// Network access, editable computer name, QR pairing, paired device revocation, on-demand discovery,
// and embedded multi-Node compute pool controls.
export function createNetwork(client) {
	return Object.freeze({
		status: () => client.get("/network/status", { surface: "network-status" }),
		renameComputer: (name) => client.post("/network/computer-name", { name }),
		setAccess: (payload) => client.post("/network/access", payload),
		startPairing: () => client.post("/network/pair", {}),
		redeemPairing: (payload) => client.post("/network/pair/redeem", payload),
		removeDevice: (deviceId) =>
			client.request(`/network/devices/${encodeURIComponent(deviceId)}`, { method: "DELETE" }),
		renameDevice: (deviceId, name) =>
			client.request(`/network/devices/${encodeURIComponent(deviceId)}`, { method: "PATCH", body: { name } }),
		discover: () => client.get("/network/discover", { surface: "network-discover" }),
		toggleNode: (nodeId, enabled) =>
			client.post(`/network/nodes/${encodeURIComponent(nodeId)}/toggle`, { enabled }),
		openNodePairing: () => client.post("/network/nodes/pair-code", {}),
		pairNode: (payload) => client.post("/network/nodes/pair", payload),
		removeNode: (nodeId) =>
			client.request(`/network/nodes/${encodeURIComponent(nodeId)}`, { method: "DELETE" }),
		pauseCompute: (mode) => client.post("/network/compute/pause", { mode }),
		setAllowRemoteCompute: (enabled) => client.post("/network/compute/remote-jobs", { enabled }),
		setStartNodeOnSignIn: (enabled) => client.post("/network/compute/autostart", { enabled }),
		syncNodePacks: (nodeId) =>
			client.post(`/network/nodes/${encodeURIComponent(nodeId)}/sync-packs`, {}),
		setNodeTray: (enabled) => client.post("/network/compute/tray", { enabled }),
		openNodeDashboard: () => client.post("/network/compute/dashboard", {}),
	});
}
