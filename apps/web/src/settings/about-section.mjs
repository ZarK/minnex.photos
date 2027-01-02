// Settings -> About: version summary, Stage 0 evaluation terms, component/purpose/license/source table,
// formatted HTML Third-party notices viewer and Markdown download, and conditional Check for updates.
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";

const CATEGORIES = [
	["all", "All"],
	["tool", "Media tools"],
	["library", "Libraries"],
	["model", "AI models"],
	["font", "Fonts"],
	["data", "Datasets"],
];

const CATEGORY_LABELS = {
	app: "Application",
	tool: "Media tool",
	library: "Library",
	model: "AI model",
	font: "Font",
	data: "Dataset",
};

const STATUS_LABELS = {
	installed: "Installed",
	bundled: "Bundled",
	available: "Available",
	optional: "Optional",
};

function hasUnsafeUrlCharacters(value) {
	for (let i = 0; i < value.length; i++) {
		const code = value.charCodeAt(i);
		if (code <= 0x20 || code === 0x7f) return true;
		const ch = value[i];
		if (ch === "<" || ch === ">" || ch === '"' || ch === "'" || ch === "`") {
			return true;
		}
	}
	return false;
}

export function safeHref(url) {
	if (typeof url !== "string") return null;
	const trimmed = url.trim();
	if (!/^https?:\/\//i.test(trimmed)) return null;
	if (hasUnsafeUrlCharacters(trimmed)) return null;
	try {
		const parsed = new URL(trimmed);
		if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
			return null;
		}
		return trimmed;
	} catch {
		return null;
	}
}

function safeDownloadHref(url) {
	if (typeof url !== "string") return "";
	const trimmed = url.trim();
	if (trimmed === "") return "";
	if (hasUnsafeUrlCharacters(trimmed)) return "";
	if (
		(trimmed.startsWith("/") && !trimmed.startsWith("//")) ||
		trimmed.startsWith("./")
	) {
		return trimmed;
	}
	return safeHref(trimmed) ?? "";
}

function unescapeMarkdownText(text) {
	return String(text ?? "").replace(/\\([|\\*[\]`_])/g, "$1");
}

function renderExternalLink(href, labelText) {
	return `<a class="ab-link" href="${esc(href)}" target="_blank" rel="noopener noreferrer">${esc(labelText)}</a>`;
}

function shortUrlLabel(href) {
	return href.replace(/^https?:\/\//i, "").replace(/\/$/, "");
}

function sourceCellHtml(source) {
	const href = safeHref(source);
	if (!href) return esc(source ?? "");
	return renderExternalLink(href, shortUrlLabel(href));
}

function splitBareUrlTrailing(rawUrl) {
	let urlPart = rawUrl;
	while (urlPart.length > 0) {
		const last = urlPart[urlPart.length - 1];
		if (/[.,;:!?]/.test(last)) {
			urlPart = urlPart.slice(0, -1);
			continue;
		}
		if (last === ")") {
			let opens = 0;
			let closes = 0;
			for (let i = 0; i < urlPart.length; i++) {
				if (urlPart[i] === "(") opens++;
				else if (urlPart[i] === ")") closes++;
			}
			if (closes > opens) {
				urlPart = urlPart.slice(0, -1);
				continue;
			}
		}
		break;
	}
	return { urlPart, trailing: rawUrl.slice(urlPart.length) };
}

const INLINE_TOKEN_SOURCE =
	/`([^`]+)`|\[([^\]]+)\]\(([^)\s]+)\)|<([a-zA-Z][a-zA-Z0-9+.-]*:[^\s<>"]*)>|\*\*([^*]+)\*\*|(https?:\/\/[^\s<>[\]"]+)/
		.source;

export function formatNoticesInline(raw) {
	const input = String(raw ?? "");
	const tokenRe = new RegExp(INLINE_TOKEN_SOURCE, "g");
	let out = "";
	let lastIndex = 0;
	for (const match of input.matchAll(tokenRe)) {
		const matchIndex = match.index ?? 0;
		if (matchIndex > lastIndex) {
			out += esc(unescapeMarkdownText(input.slice(lastIndex, matchIndex)));
		}
		if (match[1] !== undefined) {
			out += `<code class="ab-notices-code">${esc(match[1])}</code>`;
		} else if (match[2] !== undefined && match[3] !== undefined) {
			const label = unescapeMarkdownText(match[2]);
			const href = safeHref(match[3]);
			if (href) {
				out += renderExternalLink(href, label);
			} else {
				out += `${esc(label)} (${esc(unescapeMarkdownText(match[3]))})`;
			}
		} else if (match[4] !== undefined) {
			const href = safeHref(match[4]);
			if (href) {
				out += renderExternalLink(href, shortUrlLabel(href));
			} else {
				out += esc(match[0]);
			}
		} else if (match[5] !== undefined) {
			out += `<strong>${formatNoticesInline(match[5])}</strong>`;
		} else if (match[6] !== undefined) {
			const { urlPart, trailing } = splitBareUrlTrailing(match[6]);
			const href = safeHref(urlPart);
			if (href) {
				out += renderExternalLink(href, shortUrlLabel(href)) + esc(trailing);
			} else {
				out += esc(match[6]);
			}
		}
		lastIndex = matchIndex + match[0].length;
	}
	if (lastIndex < input.length) {
		out += esc(unescapeMarkdownText(input.slice(lastIndex)));
	}
	return out;
}

function splitTableCells(line) {
	let body = line.trim();
	if (body.startsWith("|")) body = body.slice(1);
	if (/(?<!\\)\|$/.test(body)) body = body.slice(0, -1);
	return body.split(/(?<!\\)\|/).map((cell) => cell.trim());
}

function isTableCandidateRow(line) {
	const trimmed = line.trim();
	return (
		trimmed.startsWith("|") &&
		trimmed.length > 1 &&
		/(?<!\\)\|/.test(trimmed.slice(1))
	);
}

function parseTableAlignments(line, expectedColumns) {
	if (!isTableCandidateRow(line)) return null;
	const cells = splitTableCells(line);
	if (cells.length === 0 || cells.length !== expectedColumns) return null;
	const alignments = [];
	for (const cell of cells) {
		if (!/^:?-{3,}:?$/.test(cell)) return null;
		if (cell.startsWith(":") && cell.endsWith(":")) alignments.push("center");
		else if (cell.endsWith(":")) alignments.push("right");
		else alignments.push("left");
	}
	return alignments;
}

function alignClass(alignment) {
	if (alignment === "right") return ' class="ab-col-num"';
	if (alignment === "center") return ' class="ab-col-center"';
	return "";
}

const FENCE_OPEN_RE = /^(`{3,}|~{3,})([^`~]*)$/;
const HEADING_RE = /^(#{1,6})\s+(.+?)(?:\s+#+)?$/;
const HR_RE = /^(?:-{3,}|\*{3,}|_{3,})$/;
const UNORDERED_ITEM_RE = /^\s*[-*]\s+(.+)$/;
const ORDERED_ITEM_RE = /^\s*\d+\.\s+(.+)$/;
const BLOCKQUOTE_RE = /^\s*>\s?(.*)$/;

function isNonParagraphBlockStart(lines, index) {
	const line = lines[index];
	const trimmed = line.trim();
	if (trimmed === "") return true;
	if (FENCE_OPEN_RE.test(trimmed)) return true;
	if (HEADING_RE.test(trimmed)) return true;
	if (HR_RE.test(trimmed)) return true;
	if (UNORDERED_ITEM_RE.test(line)) return true;
	if (ORDERED_ITEM_RE.test(line)) return true;
	if (BLOCKQUOTE_RE.test(line)) return true;
	if (
		isTableCandidateRow(line) &&
		index + 1 < lines.length &&
		parseTableAlignments(lines[index + 1], splitTableCells(line).length) !==
			null
	) {
		return true;
	}
	return false;
}

/**
 * Converts notices Markdown (headings, pipe tables, unordered/ordered lists, blockquotes,
 * inline code/bold, safe http(s) links, and fenced license blocks) into escaped HTML.
 */
export function renderNoticesMarkdownHtml(
	markdown,
	{ omitDuplicateTitle = "" } = {},
) {
	const normalized = String(markdown ?? "").replace(
		/\r\n?|[\u2028\u2029]/g,
		"\n",
	);
	if (normalized.trim() === "") {
		return '<p class="st-card-sub">No third-party notices are available.</p>';
	}
	const lines = normalized.split("\n");
	const blocks = [];
	const normalizedDupTitle = String(omitDuplicateTitle ?? "")
		.trim()
		.toLowerCase();
	let sawContentBlock = false;
	let lastHeadingLabel = "License text";
	let i = 0;

	while (i < lines.length) {
		const line = lines[i];
		const trimmed = line.trim();

		if (trimmed === "") {
			i++;
			continue;
		}

		const fenceMatch = FENCE_OPEN_RE.exec(trimmed);
		if (fenceMatch) {
			const fenceChar = fenceMatch[1][0];
			const fenceLen = fenceMatch[1].length;
			const closeRe = new RegExp(`^\\${fenceChar}{${fenceLen},}\\s*$`);
			i++;
			const codeLines = [];
			while (i < lines.length && !closeRe.test(lines[i].trim())) {
				codeLines.push(lines[i]);
				i++;
			}
			if (i < lines.length) i++;
			sawContentBlock = true;
			blocks.push(
				`<div class="ab-notices-license-wrap" tabindex="0" role="region" aria-label="${esc(lastHeadingLabel)}"><pre class="ab-notices-license"><code>${esc(codeLines.join("\n"))}</code></pre></div>`,
			);
			continue;
		}

		const headingMatch = HEADING_RE.exec(trimmed);
		if (headingMatch) {
			const level = headingMatch[1].length;
			const plainHeading = unescapeMarkdownText(headingMatch[2]).trim();
			lastHeadingLabel = plainHeading || "Notice section";
			i++;
			if (
				!sawContentBlock &&
				level === 1 &&
				normalizedDupTitle !== "" &&
				plainHeading.toLowerCase() === normalizedDupTitle
			) {
				sawContentBlock = true;
				continue;
			}
			sawContentBlock = true;
			blocks.push(
				`<h${level} class="ab-notices-h${level}">${formatNoticesInline(headingMatch[2])}</h${level}>`,
			);
			continue;
		}

		if (HR_RE.test(trimmed)) {
			sawContentBlock = true;
			blocks.push('<hr class="ab-notices-hr">');
			i++;
			continue;
		}

		if (isTableCandidateRow(line) && i + 1 < lines.length) {
			const headers = splitTableCells(line);
			const alignments = parseTableAlignments(lines[i + 1], headers.length);
			if (alignments) {
				const licenseColIndex = headers.findIndex(
					(h) => unescapeMarkdownText(h).trim().toLowerCase() === "license",
				);
				i += 2;
				const bodyRows = [];
				while (i < lines.length && isTableCandidateRow(lines[i])) {
					const rawCells = splitTableCells(lines[i]);
					const rowCells = headers.map((_, colIdx) => {
						const cellText = rawCells[colIdx] ?? "";
						const cls = alignClass(alignments[colIdx]);
						if (
							colIdx === licenseColIndex &&
							cellText !== "" &&
							!/[`[\]<>]|https?:\/\//i.test(cellText)
						) {
							return `<td${cls}><span class="ab-spdx">${esc(unescapeMarkdownText(cellText))}</span></td>`;
						}
						return `<td${cls}>${formatNoticesInline(cellText)}</td>`;
					});
					bodyRows.push(`<tr>${rowCells.join("")}</tr>`);
					i++;
				}
				const headHtml = headers
					.map(
						(h, colIdx) =>
							`<th scope="col"${alignClass(alignments[colIdx])}>${formatNoticesInline(h)}</th>`,
					)
					.join("");
				const tableLabel =
					lastHeadingLabel !== "License text"
						? lastHeadingLabel
						: "Third-party components";
				sawContentBlock = true;
				blocks.push(
					`<div class="st-card ab-table-wrap ab-notices-table-wrap" tabindex="0" role="region" aria-label="${esc(tableLabel)}"><table class="ab-table ab-notices-table"><thead><tr>${headHtml}</tr></thead><tbody>${bodyRows.join("")}</tbody></table></div>`,
				);
				continue;
			}
		}

		const unorderedMatch = UNORDERED_ITEM_RE.exec(line);
		if (unorderedMatch) {
			const items = [];
			while (i < lines.length) {
				const m = UNORDERED_ITEM_RE.exec(lines[i]);
				if (!m) break;
				items.push(`<li>${formatNoticesInline(m[1])}</li>`);
				i++;
			}
			sawContentBlock = true;
			blocks.push(`<ul class="ab-notices-list">${items.join("")}</ul>`);
			continue;
		}

		const orderedMatch = ORDERED_ITEM_RE.exec(line);
		if (orderedMatch) {
			const items = [];
			while (i < lines.length) {
				const m = ORDERED_ITEM_RE.exec(lines[i]);
				if (!m) break;
				items.push(`<li>${formatNoticesInline(m[1])}</li>`);
				i++;
			}
			sawContentBlock = true;
			blocks.push(`<ol class="ab-notices-list">${items.join("")}</ol>`);
			continue;
		}

		const quoteMatch = BLOCKQUOTE_RE.exec(line);
		if (quoteMatch) {
			const quoteLines = [];
			while (i < lines.length) {
				const m = BLOCKQUOTE_RE.exec(lines[i]);
				if (!m) break;
				if (m[1].trim() !== "") quoteLines.push(m[1].trim());
				i++;
			}
			sawContentBlock = true;
			blocks.push(
				`<blockquote class="ab-notices-quote">${formatNoticesInline(quoteLines.join(" "))}</blockquote>`,
			);
			continue;
		}

		// Always consume at least the current line so unmatched markers (such as "- " or "*\t") never stall.
		const paraLines = [trimmed];
		i++;
		while (i < lines.length && !isNonParagraphBlockStart(lines, i)) {
			paraLines.push(lines[i].trim());
			i++;
		}
		sawContentBlock = true;
		blocks.push(
			`<p class="ab-notices-p">${formatNoticesInline(paraLines.join(" "))}</p>`,
		);
	}

	return blocks.join("");
}

const CATEGORY_BANNER_HEADINGS = {
	recommended: "Update available",
	security: "Security update available",
	migration: "Update with library backup available",
	manual: "Manual update available",
};

/**
 * Renders a calm, category-appropriate update notice block for Settings -> About and the app banner.
 * Returns empty string for Stage 0 (`updates === null`) and for silent updates in the top banner.
 */
export function renderUpdatePlanSummary(updates, { forBanner = false } = {}) {
	if (!updates || updates.stage === 0) return "";
	const category = updates.category ?? null;
	if (forBanner && (!category || category === "silent")) return "";

	const parts = [];
	if (updates.deferredForHost) {
		parts.push(
			'<div class="ab-update-plan" data-testid="about-updates-plan" data-category="deferred">'
				+ "<b>Waiting for host update</b>"
				+ '<p class="st-card-sub">Your paired host computer is on an older version. Update the host computer first so both stay compatible.</p>'
				+ "</div>",
		);
	} else if (updates.hostAheadPrompt) {
		parts.push(
			'<div class="ab-update-plan" data-testid="about-updates-plan" data-category="host-ahead">'
				+ "<b>Host computer was updated</b>"
				+ `<p class="st-card-sub">${esc(updates.hostAheadPrompt)}</p>`
				+ "</div>",
		);
	} else if (category && updates.availableVersion) {
		const heading =
			CATEGORY_BANNER_HEADINGS[category] ??
			(category === "silent" ? "Update ready" : "Update available");
		const ver = esc(updates.availableVersion);
		const summaryText = updates.summary ? `<p class="st-card-sub">${esc(updates.summary)}</p>` : "";
		const pausedList = Array.isArray(updates.pausedSurfaces) && updates.pausedSurfaces.length > 0
			? `<p class="st-card-sub" data-testid="about-updates-paused">Paused until updated: ${esc(updates.pausedSurfaces.join(", "))}.</p>`
			: "";
		const advisoryLine = updates.advisoryId
			? `<p class="st-card-sub">Advisory: ${esc(updates.advisoryId)}</p>`
			: "";
		let extra = "";
		if (category === "silent") {
			extra = `<p class="st-card-sub">Minnex Photos ${ver} is ready and installs the next time you quit.</p>`;
		} else if (category === "migration") {
			const dur =
				typeof updates.estimatedDurationSeconds === "number" && updates.estimatedDurationSeconds > 0
					? ` Estimated time: about ${updates.estimatedDurationSeconds} seconds.`
					: "";
			const desc = updates.migrationDescription
				? `${updates.migrationDescription}${dur}`
				: `Your library will be backed up before updating.${dur}`;
			extra = `<p class="st-card-sub" data-testid="about-updates-migration-detail">${esc(desc)}</p>`;
		} else if (category === "manual") {
			const reason = updates.manualReason
				? `<p class="st-card-sub">${esc(updates.manualReason)}</p>`
				: "";
			const cmd = updates.manualCommand
				? `<pre class="ab-update-cmd" data-testid="updates-manual-command"><code>${esc(updates.manualCommand)}</code></pre>`
				: "";
			const manualHref = safeHref(updates.manualDownloadUrl);
			const link = manualHref
				? `<p class="st-card-sub"><a class="ab-link" href="${esc(manualHref)}" target="_blank" rel="noopener noreferrer" data-testid="updates-manual-link">Download Minnex Photos ${ver}</a></p>`
				: "";
			extra = `${reason}${cmd}${link}`;
		}
		const readyNote =
			updates.downloadState === "ready"
				? `<p class="st-card-sub" data-testid="about-updates-ready">Minnex Photos ${ver} is verified and ready to install.</p>`
				: "";
		parts.push(
			`<div class="ab-update-plan ab-update-cat-${esc(category)}" data-testid="about-updates-plan" data-category="${esc(category)}">`
				+ `<b>${esc(heading)}: Minnex Photos ${ver}</b>`
				+ `${summaryText}${advisoryLine}${pausedList}${extra}${readyNote}`
				+ "</div>",
		);
	}
	return parts.join("");
}

export function renderAboutSection(data, uiState) {
	if (!data) {
		return '<p class="st-card-sub">About and license information is not available right now.</p>';
	}

	const filter = uiState.filter || "all";
	const allComponents = Array.isArray(data.components) ? data.components : [];
	const visible =
		filter === "all"
			? allComponents
			: allComponents.filter((item) => item.category === filter);

	const chipsHtml = CATEGORIES.map(([key, label]) => {
		const count =
			key === "all"
				? allComponents.length
				: allComponents.filter((c) => c.category === key).length;
		const active = filter === key;
		return `<button type="button" class="ev-chip${active ? " on" : ""}" data-about-filter="${esc(key)}" data-testid="about-filter-${esc(key)}" aria-pressed="${active}">${esc(label)} (${count})</button>`;
	}).join("");

	const rowsHtml = visible
		.map((item) => {
			const verHtml = item.version
				? `<span class="ab-ver">${esc(item.version)}</span>`
				: "";
			const statusLabel = item.status
				? ` · ${esc(STATUS_LABELS[item.status] ?? item.status)}`
				: "";
			const catLabel = esc(
				CATEGORY_LABELS[item.category] ?? item.category ?? "",
			);
			return `<tr data-testid="about-row-${esc(item.id)}"><td class="ab-col-name"><div class="ab-name"><b>${esc(item.name)}</b>${verHtml}</div><div class="ab-meta">${catLabel}${statusLabel}</div></td><td class="ab-col-purpose">${esc(item.purpose ?? "")}</td><td class="ab-col-license"><span class="ab-spdx">${esc(item.license ?? "")}</span></td><td class="ab-col-source">${sourceCellHtml(item.source)}</td></tr>`;
		})
		.join("");

	const noticesDownloadUrl = safeDownloadHref(uiState.noticesDownloadUrl ?? "");
	const updates = data.updates && data.updates.stage !== 0 ? data.updates : null;
	const updatesBusy = uiState.updatesBusy === true;
	const statusHtml = updates?.lastCheckMessage
		? `<p class="st-card-sub" role="status" aria-live="polite" data-testid="about-updates-status">${esc(updates.lastCheckMessage)}</p>`
		: "";
	const planHtml = updates ? renderUpdatePlanSummary(updates) : "";
	const updateActionBtnHtml = (() => {
		if (!updates || updates.enabled === false) return "";
		if (updates.downloadState === "ready" && updates.readyVersion) {
			return `<button type="button" class="btn primary" data-updates-install data-testid="updates-install"${updatesBusy ? " disabled" : ""}>Restart to update</button>`;
		}
		if (updates.downloadState === "downloading") {
			return '<button type="button" class="btn" data-testid="updates-downloading" disabled>Downloading…</button>';
		}
		if (
			updates.availableVersion &&
			updates.category &&
			updates.category !== "manual" &&
			updates.canSelfUpdate !== false &&
			!updates.deferredForHost
		) {
			const label =
				updates.category === "migration" || updates.requiresMigrationSnapshot
					? "Back up and download"
					: "Download update";
			return `<button type="button" class="btn primary" data-updates-download data-testid="updates-download"${updatesBusy ? " disabled" : ""}>${esc(label)}</button>`;
		}
		return "";
	})();
	const restorePrevHtml = updates?.canRestorePrevious
		? '<div class="st-card-row" data-testid="about-restore-previous-row">'
			+ '<div class="st-card-info">'
			+ '<div class="st-card-title"><b>Previous version backup</b></div>'
			+ `<p class="st-card-sub">Switch back to ${updates.previousVersion ? `Minnex Photos ${esc(updates.previousVersion)}` : "your previous version"} using the retained local copy.</p>`
			+ "</div>"
			+ '<div class="st-card-actions">'
			+ `<button type="button" class="btn" data-updates-restore-previous data-testid="updates-restore-previous"${updatesBusy ? " disabled" : ""}>Restore previous version</button>`
			+ "</div></div>"
		: "";
	const updatesCardHtml = updates
		? `<div class="st-card" data-testid="about-updates-card"><div class="st-card-row"><div class="st-card-info"><button type="button" role="switch" class="st-toggle${updates.enabled ? " on" : ""}" data-about-updates-toggle data-testid="about-updates-toggle" aria-checked="${updates.enabled === true}"${updatesBusy ? " disabled" : ""}><span class="st-knob" aria-hidden="true"></span><span><b>Automatic updates</b><small>Checks minnex.app once a day for signed Minnex Photos releases. Only the app version, OS, and architecture are requested; turn off to disable all checks.</small></span></button></div><div class="st-card-actions">${updateActionBtnHtml}<button type="button" class="btn" data-about-check-updates data-testid="about-check-updates"${updatesBusy || !updates.enabled ? " disabled" : ""}>Check for updates</button></div></div><div class="st-card-row"><div class="st-card-info"><div class="st-card-title"><b>Update channel</b><span class="st-size">Current: ${esc(updates.currentVersion ?? data.version ?? "0.9.8")}</span></div><p class="st-card-sub">Choose stable releases (latest) or early pre-releases (beta).</p>${statusHtml}${planHtml}</div><div class="st-card-actions" role="radiogroup" aria-label="Update channel"><button type="button" role="radio" class="ev-chip${updates.channel !== "beta" ? " on" : ""}" data-about-update-channel="latest" data-testid="about-update-channel-latest" aria-checked="${updates.channel !== "beta"}"${updatesBusy || !updates.enabled ? " disabled" : ""}>Latest</button><button type="button" role="radio" class="ev-chip${updates.channel === "beta" ? " on" : ""}" data-about-update-channel="beta" data-testid="about-update-channel-beta" aria-checked="${updates.channel === "beta"}"${updatesBusy || !updates.enabled ? " disabled" : ""}>Beta</button></div></div>${restorePrevHtml}</div>`
		: "";

	const downloadLinkHtml = noticesDownloadUrl
		? `<a class="btn" href="${esc(noticesDownloadUrl)}" download="THIRD-PARTY-NOTICES.md" data-testid="about-download-notices">Download notices</a>`
		: "";
	const legacyCheckBtnHtml =
		data.updateFeedEnabled && !updates
			? '<button type="button" class="btn" data-about-check-updates data-testid="about-check-updates">Check for updates</button>'
			: "";

	return `<div class="st-card" data-testid="about-summary-card"><div class="st-card-row"><div class="st-card-info"><div class="st-card-title"><b>${esc(data.name ?? "Minnex Photos")}</b><span class="st-size">${esc(data.version ?? "")}</span></div><div class="ab-versions" data-testid="about-versions"><span><b>Minnex Photos:</b> ${esc(data.version ?? "0.9.8")}</span><span><b>Engine:</b> ${esc(data.engineVersion ?? data.version ?? "0.9.8")}</span><span><b>Minnex Node:</b> ${esc(data.nodeVersion ?? "Not running")}</span><span><b>Minnex User:</b> ${esc(data.userVersion ?? "Not running")}</span></div><p class="st-card-sub" data-testid="about-name-origin"><strong>Minnex</strong> (pronounced <em>MINN-eks</em>) combines the Norwegian word <em>minne</em> (memory) with <em>index</em>, inspired by Vannevar Bush’s 1945 essay “As We May Think.”</p><p class="st-card-sub" data-testid="about-evaluation-notice">${esc(data.evaluationNotice ?? "")}</p></div><div class="st-card-actions"><button type="button" class="btn primary" data-about-view-notices data-testid="about-view-notices">Third-party notices</button>${downloadLinkHtml}${legacyCheckBtnHtml}</div></div></div>${updatesCardHtml}<div class="ev-chips ab-chips" role="group" aria-label="Filter components by category">${chipsHtml}</div><div class="st-card ab-table-wrap"><table class="ab-table" data-testid="about-components-table"><thead><tr><th scope="col">Component</th><th scope="col">Purpose</th><th scope="col">License</th><th scope="col">Source</th></tr></thead><tbody>${rowsHtml}</tbody></table></div>`;
}

export function openNoticesModal({ loadNotices, downloadUrl }) {
	const dialogTitle = "Third-party notices";
	let disposed = false;
	const modal = openModal({
		title: dialogTitle,
		size: "wide",
		className: "ab-notices-modal",
		onClose: () => {
			disposed = true;
		},
	});
	const safeDownload = safeDownloadHref(downloadUrl);
	const downloadActionHtml = safeDownload
		? `<a class="btn" href="${esc(safeDownload)}" download="THIRD-PARTY-NOTICES.md" data-testid="about-modal-download-notices">Download THIRD-PARTY-NOTICES.md</a>`
		: "";
	modal.body.innerHTML =
		'<p class="st-card-sub" data-notices-loading>Loading third-party notices…</p><article class="ab-notices-doc" data-notices-text data-testid="about-notices-content" hidden></article><p class="st-modal-err" role="alert" data-notices-err hidden></p>';
	modal.foot.innerHTML = `${downloadActionHtml}<button type="button" class="btn primary" data-modal-close>Close</button>`;

	const loadingEl = modal.body.querySelector("[data-notices-loading]");
	const contentEl = modal.body.querySelector("[data-notices-text]");
	const errEl = modal.body.querySelector("[data-notices-err]");

	let pending;
	try {
		pending = Promise.resolve(loadNotices());
	} catch (error) {
		pending = Promise.reject(error);
	}
	pending.then(
		(text) => {
			if (disposed || !modal.el.isConnected) return;
			loadingEl.hidden = true;
			contentEl.innerHTML = renderNoticesMarkdownHtml(text, {
				omitDuplicateTitle: dialogTitle,
			});
			contentEl.hidden = false;
		},
		(error) => {
			if (disposed || !modal.el.isConnected) return;
			loadingEl.hidden = true;
			errEl.textContent =
				error?.message || "Third-party notices could not be loaded.";
			errEl.hidden = false;
		},
	);
	return modal;
}
