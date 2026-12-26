// Installed Minnex user apps discovery and local one-time handoff.
export function createApps(client) {
	return Object.freeze({
		list: () => client.get("/apps", { surface: "installed-apps" }),
		open: (id) => client.post(`/apps/${encodeURIComponent(id)}/open`, {}),
	});
}
