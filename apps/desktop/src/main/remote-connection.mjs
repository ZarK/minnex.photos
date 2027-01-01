import { createHash, timingSafeEqual } from "node:crypto";
import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import https from "node:https";
import { dirname, isAbsolute, join, resolve } from "node:path";
import { resolvePhotosStateDir } from "./shell-config.mjs";

export const REMOTE_CONNECTION_FORMAT = "minnex.remote-connection/1";
export const REMOTE_CONNECTION_FILENAME = "remote-connection.json";
export const RECONNECT_RETRY_MS = 10_000;
export const DEFAULT_REMOTE_TIMEOUT_MS = 8_000;

const SHA256_HEX = /^[0-9a-f]{64}$/;

/** Resolves the path to remote-connection.json inside the Photos state folder. */
export function remoteConnectionFilePath({ env = process.env, platform = process.platform } = {}) {
	if (typeof env.MINNEX_REMOTE_CONNECTION_FILE === "string" && env.MINNEX_REMOTE_CONNECTION_FILE.length > 0) {
		if (!isAbsolute(env.MINNEX_REMOTE_CONNECTION_FILE)) {
			throw new Error("The remote connection file path must be an absolute path.");
		}
		return resolve(env.MINNEX_REMOTE_CONNECTION_FILE);
	}
	return join(resolvePhotosStateDir({ env, platform }), REMOTE_CONNECTION_FILENAME);
}

/** Empty local-mode remote-connection record. */
export function emptyRemoteConnection() {
	return {
		format: REMOTE_CONNECTION_FORMAT,
		mode: "local",
		remote: null,
	};
}

/** Normalizes a SHA-256 certificate pin (accepts hex with optional colons or sha256: prefix). */
export function normalizeCertPin(rawPin) {
	if (typeof rawPin !== "string") {
		throw new Error("Certificate pin must be a string.");
	}
	const stripped = rawPin
		.trim()
		.replace(/^sha256:/i, "")
		.replaceAll(":", "")
		.toLowerCase();
	if (!SHA256_HEX.test(stripped)) {
		throw new Error("Certificate pin must be 64 hexadecimal SHA-256 characters.");
	}
	return stripped;
}

/** Computes the lowercase hex SHA-256 fingerprint of a DER-encoded X.509 certificate. */
export function certificateFingerprintSha256(derCertificate) {
	if (!Buffer.isBuffer(derCertificate) || derCertificate.length === 0) {
		throw new Error("DER certificate buffer is required.");
	}
	return createHash("sha256").update(derCertificate).digest("hex");
}

/** Constant-time SHA-256 comparison of a peer DER certificate against an expected pin. */
export function verifyCertificatePin(derCertificate, expectedPin) {
	const normalizedExpected = normalizeCertPin(expectedPin);
	const actual = certificateFingerprintSha256(derCertificate);
	return timingSafeEqual(Buffer.from(actual, "hex"), Buffer.from(normalizedExpected, "hex"));
}

/**
 * Validates and normalizes a paired Minnex.Node HTTPS gateway URL for an app (e.g. https://host:port/photos/).
 * Rejects non-HTTPS schemes, embedded credentials, and mismatched app prefixes.
 */
export function parseRemoteGatewayUrl(rawUrl, expectedApp = "photos") {
	if (typeof rawUrl !== "string" || rawUrl.trim().length === 0) {
		return null;
	}
	try {
		const parsed = new URL(rawUrl.trim());
		if (parsed.protocol !== "https:") {
			return null;
		}
		if (parsed.username || parsed.password) {
			return null;
		}
		if (!parsed.hostname) {
			return null;
		}
		const expectedPrefix = `/${expectedApp}/`;
		let pathname = parsed.pathname || "/";
		if (pathname === "/" || pathname === "") {
			pathname = expectedPrefix;
		} else if (pathname === `/${expectedApp}`) {
			pathname = expectedPrefix;
		} else if (!pathname.startsWith(expectedPrefix)) {
			return null;
		} else {
			pathname = expectedPrefix;
		}
		const port = parsed.port ? Number(parsed.port) : 443;
		if (!Number.isInteger(port) || port < 1 || port > 65535) {
			return null;
		}
		const normalizedUrl = `${parsed.origin}${pathname}`;
		return {
			url: normalizedUrl,
			origin: parsed.origin,
			hostname: parsed.hostname,
			port,
			pathPrefix: pathname,
		};
	} catch {
		return null;
	}
}

/** Seals a paired per-device credential via Electron safeStorage. Never stores plaintext tokens. */
export function sealRemoteToken(plaintextToken, safeStorage) {
	if (typeof plaintextToken !== "string" || plaintextToken.trim().length === 0) {
		throw new Error("Remote device token must be a non-empty string.");
	}
	if (!safeStorage || typeof safeStorage.isEncryptionAvailable !== "function" || !safeStorage.isEncryptionAvailable()) {
		throw new Error("OS credential encryption (safeStorage) is unavailable; refusing to store an unencrypted remote token.");
	}
	const encrypted = safeStorage.encryptString(plaintextToken);
	return {
		scheme: "safeStorage",
		ciphertextBase64: Buffer.from(encrypted).toString("base64"),
	};
}

/** Unseals a paired per-device credential via Electron safeStorage. Rejects plaintext or unknown schemes. */
export function unsealRemoteToken(encryptedToken, safeStorage) {
	if (!encryptedToken || typeof encryptedToken !== "object" || encryptedToken.scheme !== "safeStorage") {
		throw new Error("Remote device token must use safeStorage encryption.");
	}
	if (typeof encryptedToken.ciphertextBase64 !== "string" || encryptedToken.ciphertextBase64.length === 0) {
		throw new Error("Encrypted remote device token is missing ciphertext.");
	}
	if (!safeStorage || typeof safeStorage.isEncryptionAvailable !== "function" || !safeStorage.isEncryptionAvailable()) {
		throw new Error("OS credential encryption (safeStorage) is unavailable.");
	}
	const buffer = Buffer.from(encryptedToken.ciphertextBase64, "base64");
	return safeStorage.decryptString(buffer);
}

function normalizeStringArray(values) {
	if (!Array.isArray(values)) {
		return [];
	}
	return values.filter((item) => typeof item === "string" && item.trim().length > 0).map((item) => item.trim());
}

function validateRemoteConfig(remote, expectedApp) {
	if (remote === null || remote === undefined) {
		return null;
	}
	if (typeof remote !== "object" || Array.isArray(remote)) {
		throw new Error("Remote connection entry must be an object.");
	}
	const parsedUrl = parseRemoteGatewayUrl(remote.url, expectedApp);
	if (parsedUrl === null) {
		throw new Error(`Invalid remote gateway URL for ${expectedApp}: ${String(remote.url)}`);
	}
	let certPinSha256 = null;
	if (typeof remote.certPinSha256 === "string" && remote.certPinSha256.trim().length > 0) {
		certPinSha256 = normalizeCertPin(remote.certPinSha256);
	}
	let encryptedToken = null;
	if (remote.encryptedToken !== null && remote.encryptedToken !== undefined) {
		if (
			typeof remote.encryptedToken !== "object" ||
			remote.encryptedToken.scheme !== "safeStorage" ||
			typeof remote.encryptedToken.ciphertextBase64 !== "string" ||
			remote.encryptedToken.ciphertextBase64.length === 0
		) {
			throw new Error("Remote token must be sealed with safeStorage.");
		}
		encryptedToken = {
			scheme: "safeStorage",
			ciphertextBase64: remote.encryptedToken.ciphertextBase64,
		};
	}
	const friendlyName =
		typeof remote.friendlyName === "string" && remote.friendlyName.trim().length > 0
			? remote.friendlyName.trim()
			: parsedUrl.hostname;
	const itemCount =
		typeof remote.itemCount === "number" && Number.isFinite(remote.itemCount) && remote.itemCount >= 0
			? Math.floor(remote.itemCount)
			: null;
	return {
		url: parsedUrl.url,
		certPinSha256,
		encryptedToken,
		friendlyName,
		lanIps: normalizeStringArray(remote.lanIps),
		vpnIps: normalizeStringArray(remote.vpnIps),
		hardwareSummary: typeof remote.hardwareSummary === "string" ? remote.hardwareSummary.trim() : "",
		appVersion: typeof remote.appVersion === "string" ? remote.appVersion.trim() : "",
		itemCount,
		lastConnectedAt: typeof remote.lastConnectedAt === "string" && remote.lastConnectedAt.trim().length > 0 ? remote.lastConnectedAt.trim() : null,
	};
}

/** Reads remote-connection.json, returning local mode when absent. */
export function readRemoteConnection(filePath, expectedApp = "photos") {
	if (!existsSync(filePath)) {
		return emptyRemoteConnection();
	}
	const parsed = JSON.parse(readFileSync(filePath, "utf8"));
	if (!parsed || typeof parsed !== "object" || parsed.format !== REMOTE_CONNECTION_FORMAT) {
		throw new Error(`${filePath}: format must be ${REMOTE_CONNECTION_FORMAT}.`);
	}
	const mode = parsed.mode === "remote" ? "remote" : parsed.mode === "local" ? "local" : null;
	if (mode === null) {
		throw new Error(`${filePath}: mode must be "local" or "remote".`);
	}
	const remote = validateRemoteConfig(parsed.remote ?? null, expectedApp);
	if (mode === "remote" && remote === null) {
		throw new Error(`${filePath}: remote mode requires a paired remote gateway entry.`);
	}
	return {
		format: REMOTE_CONNECTION_FORMAT,
		mode,
		remote,
	};
}

/** Atomically writes remote-connection.json. */
export function writeRemoteConnection(filePath, record, expectedApp = "photos") {
	const mode = record?.mode === "remote" ? "remote" : record?.mode === "local" ? "local" : null;
	if (mode === null) {
		throw new Error('Remote connection mode must be "local" or "remote".');
	}
	const remote = validateRemoteConfig(record?.remote ?? null, expectedApp);
	if (mode === "remote" && remote === null) {
		throw new Error("Remote mode requires a paired remote gateway entry.");
	}
	const normalized = {
		format: REMOTE_CONNECTION_FORMAT,
		mode,
		remote,
	};
	mkdirSync(dirname(filePath), { recursive: true });
	const tempPath = `${filePath}.tmp-${process.pid}-${Date.now()}`;
	writeFileSync(tempPath, `${JSON.stringify(normalized, null, 2)}\n`, "utf8");
	renameSync(tempPath, filePath);
	return normalized;
}

/** Switches between "local" and "remote" mode while preserving the saved remote pairing record. */
export function switchConnectionMode(filePath, mode, expectedApp = "photos") {
	const current = readRemoteConnection(filePath, expectedApp);
	return writeRemoteConnection(
		filePath,
		{
			format: REMOTE_CONNECTION_FORMAT,
			mode,
			remote: current.remote,
		},
		expectedApp,
	);
}

function classifyTlsError(error) {
	const code = error?.code ?? "";
	if (
		code === "DEPTH_ZERO_SELF_SIGNED_CERT" ||
		code === "SELF_SIGNED_CERT_IN_CHAIN" ||
		code === "UNABLE_TO_VERIFY_LEAF_SIGNATURE" ||
		code === "ERR_TLS_CERT_ALTNAME_INVALID" ||
		code === "CERT_HAS_EXPIRED" ||
		code === "CERT_NOT_YET_VALID" ||
		code === "UNABLE_TO_GET_ISSUER_CERT_LOCALLY"
	) {
		return { reasonCode: "cert_untrusted", reason: `Certificate verification failed (${code}): ${error.message}` };
	}
	if (code === "ETIMEDOUT") {
		return { reasonCode: "timeout", reason: `Connection timed out: ${error.message}` };
	}
	return { reasonCode: "unreachable", reason: error?.message || "Unable to reach the remote computer." };
}

/** Extracts the negotiated TLS 1.3 key-exchange group (e.g. X25519MLKEM768 or X25519) from a TLSSocket. */
export function inspectTlsKeyExchangeGroup(tlsSocket) {
	try {
		const info = tlsSocket?.getEphemeralKeyInfo?.();
		const name =
			typeof info?.name === "string" && info.name.trim().length > 0
				? info.name.trim()
				: typeof info?.type === "string" && info.type.trim().length > 0
					? info.type.trim()
					: "unknown";
		const postQuantumTlsActive = /mlkem|kyber/i.test(name);
		return { tlsKeyExchangeGroup: name, postQuantumTlsActive };
	} catch {
		return { tlsKeyExchangeGroup: "unknown", postQuantumTlsActive: false };
	}
}

/**
 * Probes GET https://<host>:<port>/<app>/health over TLS 1.3.
 * Enforces constant-time SHA-256 certificate pinning when certPinSha256 is set, or strict CA trust when unset.
 */
export async function probeRemoteGateway(config, expectedApp = "photos", options = {}) {
	const parsed = parseRemoteGatewayUrl(config?.url, expectedApp);
	if (parsed === null) {
		return {
			ok: false,
			reasonCode: "invalid_config",
			reason: `Invalid remote gateway URL for ${expectedApp}: ${String(config?.url)}`,
		};
	}
	let expectedPin = null;
	if (config.certPinSha256) {
		try {
			expectedPin = normalizeCertPin(config.certPinSha256);
		} catch (error) {
			return {
				ok: false,
				reasonCode: "invalid_config",
				reason: error instanceof Error ? error.message : String(error),
			};
		}
	}

	const timeoutMs = options.timeoutMs ?? DEFAULT_REMOTE_TIMEOUT_MS;
	const healthPath = `${parsed.pathPrefix}health`;

	return new Promise((resolveProbe) => {
		let settled = false;
		const finish = (result) => {
			if (settled) return;
			settled = true;
			clearTimeout(timer);
			resolveProbe(result);
		};

		const headers = { accept: "application/json" };
		if (options.bearerToken) {
			headers.authorization = `Bearer ${options.bearerToken}`;
		}

		const req = https.request(
			{
				hostname: parsed.hostname,
				port: parsed.port,
				path: healthPath,
				method: "GET",
				headers,
				minVersion: "TLSv1.3",
				rejectUnauthorized: expectedPin === null,
				agent: false,
			},
			(res) => {
				const tlsSocket = res.socket;
				const negotiatedProtocol = tlsSocket?.getProtocol?.() ?? "";
				const tlsGroupInfo = inspectTlsKeyExchangeGroup(tlsSocket);
				const peer = tlsSocket?.getPeerCertificate?.(false);
				const raw = peer && Buffer.isBuffer(peer.raw) ? peer.raw : null;

				if (negotiatedProtocol !== "TLSv1.3") {
					res.destroy();
					finish({
						ok: false,
						reasonCode: "cert_untrusted",
						reason: `Expected TLSv1.3 but negotiated ${negotiatedProtocol || "unknown"}.`,
					});
					return;
				}
				if (!raw) {
					res.destroy();
					finish({
						ok: false,
						reasonCode: "cert_untrusted",
						reason: "Remote gateway presented no TLS certificate.",
					});
					return;
				}
				const certFingerprintSha256 = certificateFingerprintSha256(raw);
				if (expectedPin !== null && !verifyCertificatePin(raw, expectedPin)) {
					res.destroy();
					finish({
						ok: false,
						reasonCode: "cert_mismatch",
						reason: `Certificate fingerprint mismatch: expected ${expectedPin.slice(0, 16)}…, received ${certFingerprintSha256.slice(0, 16)}….`,
					});
					return;
				}

				const chunks = [];
				let bytes = 0;
				res.on("data", (chunk) => {
					bytes += chunk.length;
					if (bytes <= 64 * 1024) {
						chunks.push(chunk);
					}
				});
				res.on("end", () => {
					if (res.statusCode !== 200) {
						finish({
							ok: false,
							reasonCode: "http_error",
							reason: `Remote gateway health check returned HTTP ${res.statusCode ?? "unknown"}.`,
						});
						return;
					}
					let body;
					try {
						body = JSON.parse(Buffer.concat(chunks).toString("utf8"));
					} catch {
						finish({
							ok: false,
							reasonCode: "http_error",
							reason: "Remote gateway /health did not return valid JSON.",
						});
						return;
					}
					if (body?.status !== "ok" || body?.app !== expectedApp || typeof body?.version !== "string") {
						finish({
							ok: false,
							reasonCode: "incompatible_app",
							reason: `Remote gateway /health reported app=${String(body?.app)} status=${String(body?.status)}, expected app=${expectedApp} status=ok.`,
						});
						return;
					}
					finish({
						ok: true,
						app: body.app,
						version: body.version,
						wireProtocolVersion:
							typeof body.wireProtocolVersion === "number" &&
							Number.isInteger(body.wireProtocolVersion)
								? body.wireProtocolVersion
								: undefined,
						minClientVersion:
							typeof body.minClientVersion === "string"
								? body.minClientVersion
								: null,
						maxClientVersion:
							typeof body.maxClientVersion === "string"
								? body.maxClientVersion
								: null,
						itemCount:
							typeof body.itemCount === "number" &&
							Number.isFinite(body.itemCount)
								? body.itemCount
								: undefined,
						negotiatedProtocol,
						tlsKeyExchangeGroup: tlsGroupInfo.tlsKeyExchangeGroup,
						postQuantumTlsActive: tlsGroupInfo.postQuantumTlsActive,
						certFingerprintSha256,
					});
				});
			},
		);

		req.on("socket", (socket) => {
			socket.once("secureConnect", () => {
				if (expectedPin === null) return;
				const peer = socket.getPeerCertificate?.(false);
				const raw = peer && Buffer.isBuffer(peer.raw) ? peer.raw : null;
				if (!raw || !verifyCertificatePin(raw, expectedPin)) {
					const observed = raw ? `${certificateFingerprintSha256(raw).slice(0, 16)}…` : "none";
					req.destroy();
					finish({
						ok: false,
						reasonCode: "cert_mismatch",
						reason: `Certificate fingerprint mismatch: expected ${expectedPin.slice(0, 16)}…, received ${observed}.`,
					});
				}
			});
		});

		const timer = setTimeout(() => {
			req.destroy();
			finish({
				ok: false,
				reasonCode: "timeout",
				reason: `Connection timed out after ${Math.max(1, Math.round(timeoutMs / 1000))} seconds.`,
			});
		}, timeoutMs);

		req.on("error", (error) => {
			finish({ ok: false, ...classifyTlsError(error) });
		});

		req.end();
	});
}

/**
 * Coordinates connecting to a paired remote computer, rendering reconnect diagnostics when offline,
 * running automatic 10-second background retries until recovery (paused on certificate errors),
 * and switching back to local mode without discarding the saved remote pairing record.
 */
export class RemoteConnectionController {
	constructor({
		file,
		app = "photos",
		productName = "Minnex Photos",
		probe = null,
		onConnected,
		onUnreachable,
		onUseLocal,
		now = () => new Date().toISOString(),
		retryIntervalMs = RECONNECT_RETRY_MS,
		timeoutMs = DEFAULT_REMOTE_TIMEOUT_MS,
	}) {
		this.file = file;
		this.app = app;
		this.productName = productName;
		this.probe = probe;
		this.onConnected = onConnected;
		this.onUnreachable = onUnreachable;
		this.onUseLocal = onUseLocal;
		this.now = now;
		this.retryIntervalMs = retryIntervalMs;
		this.timeoutMs = timeoutMs;
		this.retryTimer = null;
		this.disposed = false;
		this.activeConfig = null;
	}

	get config() {
		return this.activeConfig;
	}

	cancelRetry() {
		if (this.retryTimer !== null) {
			clearTimeout(this.retryTimer);
			this.retryTimer = null;
		}
	}

	dispose() {
		this.disposed = true;
		this.cancelRetry();
	}

	async connect(config) {
		this.cancelRetry();
		this.activeConfig = config;
		const probeFn = this.probe ?? ((cfg) => probeRemoteGateway(cfg, this.app, { timeoutMs: this.timeoutMs }));
		const result = await probeFn(config);
		if (this.disposed) {
			return result;
		}
		if (result.ok) {
			const updated = {
				...config,
				appVersion: result.version || config.appVersion,
				itemCount: typeof result.itemCount === "number" ? result.itemCount : (config.itemCount ?? null),
				lastConnectedAt: this.now(),
			};
			this.activeConfig = updated;
			try {
				const current = readRemoteConnection(this.file, this.app);
				if (current.mode === "remote") {
					writeRemoteConnection(
						this.file,
						{ format: REMOTE_CONNECTION_FORMAT, mode: "remote", remote: updated },
						this.app,
					);
				}
			} catch {
				// Persistence errors do not block opening the reachable remote library.
			}
			await this.onConnected({
				config: updated,
				version: result.version,
				certFingerprintSha256: result.certFingerprintSha256,
			});
			return result;
		}

		const reconnect = {
			productName: this.productName,
			app: this.app,
			friendlyName: config.friendlyName,
			gatewayUrl: config.url,
			gatewayPath: `/${this.app}/`,
			lanIps: config.lanIps ?? [],
			vpnIps: config.vpnIps ?? [],
			hardwareSummary: config.hardwareSummary ?? "",
			appVersion: config.appVersion ?? "",
			itemCount: config.itemCount ?? null,
			lastConnectedAt: config.lastConnectedAt ?? null,
			reason: result.reason,
			reasonCode: result.reasonCode,
			retryIntervalSeconds: Math.max(1, Math.round(this.retryIntervalMs / 1000)),
		};
		await this.onUnreachable(reconnect);

		// Pause automatic retries when the TLS certificate does not match or is untrusted.
		if (!this.disposed && result.reasonCode !== "cert_mismatch" && result.reasonCode !== "cert_untrusted") {
			this.scheduleRetry(config);
		}
		return result;
	}

	scheduleRetry(config) {
		this.cancelRetry();
		this.retryTimer = setTimeout(() => {
			this.retryTimer = null;
			if (this.disposed || this.activeConfig?.url !== config.url) {
				return;
			}
			void this.connect(config);
		}, this.retryIntervalMs);
	}

	async retryNow() {
		if (!this.activeConfig) {
			return null;
		}
		return this.connect(this.activeConfig);
	}

	async useLocalLibrary() {
		this.cancelRetry();
		this.activeConfig = null;
		const record = switchConnectionMode(this.file, "local", this.app);
		await this.onUseLocal(record);
		return record;
	}
}
