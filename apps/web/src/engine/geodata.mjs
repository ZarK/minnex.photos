// The offline maps and geodata (engine contract: geodata and map archives). Every answer comes from files
// on the engine's host; nothing here uses the network beyond the engine. Only the detailed map of the areas around
// photos is downloaded by the engine, from the map server, and only after the user's yes.
import { appUrl } from "./base-path.mjs";
import { query } from "./client.mjs";

export function createGeodata(client) {
	return Object.freeze({
		/** The offline map archives: [{ name, minZoom, maxZoom, tileType, bounds, attribution }]. */
		archives: async () => (await client.get("/maps/archives")).archives,
		/** The address of a map file or map asset, read by byte range. */
		fileUrl: (name) => `${location.origin}${appUrl(`/api/app/maps/files/${name}`)}`,
		/** The addresses near a position, nearest first: [{ lat, lon, text, postcode, postTown, municipality, metres }]. */
		reverse: (lat, lon, radius = 120) => client.get(`/geodata/reverse${query({ lat, lon, radius })}`),
		/** Addresses and named places matching words: { userPlaces, places, results }. */
		search: (q, limit) => client.get(`/geodata/search${query({ q, limit })}`, { surface: "geodata-search" }),
		/** The house numbers in a view: [[lat, lon, houseNumber, text]]. */
		addresses: ({ s, w, n, e }, surface = "geodata-addresses") => client.get(`/geodata/addresses${query({ s, w, n, e })}`, { surface }),
		/** The name of a position, from the most local name to the country. */
		name: (lat, lon) => client.get(`/geodata/name${query({ lat, lon })}`),
		zone: (lat, lon) => client.get(`/geodata/zone${query({ lat, lon })}`),
		/** The marked routes in a view, as GeoJSON. */
		trails: ({ s, w, n, e }) => client.get(`/geodata/trails${query({ s, w, n, e })}`),
		/** Land and country outlines, as GeoJSON, for maps drawn without tiles. */
		basemap: () => client.get("/geodata/basemap"),
		status: () => client.get("/geodata/status"),
		/**
		 * The detailed map of the areas around photos that no map pack draws at street level, which the engine downloads
		 * from the map server after the user's yes. Each answers { state: "off" | "none" | "checking" | "offer" |
		 * "downloading" | "failed", areas, bytes, done, automatic, problem, version }. version is the version of the
		 * detailed map the maps read, 0 when there is none; it changes once a download is in the map archives.
		 */
		detail: Object.freeze({
			status: () => client.get("/maps/detail", { surface: "maps-detail" }),
			/** Downloads the areas offered; plans their tile ranges on the map server once requested. */
			download: () => client.post("/maps/detail/download"),
			/** Not now: the areas offered are not offered again. */
			decline: () => client.post("/maps/detail/decline"),
			/** Whether new areas are downloaded without asking. */
			setAutomatic: (automatic) => client.post("/maps/detail/automatic", { automatic }),
		}),
	});
}
