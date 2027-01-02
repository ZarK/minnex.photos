import { dirname, isAbsolute, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { resolvePhotosStateDir } from "./shell-config.mjs";

async function loadRemoteModules() {
	if (process.versions?.electron !== undefined) {
		return import("@tjalve/minnex-desktop");
	}
	const distDir = dirname(
		fileURLToPath(import.meta.resolve("@tjalve/minnex-desktop/build")),
	);
	const parts = await Promise.all(
		["remote.js", "cookie.js", "ready-line.js", "pages.js"].map((file) =>
			import(pathToFileURL(`${distDir}/${file}`).href),
		),
	);
	return Object.assign({}, ...parts);
}

const desktop = await loadRemoteModules();

export const REMOTE_CONNECTION_FORMAT = desktop.REMOTE_CONNECTION_FORMAT;
export const REMOTE_CONNECTION_FORMAT_V1 = desktop.REMOTE_CONNECTION_FORMAT_V1;
export const REMOTE_CREDENTIAL_SCHEME = desktop.REMOTE_CREDENTIAL_SCHEME;
export const REMOTE_CONNECTION_FILENAME = "remote-connection.json";
export const RECONNECT_RETRY_MS = desktop.RECONNECT_RETRY_MS;
export const DEFAULT_REMOTE_TIMEOUT_MS = desktop.DEFAULT_REMOTE_TIMEOUT_MS;
export const GATEWAY_SUITE_COOKIE_NAME = desktop.GATEWAY_SUITE_COOKIE_NAME;

export const InsecureStorageBackendError = desktop.InsecureStorageBackendError;
export const RemoteConnectionController = desktop.RemoteConnectionController;
export const gatewayAppCookieName = desktop.gatewayAppCookieName;
export const inspectSafeStorageBackend = desktop.inspectSafeStorageBackend;
export const parseGatewaySetCookieHeaders = desktop.parseGatewaySetCookieHeaders;
export const emptyRemoteConnection = desktop.emptyRemoteConnection;
export const normalizeCertPin = desktop.normalizeCertPin;
export const certificateFingerprintSha256 = desktop.certificateFingerprintSha256;
export const verifyCertificatePin = desktop.verifyCertificatePin;
export const inspectTlsKeyExchangeGroup = desktop.inspectTlsKeyExchangeGroup;
export const isRetryableRemoteFailure = desktop.isRetryableRemoteFailure;
export const checkHostVersionAlignment = desktop.checkHostVersionAlignment;
export const canPersistRemoteCredentials = desktop.canPersistRemoteCredentials;
export const sealRemoteCredential = desktop.sealRemoteCredential;
export const sealRemoteToken = desktop.sealRemoteToken;
export const unsealRemoteCredential = desktop.unsealRemoteCredential;
export const unsealRemoteToken = desktop.unsealRemoteToken;

/** Resolves the path to remote-connection.json inside the Photos state folder. */
export function remoteConnectionFilePath({
	env = process.env,
	platform = process.platform,
} = {}) {
	if (
		typeof env.MINNEX_REMOTE_CONNECTION_FILE === "string" &&
		env.MINNEX_REMOTE_CONNECTION_FILE.length > 0
	) {
		if (!isAbsolute(env.MINNEX_REMOTE_CONNECTION_FILE)) {
			throw new Error("The remote connection file path must be an absolute path.");
		}
		return resolve(env.MINNEX_REMOTE_CONNECTION_FILE);
	}
	return desktop.remoteConnectionFilePath(
		resolvePhotosStateDir({ env, platform }),
	);
}

/** Validates and normalizes a paired Minnex.Node HTTPS gateway URL for an app (default `"photos"`). */
export function parseRemoteGatewayUrl(rawUrl, expectedApp = "photos") {
	return desktop.parseRemoteGatewayUrl(rawUrl, expectedApp);
}

/** Validates and normalizes a parsed remote-connection.json object (v2 or auto-migrated Core/Photos v1). */
export function parseRemoteConnectionWithMeta(value, expectedApp = "photos") {
	return desktop.parseRemoteConnectionWithMeta(value, expectedApp);
}

/** Validates and normalizes a parsed remote-connection.json object (v2 or auto-migrated Core/Photos v1). */
export function parseRemoteConnection(value, expectedApp = "photos") {
	return desktop.parseRemoteConnection(value, expectedApp);
}

/** Reads remote-connection.json returning `"missing"`, `"ok"` (auto-migrating v1), or `"damaged"` (never overwriting). */
export function readRemoteConnectionState(
	filePath,
	expectedApp = "photos",
	options = {},
) {
	return desktop.readRemoteConnectionState(filePath, expectedApp, options);
}

/** Reads remote-connection.json. Returns local default when missing; throws (never silently falls back) when damaged. */
export function readRemoteConnection(filePath, expectedApp = "photos") {
	return desktop.readRemoteConnection(filePath, expectedApp);
}

/** Atomically writes remote-connection.json as canonical `minnex.remote-connection/2` with strict mode `0600`. */
export function writeRemoteConnection(filePath, record, expectedApp = "photos") {
	return desktop.writeRemoteConnection(filePath, record, expectedApp);
}

/** Archives an untouched damaged remote-connection.json (`remote-connection.json.corrupt-<UTC>`, `0600`) and writes clean local mode. */
export function archiveDamagedRemoteConnectionAndUseLocal(
	filePath,
	expectedApp = "photos",
	now = () => new Date(),
) {
	return desktop.archiveDamagedRemoteConnectionAndUseLocal(
		filePath,
		expectedApp,
		now,
	);
}

/** Switches between `"local"` and `"remote"` mode while preserving the saved remote pairing record. */
export function switchConnectionMode(filePath, expectedAppOrMode, maybeMode) {
	if (
		maybeMode === undefined &&
		(expectedAppOrMode === "local" || expectedAppOrMode === "remote")
	) {
		return desktop.switchConnectionMode(filePath, "photos", expectedAppOrMode);
	}
	return desktop.switchConnectionMode(filePath, expectedAppOrMode, maybeMode);
}

/** Probes GET https://<host>:<port>/<app>/health over pinned TLS 1.2+/1.3 BEFORE sending Bearer bytes. */
export function probeRemoteGateway(config, expectedApp = "photos", options = {}) {
	return desktop.probeRemoteGateway(config, expectedApp, options);
}

/** Exchanges a paired device Bearer token via POST /pair/session for scoped gateway HttpOnly cookie(s). */
export function exchangeRemoteGatewaySession(
	config,
	expectedApp = "photos",
	bearerToken,
	options = {},
) {
	return desktop.exchangeRemoteGatewaySession(
		config,
		expectedApp,
		bearerToken,
		options,
	);
}
