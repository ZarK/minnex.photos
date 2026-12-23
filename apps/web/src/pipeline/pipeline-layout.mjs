// Where the steps of a job go on its map, and the map's markup: one column per tier of the engine, left to right in
// the order the steps can run, each column top to bottom in the order its steps go first; a box per step with its
// kind's colour, its name, how far it is and a bar; a line per link, solid where a step needs what another makes and
// dashed where it uses it when it is there. On a phone the same steps are a list, one band per column. Every part a
// read of the job changes (a step's state, words and bar) is drawn by stepParts, so the map can change those in place.
import { esc } from "../ui/format.mjs";
import { KINDS, columnName, stepStatus } from "./pipeline-model.mjs";

/** The size of a step's box, the gaps between columns and rows, and the margins (px, at the map's natural size). */
export const BOX = { width: 176, height: 52, gapX: 36, gapY: 12, padX: 12, top: 34, bottom: 12 };

/** How long a name may be before it is pressed into its box. */
const NAME_FITS = 19;

/**
 * The position of every step's box, and the map's natural size. Each column is centred on the tallest one.
 * @returns {{ at: Map<string, { x: number, y: number }>, width: number, height: number }}
 */
export function layoutOf(pipeline) {
	const rows = Math.max(1, ...pipeline.columns.map((column) => column.length));
	const at = new Map();
	pipeline.columns.forEach((column, index) => {
		const offset = ((rows - column.length) * (BOX.height + BOX.gapY)) / 2;
		column.forEach((id, row) => at.set(id, { x: BOX.padX + index * (BOX.width + BOX.gapX), y: BOX.top + offset + row * (BOX.height + BOX.gapY) }));
	});
	const columns = Math.max(1, pipeline.columns.length);
	return {
		at,
		width: BOX.padX * 2 + columns * BOX.width + (columns - 1) * BOX.gapX,
		height: BOX.top + rows * BOX.height + (rows - 1) * BOX.gapY + BOX.bottom,
	};
}

/** The curve of a link: from the right edge of the step that makes the field to the left edge of the one that takes it. */
export function edgePath(from, to) {
	const x1 = from.x + BOX.width;
	const y1 = from.y + BOX.height / 2;
	const x2 = to.x - 4;
	const y2 = to.y + BOX.height / 2;
	const bend = Math.max(24, (x2 - x1) / 2);
	return `M${x1},${y1} C${x1 + bend},${y1} ${x2 - bend},${y2} ${x2},${y2}`;
}

/**
 * What a read of the job changes on a step: its class (kind and tone), its words, its bar (0 to 1, or null for none)
 * and what a screen reader says of it.
 * @param {{ total: number }} job
 */
export function stepParts(step, job) {
	const status = stepStatus(step, job);
	const kind = KINDS[step.kind] ?? KINDS["streaming-item-worker"];
	return {
		className: `${kind.key} ${status.tone}`,
		word: status.word,
		bar: status.share,
		label: `${step.name}. ${kind.word}. ${status.word}.`,
	};
}

const fieldWords = (field) => String(field).replaceAll("_", " ");

/**
 * The map as SVG markup, at its natural size. `id` makes the ids of its arrow heads its own, so two maps open at
 * once (a sheet over a sheet) keep their own.
 * @param {{ total: number }} job
 */
export function mapSvg(pipeline, layout, job, id) {
	const heads = pipeline.columns.map((_, index) => `<text class="pm-head" x="${BOX.padX + index * (BOX.width + BOX.gapX) + BOX.width / 2}" y="20" text-anchor="middle">${esc(columnName(index).toUpperCase())}</text>`).join("");
	const markers = ["", "up", "down"].map((kind) => `<marker id="${esc(id)}-ah${kind ? `-${kind}` : ""}" class="pm-ah ${kind}" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M0,0 L8,4 L0,8 z"></path></marker>`).join("");
	// One line for each pair of steps, however many fields go between them: solid when the later one needs one of them.
	const pairs = new Map();
	for (const edge of pipeline.edges) {
		const key = `${edge.from}>${edge.to}`;
		if (!pairs.has(key)) pairs.set(key, { from: edge.from, to: edge.to, needs: [], uses: [] });
		pairs.get(key)[edge.needs ? "needs" : "uses"].push(fieldWords(edge.field));
	}
	const edges = [...pairs.values()].map((pair) => {
		const from = pipeline.steps.get(pair.from);
		const to = pipeline.steps.get(pair.to);
		const title = [pair.needs.length > 0 ? `needs ${pair.needs.join(" and ")}` : "", pair.uses.length > 0 ? `uses, when it is there, ${pair.uses.join(" and ")}` : ""].filter(Boolean).join(" and ");
		return `<path class="pm-edge${pair.needs.length > 0 ? "" : " soft"}" data-from="${esc(pair.from)}" data-to="${esc(pair.to)}" d="${edgePath(layout.at.get(pair.from), layout.at.get(pair.to))}" marker-end="url(#${esc(id)}-ah)"><title>${esc(`${to.name} ${title} from ${from.name}`)}</title></path>`;
	}).join("");
	const nodes = [...pipeline.steps.values()].map((step) => {
		const { x, y } = layout.at.get(step.id);
		const parts = stepParts(step, job);
		const squeeze = step.name.length > NAME_FITS ? ` textLength="${BOX.width - 24}" lengthAdjust="spacingAndGlyphs"` : "";
		return `<g class="pm-node ${parts.className}" data-step="${esc(step.id)}" tabindex="-1" role="button" aria-label="${esc(parts.label)}">`
			+ `<rect class="pm-box" x="${x}" y="${y}" width="${BOX.width}" height="${BOX.height}" rx="7"></rect>`
			+ `<rect class="pm-kind" x="${x}" y="${y}" width="5" height="${BOX.height}" rx="2"></rect>`
			+ `<text class="pm-name" x="${x + 14}" y="${y + 20}"${squeeze}>${esc(step.name)}</text>`
			+ `<text class="pm-word" x="${x + 14}" y="${y + 37}">${esc(parts.word)}</text>`
			+ `<rect class="pm-track" x="${x + 14}" y="${y + BOX.height - 8}" width="${BOX.width - 28}" height="3" rx="1.5"${parts.bar === null ? " hidden" : ""}></rect>`
			+ `<rect class="pm-fill" x="${x + 14}" y="${y + BOX.height - 8}" width="${barWidth(parts.bar)}" height="3" rx="1.5"${parts.bar === null ? " hidden" : ""}></rect>`
			+ "</g>";
	}).join("");
	return `<svg class="pm-svg" xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${layout.width} ${layout.height}" width="${layout.width}" height="${layout.height}">`
		+ `<defs>${markers}</defs><g class="pm-heads" aria-hidden="true">${heads}</g><g class="pm-edges" aria-hidden="true">${edges}</g><g class="pm-nodes">${nodes}</g></svg>`;
}

/** The width of a step's bar for a share of its work (0 to 1). */
export const barWidth = (share) => ((BOX.width - 28) * Math.max(0, Math.min(1, share ?? 0))).toFixed(1);

/**
 * The steps as a list, for a phone: one band per column, its steps in order, each a button with its kind's colour,
 * its name, its words and its bar.
 * @param {{ total: number }} job
 */
export function listHtml(pipeline, job) {
	return pipeline.columns.map((column, index) => `<li class="pm-band"><h4>${esc(columnName(index))}</h4><ul>${column.map((id) => {
		const step = pipeline.steps.get(id);
		const parts = stepParts(step, job);
		return `<li><button type="button" class="pm-row ${parts.className}" data-step="${esc(id)}" aria-label="${esc(parts.label)}"><i class="pm-kind" aria-hidden="true"></i>`
			+ `<span class="pm-name">${esc(step.name)}</span><span class="pm-word">${esc(parts.word)}</span>`
			+ `<span class="pm-bar"${parts.bar === null ? " hidden" : ""}><i style="width:${(Math.max(0, Math.min(1, parts.bar ?? 0)) * 100).toFixed(1)}%"></i></span></button></li>`;
	}).join("")}</ul></li>`).join("");
}
