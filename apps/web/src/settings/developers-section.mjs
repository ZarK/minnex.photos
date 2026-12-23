// Settings -> Developers & assistants: per-computer MCP assistant and local HTTP API permission group controls,
// plus one-click stdio MCP configuration snippet copy.
import { esc } from "../ui/format.mjs";

export const MCP_PERMISSIONS_SETTING = "surfaces.mcpPermissions";
export const API_PERMISSIONS_SETTING = "surfaces.apiPermissions";

export const PERMISSION_GROUPS = Object.freeze([
	Object.freeze({
		id: "read",
		label: "Read library",
		description: "Search photos, places, trips, routes, days, meals, albums, people counts, previews, settings, and job status.",
	}),
	Object.freeze({
		id: "import",
		label: "Import & jobs",
		description: "Add folders, inspect candidate folders, manage watched folders, import tracks, undo imports, and control jobs.",
	}),
	Object.freeze({
		id: "organize",
		label: "Organize & edit",
		description: "Create or edit albums, dates, places, titles, captions, keywords, rotation, copies, stacks, clutter, and sensitivity.",
	}),
	Object.freeze({
		id: "people",
		label: "People & pets",
		description: "Create, rename, merge, hide, or remove people and pets, review face batches, and link contacts.",
	}),
	Object.freeze({
		id: "export",
		label: "Export files",
		description: "Preview and start folder and sidecar exports.",
	}),
	Object.freeze({
		id: "admin",
		label: "Settings & maintenance",
		description: "Change settings, manage AI and map packs, configure network and compute nodes, delete thumbnails, or reset the library.",
	}),
]);

export const DEFAULT_MCP_PERMISSIONS = Object.freeze(["read"]);
export const DEFAULT_API_PERMISSIONS = Object.freeze(PERMISSION_GROUPS.map((group) => group.id));

const VALID_IDS = new Set(DEFAULT_API_PERMISSIONS);

export function normalizePermissionGroups(groups, fallback = DEFAULT_MCP_PERMISSIONS) {
	if (!Array.isArray(groups)) return [...fallback];
	const chosen = new Set(groups.filter((id) => typeof id === "string" && VALID_IDS.has(id)));
	return DEFAULT_API_PERMISSIONS.filter((id) => chosen.has(id));
}

export function togglePermissionGroup(currentGroups, groupId, enabled) {
	if (!VALID_IDS.has(groupId)) return normalizePermissionGroups(currentGroups, []);
	const chosen = new Set(normalizePermissionGroups(currentGroups, []));
	if (enabled) chosen.add(groupId);
	else chosen.delete(groupId);
	return DEFAULT_API_PERMISSIONS.filter((id) => chosen.has(id));
}

export function buildMcpSetupSnippet(mcpCommand = null) {
	const command = typeof mcpCommand?.command === "string" && mcpCommand.command.trim().length > 0
		? mcpCommand.command.trim()
		: "minnex-photos";
	const args = Array.isArray(mcpCommand?.args) && mcpCommand.args.length > 0
		? mcpCommand.args.filter((item) => typeof item === "string")
		: ["mcp"];
	return JSON.stringify(
		{
			mcpServers: {
				"minnex-photos": {
					command,
					args,
				},
			},
		},
		null,
		2,
	);
}

function renderPermissionCheckboxes(surface, activeGroups) {
	const active = new Set(activeGroups);
	const rows = PERMISSION_GROUPS.map((group) => {
		const checked = active.has(group.id) ? " checked" : "";
		return [
			'<label class="dev-perm-row">',
			`<input type="checkbox" data-surface-perm="${esc(surface)}" data-perm-group="${esc(group.id)}" data-testid="settings-${esc(surface)}-perm-${esc(group.id)}"${checked}>`,
			'<span class="dev-perm-copy">',
			`<span class="dev-perm-title"><b>${esc(group.label)}</b><code class="dev-perm-tag">${esc(group.id)}</code></span>`,
			`<small>${esc(group.description)}</small>`,
			"</span>",
			"</label>",
		].join("");
	}).join("");
	const label = surface === "mcp" ? "MCP assistant permission groups" : "Local HTTP API permission groups";
	return `<div class="dev-perm-list" role="group" aria-label="${label}">${rows}</div>`;
}

export function renderDevelopersSection({ mcpPermissions, apiPermissions, mcpCommand = null, snippetOpen = false, desktopApiDocs = false } = {}) {
	const mcp = normalizePermissionGroups(mcpPermissions, DEFAULT_MCP_PERMISSIONS);
	const api = normalizePermissionGroups(apiPermissions, DEFAULT_API_PERMISSIONS);
	const snippetHtml = snippetOpen
		? `<div class="dev-snippet-wrap"><pre class="dev-snippet" data-testid="settings-mcp-snippet">${esc(buildMcpSetupSnippet(mcpCommand))}</pre></div>`
		: "";

	return [
		'<div class="st-card" data-testid="settings-mcp-permissions-card">',
		'<div class="st-card-row">',
		'<div class="st-card-info">',
		'<div class="st-card-title"><b>AI assistants (MCP)</b></div>',
		'<p class="st-card-sub">Choose which capability groups local MCP assistants can list and call through <code>minnex-photos mcp</code> on this computer. Read library is on by default.</p>',
		"</div>",
		'<div class="st-card-actions">',
		'<button type="button" class="btn" data-copy-mcp-setup data-testid="settings-copy-mcp-setup">Copy MCP setup</button>',
		"</div>",
		"</div>",
		snippetHtml,
		renderPermissionCheckboxes("mcp", mcp),
		"</div>",
		'<div class="st-card" data-testid="settings-api-permissions-card">',
		'<div class="st-card-row">',
		'<div class="st-card-info">',
		'<div class="st-card-title"><b>Local HTTP API</b></div>',
		'<p class="st-card-sub">Choose which capability groups local scripts and tools can call through <code>/api/v1</code> on this computer. All six groups are on by default.</p>',
		"</div>",
		'<div class="st-card-actions">',
		'<button type="button" class="btn" data-open-api-docs data-testid="settings-open-api-docs">Open Local API Reference</button>',
		desktopApiDocs
			? '<button type="button" class="btn" data-open-api-docs-browser data-testid="settings-open-api-docs-browser">Open in browser</button>'
			: "",
		"</div>",
		"</div>",
		renderPermissionCheckboxes("api", api),
		"</div>",
	].join("");
}
