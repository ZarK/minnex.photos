import { mkdirSync } from "node:fs";
import { homedir } from "node:os";
import { join } from "node:path";

/**
 * The environment that points an engine at a test library: MINNEX_PHOTOS_HOME names the library folder, and the OS
 * cache, state, log and app record folders and the secrets stay out of the user's own, in a folder beside the library.
 * macOS takes those folders from the home folder only, so there the engine gets a home folder of its own, and still
 * reads the models and maps from the user's. MINNEX_HOME is emptied, which the engine reads as unset.
 */
export function photosLibraryEnvironment(libraryFolder: string): Record<string, string> {
	const system = `${libraryFolder}.os`;
	return {
		MINNEX_PHOTOS_HOME: libraryFolder,
		MINNEX_HOME: "",
		MINNEX_APPS_DIR: join(system, "apps"),
		// The models are read from the user's pack store, which an engine only reads.
		MINNEX_PACKS_DIR: process.env.MINNEX_PACKS_DIR || packStore(),
		MINNEX_ARCHIVE_HOME: join(system, "archive"),
		LOCALAPPDATA: join(system, "local"),
		XDG_CACHE_HOME: join(system, "cache"),
		XDG_STATE_HOME: join(system, "state"),
		XDG_CONFIG_HOME: join(system, "config"),
		MINNEX_TEST_CREDENTIALS: "memory",
		...(process.platform === "darwin" ? macHome(system) : {}),
	};
}

/** The user's pack store, by the storage contract. */
function packStore(): string {
	if (process.platform === "win32") return join(process.env.LOCALAPPDATA ?? join(homedir(), "AppData", "Local"), "Minnex", "Packs");
	if (process.platform === "darwin") return join(homedir(), "Library", "Application Support", "Minnex", "Packs");
	return join(process.env.XDG_DATA_HOME ?? join(homedir(), ".local", "share"), "minnex", "packs");
}

/** A home folder of the test engine's own on macOS, with the user's models and maps (the engine's own folder there). */
function macHome(system: string): Record<string, string> {
	const home = join(system, "home");
	mkdirSync(home, { recursive: true });
	return {
		HOME: home,
	};
}
