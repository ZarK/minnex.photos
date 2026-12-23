// The compare view: one column for each file of a photo, side by side, with the values the photo uses marked and the
// values that differ. Every action takes effect at once and can be put back from the History row.
import { engine } from "../engine/index.mjs";
import { COMPARE_SURFACE } from "../engine/items.mjs";
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { compareColumns, compareSubtitle, compareTitle } from "./rows-files.mjs";
import { link, whenText } from "./words.mjs";

const FOOTER = "Ignoring a file keeps it on disk without using it for display or metadata. “Not the same photo” splits it into its own photo.";
const ROWS = [
	["File", (c) => `<div class="cp-cell"><b>${esc(c.name)}</b><i>${esc(c.folder)}</i></div>`],
	["Pixels", (c) => `<div class="cp-cell">${esc(c.pixels) || '<span class="cp-none">—</span>'}<i>${esc(c.megapixels)}</i></div>`],
	["File size", (c) => `<div class="cp-cell">${esc(c.size) || '<span class="cp-none">—</span>'}<i>${esc(c.format)}</i></div>`],
	["Kind", (c) => `<div class="cp-cell">${esc(c.kind)}</div>`],
	["Taken", (c) => cell(c, "taken", c.takenHow ? `from ${c.takenHow}` : "", "usetime")],
	["Place", (c) => placeCell(c)],
	["GPS", (c) => (c.gps ? `<div class="cp-cell">${esc(c.gps)}<i>${esc(c.gpsSub)}</i></div>` : '<div class="cp-cell"><span class="cp-none">—</span></div>')],
	["Camera", (c) => cell(c, "camera", "", "")],
	["Sharpness", (c) => `<div class="cp-cell">${esc(c.sharp) || '<span class="cp-none">—</span>'}<i>${esc(c.sharpSub)}</i></div>`],
];

/** The Place cell of a column; it carries its column's id, so a place name that arrives can replace this cell alone. */
const placeCell = (column) => cell(column, "place", column.place.value ? "GPS" : "", "useplace", ` data-pcell="${esc(column.id)}"`);

function cell(column, field, sub, use, attributes = "") {
	const c = column[field === "taken" ? "taken" : field === "place" ? "place" : "camera"];
	return `<div class="cp-cell${c.isUsed ? " used" : ""}${c.differs ? " differs" : ""}"${attributes}>${c.value ? esc(c.value) : '<span class="cp-none">—</span>'}${sub ? `<i>${esc(sub)}</i>` : ""}`
		+ `${c.isUsed ? '<span class="cp-used">used</span>' : ""}${use && c.canUse ? link(use, "Use this", { arg: column.id }) : ""}</div>`;
}

/**
 * Opens the compare view of a photo.
 * @param {object} options
 * @param {string} options.id  the minnex item
 * @param {object} options.detail  its detail, for the columns before the file copies route has answered
 * @param {(id: string) => boolean} options.veiled  whether a picture of the photo stays blurred
 * @param {{ onStatus?: Function, onShowGpsOnMap?: (id: string) => void }} options.hooks
 * @param {{ changed: (what?: { picture?: boolean, follow?: string }) => void, wrote?: (changeSetId: string) => void }} options.api  what the photo view does after a change
 */
export function openCompare({ id: startId, detail, veiled, hooks, api }) {
	let id = startId;
	let view = { minnexItemId: id, fileCopies: detail?.fileCopies ?? [], splitOff: [], used: {}, shownFileCopyId: detail?.fileCopies?.find((copy) => copy.isShown)?.fileCopyId ?? null, capturedAt: detail?.values?.effective?.capturedAt };
	for (const copy of view.fileCopies) for (const field of copy.used ?? []) view.used[field] = copy.fileCopyId;
	const names = new Map();
	const asked = new Set();
	let error = "";
	const sheet = openModal({
		title: compareTitle(view.fileCopies.length),
		className: "pv-compare",
		onClose: () => api.changed(),
	});
	sheet.body.classList.add("cp-body");
	// A click outside the dialog does nothing here; × and Esc close it.
	sheet.el.addEventListener("click", (e) => {
		if (e.target === sheet.el) e.stopImmediatePropagation();
	}, true);

	const key = (position) => `${position.latitude.toFixed(5)},${position.longitude.toFixed(5)}`;
	const placeName = (position) => names.get(key(position));

	function subtitle() {
		const time = view.capturedAt;
		const hasTime = time?.precision === "datetime" && !time.keepDateOnly;
		return compareSubtitle(time?.local ? whenText(time.local, hasTime) : "No date");
	}

	/** A place name arrived: the Place cells are drawn again, and nothing else. */
	function drawPlaces() {
		const cells = new Map([...sheet.body.querySelectorAll("[data-pcell]")].map((el) => [el.dataset.pcell, el]));
		for (const c of compareColumns(view, placeName)) {
			const el = cells.get(c.id);
			if (el) el.outerHTML = placeCell(c);
		}
	}

	function draw() {
		const columns = compareColumns(view, placeName);
		const own = view.fileCopies.length;
		sheet.setTitle(compareTitle(own), subtitle());
		const cols = `grid-template-columns: 7.5rem repeat(${columns.length}, minmax(13rem, 1fr))`;
		const head = (c) => `<div class="cp-head${c.copy.isShown ? " shown" : ""}"><span class="cp-img${veiled() ? " veiled" : ""}" data-fthumb="${esc(c.id)}" tabindex="0" style="aspect-ratio:${c.copy.width && c.copy.height ? (c.copy.width / c.copy.height).toFixed(3) : 1.5}"><img src="${esc(engine.items.fileCopyThumbnailUrl(c.id, "medium"))}" alt=""></span>`
			+ `<div class="cp-tags">${c.tags.map((tag) => `<b class="${tag.cls === "shown" ? "cp-shown" : "cp-tag"}">${esc(tag.text)}</b>`).join("")}</div></div>`;
		const foot = (c) => (c.apart
			? `<div class="cp-foot"><button type="button" class="btn" data-act="join" data-arg="${esc(c.id)}">Confirm match</button></div>`
			: `<div class="cp-foot">${c.canShow ? `<button type="button" class="btn primary" data-act="show" data-arg="${esc(c.id)}">Use as primary</button>` : ""}`
				+ `<button type="button" class="btn" data-act="aside" data-arg="${esc(c.id)}">${c.copy.setAside ? "Restore" : "Ignore"}</button>`
				+ `<button type="button" class="btn" data-act="edit" data-arg="${esc(c.id)}" data-testid="${esc(c.edit.testId)}">${esc(c.edit.text)}</button>`
				+ `<button type="button" class="linkbtn" data-act="apart" data-arg="${esc(c.id)}" data-testid="file-copy-${esc(c.id)}-not-same-photo">Not the same photo</button></div>`);
		const hasGps = columns.some((c) => c.gps);
		sheet.body.innerHTML = `${error ? `<p class="cp-error" role="alert">${esc(error)}</p>` : ""}${hasGps && hooks.onShowGpsOnMap ? '<div class="cp-top"><button type="button" class="btn" data-act="gpsmap">Show their GPS on the map</button></div>' : ""}`
			+ `<div class="cp-scroll"><div class="cp-grid" style="${cols}"><div class="cp-corner"></div>${columns.map(head).join("")}`
			+ ROWS.map(([label, fn]) => `<div class="cp-label">${label}</div>${columns.map(fn).join("")}`).join("")
			+ `<div class="cp-corner"></div>${columns.map(foot).join("")}</div></div>`;
		sheet.foot.innerHTML = `<span class="vnote cp-note">${esc(FOOTER)}</span>`;
		// The names of the places at each file's own position come after the columns.
		for (const c of columns) {
			const position = c.copy.gps;
			if (!position || asked.has(key(position))) continue;
			asked.add(key(position));
			engine.geodata.name(position.latitude, position.longitude).then((answer) => {
				if (answer?.place?.name && !answer.place.unnamed) {
					names.set(key(position), answer.place.name);
					if (!sheet.el.isConnected) return;
					drawPlaces();
				}
			}).catch(() => {});
		}
	}

	async function reload() {
		try {
			const next = await engine.items.fileCopies(id);
			view = next;
			error = "";
		} catch (failure) {
			error = failure.message;
		}
		if (sheet.el.isConnected) draw();
	}

	async function run(command, targets, payload, message) {
		try {
			const answer = await engine.items.write(command, { targets, payload, surface: COMPARE_SURFACE });
			api.wrote?.(answer.changeSetId);
			hooks.onStatus?.(message, answer.changeSetId ? async () => {
				await engine.items.undo(answer.changeSetId, COMPARE_SURFACE);
				await reload();
				api.changed({ picture: true });
			} : null);
			return answer;
		} catch (failure) {
			error = failure.message;
			draw();
			return null;
		}
	}

	const columnOf = (copyId) => compareColumns(view, placeName).find((c) => c.id === copyId);
	sheet.el.addEventListener("click", async (e) => {
		const button = e.target.closest("[data-act]");
		if (!button) return;
		const arg = button.dataset.arg;
		const column = arg ? columnOf(arg) : null;
		const act = button.dataset.act;
		if (act === "gpsmap") {
			hooks.onShowGpsOnMap?.(id);
			return;
		}
		if (act === "show") await run("showFileCopy", [id], { fileCopyId: arg }, `Shown from ${column?.name ?? "that file"}.`);
		else if (act === "aside") await run("setFileCopyAside", [arg], { aside: !column?.copy.setAside }, `${column?.name ?? "The file"} ${column?.copy.setAside ? "used again" : "set aside"}.`);
		else if (act === "edit") await run("markFileCopyEdit", [arg], { edit: !column?.edit?.marked }, `${column?.name ?? "The file"} ${column?.edit?.marked ? "no longer marked as an edit" : "marked as an edit"}.`);
		else if (act === "join") await run("joinFileCopy", [id, arg], {}, `${column?.name ?? "The file"} is this photo.`);
		else if (act === "apart") {
			const wasShown = column?.copy.isShown === true;
			const answer = await run("splitFileCopy", [id], { fileCopyId: arg }, `${column?.name ?? "The file"} is not this photo.`);
			// The shown file that was split off is a photo of its own now: the view follows it.
			if (answer && wasShown && answer.created?.minnexItemId) {
				id = answer.created.minnexItemId;
				api.changed({ picture: true, follow: id });
			}
		} else if (act === "usetime") {
			const time = column?.copy.capturedAt;
			if (!time?.local) return;
			const dateOnly = time.standIn || time.precision !== "datetime";
			await run(dateOnly ? "setCaptureDate" : "setCaptureTime", [id], dateOnly ? { date: time.local.slice(0, 10) } : { at: time.local.slice(0, 19), from: arg }, `Date set to ${whenText(time.local, !dateOnly)}.`);
		} else if (act === "useplace") {
			const position = column?.copy.gps;
			if (position) await run("setPlace", [id], { location: { lat: position.latitude, lon: position.longitude }, fromFileCopyId: arg }, "Place set.");
		} else return;
		await reload();
		api.changed({ picture: act === "show" || act === "apart" });
	});
	draw();
	reload();
	return sheet;
}
