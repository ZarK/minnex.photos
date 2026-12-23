// The words for a pack the engine is missing, once for every place that needs one: the offline map and the
// sensitivity check say what is missing, what is on its way, what is damaged, and the command that fixes it.
// The engine judges the packs (setup status); this only puts that into plain words.
import { esc } from "../ui/format.mjs";

/** Where the packs and their install commands are listed. */
export const SETUP_DOCS = "docs/setup-resources.md";

const SIZE_UNITS = ["B", "KB", "MB", "GB", "TB"];

/** "12 MB", for the size of a pack on its way. */
export function sizeText(bytes) {
	let value = Math.max(0, bytes);
	let unit = 0;
	while (value >= 1000 && unit < SIZE_UNITS.length - 1) {
		value /= 1000;
		unit++;
	}
	return `${value >= 10 || unit === 0 ? Math.round(value) : value.toFixed(1)} ${SIZE_UNITS[unit]}`;
}

const NONE = Object.freeze({ kind: "ready", lead: "", step: "", packs: [], commands: [] });

/** What to do while Minnex Node cannot say, by how it is. */
function nodeStep(node) {
	if (node?.state === "off") return "";
	return node?.state === "not-answering" ? "Wait a moment, then check again." : "Start Minnex Node, or install it, then check again.";
}

/**
 * What a need says. `kind` is "ready" (nothing to say), "node" (Minnex Node does not run or does not answer, so it
 * cannot say which packs it has, or the packs to install need it), "installing", "broken", "licence" (a pack waits
 * for its licence to be accepted in Minnex Node) or "missing".
 * @param {{ state: string, packs: Array<{ id: string, state: string, bytesDone: number, bytesTotal: number, problem: string | null }>, commands: string[] } | null | undefined} need
 * @param {{ reachable: boolean, state?: string, problem: string | null } | undefined} node
 * @param {string} subject  what lacks the packs: "The offline map"
 * @param {boolean} [plural]  whether the subject takes "are" and "need"
 * @returns {{ kind: string, lead: string, step: string, packs: Array<{ id: string, line: string, percent: number | null }>, commands: string[] }}
 */
export function needWords(need, node, subject, plural = false) {
	if (!need || need.state === "ready") return NONE;
	const why = (node?.problem ?? "Minnex Node is not running.").replace(/\.$/, "");
	if (need.state === "unknown") {
		// Node cannot say which packs it has: no pack is said to be missing.
		const own = `${subject[0].toLowerCase()}${subject.slice(1)}`;
		return { kind: "node", lead: `${why}, so it cannot tell whether ${own} ${plural ? "have their" : "has its"} packs.`, step: nodeStep(node), packs: [], commands: [] };
	}
	const ids = need.packs.map((pack) => pack.id);
	const list = ids.length > 1 ? `${ids.slice(0, -1).join(", ")} and ${ids.at(-1)}` : (ids[0] ?? "");
	const packs = need.packs.map((pack) => ({ id: pack.id, line: packLine(pack), percent: pack.state === "installing" && pack.bytesTotal > 0 ? Math.min(100, Math.floor((pack.bytesDone / pack.bytesTotal) * 100)) : null }));
	if (node && !node.reachable) {
		return {
			kind: "node",
			lead: `${subject} ${plural ? "need" : "needs"} ${list}, which Minnex Node installs. ${why}.`,
			step: nodeStep(node),
			packs: [],
			commands: need.commands,
		};
	}
	const waiting = need.packs.filter((pack) => pack.state === "needs-acceptance");
	const refused = need.packs.filter((pack) => pack.state === "refused");
	const damaged = need.packs.filter((pack) => pack.state === "broken");
	if (need.state === "installing") return { kind: "installing", lead: `${subject} ${plural ? "are" : "is"} being installed: ${list}.`, step: "", packs, commands: [] };
	if (damaged.length > 0) {
		return { kind: "broken", lead: `${subject} cannot use ${damaged.map((pack) => pack.id).join(", ")}: ${damaged[0].problem?.replace(/\.$/, "") ?? "its files are damaged"}.`, step: "Install it again, then check again.", packs: [], commands: need.commands };
	}
	if (waiting.length > 0 || refused.length > 0) {
		const lead = waiting.length > 0
			? `${waiting.map((pack) => pack.id).join(", ")} ${waiting.length === 1 ? "waits" : "wait"} for ${waiting.length === 1 ? "its" : "their"} licence to be accepted in Minnex Node.`
			: `Minnex Node refused ${refused.map((pack) => pack.id).join(", ")}.`;
		return { kind: "licence", lead, step: need.commands.length > 0 ? "Accept it there, install the rest in a terminal, then check again." : "Open Minnex Node to see why, then check again.", packs: [], commands: need.commands };
	}
	return { kind: "missing", lead: `${subject} ${plural ? "need" : "needs"} ${list}, which ${ids.length === 1 ? "is" : "are"} not installed.`, step: "Install them in a terminal, then check again.", packs: [], commands: need.commands };
}

function packLine(pack) {
	return pack.bytesTotal > 0 ? `${pack.id}: ${sizeText(pack.bytesDone)} of ${sizeText(pack.bytesTotal)}` : `${pack.id}: downloading…`;
}

/** The offline map's words. */
export const mapWords = (status) => needWords(status?.map, status?.node, "The offline map");

/** The words of the registers that searching for a place reads. */
export const placesWords = (status) => needWords(status?.places, status?.node, "Place names and addresses", true);

/** The words of the sensitivity check's packs. */
export const checkNeedWords = (status) => needWords(status?.sensitivity?.need, status?.node, "The sensitivity check");

/** The HTML of words: the lead, what is on its way, a copyable command, and a button to look again. */
export function needHtml(words) {
	const bars = words.packs.map((pack) => `<div class="setup-pack"><span>${esc(pack.line)}</span>${pack.percent === null ? "" : `<progress max="100" value="${pack.percent}"></progress>`}</div>`).join("");
	const commands = words.commands.length > 0 ? `<pre class="setup-code">${esc(words.commands.join("\n"))}</pre>` : "";
	const copy = words.commands.length > 0 ? '<button type="button" class="btn" data-setup-copy>Copy</button>' : "";
	return `<p class="setup-lead">${esc(words.lead)}</p>${words.step ? `<p class="setup-step">${esc(words.step)}</p>` : ""}${bars}${commands}`
		+ `<div class="setup-acts">${copy}<button type="button" class="btn" data-setup-check>Check again</button></div>`
		+ `<p class="setup-docs">The packs and their commands are listed in ${esc(SETUP_DOCS)}.</p>`;
}
