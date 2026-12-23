import { execFile } from "node:child_process";
import { existsSync, lstatSync, readFileSync, realpathSync } from "node:fs";
import fs from "node:fs/promises";
import { request as httpRequest } from "node:http";
import { homedir } from "node:os";
import { basename, dirname, isAbsolute, join, relative, resolve } from "node:path";
import { promisify } from "node:util";
import { resolvePhotosAppsDir } from "./shell-config.mjs";

const execFileAsync = promisify(execFile);

export const APP_RECORD_FORMAT = "minnex.app/1";
export const RECORD_MARGIN_MS = 5_000;
export const DEFAULT_STOP_TIMEOUT_MS = 70_000;
export const DEFAULT_POLL_INTERVAL_MS = 100;
const HEALTH_TIMEOUT_MS = 2_000;
const DRAIN_TIMEOUT_MS = 5_000;
const MAX_RESPONSE_BYTES = 64 * 1024;
const MAX_TOKEN_BYTES = 4096;
const WINDOWS_NAMED_PIPE_PATTERN = /^\\\\\.\\pipe\\minnex-[a-z0-9._-]+$/i;
const UNIX_SOCKET_PATTERN = /^\/.+$/;
const LOOPBACK_URL_PATTERN = /^http:\/\/127\.0\.0\.1:([0-9]{1,5})$/;
const SERVICE_NAME_PATTERN = /^[a-z][a-z0-9]*$/;

/** Returns true when `pid` exists in the OS process table (including EPERM). */
export function isProcessAlive(pid) {
	if (!Number.isInteger(pid) || pid < 1) {
		return false;
	}
	try {
		process.kill(pid, 0);
		return true;
	} catch (error) {
		return error?.code === "EPERM";
	}
}

function realpathSafe(targetPath) {
	const resolved = resolve(targetPath);
	try {
		return realpathSync(resolved);
	} catch {
		const tail = [];
		let current = resolved;
		for (;;) {
			const parent = dirname(current);
			if (parent === current) {
				return resolved;
			}
			tail.unshift(basename(current));
			current = parent;
			try {
				return join(realpathSync(current), ...tail);
			} catch {
				// Keep walking up until an existing ancestor directory resolves.
			}
		}
	}
}

/**
 * Returns true when `candidatePath` is strictly inside `rootDir` (never equal to `rootDir`),
 * resolving symlinks when both paths exist.
 */
export function isExecutableInsideDirectory(
	candidatePath,
	rootDir,
	platform = process.platform,
) {
	if (
		typeof candidatePath !== "string" ||
		candidatePath.length === 0 ||
		typeof rootDir !== "string" ||
		rootDir.length === 0
	) {
		return false;
	}
	let resolvedRoot = realpathSafe(rootDir);
	let resolvedCandidate = realpathSafe(candidatePath);
	if (platform === "win32") {
		resolvedRoot = resolvedRoot.toLowerCase();
		resolvedCandidate = resolvedCandidate.toLowerCase();
	}
	const rel = relative(resolvedRoot, resolvedCandidate);
	return rel !== "" && !rel.startsWith("..") && !isAbsolute(rel);
}

/**
 * Resolves the allowed Minnex machine-local directory roots from which a service
 * loopback token file may be read (never arbitrary files outside Minnex folders).
 */
export function allowedServiceTokenRoots({
	appsDir = null,
	targetDir = null,
	env = process.env,
	platform = process.platform,
} = {}) {
	const roots = new Set();
	const addRoot = (candidate) => {
		if (typeof candidate === "string" && candidate.length > 0 && isAbsolute(candidate)) {
			roots.add(resolve(candidate));
		}
	};
	addRoot(appsDir ?? resolvePhotosAppsDir({ env, platform }));
	addRoot(targetDir);
	if (typeof targetDir === "string" && isAbsolute(targetDir)) {
		addRoot(dirname(resolve(targetDir)));
	}
	addRoot(env?.MINNEX_LOCAL_ROOT);
	const home = env?.HOME || env?.USERPROFILE || homedir();
	if (platform === "win32") {
		const local =
			env?.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA)
				? env.LOCALAPPDATA
				: join(home, "AppData", "Local");
		addRoot(join(local, "Minnex"));
	} else if (platform === "darwin") {
		addRoot(join(home, "Library", "Application Support", "Minnex"));
	} else {
		const stateHome =
			env?.XDG_STATE_HOME && isAbsolute(env.XDG_STATE_HOME)
				? env.XDG_STATE_HOME
				: join(home, ".local", "state");
		const dataHome =
			env?.XDG_DATA_HOME && isAbsolute(env.XDG_DATA_HOME)
				? env.XDG_DATA_HOME
				: join(home, ".local", "share");
		addRoot(join(stateHome, "minnex"));
		addRoot(join(dataHome, "minnex"));
	}
	return [...roots];
}

/**
 * Resolves the allowed Minnex machine-local directory roots from which a service
 * Unix socket may be contacted (Minnex local roots plus the OS short private
 * fallback subfolder `$TMPDIR/minnex-<service>` on macOS or `$XDG_RUNTIME_DIR/minnex-<service>` on Linux).
 */
export function allowedServiceSocketRoots({
	appsDir = null,
	targetDir = null,
	serviceName = null,
	env = process.env,
	platform = process.platform,
} = {}) {
	const roots = new Set(
		allowedServiceTokenRoots({ appsDir, targetDir, env, platform }),
	);
	if (typeof serviceName === "string" && SERVICE_NAME_PATTERN.test(serviceName)) {
		const shortParent =
			platform === "darwin"
				? env?.TMPDIR
				: platform === "linux"
					? env?.XDG_RUNTIME_DIR
					: null;
		if (typeof shortParent === "string" && isAbsolute(shortParent)) {
			roots.add(join(resolve(shortParent), `minnex-${serviceName}`));
		}
	}
	return [...roots];
}

async function linuxPidOwnsLoopbackPort(pid, port) {
	const portHex = port.toString(16).toUpperCase().padStart(4, "0");
	const allowedAddrs = new Set([
		`0100007F:${portHex}`,
		`7F000001:${portHex}`,
		`00000000:${portHex}`,
	]);
	const tcpTable = await fs.readFile("/proc/net/tcp", "utf8");
	const listeningInodes = new Set();
	for (const line of tcpTable.split(/\r?\n/).slice(1)) {
		const fields = line.trim().split(/\s+/);
		if (
			fields.length >= 10 &&
			fields[3] === "0A" &&
			allowedAddrs.has(fields[1]?.toUpperCase() ?? "") &&
			/^\d+$/.test(fields[9]) &&
			fields[9] !== "0"
		) {
			listeningInodes.add(fields[9]);
		}
	}
	if (listeningInodes.size === 0) {
		return false;
	}
	const fds = await fs.readdir(`/proc/${pid}/fd`);
	for (const fd of fds) {
		try {
			const target = await fs.readlink(`/proc/${pid}/fd/${fd}`);
			const match = /^socket:\[(\d+)\]$/.exec(target);
			if (match && listeningInodes.has(match[1])) {
				return true;
			}
		} catch {
			// Skip closed or unreadable descriptor entries.
		}
	}
	return false;
}

async function darwinPidOwnsLoopbackPort(pid, port) {
	const lsofBin = existsSync("/usr/sbin/lsof") ? "/usr/sbin/lsof" : "lsof";
	const { stdout } = await execFileAsync(
		lsofBin,
		["-F", "pn", "-nP", "-a", "-p", String(pid), `-iTCP:${port}`, "-sTCP:LISTEN"],
		{ timeout: 5_000, env: { ...process.env, LC_ALL: "C" } },
	);
	let currentPid = null;
	for (const line of stdout.split(/\r?\n/)) {
		if (line.startsWith("p")) {
			currentPid = Number(line.slice(1));
		} else if (
			currentPid === pid &&
			(line === `n127.0.0.1:${port}` ||
				line === `n*:${port}` ||
				line === `nlocalhost:${port}`)
		) {
			return true;
		}
	}
	return false;
}

async function windowsPidOwnsLoopbackPort(pid, port) {
	const script = `(Get-NetTCPConnection -LocalPort ${port} -State Listen -OwningProcess ${pid} -ErrorAction SilentlyContinue | Where-Object { $_.LocalAddress -eq '127.0.0.1' -or $_.LocalAddress -eq '0.0.0.0' } | Measure-Object).Count`;
	const { stdout } = await execFileAsync(
		"powershell.exe",
		["-NoProfile", "-NonInteractive", "-Command", script],
		{ timeout: 10_000, windowsHide: true },
	);
	return Number(stdout.trim()) >= 1;
}

/**
 * Verifies that `pid` owns a listening TCP socket on loopback port `port`
 * before forwarding a Bearer token to `http://127.0.0.1:<port>`.
 */
export async function pidOwnsLoopbackPort(
	pid,
	port,
	{ platform = process.platform } = {},
) {
	if (
		!Number.isInteger(pid) ||
		pid < 1 ||
		!Number.isInteger(port) ||
		port < 1 ||
		port > 65535
	) {
		return false;
	}
	try {
		if (platform === "linux") {
			return await linuxPidOwnsLoopbackPort(pid, port);
		}
		if (platform === "win32") {
			return await windowsPidOwnsLoopbackPort(pid, port);
		}
		return await darwinPidOwnsLoopbackPort(pid, port);
	} catch {
		return false;
	}
}

async function readLinuxProcess(pid) {
	const stat = await fs.readFile(`/proc/${pid}/stat`, "utf8");
	const open = stat.indexOf("(");
	const close = stat.lastIndexOf(")");
	if (open < 0 || close <= open) {
		return { name: "", started: null, commandLine: null, unreadable: true };
	}
	const name = stat.slice(open + 1, close);
	const ticks = Number(stat.slice(close + 2).split(" ")[19]);
	const procStat = await fs.readFile("/proc/stat", "utf8");
	const boot = /^btime (\d+)$/m.exec(procStat);
	let commandLine = null;
	try {
		const rawCmdline = await fs.readFile(`/proc/${pid}/cmdline`, "utf8");
		commandLine = rawCmdline.replace(/\0+/g, " ").trim() || null;
	} catch {
		// cmdline may be restricted; signal fallback requires a verified commandLine.
	}
	if (!boot || !Number.isFinite(ticks)) {
		return { name, started: null, commandLine };
	}
	return {
		name,
		started: Number(boot[1]) * 1000 + (ticks / 100) * 1000,
		commandLine,
	};
}

async function readWindowsProcess(pid) {
	if (!Number.isInteger(pid) || pid < 1) {
		return null;
	}
	const script = `$p = Get-Process -Id ${pid} -ErrorAction SilentlyContinue; if ($p) { $p.ProcessName; try { $p.StartTime.ToUniversalTime().ToString('o') } catch { '' }; try { $p.Path } catch { '' } }`;
	const { stdout } = await execFileAsync(
		"powershell.exe",
		["-NoProfile", "-NonInteractive", "-Command", script],
		{ timeout: 15_000, windowsHide: true },
	);
	const [name = "", started = "", exePath = ""] = stdout
		.split(/\r?\n/)
		.map((line) => line.trim());
	if (!name) {
		return null;
	}
	const parsedTime = started ? Date.parse(started) : Number.NaN;
	return {
		name,
		started: Number.isNaN(parsedTime) ? null : parsedTime,
		commandLine: exePath || null,
	};
}

async function readPosixProcess(pid) {
	const env = { ...process.env, LC_ALL: "C" };
	const { stdout } = await execFileAsync(
		"ps",
		["-o", "lstart=", "-o", "comm=", "-p", String(pid)],
		{ timeout: 10_000, env },
	);
	const line = stdout.trim();
	if (!line) {
		return null;
	}
	// Under LC_ALL=C, lstart is five tokens ("Wed Dec 23 15:20:00 2026") followed by comm.
	const words = line.split(/\s+/);
	if (words.length < 6) {
		return { name: "", started: null, commandLine: null, unreadable: true };
	}
	const parsedTime = Date.parse(words.slice(0, 5).join(" "));
	const comm = words.slice(5).join(" ");
	let commandLine = null;
	try {
		const argsResult = await execFileAsync(
			"ps",
			["-o", "args=", "-p", String(pid)],
			{ timeout: 5_000, env },
		);
		commandLine = argsResult.stdout.trim() || null;
	} catch {
		// Leave commandLine null when unreadable.
	}
	return {
		name: comm.split("/").pop() ?? comm,
		started: Number.isNaN(parsedTime) ? null : parsedTime,
		commandLine,
	};
}

/**
 * Inspects a live OS process by PID, returning `{ name, started, commandLine, unreadable? }`
 * or `null` when the PID no longer exists.
 */
export async function readSystemProcess(pid, { platform = process.platform } = {}) {
	if (!isProcessAlive(pid)) {
		return null;
	}
	try {
		if (platform === "linux") {
			return await readLinuxProcess(pid);
		}
		if (platform === "win32") {
			return await readWindowsProcess(pid);
		}
		return await readPosixProcess(pid);
	} catch {
		if (!isProcessAlive(pid)) {
			return null;
		}
		return { name: "", started: null, commandLine: null, unreadable: true };
	}
}

/**
 * Returns true when `pid` is alive and started no later than `recordedAt + 5 s`,
 * ruling out a recycled PID that started after the record or lock was written.
 */
export async function processCanHaveWritten(
	pid,
	recordedAt,
	{ readProcess = readSystemProcess, platform = process.platform } = {},
) {
	if (!Number.isInteger(pid) || pid < 1) {
		return false;
	}
	const found = await readProcess(pid, { platform });
	if (found === null) {
		return false;
	}
	if (found.unreadable || found.started === null) {
		return true;
	}
	const recorded = Date.parse(recordedAt ?? "");
	if (Number.isNaN(recorded)) {
		return true;
	}
	return found.started <= recorded + RECORD_MARGIN_MS;
}

function commandLineContainsPath(commandLine, targetPath, platform) {
	if (typeof commandLine !== "string" || commandLine.length === 0) {
		return false;
	}
	const haystack = platform === "win32" ? commandLine.toLowerCase() : commandLine;
	const needle = platform === "win32" ? targetPath.toLowerCase() : targetPath;
	let index = haystack.indexOf(needle);
	while (index !== -1) {
		const before = index === 0 ? " " : haystack[index - 1];
		const after =
			index + needle.length >= haystack.length
				? " "
				: haystack[index + needle.length];
		const validBefore =
			before === " " || before === "\t" || before === '"' || before === "'";
		const validAfter =
			after === " " || after === "\t" || after === '"' || after === "'";
		if (validBefore && validAfter) {
			return true;
		}
		index = haystack.indexOf(needle, index + 1);
	}
	return false;
}

/**
 * Strictly verifies that OS process command-line metadata matches the exact recorded
 * service executable path inside `targetDir` before sending any fallback signal.
 * Never authorizes signals from basename alone or unreadable process metadata.
 */
export function processMatchesServiceExecutable(
	processInfo,
	executablePath,
	targetDir,
	platform = process.platform,
) {
	if (
		!processInfo ||
		processInfo.unreadable ||
		typeof executablePath !== "string" ||
		executablePath.length === 0 ||
		typeof processInfo.commandLine !== "string" ||
		processInfo.commandLine.length === 0
	) {
		return false;
	}
	if (
		typeof targetDir === "string" &&
		targetDir.length > 0 &&
		!isExecutableInsideDirectory(executablePath, targetDir, platform)
	) {
		return false;
	}
	const candidates = new Set([
		resolve(executablePath),
		realpathSafe(executablePath),
	]);
	for (const candidate of candidates) {
		if (commandLineContainsPath(processInfo.commandLine, candidate, platform)) {
			return true;
		}
	}
	return false;
}

/**
 * Loads `<appsDir>/<serviceName>.json` (`minnex.app/1`), distinguishing a missing file
 * from a corrupt, symlinked, unreadable, or schema-invalid discovery record.
 */
export function loadServiceAppRecord(appsDir, serviceName) {
	if (
		typeof appsDir !== "string" ||
		appsDir.length === 0 ||
		!SERVICE_NAME_PATTERN.test(serviceName)
	) {
		return { status: "missing", record: null, reason: null, path: null };
	}
	const recordPath = join(appsDir, `${serviceName}.json`);
	let stat;
	try {
		stat = lstatSync(recordPath);
	} catch (error) {
		if (error?.code === "ENOENT" || error?.code === "ENOTDIR") {
			return { status: "missing", record: null, reason: null, path: recordPath };
		}
		return {
			status: "invalid",
			record: null,
			reason: `Could not inspect ${recordPath}: ${error?.message ?? String(error)}`,
			path: recordPath,
		};
	}
	if (stat.isSymbolicLink() || !stat.isFile()) {
		return {
			status: "invalid",
			record: null,
			reason: `${recordPath} must be a regular file.`,
			path: recordPath,
		};
	}
	let record;
	try {
		record = JSON.parse(readFileSync(recordPath, "utf8"));
	} catch (error) {
		return {
			status: "invalid",
			record: null,
			reason: `${recordPath} is not valid JSON: ${error?.message ?? String(error)}`,
			path: recordPath,
		};
	}
	if (
		record?.format !== APP_RECORD_FORMAT ||
		record.app !== serviceName ||
		typeof record.executable !== "string" ||
		record.executable.length === 0
	) {
		return {
			status: "invalid",
			record: null,
			reason: `${recordPath} does not match ${APP_RECORD_FORMAT} for "${serviceName}".`,
			path: recordPath,
		};
	}
	if (record.running !== null && record.running !== undefined) {
		if (
			typeof record.running !== "object" ||
			!Number.isInteger(record.running.pid) ||
			record.running.pid < 1
		) {
			return {
				status: "invalid",
				record: null,
				reason: `${recordPath} has an invalid running process entry.`,
				path: recordPath,
			};
		}
	}
	return { status: "ok", record, reason: null, path: recordPath };
}

/** Reads and validates `<appsDir>/<serviceName>.json` (`minnex.app/1`), or returns null. */
export function readServiceAppRecord(appsDir, serviceName) {
	const loaded = loadServiceAppRecord(appsDir, serviceName);
	return loaded.status === "ok" ? loaded.record : null;
}

function readTokenFromRunning(
	running,
	{ allowedTokenRoots = null, platform = process.platform } = {},
) {
	if (typeof running.tokenFile === "string" && running.tokenFile.length > 0) {
		if (!isAbsolute(running.tokenFile)) {
			return null;
		}
		if (Array.isArray(allowedTokenRoots)) {
			const allowed = allowedTokenRoots.some((root) =>
				isExecutableInsideDirectory(running.tokenFile, root, platform),
			);
			if (!allowed) {
				return null;
			}
		}
		try {
			const stat = lstatSync(running.tokenFile);
			if (stat.isSymbolicLink() || !stat.isFile() || stat.size > MAX_TOKEN_BYTES) {
				return null;
			}
			const token = readFileSync(running.tokenFile, "utf8").trim();
			if (token.length > 0 && token.length <= MAX_TOKEN_BYTES && !/[\r\n]/.test(token)) {
				return token;
			}
		} catch {
			return null;
		}
		return null;
	}
	if (typeof running.token === "string") {
		const token = running.token.trim();
		if (token.length > 0 && token.length <= MAX_TOKEN_BYTES && !/[\r\n]/.test(token)) {
			return token;
		}
	}
	return null;
}

function parseLoopbackUrlPort(rawUrl) {
	if (typeof rawUrl !== "string") {
		return null;
	}
	const match = LOOPBACK_URL_PATTERN.exec(rawUrl.trim());
	if (!match) {
		return null;
	}
	const port = Number(match[1]);
	if (!Number.isInteger(port) || port < 1 || port > 65535) {
		return null;
	}
	return port;
}

/**
 * Extracts a validated local endpoint (Minnex Unix socket inside allowed roots,
 * Minnex Windows named pipe, or loopback HTTP + token inside allowed roots).
 * Sockets and named pipes authenticate via OS permissions and never read or forward token files.
 */
export function resolveServiceEndpoint(
	running,
	{
		allowedTokenRoots = undefined,
		allowedSocketRoots = undefined,
		serviceName = null,
		env = process.env,
		platform = process.platform,
	} = {},
) {
	if (!running || typeof running !== "object") {
		return null;
	}
	const effectiveTokenRoots = Array.isArray(allowedTokenRoots)
		? allowedTokenRoots
		: allowedServiceTokenRoots({ env, platform });
	const effectiveSocketRoots = Array.isArray(allowedSocketRoots)
		? allowedSocketRoots
		: allowedServiceSocketRoots({ serviceName, env, platform });

	const rawSocket = running.socket ?? running.pipe;
	if (rawSocket !== undefined && rawSocket !== null && rawSocket !== "") {
		if (typeof rawSocket !== "string" || rawSocket.includes("\0")) {
			return null;
		}
		if (WINDOWS_NAMED_PIPE_PATTERN.test(rawSocket)) {
			return {
				kind: "socket",
				socketPath: rawSocket,
			};
		}
		if (!UNIX_SOCKET_PATTERN.test(rawSocket)) {
			return null;
		}
		const allowedSocket = effectiveSocketRoots.some((root) =>
			isExecutableInsideDirectory(rawSocket, root, platform),
		);
		if (!allowedSocket) {
			return null;
		}
		try {
			const stat = lstatSync(rawSocket);
			if (stat.isSymbolicLink()) {
				return null;
			}
		} catch (error) {
			if (error?.code !== "ENOENT") {
				return null;
			}
		}
		return {
			kind: "socket",
			socketPath: rawSocket,
		};
	}
	if (typeof running.url === "string") {
		const port = parseLoopbackUrlPort(running.url);
		if (port === null) {
			return null;
		}
		const token = readTokenFromRunning(running, {
			allowedTokenRoots: effectiveTokenRoots,
			platform,
		});
		if (!token) {
			return null;
		}
		return {
			kind: "http",
			host: "127.0.0.1",
			port,
			hostHeader: `127.0.0.1:${port}`,
			token,
		};
	}
	return null;
}

/** Sends one bounded HTTP request over a local Unix socket, Windows named pipe, or loopback URL. */
export function sendServiceRequest(
	endpoint,
	{
		method,
		path: reqPath,
		headers = {},
		includeAuth = true,
		timeoutMs = DRAIN_TIMEOUT_MS,
	},
) {
	return new Promise((resolvePromise, rejectPromise) => {
		let settled = false;
		const finish = (fn, value) => {
			if (settled) {
				return;
			}
			settled = true;
			fn(value);
		};
		const mergedHeaders = {
			accept: "application/json",
			...headers,
		};
		let requestOptions;
		if (endpoint.kind === "socket") {
			mergedHeaders.host = "localhost";
			requestOptions = {
				socketPath: endpoint.socketPath,
				path: reqPath,
				method,
				headers: mergedHeaders,
			};
		} else {
			mergedHeaders.host = endpoint.hostHeader;
			if (includeAuth && endpoint.token) {
				mergedHeaders.authorization = `Bearer ${endpoint.token}`;
			}
			requestOptions = {
				host: endpoint.host,
				port: endpoint.port,
				path: reqPath,
				method,
				headers: mergedHeaders,
			};
		}

		const req = httpRequest(requestOptions, (res) => {
			const chunks = [];
			let receivedBytes = 0;
			res.on("data", (chunk) => {
				receivedBytes += chunk.length;
				if (receivedBytes > MAX_RESPONSE_BYTES) {
					req.destroy(
						new Error(
							`Response from ${method} ${reqPath} exceeded ${MAX_RESPONSE_BYTES} bytes.`,
						),
					);
					return;
				}
				chunks.push(chunk);
			});
			res.on("end", () => {
				req.setTimeout(0);
				finish(resolvePromise, {
					status: res.statusCode ?? 0,
					body: Buffer.concat(chunks).toString("utf8"),
				});
			});
			res.on("error", (error) => finish(rejectPromise, error));
		});

		if (Number.isFinite(timeoutMs) && timeoutMs > 0) {
			req.setTimeout(timeoutMs, () => {
				const connected =
					req.socket !== undefined &&
					req.socket !== null &&
					!req.socket.connecting;
				req.destroy(
					Object.assign(
						new Error(`No answer to ${method} ${reqPath} in ${timeoutMs} ms.`),
						{ code: connected ? "ETIMEDOUT" : "ECONNREFUSED" },
					),
				);
			});
		}
		req.on("error", (error) => finish(rejectPromise, error));
		req.end();
	});
}

function delay(ms) {
	return new Promise((resolvePromise) => setTimeout(resolvePromise, ms));
}

function displayServiceName(serviceName) {
	return serviceName
		? `Minnex ${serviceName[0].toUpperCase()}${serviceName.slice(1)}`
		: "Minnex service";
}

/**
 * Probes `<appsDir>/<serviceName>.json` and, if a live instance running from inside `targetDir`
 * exists, asks it to drain via `POST /v1/drain` and waits up to `stopTimeoutMs` for PID exit.
 * On POSIX, falls back to `SIGTERM` only if drain fails/is unsupported AND OS process inspection
 * proves exact start-time ownership and a command line matching `record.executable` inside `targetDir`.
 */
export async function drainRunningService({
	serviceName,
	targetDir,
	appsDir = null,
	env = process.env,
	platform = process.platform,
	stopTimeoutMs = DEFAULT_STOP_TIMEOUT_MS,
	pollIntervalMs = DEFAULT_POLL_INTERVAL_MS,
	log = () => {},
	onProgress = null,
	readProcess = readSystemProcess,
	signalProcess = (pid, sig) => process.kill(pid, sig),
	verifyLoopbackPortOwner = pidOwnsLoopbackPort,
} = {}) {
	const effectiveAppsDir = appsDir
		? resolve(appsDir)
		: resolvePhotosAppsDir({ env, platform });
	const loaded = loadServiceAppRecord(effectiveAppsDir, serviceName);
	if (loaded.status === "invalid") {
		log(
			`Refusing to skip drain for ${serviceName}: ${loaded.reason}`,
		);
		return {
			drained: false,
			exited: false,
			reason: "invalid-record",
			error: loaded.reason,
			pid: null,
			version: null,
			drainStatus: null,
			usedSigterm: false,
		};
	}
	const record = loaded.record;
	if (!record?.running) {
		return {
			drained: false,
			exited: true,
			reason: "not-running",
			pid: null,
			version: record?.version ?? null,
			drainStatus: null,
			usedSigterm: false,
		};
	}

	const { pid, startedAt } = record.running;
	if (!isExecutableInsideDirectory(record.executable, targetDir, platform)) {
		log(
			`${serviceName} runs from ${record.executable}, outside ${targetDir}; leaving it untouched.`,
		);
		return {
			drained: false,
			exited: true,
			reason: "outside-target",
			pid,
			version: record.version ?? null,
			drainStatus: null,
			usedSigterm: false,
		};
	}

	const processInfo = await readProcess(pid, { platform });
	if (processInfo === null) {
		return {
			drained: false,
			exited: true,
			reason: "process-gone",
			pid,
			version: record.version ?? null,
			drainStatus: null,
			usedSigterm: false,
		};
	}
	const recordedStartedMs = Date.parse(startedAt ?? "");
	const hasVerifiedStartTime =
		!processInfo.unreadable &&
		processInfo.started !== null &&
		!Number.isNaN(recordedStartedMs);
	if (
		hasVerifiedStartTime &&
		processInfo.started > recordedStartedMs + RECORD_MARGIN_MS
	) {
		return {
			drained: false,
			exited: true,
			reason: "pid-recycled",
			pid,
			version: record.version ?? null,
			drainStatus: null,
			usedSigterm: false,
		};
	}

	const deadline = Date.now() + Math.max(0, stopTimeoutMs);
	const remainingBudget = () => Math.max(100, deadline - Date.now());
	const tokenRoots = allowedServiceTokenRoots({
		appsDir: effectiveAppsDir,
		targetDir,
		env,
		platform,
	});
	const socketRoots = allowedServiceSocketRoots({
		appsDir: effectiveAppsDir,
		targetDir,
		serviceName,
		env,
		platform,
	});

	const hasSocketDecl =
		record.running.socket !== undefined &&
		record.running.socket !== null &&
		record.running.socket !== "";
	const hasPipeDecl =
		record.running.pipe !== undefined &&
		record.running.pipe !== null &&
		record.running.pipe !== "";
	const hasUrlDecl =
		record.running.url !== undefined &&
		record.running.url !== null &&
		record.running.url !== "";
	const hasEndpointDecl = hasSocketDecl || hasPipeDecl || hasUrlDecl;

	// For loopback HTTP endpoints, require strict process executable identity AND OS-verified
	// loopback port ownership BEFORE reading tokenFile or sending any HTTP request.
	if (!hasSocketDecl && !hasPipeDecl && hasUrlDecl) {
		const strictIdentity =
			hasVerifiedStartTime &&
			processMatchesServiceExecutable(
				processInfo,
				record.executable,
				targetDir,
				platform,
			);
		if (!strictIdentity) {
			log(
				`${serviceName} (process ${pid}) could not be verified as ${record.executable}; refusing to read token or drain loopback endpoint.`,
			);
			return {
				drained: false,
				exited: false,
				reason: "unverified-process",
				pid,
				version: record.version ?? null,
				drainStatus: null,
				usedSigterm: false,
			};
		}
		const loopbackPort = parseLoopbackUrlPort(record.running.url);
		if (loopbackPort === null) {
			log(
				`${serviceName} (process ${pid}) recorded invalid loopback URL; refusing to drain or swap.`,
			);
			return {
				drained: false,
				exited: false,
				reason: "invalid-endpoint",
				pid,
				version: record.version ?? null,
				drainStatus: null,
				usedSigterm: false,
			};
		}
		const ownsPort = await verifyLoopbackPortOwner(pid, loopbackPort, {
			platform,
		});
		if (!ownsPort) {
			const stillThere = await readProcess(pid, { platform });
			if (stillThere === null) {
				return {
					drained: false,
					exited: true,
					reason: "process-gone",
					pid,
					version: record.version ?? null,
					drainStatus: null,
					usedSigterm: false,
				};
			}
			log(
				`${serviceName} (process ${pid}) does not own listening port 127.0.0.1:${loopbackPort}; refusing to forward bearer credentials.`,
			);
			return {
				drained: false,
				exited: false,
				reason: "unverified-endpoint",
				pid,
				version: record.version ?? null,
				drainStatus: null,
				usedSigterm: false,
			};
		}
	}

	const endpoint = resolveServiceEndpoint(record.running, {
		allowedTokenRoots: tokenRoots,
		allowedSocketRoots: socketRoots,
		serviceName,
		env,
		platform,
	});
	if (hasEndpointDecl && endpoint === null) {
		log(
			`${serviceName} (process ${pid}) endpoint or tokenFile was rejected as outside allowed Minnex roots; refusing to drain or swap.`,
		);
		return {
			drained: false,
			exited: false,
			reason: "invalid-endpoint",
			pid,
			version: record.version ?? null,
			drainStatus: null,
			usedSigterm: false,
		};
	}

	let healthState = "unknown";
	let drainStatus = null;
	let needsFallback = false;

	if (endpoint) {
		try {
			// GET /health is unauthenticated across Minnex services; never send Bearer credentials here.
			const healthRes = await sendServiceRequest(endpoint, {
				method: "GET",
				path: "/health",
				includeAuth: false,
				timeoutMs: Math.min(HEALTH_TIMEOUT_MS, remainingBudget()),
			});
			let health = null;
			try {
				health = JSON.parse(healthRes.body);
			} catch {
				health = null;
			}
			if (
				health &&
				typeof health.app === "string" &&
				health.app !== serviceName
			) {
				log(
					`${serviceName} endpoint reported mismatched app "${health.app}" while process ${pid} is still alive; refusing to drain or swap.`,
				);
				return {
					drained: false,
					exited: false,
					reason: "app-mismatch",
					pid,
					version: record.version ?? null,
					drainStatus: null,
					usedSigterm: false,
				};
			}
			if (
				healthRes.status === 200 &&
				health?.app === serviceName &&
				health?.status === "draining"
			) {
				healthState = "draining";
			} else if (
				healthRes.status === 200 &&
				health?.app === serviceName &&
				health?.status === "ok"
			) {
				healthState = "running";
			} else {
				needsFallback = true;
			}
		} catch (error) {
			log(
				`${serviceName} (process ${pid}) health check failed before drain: ${error?.message ?? String(error)}`,
			);
			needsFallback = true;
		}
	} else {
		needsFallback = true;
	}

	if (endpoint && healthState === "running") {
		onProgress?.(`Waiting for ${displayServiceName(serviceName)} to finish…`);
		try {
			log(
				`${serviceName} ${record.version} runs (process ${pid}); draining via POST /v1/drain.`,
			);
			const drainRes = await sendServiceRequest(endpoint, {
				method: "POST",
				path: "/v1/drain",
				includeAuth: true,
				timeoutMs: Math.min(DRAIN_TIMEOUT_MS, remainingBudget()),
			});
			drainStatus = drainRes.status;
			log(`POST /v1/drain to ${serviceName} answered ${drainStatus}.`);
			if (drainStatus < 200 || drainStatus >= 300) {
				needsFallback = true;
			}
		} catch (error) {
			log(
				`${serviceName} did not accept POST /v1/drain: ${error?.message ?? String(error)}`,
			);
			needsFallback = true;
		}
	} else if (healthState === "draining") {
		onProgress?.(`Waiting for ${displayServiceName(serviceName)} to finish…`);
	}

	let usedSigterm = false;
	if (needsFallback && platform !== "win32" && pid !== process.pid) {
		const verified = await readProcess(pid, { platform });
		const verifiedStartMs = Date.parse(startedAt ?? "");
		const strictStartMatch =
			verified !== null &&
			!verified.unreadable &&
			verified.started !== null &&
			!Number.isNaN(verifiedStartMs) &&
			verified.started <= verifiedStartMs + RECORD_MARGIN_MS;
		const strictPathMatch = processMatchesServiceExecutable(
			verified,
			record.executable,
			targetDir,
			platform,
		);
		if (strictStartMatch && strictPathMatch) {
			onProgress?.(`Stopping ${displayServiceName(serviceName)} for update…`);
			log(
				`${serviceName} (process ${pid}) did not drain over HTTP; sending graceful SIGTERM to verified service process.`,
			);
			try {
				signalProcess(pid, "SIGTERM");
				usedSigterm = true;
			} catch (error) {
				if (error?.code !== "ESRCH") {
					log(
						`Could not send SIGTERM to ${serviceName} (process ${pid}): ${error?.message ?? String(error)}`,
					);
				}
			}
		} else if (verified !== null) {
			log(
				`Refusing SIGTERM fallback for process ${pid}: strict start-time and path verification failed for ${record.executable}.`,
			);
		}
	}

	const isStillOriginalProcess = async () => {
		if (readProcess === readSystemProcess) {
			if (!isProcessAlive(pid)) {
				return false;
			}
		}
		return processCanHaveWritten(pid, startedAt, { readProcess, platform });
	};

	let stillAlive = await isStillOriginalProcess();
	while (stillAlive && Date.now() < deadline) {
		await delay(Math.min(pollIntervalMs, Math.max(1, deadline - Date.now())));
		stillAlive = await isStillOriginalProcess();
	}

	const drainAccepted =
		healthState === "draining" ||
		(drainStatus !== null && drainStatus >= 200 && drainStatus < 300);
	log(
		stillAlive
			? `${serviceName} (process ${pid}) still runs after ${stopTimeoutMs} ms.`
			: `${serviceName} (process ${pid}) stopped cleanly.`,
	);
	return {
		drained: !stillAlive && drainAccepted,
		exited: !stillAlive,
		reason: stillAlive ? "timeout" : "exited",
		pid,
		version: record.version ?? null,
		drainStatus,
		usedSigterm,
	};
}
