import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import {
	createReadStream,
	existsSync,
	lstatSync,
	mkdirSync,
	readdirSync,
	readFileSync,
	renameSync,
	rmdirSync,
	rmSync,
	utimesSync,
	writeFileSync,
} from "node:fs";
import fs from "node:fs/promises";
import os from "node:os";
import {
	basename,
	dirname,
	isAbsolute,
	join,
	relative,
	resolve,
} from "node:path";
import { fileURLToPath } from "node:url";
import {
	DEFAULT_POLL_INTERVAL_MS,
	DEFAULT_STOP_TIMEOUT_MS,
	drainRunningService,
	processCanHaveWritten,
} from "./services-drain.mjs";
import { resolveServicesDir } from "./shell-config.mjs";

export const SERVICES_PINS_FORMAT = "minnex.services/1";
export const SERVICES_BUNDLE_FORMAT = "minnex.services-bundle/1";
export const SERVICES_CLIENT_FORMAT = "minnex.services-client/1";
export const SERVICES_FOLDER_FORMAT = "minnex.services-folder/1";
export const SERVICE_MANIFEST_FORMAT = "minnex.service/1";
export const SERVICES_RESOURCE = "services";
export const SERVICES_MARKER = "minnex-services.json";
export const SERVICES_LOCK = "services.lock";
export const CLIENTS_FOLDER = "clients";
export const SERVICES_CLI_ARG = "--minnex-services";
export const REQUIRED_CARRIED_SERVICES = Object.freeze(["node", "user"]);
export const SHA256_PATTERN = /^[0-9a-f]{64}$/;
export const PLACEHOLDER_SHA256 = "0".repeat(64);

const DEFAULT_LOCK_TIMEOUT_MS = 180_000;
const STALE_LOCK_MS = 10 * 60_000;
const CORRUPT_LOCK_GRACE_MS = 5_000;
const RECLAIM_LOCK_STALE_MS = 30_000;
const LOCK_HEARTBEAT_MS = 30_000;
const SWAP_RETRY_ATTEMPTS = 5;
const SWAP_RETRY_DELAY_MS = 100;

/** Parses --minnex-services=install or --minnex-services=uninstall from argv, or null. */
export function parseServicesCliAction(argv = process.argv) {
	if (!Array.isArray(argv)) {
		return null;
	}
	for (const arg of argv) {
		if (arg === `${SERVICES_CLI_ARG}=install`) {
			return "install";
		}
		if (arg === `${SERVICES_CLI_ARG}=uninstall`) {
			return "uninstall";
		}
	}
	return null;
}

const SERVICE_NAME_PATTERN = /^[a-z][a-z0-9]*$/;
const TARGET_PATTERN = /^(win|osx|linux)-(x64|arm64)$/;
const SEMVER_PATTERN =
	/^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/;
const LEFTOVER_PATTERNS = [
	/^[a-z][a-z0-9]*\.staging(?:-extract)?$/,
	/^[a-z][a-z0-9]*\.backup-[0-9a-f]{8}$/,
	/^\.stage-[a-z][a-z0-9]*-\d+-\d+$/,
	/^\.backup-[a-z][a-z0-9]*-\d+-\d+$/,
	/^\.removing-[a-z][a-z0-9]*-[0-9a-f]{8}$/,
];
const PREV_SERVICE_PATTERN = /^[a-z][a-z0-9]*\.prev$/;

function tarProgram(platform = process.platform, env = process.env) {
	if (platform !== "win32") return "tar";
	const root = env?.SystemRoot ?? env?.windir;
	return root ? join(root, "System32", "tar.exe") : "tar.exe";
}

function extractTarGzAsync(archivePath, destDir, platform = process.platform, env = process.env) {
	return new Promise((resolveExtract, rejectExtract) => {
		const child = spawn(tarProgram(platform, env), ["-xzf", archivePath, "-C", destDir], {
			stdio: ["ignore", "ignore", "pipe"],
			windowsHide: true,
		});
		let stderr = "";
		child.stderr?.setEncoding?.("utf8");
		child.stderr?.on?.("data", (chunk) => {
			stderr += chunk;
		});
		child.once("error", (error) => {
			rejectExtract(new Error(`${basename(archivePath)} could not be unpacked: ${error.message}`));
		});
		child.once("close", (code, signal) => {
			if (code === 0) resolveExtract();
			else {
				rejectExtract(
					new Error(
						`${basename(archivePath)} could not be unpacked (exit ${code ?? signal ?? "unknown"}): ${stderr.trim()}`,
					),
				);
			}
		});
	});
}

const SERVICES_LOCK_STALE_PATTERN = /^services\.lock\.stale-\d+-[0-9a-f]{8}$/;

function isServiceLeftover(name) {
	return LEFTOVER_PATTERNS.some((pattern) => pattern.test(name));
}

function isServicesLockEntry(name) {
	return (
		name === SERVICES_LOCK ||
		name === `${SERVICES_LOCK}.reclaim` ||
		SERVICES_LOCK_STALE_PATTERN.test(name)
	);
}

export function isSemanticVersion(value) {
	return typeof value === "string" && SEMVER_PATTERN.test(value);
}

export function compareVersions(left, right) {
	const a = SEMVER_PATTERN.exec(left);
	const b = SEMVER_PATTERN.exec(right);
	if (!a || !b) {
		return String(left).localeCompare(String(right));
	}
	for (let i = 1; i <= 3; i += 1) {
		const diff = Number(a[i]) - Number(b[i]);
		if (diff !== 0) {
			return diff;
		}
	}
	const aPre = a[4];
	const bPre = b[4];
	if (aPre === bPre) return 0;
	if (aPre === undefined) return 1;
	if (bPre === undefined) return -1;
	const aParts = aPre.split(".");
	const bParts = bPre.split(".");
	for (let i = 0; i < Math.max(aParts.length, bParts.length); i += 1) {
		const segA = aParts[i];
		const segB = bParts[i];
		if (segA === undefined) return -1;
		if (segB === undefined) return 1;
		const numA = /^\d+$/.test(segA);
		const numB = /^\d+$/.test(segB);
		if (numA && numB && Number(segA) !== Number(segB)) {
			return Number(segA) - Number(segB);
		}
		if (numA !== numB) {
			return numA ? -1 : 1;
		}
		if (segA !== segB) {
			return segA < segB ? -1 : 1;
		}
	}
	return 0;
}

/** Reads and validates apps/desktop/services.json (minnex.services/1). */
export function readServicesPins(filePath) {
	const pins = JSON.parse(readFileSync(filePath, "utf8"));
	if (pins?.format !== SERVICES_PINS_FORMAT) {
		throw new Error(`${filePath}: format must be ${SERVICES_PINS_FORMAT}.`);
	}
	if (
		!pins.services ||
		typeof pins.services !== "object" ||
		Array.isArray(pins.services)
	) {
		throw new Error(`${filePath}: services map is required.`);
	}
	for (const [name, service] of Object.entries(pins.services)) {
		if (!SERVICE_NAME_PATTERN.test(name)) {
			throw new Error(`${filePath}: invalid service name "${name}".`);
		}
		if (!isSemanticVersion(service?.version)) {
			throw new Error(
				`${filePath}: service "${name}" requires a semantic version.`,
			);
		}
		if (!service.targets || typeof service.targets !== "object") {
			throw new Error(`${filePath}: service "${name}" requires targets.`);
		}
		for (const [target, pin] of Object.entries(service.targets)) {
			if (!TARGET_PATTERN.test(target)) {
				throw new Error(
					`${filePath}: service "${name}" has unknown target "${target}".`,
				);
			}
			if (
				!pin ||
				typeof pin.archive !== "string" ||
				pin.archive !== basename(pin.archive) ||
				!pin.archive.endsWith(".tar.gz")
			) {
				throw new Error(
					`${filePath}: service "${name}" target "${target}" requires a .tar.gz archive filename.`,
				);
			}
			if (typeof pin.sha256 !== "string" || !SHA256_PATTERN.test(pin.sha256)) {
				throw new Error(
					`${filePath}: service "${name}" target "${target}" requires a 64-char lowercase hex sha256.`,
				);
			}
		}
	}
	return pins;
}

/** Reads <resources>/services/services.json (minnex.services-bundle/1), or null when no carried services exist. */
export function readServicesBundle(resourcesDir) {
	if (!resourcesDir) {
		return null;
	}
	const filePath = join(resourcesDir, SERVICES_RESOURCE, "services.json");
	if (!existsSync(filePath)) {
		return null;
	}
	const bundle = JSON.parse(readFileSync(filePath, "utf8"));
	if (
		bundle?.format !== SERVICES_BUNDLE_FORMAT ||
		!bundle.services ||
		typeof bundle.services !== "object"
	) {
		throw new Error(`${filePath}: format must be ${SERVICES_BUNDLE_FORMAT}.`);
	}
	for (const [name, entry] of Object.entries(bundle.services)) {
		if (
			!SERVICE_NAME_PATTERN.test(name) ||
			!isSemanticVersion(entry?.version)
		) {
			throw new Error(
				`${filePath}: invalid carried service "${name}" (${String(entry?.version)}).`,
			);
		}
		if (
			entry.archive !== undefined &&
			(typeof entry.archive !== "string" ||
				entry.archive !== basename(entry.archive) ||
				!entry.archive.endsWith(".tar.gz"))
		) {
			throw new Error(
				`${filePath}: service "${name}" has an invalid archive filename.`,
			);
		}
		if (entry.sha256 !== undefined && !SHA256_PATTERN.test(entry.sha256)) {
			throw new Error(
				`${filePath}: service "${name}" has an invalid sha256 digest.`,
			);
		}
	}
	return bundle;
}

/** Walks a directory tree and throws if any symbolic link or non-regular entry is found. */
function assertNoSymlinks(rootDir) {
	const rootStat = lstatSync(rootDir);
	if (rootStat.isSymbolicLink() || !rootStat.isDirectory()) {
		throw new Error(
			`${rootDir} must be a real directory without symbolic links.`,
		);
	}
	const stack = [rootDir];
	let fileCount = 0;
	while (stack.length > 0) {
		const current = stack.pop();
		for (const entry of readdirSync(current)) {
			const full = join(current, entry);
			const stat = lstatSync(full);
			if (stat.isSymbolicLink()) {
				throw new Error(
					`Refusing symbolic link in carried service copy: ${full}`,
				);
			}
			if (stat.isDirectory()) {
				stack.push(full);
			} else if (stat.isFile()) {
				fileCount += 1;
			} else {
				throw new Error(
					`Unsupported file entry in carried service copy: ${full}`,
				);
			}
		}
	}
	return fileCount;
}

/** Validates service.json inside an unpacked carried service directory. */
export function readServiceManifest(folder, expectedApp, expectedVersion) {
	const manifestPath = join(folder, "service.json");
	const manifest = JSON.parse(readFileSync(manifestPath, "utf8"));
	if (manifest?.format !== SERVICE_MANIFEST_FORMAT) {
		throw new Error(
			`${folder}: service.json must use format ${SERVICE_MANIFEST_FORMAT}.`,
		);
	}
	if (manifest.app !== expectedApp || manifest.version !== expectedVersion) {
		throw new Error(
			`${folder}: service.json reports ${manifest.app} ${manifest.version}, expected ${expectedApp} ${expectedVersion}.`,
		);
	}
	const command = manifest.command;
	if (
		typeof command !== "string" ||
		command.length === 0 ||
		isAbsolute(command)
	) {
		throw new Error(
			`${folder}: service.json command must be a relative path inside the service folder.`,
		);
	}
	const resolvedCommand = resolve(folder, command);
	const rel = relative(resolve(folder), resolvedCommand);
	if (rel.startsWith("..") || isAbsolute(rel)) {
		throw new Error(
			`${folder}: service.json command escapes the service folder.`,
		);
	}
	const commandStat = lstatSync(resolvedCommand);
	if (commandStat.isSymbolicLink() || !commandStat.isFile()) {
		throw new Error(
			`${folder}: service.json command ${command} must be a regular file.`,
		);
	}
	return {
		command,
		args: Array.isArray(manifest.args)
			? manifest.args.filter((arg) => typeof arg === "string")
			: [],
	};
}

function isInsideOrEqual(parentDir, childDir) {
	const rel = relative(resolve(parentDir), resolve(childDir));
	return rel === "" || (!rel.startsWith("..") && !isAbsolute(rel));
}

function assertNotInsideForbiddenDirs(targetServicesDir, env) {
	for (const forbidden of [env?.MINNEX_HOME, env?.MINNEX_PACKS_DIR]) {
		if (
			typeof forbidden === "string" &&
			forbidden.length > 0 &&
			isAbsolute(forbidden)
		) {
			if (
				isInsideOrEqual(forbidden, targetServicesDir) ||
				isInsideOrEqual(targetServicesDir, forbidden)
			) {
				throw new Error(
					`Services directory ${targetServicesDir} must be outside ${resolve(forbidden)}.`,
				);
			}
		}
	}
}

function assertSafeServicesDirectory(servicesDir, env) {
	const resolvedServices = resolve(servicesDir);
	assertNotInsideForbiddenDirs(resolvedServices, env);
	let stat;
	try {
		stat = lstatSync(resolvedServices);
	} catch (error) {
		if (error?.code === "ENOENT") {
			return;
		}
		throw error;
	}
	if (stat.isSymbolicLink() || !stat.isDirectory()) {
		throw new Error(
			`Services directory ${resolvedServices} must be a real folder.`,
		);
	}
	const markerPath = join(resolvedServices, SERVICES_MARKER);
	let entries;
	try {
		entries = readdirSync(resolvedServices);
	} catch (error) {
		if (error?.code === "ENOENT") {
			return;
		}
		throw error;
	}
	const others = entries.filter(
		(name) =>
			name !== SERVICES_MARKER &&
			!name.startsWith(`${SERVICES_MARKER}.tmp-`) &&
			!isServicesLockEntry(name),
	);
	if (!existsSync(markerPath) && others.length > 0) {
		throw new Error(
			`Refusing to modify non-empty directory without ${SERVICES_MARKER}: ${resolvedServices}`,
		);
	}
}

function ensureServicesMarker(servicesDir) {
	const resolvedServices = resolve(servicesDir);
	const markerPath = join(resolvedServices, SERVICES_MARKER);
	if (existsSync(markerPath)) {
		const stat = lstatSync(markerPath);
		if (stat.isSymbolicLink() || !stat.isFile()) {
			throw new Error(`Services marker ${markerPath} must be a regular file.`);
		}
		return;
	}
	const tempMarker = join(
		resolvedServices,
		`${SERVICES_MARKER}.tmp-${process.pid}-${randomBytes(4).toString("hex")}`,
	);
	writeFileSync(
		tempMarker,
		`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT, createdAt: new Date().toISOString() }, null, 2)}\n`,
		"utf8",
	);
	renameSync(tempMarker, markerPath);
}

function readInstalledServiceVersion(destDir, serviceName) {
	try {
		const dirStat = lstatSync(destDir);
		if (dirStat.isSymbolicLink() || !dirStat.isDirectory()) {
			return null;
		}
		const manifestPath = join(destDir, "service.json");
		if (!existsSync(manifestPath) || lstatSync(manifestPath).isSymbolicLink()) {
			return null;
		}
		const manifest = JSON.parse(readFileSync(manifestPath, "utf8"));
		if (
			manifest?.format === SERVICE_MANIFEST_FORMAT &&
			manifest.app === serviceName &&
			isSemanticVersion(manifest.version)
		) {
			return manifest.version;
		}
	} catch {
		return null;
	}
	return null;
}

async function sha256Stream(filePath) {
	const hash = createHash("sha256");
	for await (const chunk of createReadStream(filePath)) {
		hash.update(chunk);
	}
	return hash.digest("hex");
}

/**
 * Copies a symlink-free service directory into `destDir` and verifies every file's SHA-256.
 * On any worker error, signals sibling workers to stop and waits for all in-flight operations
 * to settle before rethrowing so callers can remove `destDir` without concurrent late writes.
 */
async function copyVerifiedDirectory(
	sourceDir,
	destDir,
	platform,
	{ copyFileImpl = (src, dst) => fs.copyFile(src, dst) } = {},
) {
	const jobs = [];
	const walk = async (src, dst) => {
		await fs.mkdir(dst, { recursive: false });
		for (const entry of await fs.readdir(src)) {
			const srcChild = join(src, entry);
			const dstChild = join(dst, entry);
			const stat = await fs.lstat(srcChild);
			if (stat.isSymbolicLink()) {
				throw new Error(
					`Refusing symbolic link in carried service copy: ${srcChild}`,
				);
			}
			if (stat.isDirectory()) {
				await walk(srcChild, dstChild);
			} else if (stat.isFile()) {
				jobs.push({ src: srcChild, dst: dstChild, mode: stat.mode & 0o777 });
			} else {
				throw new Error(
					`Unsupported file entry in carried service copy: ${srcChild}`,
				);
			}
		}
	};
	await walk(sourceDir, destDir);

	let cursor = 0;
	let firstError = null;
	const worker = async () => {
		while (!firstError && cursor < jobs.length) {
			const job = jobs[cursor];
			cursor += 1;
			try {
				await copyFileImpl(job.src, job.dst);
				if (firstError) {
					return;
				}
				if (platform !== "win32") {
					await fs.chmod(job.dst, job.mode);
				}
				const [expectedHash, actualHash] = await Promise.all([
					sha256Stream(job.src),
					sha256Stream(job.dst),
				]);
				if (expectedHash !== actualHash) {
					throw new Error(`Copied service file checksum mismatch: ${job.src}`);
				}
			} catch (error) {
				if (!firstError) {
					firstError = error;
				}
				return;
			}
		}
	};

	await Promise.allSettled(
		Array.from({ length: Math.min(16, Math.max(1, jobs.length)) }, worker),
	);
	if (firstError) {
		throw firstError;
	}
	return jobs.length;
}

function tryReclaimStaleLock(lockFile, expectedSnapshot) {
	const reclaimLock = `${lockFile}.reclaim`;
	try {
		if (existsSync(reclaimLock)) {
			const reclaimStat = lstatSync(reclaimLock);
			if (
				!reclaimStat.isSymbolicLink() &&
				Date.now() - reclaimStat.mtimeMs > RECLAIM_LOCK_STALE_MS
			) {
				rmSync(reclaimLock, { force: true });
			}
		}
		writeFileSync(reclaimLock, `${process.pid}\n`, { flag: "wx", mode: 0o600 });
	} catch {
		return false;
	}

	try {
		if (!existsSync(lockFile)) {
			return true;
		}
		const currentStat = lstatSync(lockFile);
		if (currentStat.isSymbolicLink()) {
			throw new Error(`Refusing symbolic link at ${lockFile}.`);
		}
		const currentRaw = readFileSync(lockFile, "utf8");
		// Verify the lock file has not been replaced by another contender since we inspected it.
		if (
			currentRaw !== expectedSnapshot.raw ||
			currentStat.ino !== expectedSnapshot.ino ||
			currentStat.mtimeMs !== expectedSnapshot.mtimeMs
		) {
			return false;
		}
		const aside = `${lockFile}.stale-${process.pid}-${randomBytes(4).toString("hex")}`;
		renameSync(lockFile, aside);
		rmSync(aside, { force: true });
		return true;
	} catch (error) {
		if (error?.message?.includes("Refusing symbolic link")) {
			throw error;
		}
		return false;
	} finally {
		rmSync(reclaimLock, { force: true });
	}
}

/**
 * Runs `fn` while holding `<servicesDir>/services.lock`, maintaining a heartbeat while live,
 * refusing to expire live same-host holders, reclaiming dead/corrupt locks atomically without
 * TOCTOU takeover races, and cleaning up only its own lock file on exit.
 */
export async function withServicesLock(
	servicesDir,
	timeoutMs,
	fn,
	{
		log = () => {},
		platform = process.platform,
		readProcess = undefined,
		createDir = true,
		onBeforeLockWrite = null,
	} = {},
) {
	if (createDir) {
		mkdirSync(servicesDir, { recursive: true });
	}
	const lockFile = join(servicesDir, SERVICES_LOCK);
	const info = {
		pid: process.pid,
		hostname: os.hostname(),
		startedAt: new Date().toISOString(),
	};
	const deadline = Date.now() + timeoutMs;
	let waiting = false;

	for (;;) {
		if (typeof onBeforeLockWrite === "function") {
			await onBeforeLockWrite();
		}
		try {
			const dirStat = lstatSync(servicesDir);
			if (dirStat.isSymbolicLink() || !dirStat.isDirectory()) {
				throw new Error(
					`Services directory ${servicesDir} must be a real folder.`,
				);
			}
		} catch (error) {
			if (error?.code === "ENOENT") {
				if (!createDir) {
					throw error;
				}
				if (Date.now() >= deadline) {
					throw error;
				}
				mkdirSync(servicesDir, { recursive: true });
				continue;
			}
			throw error;
		}
		try {
			writeFileSync(lockFile, `${JSON.stringify(info)}\n`, {
				flag: "wx",
				mode: 0o600,
			});
			break;
		} catch (error) {
			if (error?.code === "ENOENT") {
				if (!createDir) {
					throw error;
				}
				if (Date.now() >= deadline) {
					throw error;
				}
				// Concurrent uninstaller removed the empty servicesDir right before lock creation; recreate and retry.
				mkdirSync(servicesDir, { recursive: true });
				continue;
			}
			if (error?.code !== "EEXIST") {
				throw error;
			}
		}

		let snapshot = null;
		let stale = false;
		try {
			const stat = lstatSync(lockFile);
			if (stat.isSymbolicLink()) {
				throw new Error(`Refusing symbolic link at ${lockFile}.`);
			}
			const raw = readFileSync(lockFile, "utf8");
			snapshot = { raw, ino: stat.ino, mtimeMs: stat.mtimeMs };
			let holder = null;
			try {
				holder = JSON.parse(raw);
			} catch {
				holder = null;
			}
			if (holder === null || typeof holder !== "object") {
				// Reclaim corrupt/truncated lock files once the brief write grace window passes.
				stale = Date.now() - stat.mtimeMs > CORRUPT_LOCK_GRACE_MS;
			} else if (
				holder.hostname === os.hostname() &&
				Number.isInteger(holder.pid) &&
				holder.pid > 0
			) {
				// On the same host, trust PID liveness instead of expiring a live installer.
				const holderAlive = await processCanHaveWritten(
					holder.pid,
					holder.startedAt,
					{
						platform,
						...(readProcess ? { readProcess } : {}),
					},
				);
				stale = !holderAlive;
			} else {
				stale = Date.now() - stat.mtimeMs > STALE_LOCK_MS;
			}
		} catch (error) {
			if (error?.message?.includes("Refusing symbolic link")) {
				throw error;
			}
			stale = false;
		}

		if (stale && snapshot !== null) {
			if (tryReclaimStaleLock(lockFile, snapshot)) {
				continue;
			}
		}

		if (Date.now() >= deadline) {
			throw new Error(
				`Another Minnex installer holds ${lockFile}. Try again in a moment.`,
			);
		}
		if (!waiting) {
			waiting = true;
			log(`Waiting for ${SERVICES_LOCK} in ${servicesDir}.`);
		}
		await new Promise((resolvePromise) => setTimeout(resolvePromise, 150));
	}

	const heartbeat = setInterval(() => {
		try {
			const current = JSON.parse(readFileSync(lockFile, "utf8"));
			if (
				current?.pid === info.pid &&
				current?.startedAt === info.startedAt &&
				current?.hostname === info.hostname
			) {
				const now = new Date();
				utimesSync(lockFile, now, now);
			}
		} catch {
			// Ignore transient heartbeat errors.
		}
	}, LOCK_HEARTBEAT_MS);
	heartbeat.unref?.();

	try {
		return await fn();
	} finally {
		clearInterval(heartbeat);
		try {
			const current = JSON.parse(readFileSync(lockFile, "utf8"));
			if (
				current?.pid === info.pid &&
				current?.startedAt === info.startedAt &&
				current?.hostname === info.hostname
			) {
				rmSync(lockFile, { force: true });
			}
		} catch {
			// Lock file was already removed.
		}
	}
}

function removeLeftovers(servicesDir, log) {
	for (const name of readdirSync(servicesDir)) {
		if (!isServiceLeftover(name)) {
			continue;
		}
		const full = join(servicesDir, name);
		try {
			rmSync(full, { recursive: true, force: true });
			log(`Removed leftover ${full}.`);
		} catch (error) {
			log(`Leftover ${full} remains: ${error?.message ?? String(error)}`);
		}
	}
}

async function renameWithTransientRetry(
	fromPath,
	toPath,
	renameFn,
	isCustomRename,
) {
	const attempts = isCustomRename ? 1 : SWAP_RETRY_ATTEMPTS;
	for (let attempt = 1; attempt <= attempts; attempt += 1) {
		try {
			await renameFn(fromPath, toPath);
			return;
		} catch (error) {
			const transient =
				error?.code === "EBUSY" ||
				error?.code === "EPERM" ||
				error?.code === "EACCES";
			if (!transient || attempt >= attempts) {
				throw error;
			}
			await new Promise((resolvePromise) =>
				setTimeout(resolvePromise, SWAP_RETRY_DELAY_MS),
			);
		}
	}
}

function displayServiceName(serviceName) {
	return serviceName
		? `Minnex ${serviceName[0].toUpperCase()}${serviceName.slice(1)}`
		: "Minnex service";
}

const DEFAULT_APP_VERSION = (() => {
	try {
		const pkgPath = resolve(
			dirname(fileURLToPath(import.meta.url)),
			"..",
			"..",
			"package.json",
		);
		const pkg = JSON.parse(readFileSync(pkgPath, "utf8"));
		if (typeof pkg?.version === "string" && pkg.version.trim().length > 0) {
			return pkg.version.trim();
		}
	} catch {
		// Fall through to safe fallback when package.json is unavailable.
	}
	return "0.0.0";
})();

/**
 * Installs or upgrades carried Minnex.Node and Minnex.User copies from
 * `<resourcesDir>/services/<service>/` into `<servicesDir>/<service>/` under a lock:
 * stages and checksum-verifies the incoming copy first, drains any running copy inside
 * the destination directory via `POST /v1/drain`, waits for PID exit, and atomically
 * swaps `destDir` ↔ `backupDir` ↔ `stagingDir` with rollback on failure.
 */
export async function installCarriedServices({
	resourcesDir,
	servicesDir = null,
	appsDir = null,
	env = process.env,
	platform = process.platform,
	app = "photos",
	productName = "Minnex Photos",
	appVersion = DEFAULT_APP_VERSION,
	programPath = process.execPath,
	stopTimeoutMs = DEFAULT_STOP_TIMEOUT_MS,
	lockTimeoutMs = DEFAULT_LOCK_TIMEOUT_MS,
	pollIntervalMs = DEFAULT_POLL_INTERVAL_MS,
	log = () => {},
	onProgress = null,
	retainPrev = false,
	swapRename = null,
	copyFileImpl = undefined,
	readProcess = undefined,
	signalProcess = undefined,
	verifyLoopbackPortOwner = undefined,
} = {}) {
	const bundle = readServicesBundle(resourcesDir);
	if (bundle === null) {
		return { installed: [], skipped: true, servicesDir: null };
	}
	if (!SERVICE_NAME_PATTERN.test(app)) {
		throw new Error(`Invalid client app name "${app}".`);
	}
	const targetServicesDir = servicesDir
		? resolve(servicesDir)
		: resolveServicesDir({ env, platform });
	assertSafeServicesDirectory(targetServicesDir, env);

	const isCustomRename = typeof swapRename === "function";
	const renameFn = isCustomRename
		? swapRename
		: (fromPath, toPath) => fs.rename(fromPath, toPath);

	return withServicesLock(
		targetServicesDir,
		lockTimeoutMs,
		async () => {
			assertSafeServicesDirectory(targetServicesDir, env);
			ensureServicesMarker(targetServicesDir);
			removeLeftovers(targetServicesDir, log);

			const installed = [];
			const carriedVersions = {};
			for (const [serviceName, entry] of Object.entries(bundle.services)) {
				const servicesResourceRoot = join(resourcesDir, SERVICES_RESOURCE);
				const unpackedSourceDir = join(servicesResourceRoot, serviceName);
				const hasUnpackedDir =
					existsSync(unpackedSourceDir) &&
					!lstatSync(unpackedSourceDir).isSymbolicLink() &&
					lstatSync(unpackedSourceDir).isDirectory();
				const archivePath =
					typeof entry.archive === "string"
						? join(servicesResourceRoot, entry.archive)
						: null;
				const hasArchiveFile =
					!hasUnpackedDir &&
					archivePath !== null &&
					existsSync(archivePath) &&
					!lstatSync(archivePath).isSymbolicLink() &&
					lstatSync(archivePath).isFile();

				if (hasUnpackedDir) {
					assertNoSymlinks(unpackedSourceDir);
					readServiceManifest(unpackedSourceDir, serviceName, entry.version);
				} else if (!hasArchiveFile) {
					throw new Error(
						`Carried service "${serviceName}" (${entry.version}) is missing both unpacked folder and archive in ${servicesResourceRoot}.`,
					);
				}

				const destDir = join(targetServicesDir, serviceName);
				const hadDest = existsSync(destDir);
				if (hadDest) {
					const existingVersion = readInstalledServiceVersion(
						destDir,
						serviceName,
					);
					if (existingVersion === null) {
						throw new Error(
							`Refusing to overwrite non-Minnex directory at ${destDir}.`,
						);
					}
					if (compareVersions(entry.version, existingVersion) <= 0) {
						carriedVersions[serviceName] = entry.version;
						continue;
					}
				}

				onProgress?.(`Updating ${displayServiceName(serviceName)}…`);

				// 1. Stage and verify the incoming copy first so failures never disturb a running service.
				const stagingDir = join(targetServicesDir, `${serviceName}.staging`);
				const extractDir = join(
					targetServicesDir,
					`${serviceName}.staging-extract`,
				);
				rmSync(stagingDir, { recursive: true, force: true });
				rmSync(extractDir, { recursive: true, force: true });
				let copiedFiles = 0;
				try {
					if (hasUnpackedDir) {
						copiedFiles = await copyVerifiedDirectory(
							unpackedSourceDir,
							stagingDir,
							platform,
							copyFileImpl ? { copyFileImpl } : {},
						);
					} else {
						if (typeof entry.sha256 !== "string" || !SHA256_PATTERN.test(entry.sha256)) {
							throw new Error(
								`Archive-mode carried service "${serviceName}" requires a valid pinned sha256.`,
							);
						}
						const actualSha = await sha256Stream(archivePath);
						if (actualSha !== entry.sha256) {
							throw new Error(
								`Carried service archive ${entry.archive} failed SHA-256 verification (expected ${entry.sha256}, got ${actualSha}).`,
							);
						}
						mkdirSync(extractDir, { recursive: true });
						await extractTarGzAsync(archivePath, extractDir, platform, env);
						const top = readdirSync(extractDir);
						if (top.length !== 1) {
							throw new Error(
								`${entry.archive} must contain one root folder, found ${top.length}.`,
							);
						}
						const extractedRoot = join(extractDir, top[0]);
						copiedFiles = assertNoSymlinks(extractedRoot);
						renameSync(extractedRoot, stagingDir);
						rmSync(extractDir, { recursive: true, force: true });
					}
					readServiceManifest(stagingDir, serviceName, entry.version);
				} catch (error) {
					rmSync(extractDir, { recursive: true, force: true });
					rmSync(stagingDir, { recursive: true, force: true });
					throw error;
				}

				// 2. Drain any currently running copy inside destDir and wait cleanly for PID exit.
				let drainResult = null;
				if (hadDest) {
					drainResult = await drainRunningService({
						serviceName,
						targetDir: destDir,
						appsDir,
						env,
						platform,
						stopTimeoutMs,
						pollIntervalMs,
						log,
						onProgress,
						...(readProcess ? { readProcess } : {}),
						...(signalProcess ? { signalProcess } : {}),
						...(verifyLoopbackPortOwner ? { verifyLoopbackPortOwner } : {}),
					});
					if (!drainResult.exited) {
						rmSync(stagingDir, { recursive: true, force: true });
						let detail;
						if (drainResult.reason === "invalid-record") {
							detail = `Cannot verify whether ${serviceName} is running because its discovery record is invalid (${drainResult.error}); refusing to upgrade to ${entry.version}.`;
						} else if (drainResult.reason === "app-mismatch") {
							detail = `Running ${serviceName} (pid ${drainResult.pid}) endpoint reported a different app; refusing to upgrade to ${entry.version} while it is still running.`;
						} else if (
							drainResult.reason === "unverified-process" ||
							drainResult.reason === "unverified-endpoint" ||
							drainResult.reason === "invalid-endpoint"
						) {
							detail = `Running ${serviceName} (pid ${drainResult.pid}) endpoint could not be verified (${drainResult.reason}); refusing to upgrade to ${entry.version} while it is still running.`;
						} else {
							detail = `Timed out after ${stopTimeoutMs} ms waiting for running ${serviceName} (pid ${drainResult.pid}) to exit before upgrading to ${entry.version}.`;
						}
						throw new Error(detail);
					}
				}

				// 3. Atomically swap destDir <-> backupDir <-> stagingDir with rollback on failure.
				const backupDir = join(
					targetServicesDir,
					`${serviceName}.backup-${randomBytes(4).toString("hex")}`,
				);
				let backedUp = false;
				try {
					if (hadDest) {
						await renameWithTransientRetry(
							destDir,
							backupDir,
							renameFn,
							isCustomRename,
						);
						backedUp = true;
					}
					await renameFn(stagingDir, destDir);
				} catch (error) {
					if (backedUp && !existsSync(destDir) && existsSync(backupDir)) {
						try {
							renameSync(backupDir, destDir);
							log(
								`Rolled back ${serviceName} to previous copy after swap failure.`,
							);
						} catch (rollbackError) {
							log(
								`Failed to roll back ${backupDir} to ${destDir}: ${rollbackError?.message ?? String(rollbackError)}`,
							);
						}
					}
					rmSync(stagingDir, { recursive: true, force: true });
					throw error;
				}

				if (backedUp) {
					if (retainPrev) {
						const prevDir = join(targetServicesDir, `${serviceName}.prev`);
						try {
							rmSync(prevDir, { recursive: true, force: true });
							renameSync(backupDir, prevDir);
						} catch (error) {
							log(
								`Could not retain ${prevDir} from ${backupDir}: ${error?.message ?? String(error)}`,
							);
						}
					} else {
						try {
							rmSync(backupDir, { recursive: true, force: true });
						} catch (error) {
							log(
								`Previous backup ${backupDir} remains for next install: ${error?.message ?? String(error)}`,
							);
						}
					}
				}

				installed.push({
					service: serviceName,
					version: entry.version,
					path: destDir,
					files: copiedFiles,
					drained: drainResult?.drained ?? false,
					drainedPid: drainResult?.pid ?? null,
					drainStatus: drainResult?.drainStatus ?? null,
					usedSigterm: drainResult?.usedSigterm ?? false,
				});
				carriedVersions[serviceName] = entry.version;
			}

			const clientsDir = join(targetServicesDir, CLIENTS_FOLDER);
			mkdirSync(clientsDir, { recursive: true });
			const clientFile = join(clientsDir, `${app}.json`);
			const clientTemp = `${clientFile}.tmp-${process.pid}-${randomBytes(4).toString("hex")}`;
			const clientRecord = {
				format: SERVICES_CLIENT_FORMAT,
				app,
				productName,
				version: appVersion,
				program: programPath,
				services: carriedVersions,
				updatedAt: new Date().toISOString(),
			};
			writeFileSync(
				clientTemp,
				`${JSON.stringify(clientRecord, null, 2)}\n`,
				"utf8",
			);
			renameSync(clientTemp, clientFile);

			return {
				installed,
				skipped: false,
				servicesDir: targetServicesDir,
				clientFile,
			};
		},
		{ log, platform, readProcess },
	);
}

function isMinnexServicesFolder(servicesDir) {
	const markerPath = join(servicesDir, SERVICES_MARKER);
	try {
		if (!lstatSync(markerPath).isFile()) {
			return false;
		}
		const doc = JSON.parse(readFileSync(markerPath, "utf8"));
		return doc?.format === SERVICES_FOLDER_FORMAT;
	} catch {
		return false;
	}
}

function isManagedServiceDirectory(servicesDir, serviceName) {
	if (!SERVICE_NAME_PATTERN.test(serviceName)) {
		return false;
	}
	return (
		readInstalledServiceVersion(join(servicesDir, serviceName), serviceName) !==
		null
	);
}

function readActiveClients(servicesDir, { pruneMissingPrograms = true } = {}) {
	const clientsDir = join(servicesDir, CLIENTS_FOLDER);
	if (!existsSync(clientsDir)) {
		return [];
	}
	const stat = lstatSync(clientsDir);
	if (stat.isSymbolicLink() || !stat.isDirectory()) {
		throw new Error(`Clients folder ${clientsDir} must be a real directory.`);
	}
	const active = [];
	for (const fileName of readdirSync(clientsDir).sort()) {
		if (!fileName.endsWith(".json")) {
			continue;
		}
		const fullPath = join(clientsDir, fileName);
		try {
			const record = JSON.parse(readFileSync(fullPath, "utf8"));
			if (
				record?.format !== SERVICES_CLIENT_FORMAT ||
				`${record.app}.json` !== fileName
			) {
				continue;
			}
			if (
				pruneMissingPrograms &&
				typeof record.program === "string" &&
				record.program.length > 0 &&
				!existsSync(record.program)
			) {
				rmSync(fullPath, { force: true });
				continue;
			}
			active.push(record.app);
		} catch {
			// Ignore malformed client files.
		}
	}
	return active;
}

/**
 * Removes this app from `<servicesDir>/clients/<app>.json`, drains any running managed
 * services when no other Minnex app client remains, and removes their folders cleanly.
 * Never touches MINNEX_HOME, MINNEX_PACKS_DIR, or directories lacking minnex-services.json.
 */
export async function uninstallCarriedServices({
	servicesDir = null,
	appsDir = null,
	env = process.env,
	platform = process.platform,
	app = "photos",
	pruneMissingPrograms = true,
	stopTimeoutMs = DEFAULT_STOP_TIMEOUT_MS,
	lockTimeoutMs = DEFAULT_LOCK_TIMEOUT_MS,
	pollIntervalMs = DEFAULT_POLL_INTERVAL_MS,
	log = () => {},
	readProcess = undefined,
	signalProcess = undefined,
	verifyLoopbackPortOwner = undefined,
} = {}) {
	if (!SERVICE_NAME_PATTERN.test(app)) {
		throw new Error(`Invalid client app name "${app}".`);
	}
	const targetServicesDir = servicesDir
		? resolve(servicesDir)
		: resolveServicesDir({ env, platform });
	assertNotInsideForbiddenDirs(targetServicesDir, env);

	if (!existsSync(targetServicesDir)) {
		return {
			servicesDir: targetServicesDir,
			removed: [],
			kept: [],
			keptReasons: {},
			remainingClients: [],
			removedServicesDir: false,
			skipped: true,
		};
	}
	const dirStat = lstatSync(targetServicesDir);
	if (dirStat.isSymbolicLink() || !dirStat.isDirectory()) {
		throw new Error(
			`Services directory ${targetServicesDir} must be a real folder.`,
		);
	}
	if (!isMinnexServicesFolder(targetServicesDir)) {
		return {
			servicesDir: targetServicesDir,
			removed: [],
			kept: [],
			keptReasons: {},
			remainingClients: [],
			removedServicesDir: false,
			skipped: true,
		};
	}

	let outcome;
	try {
		outcome = await withServicesLock(
			targetServicesDir,
			lockTimeoutMs,
			async () => {
				if (!isMinnexServicesFolder(targetServicesDir)) {
					return {
						removed: [],
						kept: [],
						keptReasons: {},
						remainingClients: [],
						shouldRemoveEmptyDir: false,
						skipped: true,
					};
				}
				removeLeftovers(targetServicesDir, log);
				const clientsDir = join(targetServicesDir, CLIENTS_FOLDER);
				if (existsSync(clientsDir)) {
					rmSync(join(clientsDir, `${app}.json`), { force: true });
				}
				const remainingClients = readActiveClients(targetServicesDir, {
					pruneMissingPrograms,
				});
				if (remainingClients.length > 0) {
					return {
						removed: [],
						kept: [],
						keptReasons: {},
						remainingClients,
						shouldRemoveEmptyDir: false,
						skipped: false,
					};
				}

				const removed = [];
				const kept = [];
				const keptReasons = {};
				for (const entry of readdirSync(targetServicesDir).sort()) {
					if (
						entry === CLIENTS_FOLDER ||
						entry === SERVICES_MARKER ||
						isServicesLockEntry(entry) ||
						PREV_SERVICE_PATTERN.test(entry)
					) {
						continue;
					}
					if (isManagedServiceDirectory(targetServicesDir, entry)) {
						const servicePath = join(targetServicesDir, entry);
						const drainResult = await drainRunningService({
							serviceName: entry,
							targetDir: servicePath,
							appsDir,
							env,
							platform,
							stopTimeoutMs,
							pollIntervalMs,
							log,
							...(readProcess ? { readProcess } : {}),
							...(signalProcess ? { signalProcess } : {}),
							...(verifyLoopbackPortOwner ? { verifyLoopbackPortOwner } : {}),
						});
						if (!drainResult.exited) {
							kept.push(entry);
							keptReasons[entry] =
								drainResult.error ?? drainResult.reason ?? "drain-failed";
							continue;
						}
						const aside = join(
							targetServicesDir,
							`.removing-${entry}-${randomBytes(4).toString("hex")}`,
						);
						try {
							renameSync(servicePath, aside);
							try {
								rmSync(aside, {
									recursive: true,
									force: true,
									maxRetries: 5,
									retryDelay: 200,
								});
							} catch {
								// Leftover .removing-* folder is cleaned on next install.
							}
							removed.push(entry);
						} catch (error) {
							const code = error?.code;
							if (
								code === "EBUSY" ||
								code === "EPERM" ||
								code === "EACCES" ||
								code === "ENOTEMPTY"
							) {
								kept.push(entry);
								keptReasons[entry] = code;
							} else {
								throw error;
							}
						}
					}
				}

				if (existsSync(clientsDir)) {
					for (const fileName of readdirSync(clientsDir)) {
						if (fileName.endsWith(".json") || fileName.includes(".json.tmp-")) {
							rmSync(join(clientsDir, fileName), { force: true });
						}
					}
					try {
						rmdirSync(clientsDir);
					} catch {
						// Leave clientsDir intact if unrelated files exist.
					}
				}

				// Remove the services marker ONLY under the lock when zero non-lock entries remain,
				// so a concurrent installer can never lose its marker on a non-empty services folder.
				const remainingEntries = readdirSync(targetServicesDir).filter(
					(name) => name !== SERVICES_MARKER && !isServicesLockEntry(name),
				);
				let shouldRemoveEmptyDir = false;
				if (remainingEntries.length === 0) {
					rmSync(join(targetServicesDir, SERVICES_MARKER), { force: true });
					shouldRemoveEmptyDir = true;
				}

				return {
					removed,
					kept,
					keptReasons,
					remainingClients: [],
					shouldRemoveEmptyDir,
					skipped: false,
				};
			},
			{ log, platform, readProcess, createDir: false },
		);
	} catch (error) {
		if (error?.code === "ENOENT") {
			return {
				servicesDir: targetServicesDir,
				removed: [],
				kept: [],
				keptReasons: {},
				remainingClients: [],
				removedServicesDir: false,
				skipped: true,
			};
		}
		throw error;
	}

	let removedServicesDir = false;
	if (outcome.shouldRemoveEmptyDir) {
		try {
			rmdirSync(targetServicesDir);
			removedServicesDir = true;
		} catch {
			// A concurrent installer created new files; leave the directory intact.
		}
	}

	return {
		servicesDir: targetServicesDir,
		removed: outcome.removed,
		kept: outcome.kept,
		keptReasons: outcome.keptReasons,
		remainingClients: outcome.remainingClients,
		removedServicesDir,
		skipped: outcome.skipped,
	};
}
