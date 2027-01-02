#!/usr/bin/env node
import { spawn, spawnSync } from "node:child_process";
import {
	existsSync,
	mkdirSync,
	readFileSync,
	renameSync,
	writeFileSync,
} from "node:fs";
import { homedir } from "node:os";
import { dirname, isAbsolute, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
	API_REFERENCE_CHANNEL,
	FOLDER_PICKER_CHANNEL,
	THEME_CHANGE_EVENT,
	THEME_CHANNEL,
	UPDATES_CHECK_CHANNEL,
	UPDATES_DOWNLOAD_CHANNEL,
	UPDATES_INSTALL_CHANNEL,
	UPDATES_RESTORE_PREVIOUS_CHANNEL,
	UPDATES_SET_PREFS_CHANNEL,
	UPDATES_STATUS_CHANNEL,
	handleDesktopUpdatesRequest,
	handleOpenApiReferenceRequest,
	handlePickFolderRequest,
	handleSetThemeRequest,
	shellPreloadPath,
} from "./folder-picker.mjs";
import {
	createPhotosUpdateManager,
	readBakedUpdatePolicyStage,
} from "./updates-manager.mjs";
import {
	GATEWAY_SUITE_COOKIE_NAME,
	RECONNECT_RETRY_MS,
	RemoteConnectionController,
	archiveDamagedRemoteConnectionAndUseLocal,
	emptyRemoteConnection,
	exchangeRemoteGatewaySession,
	gatewayAppCookieName,
	parseRemoteGatewayUrl,
	probeRemoteGateway,
	readRemoteConnectionState,
	remoteConnectionFilePath,
	verifyCertificatePin,
	writeRemoteConnection,
} from "./remote-connection.mjs";
import {
	installCarriedServices,
	parseServicesCliAction,
	readServicesBundle,
	uninstallCarriedServices,
} from "./services-install.mjs";
import {
	PRODUCTION_ELECTRON_FUSES,
	photosInstallPaths,
	resolvePhotosAppsDir,
	resolvePhotosDataDir,
	resolvePhotosDesktopUserDataDir,
	resolvePhotosLogsDir,
} from "./shell-config.mjs";
import {
	SMOKE_EXPECT_ENV,
	createSmokeRecorder,
	pageOutcome,
	smokeFolder,
} from "./smoke-recorder.mjs";

const defaultSidecarUrl = "http://127.0.0.1:0";
const readyPrefix = "MINNEX_READY ";
const startupStepPrefix = "MINNEX_STARTUP_STEP ";
const dataFolderPrefix = "MINNEX_DATA_FOLDER ";
const migrationRecoveryPrefix = "MINNEX_MIGRATION_RECOVERY ";
const tokenCookie = "minnex_photos_token";
const shellScheme = "minnex-shell";
const shellStartUrl = `${shellScheme}://start/start.html`;
const modulePath = fileURLToPath(import.meta.url);
const desktopPackageRoot = resolve(dirname(modulePath), "..", "..");
const repositoryRoot = resolve(desktopPackageRoot, "..", "..");
const activeWindows = new Set();

/** How long the window waits for an engine it started to announce where it listens (covers a first build on a checkout). */
const engineStartTimeoutMs = 180_000;
/** Extended budget when the engine reports active WAL database recovery during startup. */
const walRecoveryTimeoutMs = 600_000;
/** How long the window waits for an engine it did not start to answer that it is ready before it says the app could not start. */
const engineReadyTimeoutMs = 30_000;
/** How many of the engine's last error lines the window shows when the engine stops before it is ready. */
const engineErrorLines = 20;

const DESKTOP_PACKAGE_VERSION = (() => {
	try {
		const pkg = JSON.parse(
			readFileSync(join(desktopPackageRoot, "package.json"), "utf8"),
		);
		if (typeof pkg?.version === "string" && pkg.version.trim().length > 0) {
			return pkg.version.trim();
		}
	} catch {
		// Fall through to safe fallback when package.json is unavailable.
	}
	return "0.0.0";
})();

export function readDesktopAppVersion(
	electronApp = null,
	appRoot = desktopPackageRoot,
) {
	try {
		const fromElectron = electronApp?.getVersion?.();
		if (
			typeof fromElectron === "string" &&
			/^\d+\.\d+\.\d+/.test(fromElectron)
		) {
			return fromElectron;
		}
	} catch {
		// Fall through to package.json.
	}
	try {
		const pkg = JSON.parse(readFileSync(join(appRoot, "package.json"), "utf8"));
		if (typeof pkg?.version === "string" && pkg.version.trim().length > 0) {
			return pkg.version.trim();
		}
	} catch {
		// Fall through to default version.
	}
	return DESKTOP_PACKAGE_VERSION;
}

/**
 * Resolves the bundled native engine binary at `<resourcesDir>/sidecar/minnex-photos(.exe)`,
 * or null when not present.
 */
export function resolvePackagedSidecarBinary({
	resourcesDir = process.resourcesPath ?? null,
	platform = process.platform,
	existsSyncImpl = existsSync,
} = {}) {
	if (typeof resourcesDir !== "string" || resourcesDir.length === 0) {
		return null;
	}
	const binaryName = platform === "win32" ? "minnex-photos.exe" : "minnex-photos";
	const candidate = join(resourcesDir, "sidecar", binaryName);
	return existsSyncImpl(candidate) ? candidate : null;
}

/**
 * Resolves whether the desktop shell should launch the bundled native sidecar binary
 * or the repository dev launcher.
 */
export function resolveEngineLaunchSpec({
	env = process.env,
	isPackaged = false,
	resourcesDir = process.resourcesPath ?? null,
	platform = process.platform,
	existsSyncImpl = existsSync,
} = {}) {
	const packagedBinary = resolvePackagedSidecarBinary({
		resourcesDir,
		platform,
		existsSyncImpl,
	});
	const usePackaged =
		isPackaged === true ||
		(packagedBinary !== null && env.MINNEX_SIDECAR_PREFER_REPO !== "1");
	if (usePackaged) {
		const binaryName =
			platform === "win32" ? "minnex-photos.exe" : "minnex-photos";
		const targetPath =
			packagedBinary ?? join(resourcesDir ?? "", "sidecar", binaryName);
		return {
			kind: "packaged",
			command: targetPath,
			args: [],
			cwd: dirname(targetPath),
		};
	}
	return {
		kind: "repo",
		command: resolveNodeBinary(env, platform),
		args: ["scripts/sidecar/run-sidecar-launch.mjs"],
		cwd: repositoryRoot,
	};
}

/**
 * Determines whether the desktop shell should spawn a local engine process.
 * Packaged builds default to starting the bundled native engine unless explicitly disabled
 * (`MINNEX_DESKTOP_START_SIDECAR=0`) or connecting to an explicit `MINNEX_SIDECAR_URL`.
 */
export function shouldStartLocalEngine({
	env = process.env,
	isPackaged = false,
	resourcesDir = process.resourcesPath ?? null,
	platform = process.platform,
	existsSyncImpl = existsSync,
} = {}) {
	if (env.MINNEX_DESKTOP_START_SIDECAR === "1") {
		return true;
	}
	if (env.MINNEX_DESKTOP_START_SIDECAR === "0") {
		return false;
	}
	if (
		typeof env.MINNEX_SIDECAR_URL === "string" &&
		env.MINNEX_SIDECAR_URL.trim().length > 0
	) {
		return false;
	}
	if (isPackaged === true) {
		return true;
	}
	return (
		env.MINNEX_SIDECAR_PREFER_REPO !== "1" &&
		resolvePackagedSidecarBinary({ resourcesDir, platform, existsSyncImpl }) !==
			null
	);
}

export function readDesktopLaunchContract(env = process.env) {
	return {
		app: "Minnex.Photos.Desktop",
		mode: "desktop-runtime",
		sidecarUrl: resolveSidecarUrl(env),
		sidecarLaunch: shouldStartLocalEngine({ env }) ? "start" : "connect",
		librarySourceRoot: env.MINNEX_LIBRARY_SOURCE_ROOT ?? null,
		processingProfile: env.MINNEX_PROCESSING_PROFILE ?? null,
		networkDisabled: env.MINNEX_DISABLE_NETWORK === "1",
		installPaths: photosInstallPaths(),
		fuses: { ...PRODUCTION_ELECTRON_FUSES },
	};
}

export function resolveDesktopWindowIcon({
	platform = process.platform,
	appRoot = desktopPackageRoot,
	existsSyncImpl = existsSync,
} = {}) {
	if (typeof appRoot !== "string" || appRoot.length === 0) {
		return null;
	}
	const fileName =
		platform === "win32"
			? "icon.ico"
			: platform === "linux"
				? "icon.png"
				: null;
	if (fileName === null) {
		return null;
	}
	const candidate = join(appRoot, "icons", fileName);
	return existsSyncImpl(candidate) ? candidate : null;
}

export function createElectronWindowOptions({
	preload = shellPreloadPath(),
	platform = process.platform,
	appRoot = desktopPackageRoot,
	existsSyncImpl = existsSync,
	dark = false,
} = {}) {
	const icon = resolveDesktopWindowIcon({
		platform,
		appRoot,
		existsSyncImpl,
	});
	return {
		width: 1120,
		height: 760,
		minWidth: 720,
		minHeight: 560,
		show: true,
		title: "Minnex Photos",
		backgroundColor: dark ? "#1e1b18" : "#faf8f3",
		...(platform === "win32" || platform === "linux"
			? { autoHideMenuBar: true }
			: {}),
		...(icon ? { icon } : {}),
		webPreferences: {
			contextIsolation: true,
			nodeIntegration: false,
			sandbox: true,
			...(preload ? { preload } : {}),
		},
	};
}

/** The page the window shows while the engine starts, when it needs recovery, or when a paired computer is offline. */
export function startPagePath(appRoot = desktopPackageRoot) {
	return join(appRoot, "src", "start", "start.html");
}

async function probeEngineApp({
	env = process.env,
	fetchImpl = fetch,
	engine = null,
} = {}) {
	const address = engineAddress(env, engine);
	if (address === null) {
		return { appUrl: null, status: null };
	}
	const appUrl = new URL("/", address).toString();
	try {
		const response = await fetchImpl(appUrl, {
			method: "GET",
			headers: { Accept: "text/html", ...signInHeaders(engine) },
		});
		const type = response.headers?.get?.("content-type") ?? "";
		const status =
			typeof response.status === "number"
				? response.status
				: response.ok
					? 200
					: null;
		return {
			appUrl: response.ok && type.startsWith("text/html") ? appUrl : null,
			status,
		};
	} catch {
		return { appUrl: null, status: null };
	}
}

/**
 * The app's address at the engine when the engine serves it (AM20 Part 1): the window then loads the same
 * app a browser on any device loads. Null when the engine answers without the app.
 */
export async function resolveEngineAppUrl({
	env = process.env,
	fetchImpl = fetch,
	engine = null,
} = {}) {
	const result = await probeEngineApp({ env, fetchImpl, engine });
	return result.appUrl;
}

/**
 * Keeps the window on the engine's origin: links elsewhere open in the system browser, new windows are
 * refused, and the mouse's back and forward buttons move through the app's history.
 */
export function keepWindowOnEngine(window, appUrl, shell) {
	const origin = new URL(appUrl).origin;
	const openOutside = (url) => {
		if (/^https?:/i.test(url)) {
			shell?.openExternal?.(url);
		}
	};
	window.webContents?.setWindowOpenHandler?.(({ url }) => {
		if (new URL(url, appUrl).origin !== origin) {
			openOutside(url);
		}
		return { action: "deny" };
	});
	window.webContents?.on?.("will-navigate", (event, url) => {
		if (new URL(url, appUrl).origin !== origin) {
			event.preventDefault();
			openOutside(url);
		}
	});
	window.on?.("app-command", (_event, command) => {
		const history = window.webContents?.navigationHistory;
		if (command === "browser-backward" && history?.canGoBack?.()) {
			history.goBack();
		} else if (command === "browser-forward" && history?.canGoForward?.()) {
			history.goForward();
		}
	});
}

/**
 * Waits until the engine answers that it is ready. Answers `{ ready: true }`, or `{ ready: false, reason, detail }`
 * with why the app could not start: the engine the desktop started stopped, did not announce where it listens in time,
 * could not open its library, or no engine answered in time. For a started engine, `startTimeoutMs` bounds waiting for
 * its `MINNEX_READY` line (no HTTP requests are sent before that); once it announces its address, an engine the desktop
 * started is waited for as long as its process runs, while `timeoutMs` bounds any other engine.
 */
export async function waitForEngine({
	env = process.env,
	fetchImpl = fetch,
	engine = null,
	debug = () => undefined,
	timeoutMs = engineReadyTimeoutMs,
	startTimeoutMs = engineStartTimeoutMs,
	walTimeoutMs = walRecoveryTimeoutMs,
	retryDelayMs = 200,
	attemptTimeoutMs = 2_000,
} = {}) {
	if (engine !== null && engine.ready === null) {
		const announced = await waitForEngineAnnouncement({
			engine,
			startTimeoutMs,
			walTimeoutMs,
			retryDelayMs,
		});
		if (!announced.ready) {
			return announced;
		}
	}
	const address = engineAddress(env, engine);
	if (address === null) {
		return {
			ready: false,
			reason: `The engine runs but did not say where it listens within ${formatDuration(startTimeoutMs)}.`,
			detail: engine?.errorOutput?.() ?? "",
		};
	}
	const ownEngine = engine !== null && !engine.adopted;
	const deadline = ownEngine
		? Number.POSITIVE_INFINITY
		: Date.now() + timeoutMs;
	let lastError = "";
	while (Date.now() <= deadline) {
		if (engine?.exit && !engine.adopted) {
			return engineStopped(engine);
		}
		let headers;
		try {
			headers = signInHeaders(engine);
		} catch (error) {
			return {
				ready: false,
				reason: "The engine token file could not be read.",
				detail: describeError(error),
			};
		}
		const answer = await raceEngineExit(
			askEngineReady({
				engineUrl: address,
				headers,
				fetchImpl,
				attemptTimeoutMs: Math.max(
					1,
					Math.min(attemptTimeoutMs, deadline - Date.now()),
				),
			}),
			engine,
		);
		if (answer === null) {
			if (engine?.adopted) {
				continue;
			}
			return engineStopped(engine);
		}
		if (answer.ready) {
			debug("sidecar-ready");
			return { ready: true };
		}
		if (answer.libraryError !== undefined) {
			return {
				ready: false,
				reason: "The engine could not open the library.",
				detail: answer.libraryError,
			};
		}
		lastError = answer.error;
		if (
			(await raceEngineExit(
				delay(Math.max(1, Math.min(retryDelayMs, deadline - Date.now()))),
				engine,
			)) === null &&
			!engine?.adopted
		) {
			return engineStopped(engine);
		}
	}
	const within = formatDuration(timeoutMs);
	if (engine === null) {
		return {
			ready: false,
			reason: `No engine answered at ${address} within ${within}.`,
			detail: lastError,
		};
	}
	return {
		ready: false,
		reason: `The engine did not get ready within ${within}.`,
		detail: [lastError, engine.errorOutput()]
			.filter((part) => part.length > 0)
			.join("\n\n"),
	};
}

async function waitForEngineAnnouncement({
	engine,
	startTimeoutMs,
	walTimeoutMs = walRecoveryTimeoutMs,
	retryDelayMs,
}) {
	const budgetForStep = (step) =>
		step?.phase === "wal" ? Math.max(startTimeoutMs, walTimeoutMs) : startTimeoutMs;
	let seenStep = engine.startupStep ?? null;
	let seenStepAt = engine.lastStartupStepAt ?? null;
	let activeTimeoutMs = budgetForStep(seenStep);
	let startDeadline = (seenStepAt ?? Date.now()) + activeTimeoutMs;
	const refreshDeadlineFromStep = () => {
		const currentStep = engine.startupStep ?? null;
		const currentStepAt = engine.lastStartupStepAt ?? null;
		if (currentStep === seenStep && currentStepAt === seenStepAt) {
			return;
		}
		seenStep = currentStep;
		seenStepAt = currentStepAt;
		const nextTimeoutMs = budgetForStep(currentStep);
		const stepBase = currentStepAt ?? Date.now();
		const nextDeadline = stepBase + nextTimeoutMs;
		if (nextDeadline > startDeadline) {
			startDeadline = nextDeadline;
			activeTimeoutMs = nextTimeoutMs;
		}
	};
	while (engine.ready === null) {
		if (engine.exit && !engine.adopted) {
			return engineStopped(engine);
		}
		refreshDeadlineFromStep();
		const remaining = startDeadline - Date.now();
		if (remaining <= 0) {
			break;
		}
		const step = delay(
			Math.max(1, Math.min(retryDelayMs, remaining)),
			engine.readyPromise ?? null,
		);
		if ((await raceEngineExit(step, engine)) === null) {
			if (engine.adopted) {
				break;
			}
			return engineStopped(engine);
		}
	}
	if (engine.ready !== null) {
		return { ready: true };
	}
	if (engine.exit && !engine.adopted) {
		return engineStopped(engine);
	}
	return {
		ready: false,
		reason: `The engine runs but did not say where it listens within ${formatDuration(activeTimeoutMs)}.`,
		detail: engine.errorOutput(),
	};
}

function formatDuration(ms) {
	if (ms >= 60_000 && ms % 60_000 === 0) {
		const minutes = Math.round(ms / 60_000);
		return `${minutes} minute${minutes === 1 ? "" : "s"}`;
	}
	const seconds = Math.max(1, Math.round(ms / 1000));
	return `${seconds} second${seconds === 1 ? "" : "s"}`;
}

async function resolveEffectiveRemoteState({
	env,
	platform = process.platform,
	remoteConnectionFile,
	safeStorage = undefined,
}) {
	const explicitFile =
		remoteConnectionFile ?? env.MINNEX_REMOTE_CONNECTION_FILE ?? null;
	if (
		!explicitFile &&
		env.MINNEX_SIDECAR_URL &&
		env.MINNEX_DISABLE_NETWORK === "1"
	) {
		return {
			file: null,
			state: {
				status: "missing",
				path: "",
				record: emptyRemoteConnection(),
			},
		};
	}
	const file = explicitFile ?? remoteConnectionFilePath({ env, platform });
	const state = await readRemoteConnectionState(file, "photos", {
		...(safeStorage ? { safeStorage } : {}),
		platform,
	});
	return { file, state };
}

export function installPinnedCertificateVerifier(session, pinConfig) {
	if (typeof session?.setCertificateVerifyProc !== "function") {
		return false;
	}
	let expectedHostname = null;
	let expectedPin = null;
	if (typeof pinConfig?.hostname === "string" && pinConfig.hostname.length > 0) {
		expectedHostname = pinConfig.hostname;
		expectedPin = pinConfig.certPinSha256 ?? pinConfig.certSha256 ?? null;
	} else if (
		typeof pinConfig?.tlsUrl === "string" &&
		pinConfig.tlsUrl.length > 0
	) {
		try {
			const parsedTls = new URL(pinConfig.tlsUrl);
			if (
				parsedTls.protocol === "https:" &&
				parsedTls.hostname === "127.0.0.1"
			) {
				expectedHostname = parsedTls.hostname;
				expectedPin = pinConfig.certSha256 ?? pinConfig.certPinSha256 ?? null;
			}
		} catch {
			expectedHostname = null;
		}
	} else {
		const parsed = parseRemoteGatewayUrl(pinConfig?.url, "photos");
		expectedHostname = parsed?.hostname ?? null;
		expectedPin = pinConfig?.certPinSha256 ?? null;
	}
	if (!expectedHostname || !expectedPin) {
		session.setCertificateVerifyProc(null);
		return false;
	}
	session.setCertificateVerifyProc((request, callback) => {
		if (request.hostname !== expectedHostname) {
			callback(-3); // Defer to default Chromium CA verification for any other host.
			return;
		}
		try {
			const pem = request.certificate?.data ?? "";
			const base64 = pem
				.replace(/-----BEGIN CERTIFICATE-----/g, "")
				.replace(/-----END CERTIFICATE-----/g, "")
				.replace(/\s+/g, "");
			if (!base64) {
				callback(-2);
				return;
			}
			const der = Buffer.from(base64, "base64");
			callback(verifyCertificatePin(der, expectedPin) ? 0 : -2);
		} catch {
			callback(-2);
		}
	});
	return true;
}

function localPortFromUrl(rawUrl) {
	try {
		const parsed = new URL(rawUrl);
		if (
			(parsed.protocol === "http:" || parsed.protocol === "https:") &&
			parsed.hostname === "127.0.0.1" &&
			parsed.port
		) {
			const port = Number(parsed.port);
			if (Number.isInteger(port) && port >= 1 && port <= 65535) {
				return port;
			}
		}
	} catch {
		// Fall through.
	}
	return null;
}

const STAGE_ONE_UPDATE_ENV_VARS = new Set([
	"MINNEX_RELEASE_STAGE",
	"MINNEX_UPDATE_FEED_URL",
	"MINNEX_UPDATE_REVOCATIONS_URL",
	"MINNEX_UPDATE_TIMESTAMP_URL",
]);

/**
 * Resolves the active install artifact path for pre-migration `.prev` retention.
 * On macOS, a packaged executable inside `<App>.app/Contents/MacOS/<Binary>` maps to the enclosing
 * `.app` bundle so the full signed bundle (including Electron, asar, and sidecar) is backed up intact.
 */
export function resolveActiveBinaryPath(
	execPath = process.execPath,
	platformName = process.platform,
) {
	if (typeof execPath !== "string" || execPath.length === 0) {
		return execPath;
	}
	if (platformName === "darwin") {
		const normalized = execPath.replace(/\\/g, "/");
		const match = normalized.match(/^(.*\.app)\/Contents\/MacOS\/[^/]+$/);
		if (match) {
			return match[1];
		}
	}
	return execPath;
}

export async function launchElectronDesktop({
	electron,
	env = process.env,
	argv = process.argv,
	fetchImpl = fetch,
	childProcess = { spawn },
	appRoot = desktopPackageRoot,
	startTimeoutMs = engineStartTimeoutMs,
	shutdownTimeoutMs = 10_000,
	retryDelayMs = 200,
	spawnSyncImpl = spawnSync,
	remoteConnectionFile = null,
	remoteProbe = null,
	remoteExchangeSession = null,
	remoteRetryIntervalMs = RECONNECT_RETRY_MS,
	remoteTimeoutMs = undefined,
	onChangeConnection = null,
	updatePolicy = undefined,
	updatePolicyPath = undefined,
	activeBinaryPath = undefined,
	updater = null,
	resolveDownloadedArtifactPath = undefined,
	updateColdRootKeys = undefined,
	updateNow = undefined,
	resourcesDir = process.resourcesPath ?? null,
	servicesDir = null,
	installCarriedServicesImpl = installCarriedServices,
	platform = process.platform,
	exitProcess = null,
	smokeWaitMs = 20_000,
	smokeCaptureAttempts = 5,
} = {}) {
	const loadedElectron = electron ?? (await import("electron"));
	const debug = createDesktopDebugLogger(env);
	const appVersion = readDesktopAppVersion(loadedElectron.app, appRoot);

	// Headless NSIS / CLI carried-services hooks run and exit immediately before creating any window.
	const servicesCliAction = parseServicesCliAction(argv);
	if (servicesCliAction !== null) {
		let exitCode = 0;
		let servicesResult = null;
		try {
			if (servicesCliAction === "install") {
				servicesResult = await installCarriedServicesImpl({
					resourcesDir,
					servicesDir,
					env,
					platform,
					appVersion,
					programPath: process.execPath,
					log: (line) => debug(`services-install ${line}`),
				});
			} else {
				servicesResult = await uninstallCarriedServices({
					servicesDir,
					env,
					platform,
					log: (line) => debug(`services-uninstall ${line}`),
				});
				if (
					Array.isArray(servicesResult?.kept) &&
					servicesResult.kept.length > 0
				) {
					exitCode = 1;
					const keptSummary = servicesResult.kept
						.map((name) => {
							const reason = servicesResult.keptReasons?.[name];
							return reason ? `${name} (${reason})` : name;
						})
						.join(", ");
					console.error(
						`[Minnex.Photos.Desktop] --minnex-services=uninstall could not remove: ${keptSummary}`,
					);
				}
			}
		} catch (error) {
			exitCode = 1;
			console.error(
				`[Minnex.Photos.Desktop] --minnex-services=${servicesCliAction} failed: ${describeError(error)}`,
			);
		}
		if (typeof exitProcess === "function") {
			exitProcess(exitCode);
		} else if (typeof loadedElectron.app?.exit === "function") {
			loadedElectron.app.exit(exitCode);
		} else {
			loadedElectron.app?.quit?.();
		}
		return {
			window: null,
			sidecarProcess: null,
			servicesAction: servicesCliAction,
			servicesResult,
			exitCode,
		};
	}

	const isPackaged = loadedElectron.app?.isPackaged === true;
	const useShellProtocol =
		isPackaged && typeof loadedElectron.protocol?.handle === "function";
	if (
		useShellProtocol &&
		!loadedElectron.app?.isReady?.() &&
		typeof loadedElectron.protocol?.registerSchemesAsPrivileged === "function"
	) {
		try {
			loadedElectron.protocol.registerSchemesAsPrivileged([
				{ scheme: shellScheme, privileges: { standard: true, secure: true } },
			]);
		} catch {
			// Scheme may already have been registered by electron-entry.cjs before import().
		}
	}

	const smokeDir = smokeFolder(env);
	const smoke = smokeDir
		? createSmokeRecorder(
				smokeDir,
				{
					app: "photos",
					productName: "Minnex Photos",
					version: appVersion,
					platform,
					arch: process.arch,
					electron: process.versions?.electron ?? "",
				},
				{
					expect: env[SMOKE_EXPECT_ENV] || undefined,
					waitMs: smokeWaitMs,
					captureAttempts: smokeCaptureAttempts,
				},
			)
		: null;
	smoke?.event({
		type: "start",
		packaged: Boolean(loadedElectron.app?.isPackaged),
	});

	const { file: effectiveRemoteFile, state: initialRemoteState } =
		await resolveEffectiveRemoteState({
			env,
			platform,
			remoteConnectionFile,
		});
	let initialConnection =
		initialRemoteState.status === "damaged"
			? emptyRemoteConnection()
			: initialRemoteState.record;
	let damagedRemoteState =
		initialRemoteState.status === "damaged" ? initialRemoteState : null;
	const needsOsKeychain =
		damagedRemoteState !== null ||
		Boolean(initialConnection.remote?.credential);

	if (typeof loadedElectron.app?.setName === "function") {
		loadedElectron.app.setName("Minnex Photos");
	}

	// Electron userData always lives inside the Minnex local folder (<Minnex local>/Photos/Desktop) on every OS, so
	// Electron never creates a profile folder outside Minnex/. Smoke runs without MINNEX_LOCAL_ROOT stay isolated.
	if (typeof loadedElectron.app?.setPath === "function") {
		const hasLocalRoot =
			typeof env.MINNEX_LOCAL_ROOT === "string" &&
			isAbsolute(env.MINNEX_LOCAL_ROOT);
		loadedElectron.app.setPath(
			"userData",
			!hasLocalRoot && smokeDir
				? join(smokeDir, ".user-data")
				: resolvePhotosDesktopUserDataDir({ env, platform }),
		);
	}

	if (typeof loadedElectron.app?.commandLine?.appendSwitch === "function") {
		if (!needsOsKeychain && platform === "darwin") {
			loadedElectron.app.commandLine.appendSwitch("use-mock-keychain");
		} else if (platform === "linux") {
			if (!needsOsKeychain) {
				loadedElectron.app.commandLine.appendSwitch("password-store", "basic");
			}
			loadedElectron.app.commandLine.appendSwitch("ozone-platform-hint", "auto");
		}
	}

	let onSecondInstance = () => {
		for (const existing of activeWindows) {
			if (existing.isMinimized?.()) {
				existing.restore?.();
			}
			existing.show?.();
			existing.focus?.();
		}
	};
	if (typeof loadedElectron.app?.requestSingleInstanceLock === "function") {
		const gotLock = loadedElectron.app.requestSingleInstanceLock();
		if (!gotLock) {
			loadedElectron.app.quit();
			return { window: null, sidecarProcess: null };
		}
		loadedElectron.app.on("second-instance", () => {
			onSecondInstance();
		});
	}

	const startsEngine = shouldStartLocalEngine({
		env,
		isPackaged,
		resourcesDir,
		platform,
	});
	const engineLaunchSpec = resolveEngineLaunchSpec({
		env,
		isPackaged,
		resourcesDir,
		platform,
	});
	let isRemoteMode =
		damagedRemoteState === null &&
		initialConnection.mode === "remote" &&
		initialConnection.remote !== null;
	const skipInitialLocalEngine = isRemoteMode || damagedRemoteState !== null;

	let hasCarriedServicesBundle = false;
	if (resourcesDir) {
		try {
			hasCarriedServicesBundle = readServicesBundle(resourcesDir) !== null;
		} catch {
			hasCarriedServicesBundle = true;
		}
	}
	let carriedServicesReady = !hasCarriedServicesBundle;

	const bakedUpdatePolicyStage = readBakedUpdatePolicyStage({
		policy: updatePolicy,
		policyPath: updatePolicyPath,
	});
	const stripStageOneUpdateEnv = bakedUpdatePolicyStage === 0;
	let activeEngineEnv = { ...env };
	let clearCustomLibraryEnv = false;
	let latestStartupStep =
		!skipInitialLocalEngine && hasCarriedServicesBundle
			? { phase: "services", label: "Updating shared services…" }
			: null;
	let onStartupStepReceived = (step) => {
		latestStartupStep = step;
	};
	let carriedServicesPromise = null;
	const ensureCarriedServicesInstalled = () => {
		if (carriedServicesReady || !hasCarriedServicesBundle || !resourcesDir) {
			return Promise.resolve();
		}
		if (carriedServicesPromise === null) {
			carriedServicesPromise = Promise.resolve()
				.then(() =>
					installCarriedServicesImpl({
						resourcesDir,
						servicesDir,
						env: activeEngineEnv,
						platform,
						appVersion,
						programPath: process.execPath,
						log: (line) => debug(`services-install ${line}`),
						onProgress: (label) =>
							onStartupStepReceived({ phase: "services", label }),
					}),
				)
				.then(
					(result) => {
						carriedServicesReady = true;
						return result;
					},
					(error) => {
						carriedServicesPromise = null;
						throw error;
					},
				);
		}
		return carriedServicesPromise;
	};

	// When no carried services bundle needs installation/draining, start the engine immediately
	// while Electron initializes. When carried services are bundled, show the startup window first
	// with live progress, finish carried-service upgrade/drain, and then launch the sidecar.
	let engine =
		!skipInitialLocalEngine && startsEngine && carriedServicesReady
			? startEngineProcess({
					env: activeEngineEnv,
					childProcess,
					clearCustomLibraryEnv,
					stripStageOneUpdateEnv,
					launchSpec: engineLaunchSpec,
					platform,
					spawnSyncImpl,
					onStartupStep: (step) => onStartupStepReceived(step),
				})
			: null;
	if (engine !== null) {
		smoke?.event({ type: "engine-spawned", kind: engineLaunchSpec.kind });
	}
	// The engine saves its library view when it shuts down, so the next start opens without a rebuild: it is
	// asked to stop, and stopped by force (including its process tree) only when it does not exit in time.
	let engineStopping = null;
	const shutDownEngine = () => {
		const running = engine;
		if (running === null || running.stopped) {
			return Promise.resolve();
		}
		engineStopping ??= requestSidecarShutdown({
			env: activeEngineEnv,
			fetchImpl,
			engine: running,
			sidecarProcess: running.child,
			timeoutMs: shutdownTimeoutMs,
		}).finally(() => running.stop({ force: !running.osExited }));
		return engineStopping;
	};

	try {
		await loadedElectron.app.whenReady();
	} catch (error) {
		engine?.stop();
		throw error;
	}
	debug("app-ready");
	smoke?.event({ type: "app-ready" });
	const startPage = startPagePath(appRoot);
	if (useShellProtocol) {
		const startHtml = readFileSync(startPage, "utf8");
		loadedElectron.protocol.handle(
			shellScheme,
			() =>
				new Response(startHtml, {
					headers: { "content-type": "text/html; charset=utf-8" },
				}),
		);
	}
	let currentWindow = null;
	let closed = false;
	let activeLocalPort = null;
	let activeAppUrl = null;
	let activeRemoteConfig = initialConnection.remote ?? null;
	let remoteController = null;
	let lastMainFrameHttpStatus = null;
	let keptOnEngine = false;
	let opening = false;
	let openLocalGeneration = 0;
	let pendingDataFolderError = null;
	let pendingLocalHash = "";
	let quitting = false;

	const helpActions = createDesktopHelpActions({
		getWindow: () => (closed ? null : currentWindow),
		getEngine: () => engine,
		getEnv: () => activeEngineEnv,
		getAppUrl: () => activeAppUrl,
		BrowserWindow: loadedElectron.BrowserWindow,
		fetchImpl,
		appRoot,
		platform,
		resourcesDir,
		clipboard: loadedElectron.clipboard,
		shell: loadedElectron.shell,
		dialog: smoke ? null : loadedElectron.dialog,
		debug,
	});
	let activeTheme = "system";
	const applyDesktopTheme = (next, { notifyRenderer = false } = {}) => {
		const mode = next === "light" || next === "dark" ? next : "system";
		activeTheme = mode;
		if (loadedElectron.nativeTheme && "themeSource" in loadedElectron.nativeTheme) {
			try {
				loadedElectron.nativeTheme.themeSource = mode;
			} catch {
				// Ignore read-only stub nativeTheme objects in tests.
			}
		}
		const isDark =
			mode === "dark" ||
			(mode === "system" && Boolean(loadedElectron.nativeTheme?.shouldUseDarkColors));
		try {
			currentWindow?.setBackgroundColor?.(isDark ? "#1e1b18" : "#faf8f3");
		} catch {
			// Window may be closed or mocked without setBackgroundColor.
		}
		installApplicationMenu({
			electron: loadedElectron,
			platform,
			actions: menuActions,
			theme: activeTheme,
		});
		if (notifyRenderer && !closed && currentWindow && !isRemoteMode) {
			try {
				currentWindow.webContents?.send?.(THEME_CHANGE_EVENT, mode);
			} catch {
				// Renderer may not be ready yet.
			}
		}
		return mode;
	};

	const menuActions = {
		...helpActions,
		setTheme: (mode) => applyDesktopTheme(mode, { notifyRenderer: true }),
	};
	installApplicationMenu({
		electron: loadedElectron,
		platform,
		actions: menuActions,
		theme: activeTheme,
	});

	const finishSmokeAndQuit = async (outcome) => {
		if (!smoke) {
			return;
		}
		smoke.event({
			type: "smoke-finish",
			ok: Boolean(outcome?.ok),
			status: outcome?.status ?? null,
			reason: outcome?.reason ?? null,
		});
		await smoke.finish(currentWindow, outcome);
		await shutDownEngine();
		loadedElectron.app?.quit?.();
	};

	const shutDownEngineForInstall = async () => {
		const running = engine;
		if (running === null || running.adopted || running.osExited) {
			return;
		}
		await shutDownEngine();
		if (!running.osExited && running.exited) {
			await Promise.race([
				running.exited,
				new Promise((resolveWait) => setTimeout(resolveWait, shutdownTimeoutMs)),
			]);
		}
		if (!running.osExited && running.exit === null) {
			const error = new Error(
				"Refusing to install update because the Minnex Photos engine did not exit cleanly.",
			);
			error.code = "engine_stop_unconfirmed";
			throw error;
		}
	};

	const resolvedActiveBinaryPath =
		activeBinaryPath ?? resolveActiveBinaryPath(process.execPath, platform);
	const updatesManager = createPhotosUpdateManager({
		installedVersion: appVersion,
		env: activeEngineEnv,
		platform,
		arch: process.arch,
		packaged: isPackaged,
		activeBinaryPath: resolvedActiveBinaryPath,
		fetchImpl,
		...(updatePolicy !== undefined ? { policy: updatePolicy } : {}),
		...(updatePolicyPath !== undefined ? { policyPath: updatePolicyPath } : {}),
		...(updater !== null ? { updater } : {}),
		...(resolveDownloadedArtifactPath ? { resolveDownloadedArtifactPath } : {}),
		...(updateColdRootKeys ? { coldRootKeys: updateColdRootKeys } : {}),
		...(updateNow ? { now: updateNow } : {}),
		beforeInstall: shutDownEngineForInstall,
		relaunchApp: async () => {
			await shutDownEngineForInstall();
			loadedElectron.app?.relaunch?.();
			loadedElectron.app?.exit?.(0);
		},
		log: (line) => debug(`updates ${line}`),
	});
	await updatesManager.initialize().catch((error) =>
		debug(`updates-init-failed ${describeError(error)}`),
	);

	const registerFolderPicker = () => {
		if (typeof loadedElectron.ipcMain?.handle !== "function") {
			return;
		}
		const runUpdatesIpc = (action) => (event, options) =>
			handleDesktopUpdatesRequest(
				{
					localPort: isRemoteMode ? null : activeLocalPort,
					window: currentWindow,
					windowDestroyed: closed || currentWindow === null,
					windowWebContents: currentWindow?.webContents ?? null,
					runAction: async (act, opts) => {
						if (act === "status") return updatesManager.getStatus();
						if (act === "check") return updatesManager.checkForUpdates();
						if (act === "download") return updatesManager.downloadUpdate();
						if (act === "install") return updatesManager.installNow();
						if (act === "set-prefs") return updatesManager.setPreferences(opts);
						if (act === "restore-previous") {
							return updatesManager.restorePreviousVersion({ relaunch: true });
						}
						throw new Error(`Unsupported update action: ${String(act)}`);
					},
				},
				{
					sender: event?.sender,
					senderFrameUrl: event?.senderFrame?.url ?? event?.sender?.getURL?.(),
					isMainFrame: event?.senderFrame
						? event.senderFrame === currentWindow?.webContents?.mainFrame
						: true,
					options,
				},
				action,
			);
		for (const [channel, action] of [
			[UPDATES_STATUS_CHANNEL, "status"],
			[UPDATES_CHECK_CHANNEL, "check"],
			[UPDATES_DOWNLOAD_CHANNEL, "download"],
			[UPDATES_INSTALL_CHANNEL, "install"],
			[UPDATES_SET_PREFS_CHANNEL, "set-prefs"],
			[UPDATES_RESTORE_PREVIOUS_CHANNEL, "restore-previous"],
		]) {
			loadedElectron.ipcMain.removeHandler?.(channel);
			loadedElectron.ipcMain.handle(channel, runUpdatesIpc(action));
		}
		loadedElectron.ipcMain.removeHandler?.(API_REFERENCE_CHANNEL);
		loadedElectron.ipcMain.handle(API_REFERENCE_CHANNEL, (event, options) =>
			handleOpenApiReferenceRequest(
				{
					localPort: isRemoteMode ? null : activeLocalPort,
					window: currentWindow,
					windowDestroyed: closed || currentWindow === null,
					windowWebContents: currentWindow?.webContents ?? null,
					openInWindow: () => helpActions.openLocalApiReference(),
					openInBrowser: () => helpActions.openLocalApiReferenceInBrowser(),
				},
				{
					sender: event?.sender,
					senderFrameUrl: event?.senderFrame?.url ?? event?.sender?.getURL?.(),
					isMainFrame: event?.senderFrame
						? event.senderFrame === currentWindow?.webContents?.mainFrame
						: true,
					options,
				},
			),
		);
		loadedElectron.ipcMain.removeHandler?.(THEME_CHANNEL);
		loadedElectron.ipcMain.handle(THEME_CHANNEL, (event, options) =>
			handleSetThemeRequest(
				{
					localPort: isRemoteMode ? null : activeLocalPort,
					window: currentWindow,
					windowDestroyed: closed || currentWindow === null,
					windowWebContents: currentWindow?.webContents ?? null,
					setTheme: (theme) => applyDesktopTheme(theme, { notifyRenderer: false }),
				},
				{
					sender: event?.sender,
					senderFrameUrl: event?.senderFrame?.url ?? event?.sender?.getURL?.(),
					isMainFrame: event?.senderFrame
						? event.senderFrame === currentWindow?.webContents?.mainFrame
						: true,
					options,
				},
			),
		);
		if (typeof loadedElectron.dialog?.showOpenDialog !== "function") {
			return;
		}
		loadedElectron.ipcMain.removeHandler?.(FOLDER_PICKER_CHANNEL);
		loadedElectron.ipcMain.handle(FOLDER_PICKER_CHANNEL, (event, options) =>
			handlePickFolderRequest(
				{
					localPort: isRemoteMode ? null : activeLocalPort,
					window: currentWindow,
					windowDestroyed: closed || currentWindow === null,
					windowWebContents: currentWindow?.webContents ?? null,
					showOpenDialog: (parent, dialogOptions) =>
						loadedElectron.dialog.showOpenDialog(parent, dialogOptions),
				},
				{
					sender: event?.sender,
					senderFrameUrl: event?.senderFrame?.url ?? event?.sender?.getURL?.(),
					isMainFrame: event?.senderFrame
						? event.senderFrame === currentWindow?.webContents?.mainFrame
						: true,
					options,
				},
			),
		);
	};

	const showStartPage = async (query) => {
		const targetWindow = currentWindow;
		if (!closed && targetWindow) {
			activeLocalPort = null;
			if (useShellProtocol) {
				const params = new URLSearchParams(
					Object.entries(query ?? {}).filter(
						([, value]) => value !== undefined && value !== null,
					),
				);
				const target =
					params.size > 0
						? `${shellStartUrl}?${params.toString()}`
						: shellStartUrl;
				await targetWindow.loadURL(target);
			} else {
				await targetWindow.loadFile(startPage, { query });
			}
		}
	};

	const pushStartupStepToStartPage = (step) => {
		const targetWindow = currentWindow;
		if (!step || closed || !targetWindow || activeAppUrl !== null) {
			return;
		}
		if (typeof targetWindow.webContents?.executeJavaScript !== "function") {
			return;
		}
		Promise.resolve(
			targetWindow.webContents.executeJavaScript(
				`globalThis.__minnexSetStartupStep && globalThis.__minnexSetStartupStep(${JSON.stringify(step)});`,
			),
		).catch(() => undefined);
	};
	onStartupStepReceived = (step) => {
		latestStartupStep = step;
		pushStartupStepToStartPage(step);
	};

	const openLocal = async () => {
		const targetWindow = currentWindow;
		if (!targetWindow || closed) {
			return;
		}
		const runGeneration = ++openLocalGeneration;
		opening = true;
		pendingDataFolderError = null;
		try {
			await showStartPage({
				state: "starting",
				engine:
					engine === null && !startsEngine
						? (activeEngineEnv.MINNEX_SIDECAR_URL ?? "")
						: "",
				...(latestStartupStep
					? {
							stepPhase: latestStartupStep.phase,
							stepLabel: latestStartupStep.label,
						}
					: {}),
			});
			if (!carriedServicesReady) {
				try {
					await ensureCarriedServicesInstalled();
				} catch (error) {
					const detail = describeError(error);
					debug(`services-install-failed ${detail}`);
					if (closed || currentWindow !== targetWindow) {
						return;
					}
					const reason = "Shared services could not be updated.";
					await showStartPage({
						state: "failed",
						reason,
						detail,
					});
					await finishSmokeAndQuit({
						ok: false,
						reason: `${reason} ${detail}`,
					});
					return;
				}
				if (closed || currentWindow !== targetWindow) {
					return;
				}
			}
			if (startsEngine && carriedServicesReady && engine === null) {
				latestStartupStep = null;
				engine = startEngineProcess({
					env: activeEngineEnv,
					childProcess,
					clearCustomLibraryEnv,
					stripStageOneUpdateEnv,
					launchSpec: engineLaunchSpec,
					platform,
					spawnSyncImpl,
					onStartupStep: (step) => onStartupStepReceived(step),
				});
				engineStopping = null;
				smoke?.event({ type: "engine-spawned", kind: engineLaunchSpec.kind });
			}
			const outcome = await waitForEngine({
				env: activeEngineEnv,
				fetchImpl,
				engine,
				debug,
				startTimeoutMs,
				retryDelayMs,
			});
			if (closed || currentWindow !== targetWindow) {
				return;
			}
			if (!outcome.ready) {
				const dataFolderError = outcome.dataFolderError ?? null;
				const migrationRecovery =
					outcome.migrationRecovery ?? engine?.migrationRecovery ?? null;
				pendingDataFolderError = dataFolderError;
				let canRestorePrevious = false;
				if (migrationRecovery) {
					try {
						const updateState = await updatesManager.getStatus();
						canRestorePrevious = Boolean(updateState?.canRestorePrevious);
						if (migrationRecovery.autoFallbackPrev && canRestorePrevious) {
							debug("migration-auto-fallback-prev");
							const restored = await updatesManager.restorePreviousVersion({
								relaunch: true,
							});
							if (restored?.ok) {
								return;
							}
						}
					} catch (error) {
						debug(`migration-recovery-check-failed ${describeError(error)}`);
					}
				}
				const query = {
					state: "failed",
					reason: migrationRecovery
						? "Your library was restored safely to its pre-migration backup. You can reopen the previous version or try again."
						: outcome.reason,
					detail: outcome.detail,
					...(migrationRecovery
						? {
								migrationRecovery: "1",
								...(canRestorePrevious ? { canRestorePrevious: "1" } : {}),
							}
						: {}),
					...(dataFolderError
						? {
								dataFolderCode: dataFolderError.code,
								dataFolderPath: dataFolderError.folder,
							}
						: {}),
				};
				await showStartPage(query);
				await finishSmokeAndQuit({ ok: false, reason: outcome.reason });
				return;
			}
			smoke?.event({
				type: "engine-ready",
				announcement: engine?.ready ?? null,
			});
			const probed = await probeEngineApp({
				env: activeEngineEnv,
				fetchImpl,
				engine,
			});
			const appUrl = probed.appUrl;
			if (closed || currentWindow !== targetWindow) {
				return;
			}
			if (appUrl === null) {
				const reason = `The engine at ${engineAddress(activeEngineEnv, engine)} answers, but does not serve the app.`;
				await showStartPage({
					state: "failed",
					reason,
					detail: "",
				});
				await finishSmokeAndQuit({
					ok: false,
					status: probed.status ?? undefined,
					reason,
				});
				return;
			}
			const tlsUrl = engine?.tlsUrl ?? engine?.ready?.tlsUrl ?? null;
			const certSha256 = engine?.certSha256 ?? engine?.ready?.certSha256 ?? null;
			const pinnedLoopbackTls =
				tlsUrl !== null &&
				certSha256 !== null &&
				installPinnedCertificateVerifier(targetWindow.webContents?.session, {
					tlsUrl,
					certSha256,
				});
			if (!pinnedLoopbackTls) {
				installPinnedCertificateVerifier(targetWindow.webContents?.session, null);
			}
			const uiAppUrl = pinnedLoopbackTls
				? new URL("/", tlsUrl).toString()
				: appUrl;
			if (!keptOnEngine) {
				keptOnEngine = true;
				keepWindowOnEngine(targetWindow, uiAppUrl, loadedElectron.shell);
			}
			const targetUrl = pendingLocalHash
				? new URL(pendingLocalHash, uiAppUrl).toString()
				: uiAppUrl;
			pendingLocalHash = "";
			lastMainFrameHttpStatus = null;
			try {
				await setTokenCookie(targetWindow, uiAppUrl, engine);
				activeLocalPort = localPortFromUrl(uiAppUrl);
				activeAppUrl = uiAppUrl;
				await targetWindow.loadURL(targetUrl);
			} catch (error) {
				activeLocalPort = null;
				activeAppUrl = null;
				const reason = `The app at ${uiAppUrl} could not be loaded.`;
				await showStartPage({
					state: "failed",
					reason,
					detail: describeError(error),
				});
				await finishSmokeAndQuit({
					ok: false,
					reason: `${reason} ${describeError(error)}`,
				});
				return;
			}
			debug("window-loaded");
			if (!smoke) {
				void updatesManager.startPolling().catch((error) =>
					debug(`updates-poll-start-failed ${describeError(error)}`),
				);
				void updatesManager.onHealthyBootCommitted().catch((error) =>
					debug(`updates-prev-prune-failed ${describeError(error)}`),
				);
			}
			smoke?.event({
				type: "window-loaded",
				status: lastMainFrameHttpStatus ?? probed.status,
			});
			await finishSmokeAndQuit(
				pageOutcome(lastMainFrameHttpStatus ?? probed.status),
			);
		} finally {
			if (openLocalGeneration === runGeneration) {
				opening = false;
			}
		}
	};

	const switchToLocalAndOpen = async (initialHash = "") => {
		isRemoteMode = false;
		activeLocalPort = null;
		keptOnEngine = false;
		pendingLocalHash = initialHash;
		currentWindow?.webContents?.session?.setCertificateVerifyProc?.(null);
		if (!carriedServicesReady) {
			latestStartupStep = {
				phase: "services",
				label: "Updating shared services…",
			};
		} else if (
			(engine === null || engine.exit || engine.stopped) &&
			startsEngine
		) {
			latestStartupStep = null;
			engine = startEngineProcess({
				env: activeEngineEnv,
				childProcess,
				clearCustomLibraryEnv,
				stripStageOneUpdateEnv,
				launchSpec: engineLaunchSpec,
				platform,
				spawnSyncImpl,
				onStartupStep: (step) => onStartupStepReceived(step),
			});
			engineStopping = null;
		}
		await openLocal();
	};

	const showDamagedRemotePage = async (damaged) => {
		damagedRemoteState = damaged;
		isRemoteMode = false;
		activeRemoteConfig = null;
		activeLocalPort = null;
		activeAppUrl = null;
		await showStartPage({
			state: "remote-damaged",
			filePath: damaged.path ?? effectiveRemoteFile ?? "",
			code: damaged.code ?? "invalid_schema",
			reason:
				damaged.reason ??
				"The saved remote connection file could not be read.",
		});
		await finishSmokeAndQuit({
			ok: false,
			reason: `Damaged remote connection file: ${damaged.reason ?? "invalid"}`,
		});
	};

	const clearRemoteGatewayCookies = async (targetWindow, remoteConfig) => {
		const ses = targetWindow?.webContents?.session;
		if (!remoteConfig || !ses?.cookies?.remove) {
			return;
		}
		const parsed = parseRemoteGatewayUrl(remoteConfig.url, "photos");
		if (!parsed) {
			return;
		}
		await ses.cookies
			.remove(remoteConfig.url, gatewayAppCookieName("photos"))
			.catch(() => undefined);
		await ses.cookies
			.remove(`${parsed.origin}/`, GATEWAY_SUITE_COOKIE_NAME)
			.catch(() => undefined);
	};

	const openRemote = async (remoteConfig) => {
		const targetWindow = currentWindow;
		if (!targetWindow || closed) {
			return;
		}
		activeRemoteConfig = remoteConfig;
		damagedRemoteState = null;
		opening = true;
		activeLocalPort = null;
		let controller = null;
		try {
			await showStartPage({
				state: "starting",
				engine: remoteConfig.friendlyName || remoteConfig.url,
			});
			installPinnedCertificateVerifier(
				targetWindow.webContents?.session,
				remoteConfig,
			);
			remoteController?.dispose();
			controller = new RemoteConnectionController({
				file:
					effectiveRemoteFile ??
					remoteConnectionFilePath({ env: activeEngineEnv, platform }),
				app: "photos",
				productName: "Minnex Photos",
				safeStorage: loadedElectron.safeStorage,
				platform,
				probe:
					remoteProbe ??
					((cfg, probeOptions) =>
						probeRemoteGateway(cfg, "photos", probeOptions)),
				exchangeSession:
					remoteExchangeSession ??
					((cfg, bearerToken, exchangeOptions) =>
						exchangeRemoteGatewaySession(
							cfg,
							"photos",
							bearerToken,
							exchangeOptions,
						)),
				retryIntervalMs: remoteRetryIntervalMs,
				timeoutMs: remoteTimeoutMs,
				applySessionCookies: async (cookies, config, selectionId) => {
					if (
						closed ||
						currentWindow !== targetWindow ||
						!controller.isSelectionCurrent(selectionId)
					) {
						return;
					}
					const ses = targetWindow.webContents?.session;
					for (const cookie of cookies) {
						if (
							closed ||
							currentWindow !== targetWindow ||
							!controller.isSelectionCurrent(selectionId)
						) {
							return;
						}
						await ses?.cookies?.set?.(cookie);
					}
					if (
						!cookies.some((c) => c.name === GATEWAY_SUITE_COOKIE_NAME) &&
						ses?.cookies?.remove
					) {
						const parsed = parseRemoteGatewayUrl(config.url, "photos");
						if (parsed) {
							await ses.cookies
								.remove(`${parsed.origin}/`, GATEWAY_SUITE_COOKIE_NAME)
								.catch(() => undefined);
						}
					}
				},
				onConnected: async ({ config, selectionId }) => {
					if (
						closed ||
						currentWindow !== targetWindow ||
						!controller.isSelectionCurrent(selectionId)
					) {
						return;
					}
					activeLocalPort = null;
					activeRemoteConfig = config;
					if (!keptOnEngine) {
						keptOnEngine = true;
						keepWindowOnEngine(targetWindow, config.url, loadedElectron.shell);
					}
					lastMainFrameHttpStatus = null;
					activeAppUrl = config.url;
					if (!controller.isSelectionCurrent(selectionId)) {
						return;
					}
					await targetWindow.loadURL(config.url);
					debug("remote-window-loaded");
					await finishSmokeAndQuit(pageOutcome(lastMainFrameHttpStatus ?? 200));
				},
				onUnreachable: async (reconnect) => {
					if (closed || currentWindow !== targetWindow) return;
					await showStartPage({
						state: "remote-offline",
						friendlyName: reconnect.friendlyName,
						gatewayUrl: reconnect.gatewayUrl,
						gatewayPath: "/photos/",
						lanIps: (reconnect.lanIps ?? []).join(", "),
						vpnIps: (reconnect.vpnIps ?? []).join(", "),
						hardwareSummary: reconnect.hardwareSummary ?? "",
						appVersion: reconnect.appVersion ?? "",
						itemCount:
							reconnect.itemCount === null || reconnect.itemCount === undefined
								? ""
								: String(reconnect.itemCount),
						lastConnectedAt: reconnect.lastConnectedAt ?? "",
						reason: reconnect.reason,
						reasonCode: reconnect.reasonCode ?? "",
						hostErrorCode: reconnect.hostErrorCode ?? "",
						retrySeconds: String(reconnect.retryIntervalSeconds),
					});
					await finishSmokeAndQuit({ ok: false, reason: reconnect.reason });
				},
				onUseLocal: async () => {
					if (closed || currentWindow !== targetWindow) return;
					const previousRemote = activeRemoteConfig;
					activeRemoteConfig = null;
					await clearRemoteGatewayCookies(targetWindow, previousRemote);
					await switchToLocalAndOpen();
				},
			});
			remoteController = controller;
			await controller.connect(remoteConfig);
		} finally {
			if (controller === null || remoteController === controller) {
				opening = false;
			}
		}
	};

	const createMainWindow = () => {
		const isDark =
			activeTheme === "dark" ||
			(activeTheme === "system" && Boolean(loadedElectron.nativeTheme?.shouldUseDarkColors));
		const win = new loadedElectron.BrowserWindow(
			createElectronWindowOptions({ platform, appRoot, dark: isDark }),
		);
		currentWindow = win;
		closed = false;
		keptOnEngine = false;
		lastMainFrameHttpStatus = null;
		activeWindows.add(win);
		debug("window-created");
		smoke?.event({ type: "window-created" });
		registerFolderPicker();

		win.webContents?.on?.(
			"did-navigate",
			(_event, _navUrl, httpResponseCode) => {
				if (
					currentWindow === win &&
					typeof httpResponseCode === "number" &&
					httpResponseCode > 0
				) {
					lastMainFrameHttpStatus = httpResponseCode;
				}
			},
		);

		win.webContents?.on?.("did-finish-load", () => {
			if (
				currentWindow === win &&
				latestStartupStep !== null &&
				activeAppUrl === null
			) {
				pushStartupStepToStartPage(latestStartupStep);
			}
		});

		// Start page actions: missing-folder recovery, retry, and remote-offline reconnect controls.
		win.webContents?.on?.("will-navigate", (event, url) => {
			const showing = win.webContents.getURL?.();
			const action = startPageAction(url);
			const isStartOrigin =
				showing === undefined ||
				showing.startsWith("file:") ||
				showing.startsWith(`${shellScheme}:`);
			if (action === null || !isStartOrigin) {
				return;
			}
			event.preventDefault?.();
			if (closed || currentWindow !== win) {
				return;
			}
			const isRemoteOverrideAction =
				action === "remote-use-local" ||
				action === "remote-change" ||
				action === "remote-retry" ||
				action === "remote-damaged-retry" ||
				action === "remote-archive-use-local";
			if (opening && !isRemoteOverrideAction) {
				return;
			}
			if (action === "remote-damaged-retry") {
				const targetFile =
					effectiveRemoteFile ??
					remoteConnectionFilePath({ env: activeEngineEnv, platform });
				readRemoteConnectionState(targetFile, "photos", {
					...(loadedElectron.safeStorage
						? { safeStorage: loadedElectron.safeStorage }
						: {}),
					platform,
				})
					.then(async (nextState) => {
						if (closed || currentWindow !== win) return;
						if (nextState.status === "damaged") {
							await showDamagedRemotePage(nextState);
							return;
						}
						damagedRemoteState = null;
						initialConnection = nextState.record;
						if (
							nextState.status === "ok" &&
							nextState.migratedFrom === "minnex.remote-connection/1"
						) {
							await writeRemoteConnection(
								targetFile,
								nextState.record,
								"photos",
							).catch(() => undefined);
						}
						if (
							nextState.record.mode === "remote" &&
							nextState.record.remote
						) {
							isRemoteMode = true;
							await openRemote(nextState.record.remote);
						} else {
							await switchToLocalAndOpen();
						}
					})
					.catch((error) =>
						debug(`remote-damaged-retry-failed ${describeError(error)}`),
					);
				return;
			}
			if (action === "remote-archive-use-local") {
				const targetFile =
					effectiveRemoteFile ??
					remoteConnectionFilePath({ env: activeEngineEnv, platform });
				archiveDamagedRemoteConnectionAndUseLocal(targetFile, "photos")
					.then(async () => {
						if (closed || currentWindow !== win) return;
						damagedRemoteState = null;
						await switchToLocalAndOpen();
					})
					.catch((error) => {
						debug(`remote-archive-use-local-failed ${describeError(error)}`);
						void showStartPage({
							state: "remote-damaged",
							filePath: targetFile,
							code: "archive_failed",
							reason: `Could not archive the damaged file: ${describeError(error)}`,
						});
					});
				return;
			}
			if (action === "remote-retry") {
				if (!isRemoteMode || !remoteController) {
					return;
				}
				remoteController
					.retryNow()
					.catch((error) => debug(`remote-retry-failed ${describeError(error)}`));
				return;
			}
			if (action === "remote-change") {
				if (!isRemoteMode || !remoteController) {
					return;
				}
				if (typeof onChangeConnection === "function") {
					Promise.resolve(
						onChangeConnection({
							window: win,
							remoteController,
							remoteFile: effectiveRemoteFile,
						}),
					).catch((error) =>
						debug(`remote-change-failed ${describeError(error)}`),
					);
				} else {
					remoteController.cancelSelection();
					switchToLocalAndOpen("/settings#network").catch((error) =>
						debug(`remote-change-failed ${describeError(error)}`),
					);
				}
				return;
			}
			if (action === "remote-use-local") {
				if (!isRemoteMode || !remoteController) {
					return;
				}
				remoteController
					.useLocalLibrary()
					.catch((error) =>
						debug(`remote-use-local-failed ${describeError(error)}`),
					);
				return;
			}
			if (action === "restore-previous-version") {
				updatesManager
					.restorePreviousVersion({ relaunch: true })
					.then((result) => {
						if (!result?.ok) {
							return showStartPage({
								state: "failed",
								migrationRecovery: "1",
								reason:
									result?.reason ??
									"No previous version backup is available to restore.",
								detail: result?.manualCommand ?? "",
							});
						}
					})
					.catch((error) =>
						debug(`restore-previous-failed ${describeError(error)}`),
					);
				return;
			}
			if (action === "create-empty-library") {
				const folder =
					pendingDataFolderError?.code === "missing"
						? pendingDataFolderError.folder
						: null;
				if (folder === null) {
					return;
				}
				pendingDataFolderError = null;
				try {
					createMissingDataFolder(folder);
				} catch (error) {
					showStartPage({
						state: "failed",
						reason: `The library folder ${folder} could not be created.`,
						detail: describeError(error),
					}).catch((showError) =>
						debug(`start-failed ${describeError(showError)}`),
					);
					return;
				}
			} else if (action === "use-default-library") {
				if (pendingDataFolderError === null) {
					return;
				}
				pendingDataFolderError = null;
				try {
					clearPhotosDataLocation({ env: activeEngineEnv });
				} catch (error) {
					showStartPage({
						state: "failed",
						reason: "The saved custom library location could not be cleared.",
						detail: describeError(error),
					}).catch((showError) =>
						debug(`start-failed ${describeError(showError)}`),
					);
					return;
				}
				const { MINNEX_PHOTOS_HOME: _home, ...nextEnv } = activeEngineEnv;
				activeEngineEnv = nextEnv;
				clearCustomLibraryEnv = true;
			}
			if (!carriedServicesReady) {
				latestStartupStep = {
					phase: "services",
					label: "Updating shared services…",
				};
			} else if (engine?.exit || engine?.stopped) {
				latestStartupStep = null;
				engine = startEngineProcess({
					env: activeEngineEnv,
					childProcess,
					clearCustomLibraryEnv,
					stripStageOneUpdateEnv,
					launchSpec: engineLaunchSpec,
					platform,
					spawnSyncImpl,
					onStartupStep: (step) => onStartupStepReceived(step),
				});
				engineStopping = null;
			}
			openLocal().catch((error) => debug(`start-failed ${describeError(error)}`));
		});

		win.on?.("closed", () => {
			activeWindows.delete(win);
			if (currentWindow === win) {
				closed = true;
				currentWindow = null;
				activeLocalPort = null;
				activeAppUrl = null;
				keptOnEngine = false;
				remoteController?.dispose();
				helpActions.closeLocalApiReference();
				loadedElectron.ipcMain?.removeHandler?.(FOLDER_PICKER_CHANNEL);
				loadedElectron.ipcMain?.removeHandler?.(API_REFERENCE_CHANNEL);
				loadedElectron.ipcMain?.removeHandler?.(UPDATES_STATUS_CHANNEL);
				loadedElectron.ipcMain?.removeHandler?.(UPDATES_CHECK_CHANNEL);
				loadedElectron.ipcMain?.removeHandler?.(UPDATES_DOWNLOAD_CHANNEL);
				loadedElectron.ipcMain?.removeHandler?.(UPDATES_INSTALL_CHANNEL);
				loadedElectron.ipcMain?.removeHandler?.(UPDATES_SET_PREFS_CHANNEL);
				loadedElectron.ipcMain?.removeHandler?.(UPDATES_RESTORE_PREVIOUS_CHANNEL);
			}
			debug("window-closed");
		});

		return win;
	};

	const focusOrReopenWindow = () => {
		if (quitting) {
			return;
		}
		if (currentWindow && !closed && !currentWindow.isDestroyed?.()) {
			if (currentWindow.isMinimized?.()) {
				currentWindow.restore?.();
			}
			currentWindow.show?.();
			currentWindow.focus?.();
			if (platform === "darwin") {
				loadedElectron.app?.focus?.({ steal: true });
			}
			return;
		}
		const reopened = createMainWindow();
		reopened.show?.();
		reopened.focus?.();
		if (platform === "darwin") {
			loadedElectron.app?.focus?.({ steal: true });
		}
		if (damagedRemoteState !== null) {
			void showDamagedRemotePage(damagedRemoteState).catch((error) =>
				debug(`reopen-damaged-remote-failed ${describeError(error)}`),
			);
			return;
		}
		if (isRemoteMode && activeRemoteConfig) {
			void openRemote(activeRemoteConfig).catch((error) =>
				debug(`reopen-remote-failed ${describeError(error)}`),
			);
			return;
		}
		if (!carriedServicesReady) {
			latestStartupStep ??= {
				phase: "services",
				label: "Updating shared services…",
			};
		} else if (
			(engine === null || engine.exit || engine.stopped) &&
			startsEngine
		) {
			latestStartupStep = null;
			engine = startEngineProcess({
				env: activeEngineEnv,
				childProcess,
				clearCustomLibraryEnv,
				stripStageOneUpdateEnv,
				launchSpec: engineLaunchSpec,
				platform,
				spawnSyncImpl,
				onStartupStep: (step) => onStartupStepReceived(step),
			});
			engineStopping = null;
		}
		void openLocal().catch((error) =>
			debug(`reopen-local-failed ${describeError(error)}`),
		);
	};

	onSecondInstance = () => {
		focusOrReopenWindow();
	};

	const window = createMainWindow();

	// Standard OS lifecycle: Windows and Linux quit when the last window closes; macOS stays open
	// in the Dock with the local engine running until Quit, and clicking the Dock icon reopens the window.
	loadedElectron.app.on("window-all-closed", () => {
		remoteController?.dispose();
		if (platform !== "darwin") {
			loadedElectron.app.quit();
		}
	});
	loadedElectron.app.on("activate", () => {
		focusOrReopenWindow();
	});
	loadedElectron.app.on("before-quit", (event) => {
		updatesManager.stopPolling();
		remoteController?.dispose();
		helpActions.closeLocalApiReference();
		if (quitting) {
			return;
		}
		if (engine === null || engine.stopped || engine.adopted || engine.osExited || engine.exit) {
			quitting = true;
			updatesManager.handleBeforeQuit();
			return;
		}
		// Quit once the engine has saved its state and exited; never arm auto-install if stop is unconfirmed.
		quitting = true;
		event?.preventDefault?.();
		const running = engine;
		void shutDownEngine()
			.then(async () => {
				if (!running.osExited && running.exit === null && running.exited) {
					await Promise.race([
						running.exited,
						new Promise((resolveWait) => setTimeout(resolveWait, shutdownTimeoutMs)),
					]);
				}
				if (!running.osExited && running.exit === null) {
					updatesManager.disarmAutoInstall("engine_stop_unconfirmed");
				} else {
					updatesManager.handleBeforeQuit();
				}
			})
			.catch(() => {
				updatesManager.disarmAutoInstall("engine_stop_unconfirmed");
			})
			.finally(() => loadedElectron.app.quit());
	});

	window.show?.();
	debug("window-shown");
	window.focus?.();
	debug("window-focused");
	try {
		if (damagedRemoteState !== null) {
			await showDamagedRemotePage(damagedRemoteState);
		} else if (isRemoteMode) {
			if (effectiveRemoteFile && loadedElectron.safeStorage) {
				const postReadyState = await readRemoteConnectionState(
					effectiveRemoteFile,
					"photos",
					{ safeStorage: loadedElectron.safeStorage, platform },
				);
				if (postReadyState.status === "damaged") {
					await showDamagedRemotePage(postReadyState);
					return {
						window: currentWindow,
						sidecarProcess: engine?.child ?? null,
						remoteController,
						updatesManager,
					};
				}
			}
			if (
				effectiveRemoteFile &&
				initialRemoteState.status === "ok" &&
				initialRemoteState.migratedFrom === "minnex.remote-connection/1"
			) {
				await writeRemoteConnection(
					effectiveRemoteFile,
					initialConnection,
					"photos",
				).catch(() => undefined);
			}
			await openRemote(initialConnection.remote);
		} else {
			if (
				effectiveRemoteFile &&
				initialRemoteState.status === "ok" &&
				initialRemoteState.migratedFrom === "minnex.remote-connection/1"
			) {
				await writeRemoteConnection(
					effectiveRemoteFile,
					initialConnection,
					"photos",
				).catch(() => undefined);
			}
			await openLocal();
		}
	} catch (error) {
		await finishSmokeAndQuit({ ok: false, reason: describeError(error) }).catch(
			() => {},
		);
		remoteController?.dispose();
		engine?.stop();
		throw error;
	}
	return {
		window: currentWindow,
		sidecarProcess: engine?.child ?? null,
		remoteController,
		updatesManager,
	};
}

export function buildDesktopMcpSetupSnippet({
	env = process.env,
	platform = process.platform,
	resourcesDir = process.resourcesPath ?? null,
	existsSyncImpl = existsSync,
	readFileSyncImpl = readFileSync,
} = {}) {
	let command = null;
	let args = ["mcp"];
	const packaged = resolvePackagedSidecarBinary({
		resourcesDir,
		platform,
		existsSyncImpl,
	});
	if (packaged) {
		command = packaged;
	} else {
		const recordPath = join(
			resolvePhotosAppsDir({ env, platform }),
			"photos.json",
		);
		if (existsSyncImpl(recordPath)) {
			try {
				const record = JSON.parse(readFileSyncImpl(recordPath, "utf8"));
				if (
					typeof record?.mcp?.command === "string" &&
					record.mcp.command.trim().length > 0
				) {
					command = record.mcp.command.trim();
				} else if (
					typeof record?.executable === "string" &&
					record.executable.trim().length > 0
				) {
					command = record.executable.trim();
				}
				if (Array.isArray(record?.mcp?.args) && record.mcp.args.length > 0) {
					const validArgs = record.mcp.args.filter(
						(item) => typeof item === "string" && item.length > 0,
					);
					if (validArgs.length > 0) {
						args = validArgs;
					}
				}
			} catch {
				// Fall back to canonical command name when the app record cannot be parsed.
			}
		}
	}
	return JSON.stringify(
		{
			mcpServers: {
				"minnex-photos": {
					command: command ?? "minnex-photos",
					args,
				},
			},
		},
		null,
		2,
	);
}

function resolveNavigableEngineTarget(env, engine, activeAppUrl) {
	const localOrigins = new Set();
	let localBaseUrl = null;
	for (const candidate of [
		engineUiAddress(env, engine),
		engineAddress(env, engine),
	]) {
		if (!candidate) {
			continue;
		}
		try {
			const parsed = new URL(candidate);
			if (parsed.port !== "0") {
				localOrigins.add(parsed.origin);
				localBaseUrl ??= new URL("/", parsed).toString();
			}
		} catch {
			// Ignore malformed candidate URLs.
		}
	}
	if (typeof activeAppUrl === "string" && activeAppUrl.length > 0) {
		try {
			const activeParsed = new URL(activeAppUrl);
			return {
				baseUrl: activeAppUrl,
				isLocalEngine: localOrigins.has(activeParsed.origin),
			};
		} catch {
			return null;
		}
	}
	if (!localBaseUrl) {
		return null;
	}
	return { baseUrl: localBaseUrl, isLocalEngine: true };
}

export function createDesktopHelpActions({
	getWindow = () => null,
	getEngine = () => null,
	getEnv = () => process.env,
	getAppUrl = () => null,
	BrowserWindow = null,
	fetchImpl = fetch,
	appRoot = undefined,
	platform = process.platform,
	resourcesDir = process.resourcesPath ?? null,
	clipboard = null,
	shell = null,
	dialog = null,
	existsSyncImpl = existsSync,
	mkdirSyncImpl = mkdirSync,
	readFileSyncImpl = readFileSync,
	debug = () => undefined,
} = {}) {
	let docsWindow = null;

	const notifyUser = (message, detail = "") => {
		if (typeof dialog?.showMessageBox !== "function") {
			return;
		}
		const window = getWindow();
		const options = {
			type: "info",
			title: "Minnex Photos",
			message,
			...(detail ? { detail } : {}),
		};
		try {
			const pending = window
				? dialog.showMessageBox(window, options)
				: dialog.showMessageBox(options);
			Promise.resolve(pending).catch(() => undefined);
		} catch {
			// Ignore dialog feedback errors in headless environments.
		}
	};

	const navigateToEnginePath = async (relativePath, eventTag, label) => {
		const window = getWindow();
		const env = getEnv() ?? process.env;
		const engine = getEngine();
		const target = resolveNavigableEngineTarget(env, engine, getAppUrl());
		if (!target || typeof window?.loadURL !== "function") {
			debug(`${eventTag}-unavailable`);
			notifyUser(
				`${label} is unavailable right now.`,
				"Wait for the Minnex Photos engine to finish starting, then try again.",
			);
			return { ok: false, reason: "engine_unavailable" };
		}
		try {
			if (target.isLocalEngine) {
				await setTokenCookie(window, target.baseUrl, engine);
			}
			const targetUrl = new URL(relativePath, target.baseUrl).toString();
			await window.loadURL(targetUrl);
			return { ok: true, url: targetUrl };
		} catch (error) {
			const reason = describeError(error);
			debug(`${eventTag}-failed ${reason}`);
			notifyUser(`Could not open ${label}.`, reason);
			return { ok: false, reason };
		}
	};

	const openLocalApiReference = async () => {
		const env = getEnv() ?? process.env;
		const engine = getEngine();
		const target = resolveNavigableEngineTarget(env, engine, getAppUrl());
		const mainWindow = getWindow();
		const canSpawnWindow = typeof BrowserWindow === "function";
		if (!target || (!canSpawnWindow && typeof mainWindow?.loadURL !== "function")) {
			debug("help-api-docs-unavailable");
			notifyUser(
				"Local API Reference is unavailable right now.",
				"Wait for the Minnex Photos engine to finish starting, then try again.",
			);
			return { ok: false, reason: "engine_unavailable" };
		}
		const targetUrl = new URL("api/docs", target.baseUrl).toString();
		try {
			if (canSpawnWindow) {
				if (docsWindow && !docsWindow.isDestroyed?.()) {
					if (target.isLocalEngine) {
						await setTokenCookie(docsWindow, target.baseUrl, engine, readFileSyncImpl);
					}
					await docsWindow.loadURL?.(targetUrl);
					if (docsWindow.isMinimized?.()) {
						docsWindow.restore?.();
					}
					docsWindow.show?.();
					docsWindow.focus?.();
					return { ok: true, url: targetUrl, mode: "window", reused: true };
				}
				const icon = resolveDesktopWindowIcon({ platform, appRoot, existsSyncImpl });
				const created = new BrowserWindow({
					width: 1200,
					height: 820,
					minWidth: 720,
					minHeight: 540,
					show: true,
					title: "Minnex Photos Local API Reference",
					backgroundColor: "#f7f5f0",
					...(platform === "darwin" ? {} : { autoHideMenuBar: true }),
					...(icon ? { icon } : {}),
					webPreferences: {
						contextIsolation: true,
						nodeIntegration: false,
						sandbox: true,
					},
				});
				docsWindow = created;
				created.on?.("closed", () => {
					if (docsWindow === created) {
						docsWindow = null;
					}
				});
				keepWindowOnEngine(created, target.baseUrl, shell ?? undefined);
				if (target.isLocalEngine) {
					await setTokenCookie(created, target.baseUrl, engine, readFileSyncImpl);
				}
				await created.loadURL?.(targetUrl);
				return { ok: true, url: targetUrl, mode: "window", reused: false };
			}
			if (target.isLocalEngine) {
				await setTokenCookie(mainWindow, target.baseUrl, engine, readFileSyncImpl);
			}
			await mainWindow.loadURL(targetUrl);
			return { ok: true, url: targetUrl };
		} catch (error) {
			const reason = describeError(error);
			debug(`help-api-docs-failed ${reason}`);
			notifyUser("Could not open Local API Reference.", reason);
			return { ok: false, reason };
		}
	};

	const openLocalApiReferenceInBrowser = async () => {
		const env = getEnv() ?? process.env;
		const engine = getEngine();
		const target = resolveNavigableEngineTarget(env, engine, getAppUrl());
		if (!target) {
			debug("help-api-docs-browser-unavailable");
			notifyUser(
				"Local API Reference is unavailable right now.",
				"Wait for the Minnex Photos engine to finish starting, then try again.",
			);
			return { ok: false, reason: "engine_unavailable" };
		}
		if (typeof shell?.openExternal !== "function") {
			debug("help-api-docs-browser-shell-unavailable");
			notifyUser("Could not open Local API Reference in your browser.");
			return { ok: false, reason: "shell_unavailable" };
		}
		try {
			if (!target.isLocalEngine) {
				const remoteUrl = new URL("api/docs", target.baseUrl).toString();
				await shell.openExternal(remoteUrl);
				return { ok: true, url: remoteUrl, mode: "browser" };
			}
			const readyInfo = typeof engine?.ready === "function" ? engine.ready() : engine?.ready;
			const httpBase = engine?.httpUrl ?? readyInfo?.url ?? target.baseUrl;
			const browserBase = new URL("/", httpBase).toString();
			const token = launchToken(engine, readFileSyncImpl);
			if (!token || typeof fetchImpl !== "function") {
				const reason = !token ? "missing_launch_token" : "fetch_unavailable";
				debug(`help-api-docs-browser-failed ${reason}`);
				notifyUser(
					"Could not open Local API Reference in your browser.",
					"The desktop app could not open an authenticated browser session right now. Try opening Local API Reference in a window instead.",
				);
				return { ok: false, reason };
			}
			const codeUrl = new URL("api/v1/auth/code", browserBase).toString();
			const response = await fetchImpl(codeUrl, {
				method: "POST",
				headers: { Authorization: `Bearer ${token}` },
			});
			if (!response?.ok) {
				throw new Error(`Auth code request failed (${response?.status ?? "unknown"}).`);
			}
			const body = typeof response.json === "function"
				? await response.json()
				: JSON.parse(await response.text());
			const code = typeof body?.code === "string" ? body.code.trim() : "";
			if (!code) {
				throw new Error("Engine returned an empty sign-in code.");
			}
			const authUrl = new URL(
				`auth?code=${encodeURIComponent(code)}&next=api/docs`,
				browserBase,
			).toString();
			await shell.openExternal(authUrl);
			return { ok: true, url: authUrl, mode: "browser" };
		} catch (error) {
			const reason = describeError(error);
			debug(`help-api-docs-browser-failed ${reason}`);
			notifyUser("Could not open Local API Reference in your browser.", reason);
			return { ok: false, reason };
		}
	};

	const closeLocalApiReference = () => {
		const openDocs = docsWindow;
		docsWindow = null;
		if (openDocs && !openDocs.isDestroyed?.()) {
			try {
				openDocs.close?.();
			} catch {
				// Ignore errors if the secondary docs window is already closing.
			}
		}
	};

	return {
		openLocalApiReference,
		openLocalApiReferenceInBrowser,
		closeLocalApiReference,
		copyMcpSetup: () => {
			const env = getEnv() ?? process.env;
			const snippet = buildDesktopMcpSetupSnippet({
				env,
				platform,
				resourcesDir,
				existsSyncImpl,
				readFileSyncImpl,
			});
			if (typeof clipboard?.writeText !== "function") {
				debug("help-clipboard-unavailable");
				notifyUser(
					"Could not copy MCP setup to the clipboard.",
					"Open Settings -> Developers & assistants to view and copy the JSON snippet.",
				);
				return { ok: false, reason: "clipboard_unavailable", snippet };
			}
			clipboard.writeText(snippet);
			notifyUser(
				"MCP setup copied to clipboard.",
				"Paste the JSON snippet into your MCP client configuration.",
			);
			return { ok: true, snippet };
		},
		openDataFolder: async () => {
			const env = getEnv() ?? process.env;
			const folder = resolvePhotosDataDir({
				env,
				platform,
				existsSyncImpl,
				readFileSyncImpl,
			});
			if (!existsSyncImpl(folder)) {
				debug("help-data-folder-missing");
				notifyUser("The library data folder does not exist yet.", folder);
				return { ok: false, reason: "folder_missing", path: folder };
			}
			if (typeof shell?.openPath !== "function") {
				debug("help-shell-unavailable");
				notifyUser("Could not open the library data folder.", folder);
				return { ok: false, reason: "shell_unavailable", path: folder };
			}
			try {
				const err = await shell.openPath(folder);
				if (typeof err === "string" && err.length > 0) {
					debug(`help-data-folder-failed ${err}`);
					notifyUser("Could not open the library data folder.", err);
					return { ok: false, reason: err, path: folder };
				}
				return { ok: true, path: folder };
			} catch (error) {
				const reason = describeError(error);
				debug(`help-data-folder-failed ${reason}`);
				notifyUser("Could not open the library data folder.", reason);
				return { ok: false, reason, path: folder };
			}
		},
		openLogsFolder: async () => {
			const env = getEnv() ?? process.env;
			const folder = resolvePhotosLogsDir({ env, platform });
			try {
				if (!existsSyncImpl(folder)) {
					mkdirSyncImpl(folder, { recursive: true });
				}
			} catch (error) {
				const reason = describeError(error);
				debug(`help-logs-folder-mkdir-failed ${reason}`);
				notifyUser("Could not prepare the logs folder.", reason);
				return { ok: false, reason, path: folder };
			}
			if (typeof shell?.openPath !== "function") {
				debug("help-shell-unavailable");
				notifyUser("Could not open the logs folder.", folder);
				return { ok: false, reason: "shell_unavailable", path: folder };
			}
			try {
				const err = await shell.openPath(folder);
				if (typeof err === "string" && err.length > 0) {
					debug(`help-logs-folder-failed ${err}`);
					notifyUser("Could not open the logs folder.", err);
					return { ok: false, reason: err, path: folder };
				}
				return { ok: true, path: folder };
			} catch (error) {
				const reason = describeError(error);
				debug(`help-logs-folder-failed ${reason}`);
				notifyUser("Could not open the logs folder.", reason);
				return { ok: false, reason, path: folder };
			}
		},
		openThirdPartyNotices: () =>
			navigateToEnginePath(
				"settings?part=about&notices=1",
				"help-notices",
				"Third-Party Notices",
			),
	};
}

export function installApplicationMenu({
	electron,
	platform = process.platform,
	actions = {},
	theme = "system",
}) {
	const menu = electron?.Menu;
	if (
		typeof menu?.buildFromTemplate === "function" &&
		typeof menu.setApplicationMenu === "function"
	) {
		menu.setApplicationMenu(
			menu.buildFromTemplate(
				createApplicationMenuTemplate({ platform, actions, theme }),
			),
		);
	}
}

export function createApplicationMenuTemplate({
	platform = process.platform,
	actions = {},
	theme = "system",
} = {}) {
	const currentTheme = theme === "light" || theme === "dark" ? theme : "system";
	const runMenuAction = (fn) => {
		try {
			Promise.resolve(fn?.()).catch(() => undefined);
		} catch {
			// Prevent unhandled synchronous or asynchronous menu errors.
		}
	};
	const editMenu = {
		label: "Edit",
		submenu: [
			{ role: "undo" },
			{ role: "redo" },
			{ type: "separator" },
			{ role: "cut" },
			{ role: "copy" },
			{ role: "paste" },
			{ role: "selectAll" },
		],
	};
	const viewMenu = {
		label: "View",
		submenu: [
			{ role: "reload" },
			{ role: "forceReload" },
			{ role: "toggleDevTools" },
			{ type: "separator" },
			{
				label: "Appearance",
				submenu: [
					{
						label: "System",
						type: "radio",
						checked: currentTheme === "system",
						click: () => runMenuAction(() => actions.setTheme?.("system")),
					},
					{
						label: "Light",
						type: "radio",
						checked: currentTheme === "light",
						click: () => runMenuAction(() => actions.setTheme?.("light")),
					},
					{
						label: "Dark",
						type: "radio",
						checked: currentTheme === "dark",
						click: () => runMenuAction(() => actions.setTheme?.("dark")),
					},
				],
			},
			{ type: "separator" },
			{ role: "resetZoom" },
			{ role: "zoomIn" },
			{ role: "zoomOut" },
			{ type: "separator" },
			{ role: "togglefullscreen" },
		],
	};
	const windowMenu =
		platform === "darwin"
			? {
					label: "Window",
					submenu: [
						{ role: "minimize" },
						{ role: "zoom" },
						{ type: "separator" },
						{ role: "front" },
					],
				}
			: {
					label: "Window",
					submenu: [{ role: "minimize" }, { role: "close" }],
				};
	const helpMenu = {
		label: "Help",
		role: "help",
		submenu: [
			{
				label: "Local API Reference",
				click: () => runMenuAction(actions.openLocalApiReference),
			},
			{
				label: "Open API Reference in Browser",
				click: () => runMenuAction(actions.openLocalApiReferenceInBrowser),
			},
			{
				label: "Copy MCP Setup",
				click: () => runMenuAction(actions.copyMcpSetup),
			},
			{ type: "separator" },
			{
				label: "Open Data Folder",
				click: () => runMenuAction(actions.openDataFolder),
			},
			{
				label: "Open Logs Folder",
				click: () => runMenuAction(actions.openLogsFolder),
			},
			{ type: "separator" },
			{
				label: "Third-Party Notices",
				click: () => runMenuAction(actions.openThirdPartyNotices),
			},
		],
	};
	if (platform === "darwin") {
		return [{ role: "appMenu" }, editMenu, viewMenu, windowMenu, helpMenu];
	}
	return [
		{ label: "File", submenu: [{ role: "quit" }] },
		editMenu,
		viewMenu,
		windowMenu,
		helpMenu,
	];
}

function startPageAction(url) {
	try {
		const target = new URL(url);
		if (target.protocol !== "file:" && target.protocol !== `${shellScheme}:`) {
			return null;
		}
		const action = target.searchParams.get("action");
		return action === "retry" ||
			action === "restore-previous-version" ||
			action === "create-empty-library" ||
			action === "use-default-library" ||
			action === "remote-retry" ||
			action === "remote-change" ||
			action === "remote-use-local" ||
			action === "remote-damaged-retry" ||
			action === "remote-archive-use-local"
			? action
			: null;
	} catch {
		return null;
	}
}

/** Resolves locations.json according to the storage contract without touching unrelated files. */
export function locationsFilePath({
	env = process.env,
	platform = process.platform,
} = {}) {
	const home = env.HOME || env.USERPROFILE || homedir();
	if (platform === "win32") {
		const local =
			env.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA)
				? env.LOCALAPPDATA
				: join(home, "AppData", "Local");
		return join(local, "Minnex", "locations.json");
	}
	if (platform === "darwin") {
		return join(
			home,
			"Library",
			"Application Support",
			"Minnex",
			"locations.json",
		);
	}
	const config =
		env.XDG_CONFIG_HOME && isAbsolute(env.XDG_CONFIG_HOME)
			? env.XDG_CONFIG_HOME
			: join(home, ".config");
	return join(config, "minnex", "locations.json");
}

/**
 * Clears the custom Photos data folder from locations.json while keeping other apps, packs, and unknown fields intact.
 * Skips locations.json when MINNEX_HOME is set (development and test runs never read locations.json).
 */
export function clearPhotosDataLocation({
	env = process.env,
	platform = process.platform,
} = {}) {
	if (typeof env.MINNEX_HOME === "string" && env.MINNEX_HOME.length > 0) {
		return false;
	}
	const file = locationsFilePath({ env, platform });
	if (!existsSync(file)) {
		return false;
	}
	const parsed = JSON.parse(readFileSync(file, "utf-8"));
	if (
		parsed === null ||
		typeof parsed !== "object" ||
		parsed.format !== "minnex.locations/1"
	) {
		return false;
	}
	if (
		parsed.apps === null ||
		typeof parsed.apps !== "object" ||
		parsed.apps.photos === null ||
		typeof parsed.apps.photos !== "object"
	) {
		return false;
	}
	if (!("data" in parsed.apps.photos)) {
		return false;
	}
	const { data: _clearedData, ...remainingPhotos } = parsed.apps.photos;
	const nextApps = { ...parsed.apps };
	if (Object.keys(remainingPhotos).length === 0) {
		const { photos: _removedPhotos, ...otherApps } = nextApps;
		parsed.apps = otherApps;
	} else {
		parsed.apps = { ...nextApps, photos: remainingPhotos };
	}
	const temp = `${file}.tmp-${process.pid}-${Date.now()}`;
	writeFileSync(temp, `${JSON.stringify(parsed, null, 2)}\n`, "utf-8");
	renameSync(temp, file);
	return true;
}

function isValidAbsolutePath(folder) {
	return (
		typeof folder === "string" &&
		folder.length > 0 &&
		!folder.includes("\0") &&
		isAbsolute(folder) &&
		!folder.split(/[\\/]/).includes("..")
	);
}

/** Reads one structured migration recovery line emitted on sidecar stderr (`MINNEX_MIGRATION_RECOVERY {...}`). */
export function parseMigrationRecoveryLine(line) {
	if (typeof line !== "string" || !line.startsWith(migrationRecoveryPrefix)) {
		return null;
	}
	try {
		const parsed = JSON.parse(line.slice(migrationRecoveryPrefix.length));
		if (parsed === null || typeof parsed !== "object") {
			return null;
		}
		const outcome = typeof parsed.outcome === "string" ? parsed.outcome.trim() : "";
		if (outcome.length === 0) {
			return null;
		}
		return {
			outcome,
			fromVersion: typeof parsed.fromVersion === "string" ? parsed.fromVersion : null,
			toVersion: typeof parsed.toVersion === "string" ? parsed.toVersion : null,
			bootFailureCount:
				typeof parsed.bootFailureCount === "number" ? parsed.bootFailureCount : 0,
			rollbackLogPath:
				typeof parsed.rollbackLogPath === "string" ? parsed.rollbackLogPath : null,
			autoFallbackPrev: Boolean(parsed.autoFallbackPrev),
			failureReason:
				typeof parsed.failureReason === "string" ? parsed.failureReason : null,
		};
	} catch {
		return null;
	}
}

/**
 * Reads one structured data-folder error line from the engine's stderr.
 * Rejects unknown codes, relative paths, null bytes, and parent-directory traversal.
 */
export function parseDataFolderLine(line) {
	if (typeof line !== "string" || !line.startsWith(dataFolderPrefix)) {
		return null;
	}
	try {
		const parsed = JSON.parse(line.slice(dataFolderPrefix.length));
		if (parsed === null || typeof parsed !== "object") {
			return null;
		}
		const { code, folder } = parsed;
		if (code !== "missing" && code !== "not-a-folder") {
			return null;
		}
		if (!isValidAbsolutePath(folder)) {
			return null;
		}
		return { code, folder };
	} catch {
		return null;
	}
}

/**
 * Creates the engine-named missing data folder when it is still missing.
 * Never creates a folder that already exists (directory or file) or a non-absolute/traversal path.
 */
export function createMissingDataFolder(folder) {
	if (!isValidAbsolutePath(folder)) {
		throw new Error(
			`Refusing to create invalid data folder path: ${String(folder)}`,
		);
	}
	if (existsSync(folder)) {
		return false;
	}
	mkdirSync(folder, { recursive: true });
	return true;
}

/**
 * Starts the engine through the repository's engine launcher. Its error output passes through to the desktop's
 * and its last lines are kept, to say why it stopped when it stops before it is ready.
 */
function startEngineProcess({
	env,
	childProcess,
	clearCustomLibraryEnv = false,
	stripStageOneUpdateEnv = false,
	launchSpec = null,
	platform = process.platform,
	spawnSyncImpl = spawnSync,
	onStartupStep = null,
}) {
	// The processing profile and network switch pass through from the desktop's environment: tests
	// set them offline; the app lets weather reach its service once the user turns weather on.
	const combinedEnv = {
		...process.env,
		...env,
		// ONNX Runtime reads this before the engine can switch its telemetry off.
		ORT_DISABLE_TELEMETRY: "1",
	};
	const engineEnv = Object.fromEntries(
		Object.entries(combinedEnv).filter(([key]) => {
			if (clearCustomLibraryEnv && key === "MINNEX_PHOTOS_HOME") {
				return false;
			}
			if (stripStageOneUpdateEnv && STAGE_ONE_UPDATE_ENV_VARS.has(key)) {
				return false;
			}
			return true;
		}),
	);
	const resolvedSpec = launchSpec ?? {
		kind: "repo",
		command: resolveNodeBinary(engineEnv),
		args: ["scripts/sidecar/run-sidecar-launch.mjs"],
		cwd: repositoryRoot,
	};
	const child = childProcess.spawn(resolvedSpec.command, resolvedSpec.args, {
		cwd: resolvedSpec.cwd,
		env: engineEnv,
		stdio: ["pipe", "pipe", "pipe"],
		windowsHide: true,
		...(platform !== "win32" ? { detached: true } : {}),
	});
	const lines = [];
	let partial = "";
	const recordStderrLine = (line) => {
		const trimmed = line.trim();
		if (trimmed.length === 0) {
			return;
		}
		const parsedDataFolder = parseDataFolderLine(trimmed);
		if (parsedDataFolder !== null) {
			handle.dataFolderError = parsedDataFolder;
			return;
		}
		const parsedRecovery = parseMigrationRecoveryLine(trimmed);
		if (parsedRecovery !== null) {
			handle.migrationRecovery = parsedRecovery;
			return;
		}
		lines.push(line);
	};
	child.stderr?.setEncoding?.("utf-8");
	child.stderr?.on?.("data", (chunk) => {
		process.stderr.write(chunk);
		const text = partial + String(chunk);
		const parts = text.split(/\r?\n/);
		partial = parts.pop() ?? "";
		for (const line of parts) {
			recordStderrLine(line);
		}
		lines.splice(0, Math.max(0, lines.length - engineErrorLines));
	});
	let unread = "";
	let notifyReady = () => {};
	const readyPromise = new Promise((resolveReady) => {
		notifyReady = resolveReady;
	});
	const recordStdoutLine = (line) => {
		const step = parseStartupStepLine(line);
		if (step !== null) {
			handle.startupStep = step;
			handle.lastStartupStepAt = Date.now();
			onStartupStep?.(step);
			return;
		}
		if (handle.ready !== null) {
			return;
		}
		const parsed = parseReadyLine(line);
		if (parsed !== null) {
			handle.ready = parsed;
			handle.httpUrl = parsed.url;
			handle.tlsUrl = parsed.tlsUrl ?? null;
			handle.certSha256 = parsed.certSha256 ?? null;
			notifyReady();
		}
	};
	child.stdout?.setEncoding?.("utf-8");
	child.stdout?.on?.("data", (chunk) => {
		process.stdout.write(chunk);
		const parts = (unread + String(chunk)).split(/\r?\n/);
		unread = parts.pop() ?? "";
		for (const line of parts) {
			recordStdoutLine(line);
		}
	});
	const handle = {
		child,
		ready: null,
		httpUrl: null,
		tlsUrl: null,
		certSha256: null,
		readyPromise,
		startupStep: null,
		lastStartupStepAt: null,
		dataFolderError: null,
		migrationRecovery: null,
		adopted: false,
		osExited: false,
		exit: null,
		stopped: false,
		exited: null,
		errorOutput: () => {
			const tail = partial.trim();
			const trailing =
				tail.length > 0 && parseDataFolderLine(tail) === null ? [partial] : [];
			return [...lines, ...trailing]
				.filter((line) => line.trim().length > 0)
				.join("\n");
		},
		stop({ force = false } = {}) {
			if (!handle.stopped) {
				handle.stopped = true;
				try {
					child.stdin?.end?.();
				} catch {
					// Ignore already-closed stdin.
				}
				if (force && !handle.osExited && handle.exit === null && !handle.adopted) {
					// Run tree termination BEFORE child.kill() so Windows taskkill /PID /T /F sees the live parent-child hierarchy.
					terminateChildProcessTree(child, { platform, spawnSyncImpl });
				} else {
					child.kill?.();
				}
			}
		},
	};
	if (typeof child.once === "function") {
		handle.exited = new Promise((resolveExit) => {
			child.once("error", (error) => {
				handle.osExited = true;
				handle.exit ??= { error };
				resolveExit(handle.exit);
			});
			child.once("exit", (code, signal) => {
				handle.osExited = true;
				const finish = () => {
					if (unread.trim().length > 0) {
						recordStdoutLine(unread);
						unread = "";
					}
					if (partial.trim().length > 0) {
						recordStderrLine(partial);
						partial = "";
					}
					handle.exit ??= { code, signal };
					// A second start names the engine that already runs on its ready line and exits: the window uses that one.
					handle.adopted = code === 0 && handle.ready !== null;
					resolveExit(handle.exit);
				};
				// The last output can come after the exit.
				if (
					code === 0 &&
					typeof child.stdout?.once === "function" &&
					child.stdout.readableEnded === false
				) {
					child.stdout.once("end", finish);
				} else if (
					code !== 0 &&
					typeof child.stderr?.once === "function" &&
					child.stderr.readableEnded === false
				) {
					child.stderr.once("end", finish);
				} else {
					finish();
				}
			});
		});
	}
	return handle;
}

function engineStopped(engine) {
	if (engine.dataFolderError) {
		const reason =
			engine.dataFolderError.code === "not-a-folder"
				? "The selected library path is a file instead of a folder. Move or rename the file and try again, or start with a new empty library in the default folder. Your saved weather, detailed maps, and packs stay intact."
				: "Minnex.Photos could not find the selected library folder. If it is on an external drive, connect the drive and try again. You can also start with a new empty library in the default folder or create an empty library here. Your saved weather, detailed maps, and packs stay intact.";
		return {
			ready: false,
			reason,
			detail: engine.errorOutput(),
			dataFolderError: engine.dataFolderError,
		};
	}
	const { code, signal, error } = engine.exit;
	const reason = error
		? `The engine could not be started: ${describeError(error)}`
		: `The engine stopped before it was ready (${signal ? `signal ${signal}` : `exit code ${code ?? "none"}`}).`;
	return {
		ready: false,
		reason,
		detail: engine.errorOutput(),
		...(engine.migrationRecovery
			? { migrationRecovery: engine.migrationRecovery }
			: {}),
	};
}

/** Answers null when the engine the desktop started exits first. */
function raceEngineExit(promise, engine) {
	return engine?.exited && !engine.adopted
		? Promise.race([promise, engine.exited.then(() => null)])
		: promise;
}

/** The HTTP control/probe address of the engine: used by Node fetch probes and shutdown. */
function engineAddress(env, engine) {
	return engine !== null
		? (engine.httpUrl ?? engine.ready?.url ?? null)
		: resolveSidecarUrl(env);
}

/** The UI address for the Electron BrowserWindow: prefers pinned loopback TLS HTTP/2 when announced. */
function engineUiAddress(env, engine) {
	return engine !== null
		? (engine.tlsUrl ??
				engine.ready?.tlsUrl ??
				engine.httpUrl ??
				engine.ready?.url ??
				null)
		: resolveSidecarUrl(env);
}

/** The token of this launch, from the file the ready line names; the token itself is never on the line. */
function launchToken(engine, readFileSyncImpl = readFileSync) {
	const ready = typeof engine?.ready === "function" ? engine.ready() : engine?.ready;
	return ready?.tokenFile
		? readFileSyncImpl(ready.tokenFile, "utf8").trim()
		: null;
}

function signInHeaders(engine) {
	const token = launchToken(engine);
	return token ? { Cookie: `${tokenCookie}=${token}` } : {};
}

/** Sets the cookie of the app before the window loads it (surfaces contract, Token). */
async function setTokenCookie(window, appUrl, engine, readFileSyncImpl = readFileSync) {
	const token = launchToken(engine, readFileSyncImpl);
	if (!token) {
		return;
	}
	const ready = typeof engine?.ready === "function" ? engine.ready() : engine?.ready;
	const urls = [appUrl];
	const httpUrl = engine?.httpUrl ?? ready?.url ?? null;
	if (httpUrl) {
		const normalizedHttp = new URL("/", httpUrl).toString();
		if (!urls.includes(normalizedHttp)) {
			urls.push(normalizedHttp);
		}
	}
	for (const url of urls) {
		await window.webContents?.session?.cookies?.set?.({
			url,
			name: tokenCookie,
			value: token,
			path: "/",
			httpOnly: true,
			secure: url.startsWith("https:"),
			sameSite: "strict",
		});
	}
}

/** Reads one startup progress step emitted on sidecar stdout (`MINNEX_STARTUP_STEP {...}`). */
export function parseStartupStepLine(line) {
	if (typeof line !== "string" || !line.startsWith(startupStepPrefix)) {
		return null;
	}
	try {
		const parsed = JSON.parse(line.slice(startupStepPrefix.length));
		if (parsed === null || typeof parsed !== "object") {
			return null;
		}
		const phase = typeof parsed.phase === "string" ? parsed.phase.trim() : "";
		const label = typeof parsed.label === "string" ? parsed.label.trim() : "";
		if (phase.length === 0 || label.length === 0 || label.length > 160) {
			return null;
		}
		return { phase, label };
	} catch {
		return null;
	}
}

/** Deterministically kills a still-running sidecar process tree after graceful shutdown times out. */
export function terminateChildProcessTree(
	child,
	{
		platform = process.platform,
		spawnSyncImpl = spawnSync,
		killImpl = process.kill,
	} = {},
) {
	if (!child) {
		return false;
	}
	const pid = child.pid;
	if (platform === "win32") {
		if (Number.isInteger(pid) && pid > 0) {
			try {
				const killed = spawnSyncImpl("taskkill", ["/PID", String(pid), "/T", "/F"], {
					stdio: "ignore",
					windowsHide: true,
					timeout: 5_000,
				});
				if (
					killed !== null &&
					typeof killed === "object" &&
					killed.status === 0 &&
					!killed.error
				) {
					return true;
				}
			} catch {
				// Fall through to child.kill.
			}
		}
		try {
			child.kill?.("SIGKILL");
			return true;
		} catch {
			return false;
		}
	}
	let killedGroup = false;
	if (Number.isInteger(pid) && pid > 0 && typeof killImpl === "function") {
		try {
			killImpl(-pid, "SIGKILL");
			killedGroup = true;
		} catch {
			// Fall through to direct child.kill when the child was not a process-group leader.
		}
	}
	try {
		child.kill?.("SIGKILL");
		return true;
	} catch {
		return killedGroup;
	}
}

/** Reads one line of the engine's output; the ready line says where it listens. */
export function parseReadyLine(line) {
	if (typeof line !== "string" || !line.startsWith(readyPrefix)) {
		return null;
	}
	try {
		const ready = JSON.parse(line.slice(readyPrefix.length));
		if (
			ready === null ||
			typeof ready !== "object" ||
			ready.app !== "photos" ||
			typeof ready.url !== "string"
		) {
			return null;
		}
		const match = /^http:\/\/127\.0\.0\.1:(\d+)$/.exec(ready.url);
		if (match === null) {
			return null;
		}
		const port = Number(match[1]);
		if (!Number.isInteger(port) || port < 1 || port > 65535) {
			return null;
		}
		if (!isValidAbsolutePath(ready.tokenFile)) {
			return null;
		}
		const hasTlsUrl = ready.tlsUrl !== undefined;
		const hasCertSha = ready.certSha256 !== undefined;
		if (hasTlsUrl !== hasCertSha) {
			return null;
		}
		if (hasTlsUrl) {
			if (
				typeof ready.tlsUrl !== "string" ||
				typeof ready.certSha256 !== "string"
			) {
				return null;
			}
			const tlsMatch = /^https:\/\/127\.0\.0\.1:(\d+)$/.exec(ready.tlsUrl);
			if (tlsMatch === null) {
				return null;
			}
			const tlsPort = Number(tlsMatch[1]);
			if (!Number.isInteger(tlsPort) || tlsPort < 1 || tlsPort > 65535) {
				return null;
			}
			if (!/^[0-9a-f]{64}$/.test(ready.certSha256)) {
				return null;
			}
		}
		return ready;
	} catch {
		return null;
	}
}

async function askEngineReady({
	engineUrl,
	headers = {},
	fetchImpl,
	attemptTimeoutMs,
}) {
	const controller = new AbortController();
	const timer = setTimeout(() => controller.abort(), attemptTimeoutMs);
	try {
		const response = await fetchImpl(new URL("/api/app/ready", engineUrl), {
			headers,
			signal: controller.signal,
		});
		const body = await response.text();
		const parsed = parseOptionalJson(body);
		if (response.ok && parsed?.ready !== false) {
			return { ready: true };
		}
		const libraryError = parsed?.database?.error;
		if (typeof libraryError === "string" && libraryError.length > 0) {
			return { ready: false, libraryError };
		}
		return {
			ready: false,
			error: `The engine answered ${response.status} ${response.statusText}: ${truncateBody(body)}`,
		};
	} catch (error) {
		return { ready: false, error: describeError(error) };
	} finally {
		clearTimeout(timer);
	}
}

/** An error's message with what caused it: a failed fetch says why only in its cause ("connect ECONNREFUSED …"). */
function describeError(error) {
	if (!(error instanceof Error)) {
		return String(error);
	}
	const cause = error.cause;
	const causeText =
		cause instanceof Error ? cause.message || cause.code : undefined;
	return typeof causeText === "string" &&
		causeText.length > 0 &&
		!error.message.includes(causeText)
		? `${error.message}: ${causeText}`
		: error.message;
}

/**
 * Asks the sidecar to shut down (closing stdin and requesting HTTP shutdown) and waits for its process to exit,
 * at most <c>timeoutMs</c>; the caller stops it by force afterwards when it still runs.
 */
async function requestSidecarShutdown({
	env,
	fetchImpl,
	engine,
	sidecarProcess,
	timeoutMs = 10_000,
}) {
	try {
		sidecarProcess?.stdin?.end?.();
	} catch {
		// Ignore already-closed stdin.
	}
	const address = engineAddress(env, engine);
	if (address === null) {
		return;
	}
	const exited =
		typeof sidecarProcess.once === "function" && !engine?.adopted
			? new Promise((resolveExit) => sidecarProcess.once("exit", resolveExit))
			: null;
	const controller = new AbortController();
	const abortTimer = setTimeout(
		() => controller.abort(),
		Math.min(timeoutMs, 2_000),
	);
	try {
		const response = await fetchImpl(
			new URL("/api/app/runtime/shutdown", address),
			{
				method: "POST",
				headers: {
					"Content-Type": "application/json",
					Origin: new URL(address).origin,
					...signInHeaders(engine),
				},
				body: JSON.stringify({ reason: "desktop-quit" }),
				signal: controller.signal,
			},
		);
		if (!response.ok || exited === null) {
			return;
		}
	} catch {
		return;
	} finally {
		clearTimeout(abortTimer);
	}
	let timer;
	await Promise.race([
		exited,
		new Promise((resolveWait) => {
			timer = setTimeout(resolveWait, timeoutMs);
		}),
	]);
	clearTimeout(timer);
}

function parseOptionalJson(body) {
	if (body.length === 0) {
		return undefined;
	}
	try {
		return JSON.parse(body);
	} catch {
		return undefined;
	}
}

function delay(ms, wake = null) {
	return new Promise((resolveDelay) => {
		const timer = setTimeout(resolveDelay, ms);
		wake?.then(() => {
			clearTimeout(timer);
			resolveDelay();
		});
	});
}

function resolveNodeBinary(env, platform = process.platform) {
	return (
		env.MINNEX_NODE_BINARY ??
		env.npm_node_execpath ??
		(platform === "win32" ? "node.exe" : "node")
	);
}

function createDesktopDebugLogger(env) {
	if (env.MINNEX_DESKTOP_DEBUG !== "1") {
		return () => undefined;
	}
	return (event) => console.error(`[Minnex.Photos.Desktop] ${event}`);
}

function resolveSidecarUrl(env) {
	return env.MINNEX_SIDECAR_URL ?? defaultSidecarUrl;
}

function truncateBody(body) {
	const normalizedBody = body.replace(/\s+/g, " ").trim();
	return normalizedBody.length > 120
		? `${normalizedBody.slice(0, 117)}...`
		: normalizedBody;
}

if (
	process.argv[1] !== undefined &&
	import.meta.url === pathToFileURL(resolve(process.argv[1])).href
) {
	if (process.versions.electron !== undefined) {
		await launchElectronDesktop();
	} else {
		console.log(JSON.stringify(readDesktopLaunchContract(), null, 2));
	}
}
