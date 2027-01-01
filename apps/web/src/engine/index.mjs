// The engine data adapter (AM20 Part 3): the only module that talks to the engine. Every other module
// imports `engine` from here.
import { createAlbums } from "./albums.mjs";
import { createApps } from "./apps.mjs";
import { appUrl } from "./base-path.mjs";
import { createClient } from "./client.mjs";
import { createDerivatives } from "./derivatives.mjs";
import { createEvents } from "./events.mjs";
import { createExports } from "./exports.mjs";
import { createFolders } from "./folders.mjs";
import { createGeodata } from "./geodata.mjs";
import { createIntent } from "./intent.mjs";
import { createItems } from "./items.mjs";
import { createLibrary } from "./library.mjs";
import { createNetwork } from "./network.mjs";
import { createPets } from "./pets.mjs";
import { createStudio } from "./studio.mjs";
import { createPersonCards } from "./person-cards.mjs";
import { createSetup } from "./setup.mjs";

export { EngineError } from "./client.mjs";
export { TILE, tileStarts } from "./grid-index.mjs";

export function createEngine(options) {
	const client = createClient(options);
	const events = createEvents(client);
	const personCards = createPersonCards(client);
	// Names and portraits change with people's own changes and with the user's writes.
	let listening = false;
	const cards = Object.freeze({
		...personCards,
		get(personId) {
			if (!listening) {
				listening = true;
				for (const name of ["people.changed", "intent.applied"]) events.on(name, () => personCards.forget());
			}
			return personCards.get(personId);
		},
		many(personIds) {
			return Promise.all(personIds.map((personId) => cards.get(personId)));
		},
	});
	return Object.freeze({
		client,
		library: createLibrary(client),
		items: createItems(client),
		/** The edited versions of photos: see derivatives.mjs. */
		derivatives: createDerivatives(client),
		/** The Studio tools of a photo and their jobs: see studio.mjs. */
		studio: createStudio(client),
		intent: createIntent(client),
		events,
		/** Names and portraits of persons, many in one request: see person-cards.mjs. */
		personCards: cards,
		albums: createAlbums(client),
		apps: createApps(client),
		/** Copies of photos written to a folder, and how each export stands: see exports.mjs. */
		exports: createExports(client),
		pets: createPets(client),
		folders: createFolders(client),
		geodata: createGeodata(client),
		network: createNetwork(client),
		setup: createSetup(client),
		ready: () => client.get("/ready"),
		/** Where the library, its cache and its previews are, live sizes, and warnings about folders a sync client copies. */
		libraryFolders: () => client.get("/library-folders"),
		/** Opens the active library or thumbnail cache folder on this computer. */
		openLibraryFolder: (target) => client.post("/library-folders/open", { target }),
		/** Deletes cached thumbnails and display renditions for the active library and schedules regeneration. */
		deleteThumbnails: () => client.post("/library-folders/thumbnails/delete", {}),
		/** Lists committed and active pre-migration library backups in .backups/. */
		migrationBackups: () => client.get("/library-folders/migration-backups"),
		/** Deletes committed pre-migration backups while keeping any active in-flight snapshot protected. */
		deleteMigrationBackups: () => client.post("/library-folders/migration-backups/delete", {}),
		/** Wipes the active library database and thumbnails while keeping original photos, packs, detailed maps, and weather. */
		resetLibrary: () => client.post("/library-folders/reset", {}),
		/** Whether Minnex Contacts is running on this computer. */
		contactsStatus: () => client.get("/people/contacts/status"),
		/** Version summary, evaluation notice, components, licenses, and required attributions. */
		about: () => client.get("/about", { surface: "about" }),
		/** Updates Stage 1 automatic update preferences (enabled and latest/beta channel). */
		setAboutUpdates: (payload) => client.post("/about/updates", payload),
		/** Runs a Stage 1 update check and returns the updated About snapshot and check message. */
		checkAboutUpdates: () => client.post("/about/updates/check", {}),
		/** URL for downloading or viewing THIRD-PARTY-NOTICES.md across local, remote, and /photos/ sessions. */
		aboutNoticesUrl: (download = false) => appUrl(`/api/app/about/notices${download ? "?download=1" : ""}`),
		/** Reads the full THIRD-PARTY-NOTICES.md text from the engine. */
		aboutNoticesText: async () => {
			const response = await globalThis.fetch(appUrl("/api/app/about/notices"), {
				headers: { Accept: "text/markdown, text/plain" },
				credentials: "same-origin",
			});
			if (!response.ok) throw new Error(`Could not load third-party notices (${response.status}).`);
			return response.text();
		},
	});
}

export const engine = createEngine();
