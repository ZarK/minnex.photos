// Settings -> AI & models: External OpenAI-compatible inference engines (Ollama, llama.cpp, LM Studio, vLLM),
// one-click local port discovery (:11434, :1234, :8080, :8000), Add server modal with strict URL validation
// and API key non-echo, and generative VLM task routing (photos.food-reading).
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";

export const DEFAULT_VLM_FUNCTION_ID = "photos.food-reading";

const BACKEND_STATE_LABELS = {
	connected: "Connected",
	ready: "Connected",
	running: "Connected",
	offline: "Offline",
	error: "Unreachable",
	checking: "Checking",
};

export function sanitizeUiCopy(value) {
	if (!value) return "";
	return String(value).replace(/\u2014/g, " · ");
}

export function encodeRouteOptionValue(backendId, modelId) {
	return `url:${encodeURIComponent(backendId)}:${encodeURIComponent(modelId)}`;
}

export function decodeRouteOptionValue(raw) {
	if (!raw || raw === "auto") {
		return { kind: "auto" };
	}
	if (!raw.startsWith("url:")) {
		return { kind: "auto" };
	}
	const rest = raw.slice(4);
	const sep = rest.indexOf(":");
	if (sep <= 0 || sep >= rest.length - 1) {
		return { kind: "auto" };
	}
	return {
		kind: "url",
		backend: decodeURIComponent(rest.slice(0, sep)),
		model: decodeURIComponent(rest.slice(sep + 1)),
	};
}

export function validateBackendUrlInput(rawUrl) {
	const trimmed = String(rawUrl ?? "").trim();
	if (!trimmed) {
		return "Enter a server URL, such as http://127.0.0.1:11434/v1.";
	}
	if (trimmed.length > 512) {
		return "Server URL must be 512 characters or fewer.";
	}
	let parsed;
	try {
		parsed = new URL(trimmed);
	} catch {
		return "Enter a valid http:// or https:// server URL, such as http://127.0.0.1:11434/v1.";
	}
	if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
		return "Enter a valid http:// or https:// server URL, such as http://127.0.0.1:11434/v1.";
	}
	if (!parsed.hostname) {
		return "Enter a valid http:// or https:// server URL, such as http://127.0.0.1:11434/v1.";
	}
	if (parsed.username || parsed.password) {
		return "Do not include credentials in the server URL. Enter the API key in the API key field instead.";
	}
	if (parsed.search || parsed.hash) {
		return "Server URL must not include a query string or fragment.";
	}
	return null;
}

function resolveActiveFunctionRoute(
	backendsData,
	functionId = DEFAULT_VLM_FUNCTION_ID,
) {
	const routesMap = backendsData?.routes?.functions;
	if (routesMap && typeof routesMap === "object" && routesMap[functionId]) {
		return routesMap[functionId];
	}
	const fnEntry = Array.isArray(backendsData?.functions)
		? backendsData.functions.find((fn) => fn?.id === functionId)
		: null;
	if (fnEntry?.route) {
		return fnEntry.route;
	}
	return backendsData?.routes?.default ?? { kind: "auto" };
}

export function renderInferenceEnginesCard(
	backendsData,
	{ busyId = null, discoveredBackends = null, discoveredScanned = false } = {},
) {
	const busy = busyId !== null;
	const reachable = backendsData?.reachable === true;
	const items = Array.isArray(backendsData?.items) ? backendsData.items : [];
	const discovering = busyId === "backends-discover";

	let offlineHtml = "";
	if (backendsData && !reachable) {
		const problem = sanitizeUiCopy(
			backendsData.problem || "Minnex Node is not running right now.",
		);
		offlineHtml = [
			`<div class="st-card-row st-ie-offline" data-testid="settings-backends-node-note">`,
			'<div class="st-card-info">',
			`<p class="st-card-sub"><b>Minnex Node is offline.</b> ${esc(problem)} Start Minnex Node to scan local ports or register an inference server.</p>`,
			"</div></div>",
		].join("");
	}

	let discoveredHtml = "";
	if (reachable && (discoveredScanned || Array.isArray(discoveredBackends))) {
		const list = Array.isArray(discoveredBackends) ? discoveredBackends : [];
		if (list.length === 0) {
			discoveredHtml =
				'<div class="st-ie-discovered" data-testid="settings-backends-discovered">' +
				'<p class="st-card-sub">No running OpenAI-compatible servers were detected on local ports 11434, 1234, 8080, or 8000.</p>' +
				"</div>";
		} else {
			const discRows = list
				.map((entry, idx) => {
					const models = Array.isArray(entry.models) ? entry.models : [];
					const modelSummary =
						models.length > 0
							? `${models.length} ${models.length === 1 ? "model" : "models"}: ${models
									.slice(0, 4)
									.map((m) => m.id)
									.join(", ")}${models.length > 4 ? "…" : ""}`
							: "No models reported yet";
					const addingThis = busyId === `backend-disc-${idx}`;
					const action = entry.alreadyAdded
						? `<span class="st-pill st-pill-ok" data-testid="settings-backend-discovered-added-${idx}">Added</span>`
						: `<button type="button" class="btn primary" data-ai-add-discovered="${idx}" data-testid="settings-backend-add-discovered-${idx}"${busy ? " disabled" : ""}>${addingThis ? "Adding…" : "Add"}</button>`;
					return [
						`<div class="st-ie-disc-row" data-testid="settings-backend-discovered-${idx}">`,
						'<div class="st-card-info">',
						`<div class="st-card-title"><b>${esc(entry.suggestedLabel || "Local server")}</b><span class="st-size">${esc(modelSummary)}</span></div>`,
						`<div class="st-path">${esc(entry.url)}</div>`,
						"</div>",
						`<div class="st-card-actions">${action}</div>`,
						"</div>",
					].join("");
				})
				.join("");
			discoveredHtml = [
				`<div class="st-ie-discovered" data-testid="settings-backends-discovered">`,
				'<div class="st-ie-disc-head">Detected on this computer</div>',
				discRows,
				"</div>",
			].join("");
		}
	}

	let configuredRowsHtml = "";
	if (items.length > 0) {
		configuredRowsHtml = items
			.map((backend) => {
				const rawState = String(backend.state ?? "connected").toLowerCase();
				const stateLabel =
					BACKEND_STATE_LABELS[rawState] ?? backend.state ?? "Configured";
				const stateClass =
					rawState === "connected" ||
					rawState === "ready" ||
					rawState === "running"
						? "net-pill-ok"
						: rawState === "checking"
							? "net-pill-warn"
							: "net-pill-muted";
				const models = Array.isArray(backend.models) ? backend.models : [];
				const modelsText =
					models.length > 0
						? `Models: ${models.map((m) => m.id).join(", ")}`
						: "No models reported yet";
				const concurrency =
					Number(backend.concurrency) > 0
						? `Up to ${backend.concurrency} concurrent`
						: "";
				const keyBadge =
					backend.hasKey === true
						? `<span class="st-pill" data-testid="settings-backend-key-badge-${esc(backend.id)}">API key saved</span>`
						: "";
				const removingThis = busyId === `backend-rm-${backend.id}`;
				return [
					`<div class="st-card-row st-ie-row" data-testid="settings-backend-row-${esc(backend.id)}">`,
					'<div class="st-card-info">',
					'<div class="st-card-title">',
					`<b>${esc(backend.label || backend.id)}</b>`,
					`<span class="st-pill ${stateClass}" data-testid="settings-backend-state-${esc(backend.id)}">${esc(stateLabel)}</span>`,
					keyBadge,
					concurrency ? `<span class="st-size">${esc(concurrency)}</span>` : "",
					"</div>",
					`<div class="st-path">${esc(backend.url)}</div>`,
					`<p class="st-card-sub" data-testid="settings-backend-models-${esc(backend.id)}">${esc(modelsText)}</p>`,
					"</div>",
					'<div class="st-card-actions">',
					`<button type="button" class="btn st-danger" data-ai-remove-backend="${esc(backend.id)}" data-testid="settings-backend-remove-${esc(backend.id)}" aria-label="Remove inference server ${esc(backend.label || backend.id)}"${busy || !reachable ? " disabled" : ""}>${removingThis ? "Removing…" : "Remove"}</button>`,
					"</div></div>",
				].join("");
			})
			.join("");
	} else if (reachable) {
		configuredRowsHtml =
			'<div class="st-card-row" data-testid="settings-backends-empty">' +
			'<div class="st-card-info">' +
			'<p class="st-card-sub">No external inference servers configured yet. Built-in local packs handle visual search, faces, pets, and text in photos automatically.</p>' +
			"</div></div>";
	}

	const activeRoute = resolveActiveFunctionRoute(
		backendsData,
		DEFAULT_VLM_FUNCTION_ID,
	);
	const currentVal =
		activeRoute?.kind === "url" && activeRoute.backend && activeRoute.model
			? encodeRouteOptionValue(activeRoute.backend, activeRoute.model)
			: "auto";
	const optionEntries = [
		{
			value: "auto",
			label: "Automatic (Minnex Node chooses an available model)",
		},
	];
	const seenValues = new Set(["auto"]);
	for (const backend of items) {
		const models = Array.isArray(backend.models) ? backend.models : [];
		for (const model of models) {
			if (!model?.id) continue;
			const val = encodeRouteOptionValue(backend.id, model.id);
			if (seenValues.has(val)) continue;
			seenValues.add(val);
			optionEntries.push({
				value: val,
				label: `${backend.label || backend.id} · ${model.id}`,
			});
		}
	}
	if (currentVal !== "auto" && !seenValues.has(currentVal)) {
		const matchedBackend = items.find((b) => b.id === activeRoute.backend);
		const labelPrefix = matchedBackend?.label || activeRoute.backend;
		optionEntries.push({
			value: currentVal,
			label: `${labelPrefix} · ${activeRoute.model}`,
		});
	}

	const optionsHtml = optionEntries
		.map(
			(opt) =>
				`<option value="${esc(opt.value)}"${opt.value === currentVal ? " selected" : ""}>${esc(opt.label)}</option>`,
		)
		.join("");

	const routingRowHtml = [
		'<div class="st-card-row st-ie-route-row" data-testid="settings-vlm-routing-row">',
		'<div class="st-card-info">',
		'<label class="st-card-title" for="st-vlm-route"><b>Generative vision model routing</b></label>',
		'<p class="st-card-sub">Chooses which vision-language model reads meals and food photos when Analyse food is on.</p>',
		"</div>",
		'<div class="st-card-actions st-ie-route-control">',
		`<select id="st-vlm-route" class="st-ie-select" data-ai-vlm-route data-testid="settings-vlm-route-select"${busy || !reachable ? " disabled" : ""}>${optionsHtml}</select>`,
		"</div></div>",
	].join("");

	return [
		"<h3>External inference engines</h3>",
		'<div class="st-card" data-testid="settings-inference-engines-card">',
		'<div class="st-card-row">',
		'<div class="st-card-info">',
		'<div class="st-card-title"><b>Inference engines (Ollama, llama.cpp, LM Studio, vLLM)</b></div>',
		'<p class="st-card-sub">Connect local or LAN OpenAI-compatible servers for generative vision tasks. Stored API keys stay in Minnex Node and are never shown again.</p>',
		"</div>",
		'<div class="st-card-actions">',
		`<button type="button" class="btn" data-ai-discover-backends data-testid="settings-backends-discover"${busy || !reachable ? " disabled" : ""}>${discovering ? "Scanning…" : "Find local servers"}</button>`,
		`<button type="button" class="btn primary" data-ai-add-backend data-testid="settings-backends-add"${busy || !reachable ? " disabled" : ""}>Add server…</button>`,
		"</div></div>",
		offlineHtml,
		discoveredHtml,
		configuredRowsHtml,
		routingRowHtml,
		"</div>",
	].join("");
}

export function openAddBackendModal({ onSave }) {
	let saving = false;
	const modal = openModal({
		title: "Add inference server",
		size: "narrow",
		className: "st-confirm",
		mayClose: () => !saving,
	});
	modal.body.innerHTML = [
		'<form class="net-modal-form" data-add-backend-form novalidate>',
		'<label class="net-field"><span>Server URL (OpenAI-compatible)</span>',
		'<input type="url" placeholder="http://127.0.0.1:11434/v1" maxlength="512" required data-ab-url data-testid="add-backend-url-input"></label>',
		'<label class="net-field"><span>Display name (optional)</span>',
		'<input type="text" placeholder="Ollama" maxlength="80" data-ab-label data-testid="add-backend-label-input"></label>',
		'<label class="net-field"><span>API key (optional)</span>',
		'<input type="password" autocomplete="off" placeholder="Stored in Minnex Node, never shown again" maxlength="4096" data-ab-key data-testid="add-backend-key-input"></label>',
		'<label class="net-field"><span>Concurrency limit (optional)</span>',
		'<input type="number" min="1" max="256" placeholder="Automatic" data-ab-concurrency data-testid="add-backend-concurrency-input"></label>',
		'<p class="st-modal-err" role="alert" data-modal-err data-testid="add-backend-error" hidden></p>',
		'<button type="submit" hidden tabindex="-1" aria-hidden="true"></button>',
		"</form>",
	].join("");
	modal.foot.innerHTML = [
		'<button type="button" class="btn" data-modal-close>Cancel</button>',
		'<button type="button" class="btn primary" data-ab-submit data-testid="add-backend-submit">Add server</button>',
	].join("");

	const urlInput = modal.body.querySelector("[data-ab-url]");
	const labelInput = modal.body.querySelector("[data-ab-label]");
	const keyInput = modal.body.querySelector("[data-ab-key]");
	const concInput = modal.body.querySelector("[data-ab-concurrency]");
	const errEl = modal.body.querySelector("[data-modal-err]");
	const submitBtn = modal.foot.querySelector("[data-ab-submit]");
	const cancelBtn = modal.foot.querySelector("[data-modal-close]");
	urlInput?.focus();

	function showError(msg) {
		errEl.textContent = sanitizeUiCopy(msg);
		errEl.hidden = false;
	}

	async function submit() {
		if (saving) return;
		const rawUrl = urlInput.value.trim();
		const urlErr = validateBackendUrlInput(rawUrl);
		if (urlErr) {
			showError(urlErr);
			urlInput?.focus();
			return;
		}
		const rawConc = concInput.value.trim();
		let concurrency = null;
		if (rawConc.length > 0) {
			const parsed = Number(rawConc);
			if (!Number.isInteger(parsed) || parsed < 1 || parsed > 256) {
				showError(
					"Concurrency limit must be a whole number between 1 and 256.",
				);
				concInput?.focus();
				return;
			}
			concurrency = parsed;
		}

		const payload = {
			url: rawUrl,
			type: "openai",
		};
		const cleanLabel = labelInput.value.trim();
		if (cleanLabel) payload.label = cleanLabel;
		const cleanKey = keyInput.value.trim();
		if (cleanKey) payload.apiKey = cleanKey;
		if (concurrency !== null) payload.concurrency = concurrency;

		saving = true;
		submitBtn.disabled = true;
		cancelBtn.disabled = true;
		submitBtn.textContent = "Adding…";
		errEl.hidden = true;
		try {
			await onSave(payload);
			keyInput.value = "";
			saving = false;
			modal.close();
		} catch (error) {
			saving = false;
			submitBtn.disabled = false;
			cancelBtn.disabled = false;
			submitBtn.textContent = "Add server";
			const detail = [error?.message, error?.hint].filter(Boolean).join(" ");
			showError(detail || "Inference server could not be added.");
		}
	}

	modal.body
		.querySelector("[data-add-backend-form]")
		?.addEventListener("submit", (e) => {
			e.preventDefault();
			void submit();
		});
	submitBtn?.addEventListener("click", () => {
		void submit();
	});
}
