// Setup, first-run onboarding, cloud-synced folder warnings, and AI/map pack management.
export function createSetup(client) {
	return Object.freeze({
		/**
		 * { node: { reachable, state, problem }, map: need, places: need, sensitivity: { need, progress }, docs }.
		 */
		status: () => client.get("/setup/status", { surface: "setup-status" }),
		/** Asks Minnex Node again (starting it when it does not run) and loads the packs it has now, without a restart. */
		check: () => client.post("/setup/check"),
		/** Full first-run and Settings -> AI & models state: storage locations, warnings, and five feature rows. */
		onboarding: () => client.get("/setup/onboarding", { surface: "setup-onboarding" }),
		/** Lightweight active AI model & offline map download summary (single IPC call, no disk walk). */
		downloads: (signal) => client.get("/setup/downloads", { surface: "setup-downloads", signal }),
		/** Evaluates a candidate Library location ("data") or Model storage ("packs") folder for sync/network warnings. */
		checkLocation: (key, path) => client.post("/setup/check-location", { key, path }),
		/** Updates or resets (path: null) the Library location ("data") or Model storage ("packs") path. */
		setLocation: (key, path) => client.post("/setup/locations", { key, path }),
		/** Persists first-run completion and starts selected background downloads via Minnex.Node. */
		complete: (payload) => client.post("/setup/complete", payload),
		/** Installs one AI or map feature (and optional regional map or optional pack ids) via Minnex.Node. */
		installFeature: (featureId, regions, optionalPacks) => {
			const body = {};
			if (regions) body.regions = regions;
			if (optionalPacks) body.optionalPacks = optionalPacks;
			return client.post(`/setup/features/${encodeURIComponent(featureId)}/install`, body);
		},
		/** Cancels an active download for one AI or map feature or optional pack via Minnex.Node. */
		cancelFeature: (featureId, regions, optionalPacks) => {
			const body = {};
			if (regions) body.regions = regions;
			if (optionalPacks) body.optionalPacks = optionalPacks;
			return client.post(`/setup/features/${encodeURIComponent(featureId)}/cancel`, body);
		},
		/** Removes installed packs for one feature (or one regional map or optional pack) while keeping catalog readings intact. */
		removeFeature: (featureId, region = null, optionalPack = null) => {
			const params = new URLSearchParams();
			if (region) params.set("region", region);
			if (optionalPack) params.set("optionalPack", optionalPack);
			const qs = params.toString();
			return client.request(
				`/setup/features/${encodeURIComponent(featureId)}${qs ? `?${qs}` : ""}`,
				{ method: "DELETE" },
			);
		},
		/** Lists external OpenAI-compatible inference engines, registered functions, and active routes on Minnex.Node. */
		backends: () => client.get("/setup/backends", { surface: "setup-backends" }),
		/** Scans local ports 11434, 1234, 8080, and 8000 for running OpenAI-compatible inference servers. */
		discoverBackends: () => client.post("/setup/backends/discover", {}),
		/** Registers an external OpenAI-compatible inference server in Minnex.Node (never echoes stored API keys). */
		addBackend: (payload) => client.post("/setup/backends", payload),
		/** Removes a configured external inference server and resets any routes pointing at it to automatic. */
		removeBackend: (backendId) =>
			client.request(`/setup/backends/${encodeURIComponent(backendId)}`, { method: "DELETE" }),
		/** Lists registered Minnex.Node functions and their active routes. */
		functions: () => client.get("/setup/functions", { surface: "setup-functions" }),
		/** Reads the Minnex.Node routing table ({ default, functions }). */
		routes: () => client.get("/setup/routes", { surface: "setup-routes" }),
		/** Updates either one function route ({ functionId, route }) or the full Minnex.Node routing table. */
		setRoutes: (payload) => client.request("/setup/routes", { method: "PUT", body: payload }),
		/** Reads detected hardware facts and active model runtime device status ({ hardware, models }). */
		hardware: () => client.get("/config/hardware", { surface: "config-hardware" }),
	});
}
