import { existsSync, readFileSync } from "node:fs";
import { homedir } from "node:os";
import { isAbsolute, join, resolve } from "node:path";

/** All six supported desktop package targets. */
export const DESKTOP_TARGETS = Object.freeze([
	"win-x64",
	"win-arm64",
	"osx-arm64",
	"osx-x64",
	"linux-x64",
	"linux-arm64",
]);

/** All four supported Linux package formats. */
export const LINUX_FORMATS = Object.freeze(["AppImage", "deb", "rpm", "pacman"]);

/** Linux launcher flag enabling native Wayland with automatic X11 fallback. */
export const WAYLAND_OZONE_FLAG = "--ozone-platform-hint=auto";

/** Required icon sizes for desktop packaging and Linux hicolor themes. */
export const ICON_SIZES = Object.freeze([16, 24, 32, 48, 64, 128, 256, 512]);

/** Production Electron fuses and renderer isolation settings enforced on packaged builds. */
export const PRODUCTION_ELECTRON_FUSES = Object.freeze({
	contextIsolation: true,
	sandbox: true,
	nodeIntegration: false,
	enableCookieEncryption: true,
	enableEmbeddedAsarIntegrityValidation: true,
	onlyLoadAppFromAsar: true,
	runAsNode: false,
	enableNodeOptionsEnvironmentVariable: false,
	enableNodeCliInspectArguments: false,
});

/** Installation paths and launcher identifiers for Minnex Photos. */
export function photosInstallPaths() {
	return Object.freeze({
		appId: "app.minnex.photos",
		app: "photos",
		productName: "Minnex Photos",
		folder: "Photos",
		windowsInstallDir: "%LOCALAPPDATA%\\Minnex\\Programs\\Photos",
		windowsNsisInstallDir: "$LOCALAPPDATA\\Minnex\\Programs\\Photos",
		windowsExecutableStem: "MinnexPhotos",
		windowsExecutable: "MinnexPhotos.exe",
		macAppName: "Minnex Photos.app",
		macInstallPath: "/Applications/Minnex Photos.app",
		macDisplayName: "Minnex Photos",
		macExecutable: "MinnexPhotos",
		linuxInstallDir: "/opt/minnex/photos",
		linuxExecutable: "minnex-photos",
		linuxSymlink: "/usr/bin/minnex-photos",
		linuxWmClass: "minnex-photos",
	});
}

/** CLI shim descriptor installed beside packaged Minnex Photos binaries. */
export function createCliShimConfig() {
	const paths = photosInstallPaths();
	return Object.freeze({
		command: "minnex-photos",
		win32: {
			shim: "minnex-photos.cmd",
			target: `${paths.windowsInstallDir}\\${paths.windowsExecutable}`,
		},
		darwin: {
			shim: "minnex-photos",
			target: `${paths.macInstallPath}/Contents/MacOS/${paths.macExecutable}`,
		},
		linux: {
			shim: paths.linuxSymlink,
			target: `${paths.linuxInstallDir}/${paths.linuxExecutable}`,
			flags: [WAYLAND_OZONE_FLAG],
		},
	});
}

/**
 * Shared desktop packaging configuration for Minnex Photos across Windows, macOS, and Linux.
 * Uses per-user non-elevated Windows NSIS, Wayland defaults, and production fuses.
 */
export function createPhotosBuilderConfig({ iconsDir = "icons" } = {}) {
	const paths = photosInstallPaths();
	return {
		appId: paths.appId,
		productName: paths.productName,
		executableName: paths.linuxExecutable,
		asar: true,
		fuses: { ...PRODUCTION_ELECTRON_FUSES },
		installPaths: paths,
		cliShim: createCliShimConfig(),
		icons: {
			directory: iconsDir,
			svg: `${iconsDir}/icon.svg`,
			sizes: [...ICON_SIZES],
		},
		win: {
			target: [{ target: "nsis", arch: ["x64", "arm64"] }],
			executableName: paths.windowsExecutableStem,
			artifactName: "Minnex.Photos-${version}-windows-${arch}.${ext}",
		},
		nsis: {
			oneClick: true,
			perMachine: false,
			allowElevation: false,
			allowToChangeInstallationDirectory: false,
			runAfterFinish: true,
			defaultInstallDir: paths.windowsNsisInstallDir,
		},
		mac: {
			target: [{ target: "dmg", arch: ["arm64", "x64"] }],
			bundleName: paths.macAppName,
			displayName: paths.macDisplayName,
			executableName: paths.macExecutable,
			installPath: paths.macInstallPath,
			hardenedRuntime: true,
			artifactName: "Minnex.Photos-${version}-macos-${arch}.${ext}",
		},
		linux: {
			target: LINUX_FORMATS.map((target) => ({ target, arch: ["x64", "arm64"] })),
			installDir: paths.linuxInstallDir,
			executableName: paths.linuxExecutable,
			symlink: paths.linuxSymlink,
			category: "Graphics",
			desktop: {
				Name: paths.productName,
				Exec: `${paths.linuxInstallDir}/${paths.linuxExecutable} ${WAYLAND_OZONE_FLAG} %U`,
				StartupWMClass: paths.linuxWmClass,
				Icon: paths.linuxExecutable,
			},
			artifactName: "Minnex.Photos-${version}-linux-${arch}.${ext}",
		},
	};
}

/** Resolves the shared Services folder (Minnex.Node, Minnex.User). */
export function resolveServicesDir({ env = process.env, platform = process.platform } = {}) {
	if (typeof env.MINNEX_SERVICES_DIR === "string" && isAbsolute(env.MINNEX_SERVICES_DIR)) {
		return resolve(env.MINNEX_SERVICES_DIR);
	}
	if (typeof env.MINNEX_LOCAL_ROOT === "string" && isAbsolute(env.MINNEX_LOCAL_ROOT)) {
		return join(resolve(env.MINNEX_LOCAL_ROOT), "Services");
	}
	const home = env.HOME || env.USERPROFILE || homedir();
	if (platform === "win32") {
		const local = env.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA) ? env.LOCALAPPDATA : join(home, "AppData", "Local");
		return join(local, "Minnex", "Services");
	}
	if (platform === "darwin") {
		return join(home, "Library", "Application Support", "Minnex", "Services");
	}
	const dataHome = env.XDG_DATA_HOME && isAbsolute(env.XDG_DATA_HOME) ? env.XDG_DATA_HOME : join(home, ".local", "share");
	return join(dataHome, "minnex", "services");
}

/**
 * Resolves the Electron `userData` folder inside the Minnex local folder, so Electron never creates a separate
 * profile folder outside `Minnex/` (no top-level `Minnex Photos` or `@minnex-photos/desktop` folder).
 */
export function resolvePhotosDesktopUserDataDir({ env = process.env, platform = process.platform } = {}) {
	if (typeof env.MINNEX_LOCAL_ROOT === "string" && isAbsolute(env.MINNEX_LOCAL_ROOT)) {
		return join(resolve(env.MINNEX_LOCAL_ROOT), "Photos", "Desktop");
	}
	const home = env.HOME || env.USERPROFILE || homedir();
	if (platform === "win32") {
		const local = env.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA) ? env.LOCALAPPDATA : join(home, "AppData", "Local");
		return join(local, "Minnex", "Photos", "Desktop");
	}
	if (platform === "darwin") {
		return join(home, "Library", "Application Support", "Minnex", "Photos", "Desktop");
	}
	const dataHome = env.XDG_DATA_HOME && isAbsolute(env.XDG_DATA_HOME) ? env.XDG_DATA_HOME : join(home, ".local", "share");
	return join(dataHome, "minnex", "photos", "desktop");
}

/** Resolves the Photos machine-local State folder used for remote-connection.json and runtime state. */
export function resolvePhotosStateDir({ env = process.env, platform = process.platform } = {}) {
	if (typeof env.MINNEX_LOCAL_ROOT === "string" && isAbsolute(env.MINNEX_LOCAL_ROOT)) {
		return join(resolve(env.MINNEX_LOCAL_ROOT), "Photos", "State");
	}
	const home = env.HOME || env.USERPROFILE || homedir();
	if (platform === "win32") {
		const local = env.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA) ? env.LOCALAPPDATA : join(home, "AppData", "Local");
		return join(local, "Minnex", "Photos", "State");
	}
	if (platform === "darwin") {
		return join(home, "Library", "Application Support", "Minnex", "Photos");
	}
	const stateHome = env.XDG_STATE_HOME && isAbsolute(env.XDG_STATE_HOME) ? env.XDG_STATE_HOME : join(home, ".local", "state");
	return join(stateHome, "minnex", "photos", "state");
}

/** Resolves the Photos OS log folder according to the Minnex storage contract. */
export function resolvePhotosLogsDir({ env = process.env, platform = process.platform } = {}) {
	if (typeof env.MINNEX_LOCAL_ROOT === "string" && isAbsolute(env.MINNEX_LOCAL_ROOT)) {
		return join(resolve(env.MINNEX_LOCAL_ROOT), "Photos", "Logs");
	}
	const home = env.HOME || env.USERPROFILE || homedir();
	if (platform === "win32") {
		const local = env.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA) ? env.LOCALAPPDATA : join(home, "AppData", "Local");
		return join(local, "Minnex", "Photos", "Logs");
	}
	if (platform === "darwin") {
		return join(home, "Library", "Logs", "Minnex", "Photos");
	}
	const stateHome = env.XDG_STATE_HOME && isAbsolute(env.XDG_STATE_HOME) ? env.XDG_STATE_HOME : join(home, ".local", "state");
	return join(stateHome, "minnex", "photos", "logs");
}

/** Resolves the shared Minnex Apps registration folder according to the Minnex storage contract. */
export function resolvePhotosAppsDir({ env = process.env, platform = process.platform } = {}) {
	if (typeof env.MINNEX_APPS_DIR === "string" && isAbsolute(env.MINNEX_APPS_DIR)) {
		return resolve(env.MINNEX_APPS_DIR);
	}
	const home = env.HOME || env.USERPROFILE || homedir();
	if (platform === "win32") {
		const local = env.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA) ? env.LOCALAPPDATA : join(home, "AppData", "Local");
		return join(local, "Minnex", "Apps");
	}
	if (platform === "darwin") {
		return join(home, "Library", "Application Support", "Minnex", "Apps");
	}
	const dataHome = env.XDG_DATA_HOME && isAbsolute(env.XDG_DATA_HOME) ? env.XDG_DATA_HOME : join(home, ".local", "share");
	return join(dataHome, "minnex", "apps");
}

/** Resolves the Photos library data folder according to the Minnex storage contract precedence. */
export function resolvePhotosDataDir({
	env = process.env,
	platform = process.platform,
	existsSyncImpl = existsSync,
	readFileSyncImpl = readFileSync,
} = {}) {
	if (typeof env.MINNEX_PHOTOS_HOME === "string" && isAbsolute(env.MINNEX_PHOTOS_HOME)) {
		return resolve(env.MINNEX_PHOTOS_HOME);
	}
	if (typeof env.MINNEX_HOME === "string" && isAbsolute(env.MINNEX_HOME)) {
		return join(resolve(env.MINNEX_HOME), "Photos");
	}
	const home = env.HOME || env.USERPROFILE || homedir();
	const locationsPath =
		platform === "win32"
			? join(env.LOCALAPPDATA && isAbsolute(env.LOCALAPPDATA) ? env.LOCALAPPDATA : join(home, "AppData", "Local"), "Minnex", "locations.json")
			: platform === "darwin"
				? join(home, "Library", "Application Support", "Minnex", "locations.json")
				: join(env.XDG_CONFIG_HOME && isAbsolute(env.XDG_CONFIG_HOME) ? env.XDG_CONFIG_HOME : join(home, ".config"), "minnex", "locations.json");
	if ((!env.MINNEX_HOME || env.MINNEX_HOME.length === 0) && existsSyncImpl(locationsPath)) {
		try {
			const parsed = JSON.parse(readFileSyncImpl(locationsPath, "utf8"));
			const chosen = parsed?.format === "minnex.locations/1" ? parsed?.apps?.photos?.data : null;
			if (typeof chosen === "string" && isAbsolute(chosen)) {
				return resolve(chosen);
			}
		} catch {
			// Fall back to default ~/Minnex/Photos when locations.json cannot be parsed.
		}
	}
	return join(home, "Minnex", "Photos");
}

/** Returns Linux Wayland launch flags when running on Linux. */
export function linuxWaylandArgs(platform = process.platform) {
	return platform === "linux" ? [WAYLAND_OZONE_FLAG] : [];
}
