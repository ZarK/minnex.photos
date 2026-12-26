// The page "Who you're with" (/people/with): sorting people into circles from who is in photos together. Untangle is
// a work list: first what makes the rough groups clearer, then the groups to sort, each answered for many people at
// once. Seasons shows the circles as lanes over the years, with the groups not sorted yet as dashed suggestions;
// faces are picked across lanes and put in circles together. Circles and Around you are the living networks. Only
// photos from a camera can be counted, for those who find screenshots and saved images noise.
import { prefs } from "../shell/prefs.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { patchChildren, patchHtml } from "../ui/patch.mjs";
import { circleLabel, colorOf, distinctLabels } from "./circles-model.mjs";
import { createCircles } from "./circles.mjs";
import { destroyHorizontalScrolls, syncHorizontalScroll } from "./hscroll.mjs";
import { CIRCLES, chooseFaces } from "./model.mjs";
import { openPhotoFaces } from "./photo-faces.mjs";
import { openReviewFacesModal } from "./review-faces-modal.mjs";
import { enableSweep } from "./sweep.mjs";
import { photoSrc } from "../ui/veil.mjs";
import {
	MOST_BRIDGES, MOST_RECURRING, circleChoices, defaultPicks, groupId, isBridgeSorted, isSorted, namedMembers, nextSelectedTask, personOf, putText, recurringFaces, seasonLanes, suggestedCircles, unnamedMembers, withCircles, workList, yearBars, yearsText,
} from "./with-model.mjs";

const MODES = [["untangle", "Untangle"], ["seasons", "Seasons"], ["circles", "Circles"], ["around", "Around you"]];
const validMode = (value) => MODES.some(([key]) => key === value);
const RELATIONS = [["friend", "friend"], ["colleague", "colleague"], ["neighbour", "neighbour"], ["classmate", "classmate"]];
const MODE_PREF = "ui.peopleWithMode";
const CAMERA_PREF = "ui.peopleWithCameraOnly";
const ASIDE_KEY = "people.with.aside";
const FACES_COHORT_KEY = "people.with.facesCohort";
const FACES_HANDLED_KEY = "people.with.facesHandled";
const BRIDGES_COHORT_KEY = "people.with.bridgesCohort";
const ANSWERED_KEY = "people.with.answered";
const STRENGTH_WORDS = { clear: "Clear", likely: "Likely", unsure: "Unsure" };
const FACES_IN_BAND = 8;
/** What a collage is, in the words the page and the photo-faces editor use. */
export const COLLAGE_TEXT = "A collage puts photos from different times together in one picture: its people were not together then, and one person can be in it more than once. A collage does not count when the app works out who is with whom.";

const session = () => (typeof sessionStorage === "undefined" ? null : sessionStorage);
const readJson = (key, fallback) => {
	const store = session();
	if (!store) return fallback;
	try {
		const raw = store.getItem(key);
		return raw === null ? fallback : JSON.parse(raw);
	} catch {
		return fallback;
	}
};
const writeJson = (key, value) => {
	const store = session();
	if (!store) return;
	try {
		store.setItem(key, JSON.stringify(value));
	} catch {
		// Without storage the choice lasts while the page is open.
	}
};

/**
 * @param {HTMLElement} page
 * @param {import("./people-page.mjs").Env} env
 * @param {{ initialMode?: string | null }} [options]
 * @returns {{ el: HTMLElement, load: () => Promise<void>, setMode: (nextMode: string | null) => Promise<void>, destroy: () => void }}
 */
export function createWithPage(page, env, { initialMode = null } = {}) {
	const { people, index, pictures, context } = env;
	const viewPrefs = context?.prefs ?? prefs;
	const savedMode = viewPrefs.get(MODE_PREF);
	let mode = validMode(initialMode) ? initialMode : (validMode(savedMode) ? savedMode : "untangle");
	let cameraOnly = viewPrefs.get(CAMERA_PREF) === true;
	let data = null;
	let labels = [];
	let selected = null;
	let pendingSelect = null;
	let lastCollageBatchKey = "";
	let busy = false;
	let destroyed = false;
	/** Per task: the people picked, the circles chosen and the relation chosen (for split tasks, per period). */
	const picks = new Map();
	const chosen = new Map();
	const bridgeTouched = new Set();
	const relation = new Map();
	/** In Seasons: the people picked across lanes, and the lane filter. */
	const seasonPicks = new Set();
	let laneFilter = "all";
	/** Per list of things to pick: the one picked last, for Shift and a click. */
	const anchors = new Map();
	let sweeps = [];
	const storedAside = readJson(ASIDE_KEY, []);
	const aside = new Set(Array.isArray(storedAside) ? storedAside : []);
	const storedFacesCohort = readJson(FACES_COHORT_KEY, null);
	let facesCohort = Array.isArray(storedFacesCohort) ? storedFacesCohort : null;
	const storedFacesHandled = readJson(FACES_HANDLED_KEY, []);
	const facesHandled = new Set(Array.isArray(storedFacesHandled) ? storedFacesHandled : []);
	const storedBridgesCohort = readJson(BRIDGES_COHORT_KEY, null);
	let bridgesCohort = Array.isArray(storedBridgesCohort) ? storedBridgesCohort : null;
	const storedAnswered = readJson(ANSWERED_KEY, []);
	const answered = new Set(Array.isArray(storedAnswered) ? storedAnswered : []);
	const network = createCircles(env);

	const el = document.createElement("div");
	el.className = "pw";
	page.append(el);

	const circlesOf = (personId) => index.get(personId)?.circles ?? [];
	const ownCircles = () => new Set(index.all().flatMap((person) => person.circles ?? []));
	const meId = () => personOf(data?.me);
	const nameOf = (personId) => index.get(personId)?.name ?? "Someone";
	const shortOf = (personId) => index.get(personId)?.shortName || nameOf(personId);
	let nodes = new Map();

	function faceOf(key, size, extra = "") {
		const personId = personOf(key);
		if (personId) return `<span class="pw-av" ${extra}>${pictures.avatar(index.get(personId) ?? { name: "?" }, size)}</span>`;
		const node = nodes.get(key);
		return `<span class="pw-av" ${extra}><span class="pp-av" style="--pp-size:${size}rem">${pictures.faceImage(node?.coverFaceId ?? node?.groupId ?? key.slice(6))}</span></span>`;
	}

	async function load() {
		let answer;
		try {
			await index.ready();
			answer = await people.circles(mode === "seasons" ? "seasons" : "untangle", { cameraOnly });
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			if (!data) el.innerHTML = `${head()}<p class="pp-wait">Could not load social circles. ${esc(error?.message ?? "")}</p>`;
			return;
		}
		if (destroyed) return;
		data = answer;
		if (facesCohort === null) {
			const initialFaces = recurringFaces(data, MOST_RECURRING, facesHandled).map((node) => node.groupId);
			if (initialFaces.length > 0) {
				facesCohort = initialFaces;
				writeJson(FACES_COHORT_KEY, facesCohort);
			}
		}
		if (bridgesCohort === null) {
			const initialBridges = (data.bridges ?? [])
				.filter((bridge) => !isBridgeSorted(bridge, data, circlesOf, answered))
				.slice(0, MOST_BRIDGES)
				.map((bridge) => bridge.key);
			if (initialBridges.length > 0) {
				bridgesCohort = initialBridges;
				writeJson(BRIDGES_COHORT_KEY, bridgesCohort);
			}
		}
		nodes = new Map(data.nodes.map((node) => [node.key, node]));
		const workplace = new Map(data.circles.filter((circle) => circle.valueName).map((circle) => [circle.value, circle.valueName]));
		labels = distinctLabels(data.circles.map((circle) => circleLabel(circle, { name: shortOf, workplace: (id) => workplace.get(id) ?? null, circlesOf, me: data.me })));
		// A drawn network reads again on its own and is left running when its picture comes out the same.
		const head0 = el.querySelector(".pw-head");
		if ((mode === "circles" || mode === "around") && el.querySelector("[data-network]") && head0) {
			const scratch = document.createElement("div");
			scratch.innerHTML = head();
			if (scratch.firstElementChild) patchChildren(head0, scratch.firstElementChild);
			enhanceWithScrolls();
			network.load();
			return;
		}
		render();
	}

	/** Attaches shared horizontal scroll affordances (soft fades + ‹/› chevrons, zero scrollbar) to every pan strip. */
	function enhanceWithScrolls() {
		syncHorizontalScroll(el.querySelector(".pw-head .seg"), {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous views",
			labelRight: "More views",
		});
		syncHorizontalScroll(el.querySelector(".pw-list"), {
			surface: "var(--bg-2)",
			compact: true,
			labelLeft: "Previous items",
			labelRight: "More items",
		});
		syncHorizontalScroll(el.querySelector(".pw-sbar .seg"), {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous lanes",
			labelRight: "More lanes",
		});
		syncHorizontalScroll(el.querySelector(".pw-lanes-scroll"), {
			surface: "var(--card)",
			labelLeft: "Earlier years",
			labelRight: "Later years",
		});
	}

	// ---------- The head: modes and the camera filter ----------
	function head() {
		const seg = MODES.map(([key, label]) => `<button type="button" data-mode="${key}" class="${mode === key ? "on" : ""}" aria-pressed="${mode === key}">${label}</button>`).join("");
		const left = data?.leftOut;
		const note = left ? [cameraOnly && left.notCamera ? `${fmt(left.notCamera)} not from a camera` : "", left.collages ? `${fmt(left.collages)} ${left.collages === 1 ? "collage" : "collages"}` : ""].filter(Boolean).join(" and ") : "";
		return `<div class="pw-head"><div class="hscroll-wrap pw-seg-wrap" data-key="pw-mode-seg"><span class="seg" role="group" aria-label="How to see them">${seg}</span></div>`
			+ `<label class="pw-camera" title="Phones, cameras and action cameras only: screenshots, saved images and scans are left out"><input type="checkbox" data-camera ${cameraOnly ? "checked" : ""}> Only camera photos</label>`
			+ `<span class="pp-note">${note ? `Left out: ${esc(note)}` : ""}</span></div>`;
	}

	function render() {
		if (destroyed) return;
		stopSweeps();
		network.unmount();
		if (!data || data.nodes.length < 3 || data.circles.length === 0) {
			el.innerHTML = `${head()}<p class="pp-wait">Nobody is in enough photos together yet.</p>`;
			enhanceWithScrolls();
			return;
		}
		if (mode === "circles" || mode === "around") {
			el.innerHTML = `${head()}<div data-network></div>`;
			enhanceWithScrolls();
			network.mount(el.querySelector("[data-network]"), { mode, cameraOnly });
			return;
		}
		// A new circle being typed survives the page drawing itself again.
		const typing = document.activeElement?.closest?.("[data-new-for]");
		const typed = typing ? { id: typing.dataset.newFor, value: typing.value } : null;
		patchHtml(el, head() + (mode === "seasons" ? seasonsHtml() : untangleHtml()));
		enhanceWithScrolls();
		startSweeps();
		const field = typed && el.querySelector(`[data-new-for="${CSS.escape(typed.id)}"]`);
		if (field) {
			field.value = typed.value;
			field.focus();
		}
	}

	// ---------- Picking many: drag, Shift and a click, Ctrl+A, Esc ----------
	const scroller = () => el.closest(".area-host") ?? document.scrollingElement;
	const pickOrder = (list) => [...list.querySelectorAll("button[data-face]")].map((button) => button.dataset.face);
	const pickSet = (list) => picks.get(list.dataset.pickset);

	function stopSweeps() {
		for (const sweep of sweeps) sweep.stop();
		sweeps = [];
	}

	function startSweeps() {
		for (const list of el.querySelectorAll("[data-pickset]")) {
			const isCollages = list.dataset.pickset === "collages";
			sweeps.push(enableSweep(list, {
				scroller: scroller(),
				tiles: () => [...list.querySelectorAll("button[data-face]")],
				isChosen: (id) => pickSet(list)?.has(id) ?? false,
				threshold: isCollages ? 18 : 6,
				apply: (ids, on) => {
					const set = pickSet(list);
					for (const id of ids) on ? set.add(id) : set.delete(id);
					render();
				},
			}));
		}
	}

	function pickClick(button, event) {
		const list = button.closest("[data-pickset]");
		const set = pickSet(list);
		if (!set) return;
		const { ids, on } = chooseFaces(pickOrder(list), set, button.dataset.face, { range: event.shiftKey, anchor: anchors.get(list.dataset.pickset) ?? null });
		anchors.set(list.dataset.pickset, button.dataset.face);
		for (const id of ids) on ? set.add(id) : set.delete(id);
		render();
	}

	/** Ctrl or ⌘ and A picks everything in the list shown, Esc lets go of it, unless a field or a sheet has the keys. */
	function onKey(event) {
		if (!el.isConnected || document.querySelector(".app-modal") || event.target.closest?.("input, textarea, select")) return;
		const list = el.querySelector("[data-pickset]");
		const set = list && pickSet(list);
		if (!set) return;
		if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "a") {
			event.preventDefault();
			for (const id of pickOrder(list)) set.add(id);
			render();
		} else if (event.key === "Escape" && set.size) {
			set.clear();
			render();
		}
	}
	document.addEventListener("keydown", onKey);

	// ---------- Untangle ----------
	function tasks() {
		return workList(data, { circlesOf, aside, facesCohort, facesHandled, bridgesCohort, answered });
	}

	function rememberTransition(taskId, { stayIfActive = false } = {}) {
		const list = tasks();
		const prevIdx = list.findIndex((task) => task.id === taskId);
		const afterIds = prevIdx >= 0 ? list.slice(prevIdx + 1).map((task) => task.id) : [];
		pendingSelect = { taskId, prevIdx: Math.max(0, prevIdx), afterIds, stayIfActive };
	}

	function taskRow(task) {
		const on = task.id === selected ? "on" : "";
		const row = (icon, title, sub, done = false) => `<button type="button" class="pw-task ${on} ${done ? "done" : ""}" data-task="${esc(task.id)}" aria-pressed="${Boolean(on)}"><span class="pw-ic" aria-hidden="true">${icon}</span><span><b>${esc(title)}</b><small>${esc(sub)}</small></span></button>`;
		switch (task.kind) {
			case "faces": {
				const cohortTotal = Math.max(task.faces.length, facesCohort?.length ?? task.faces.length);
				const remaining = task.faces.length;
				const overallTotal = Math.max(remaining, data.recurringUnnamedTotal ?? remaining);
				const title = remaining === cohortTotal
					? `Name ${fmt(cohortTotal)} top recurring ${cohortTotal === 1 ? "face" : "faces"}`
					: `Name top recurring faces (${fmt(remaining)} of ${fmt(cohortTotal)} left)`;
				const sub = overallTotal > cohortTotal
					? `top ${fmt(cohortTotal)} of ${fmt(overallTotal)} unnamed faces often with others`
					: "unnamed faces often in photos with others";
				return row("◐", title, sub);
			}
			case "collages": return row("⧉", `Check ${fmt(data.maybeCollages.total)} photos that may be collages`, "one person on two faces, or many faces; a collage does not count");
			case "split": return row("⑂", "One group or two?", `${labels[task.circle.index].label} · ${yearsText(task.circle.periods[0].firstYear, task.circle.periods[0].lastYear)} and ${yearsText(task.circle.periods[1].firstYear, task.circle.periods[1].lastYear)}`);
			case "bridge": {
				const personId = personOf(task.bridge.key);
				return row("⇄", `${shortOf(personId)} links ${task.bridge.links.length} groups`, "say which circles they are in");
			}
			default: {
				const circle = task.circle;
				const sub = [task.sorted ? "sorted" : STRENGTH_WORDS[circle.strength]?.toLowerCase(), yearsText(circle.firstYear, circle.lastYear), `${fmt(circle.moments)} photos together`].filter(Boolean).join(" · ");
				return row(task.sorted ? "✓" : circle.oneDay ? "◌" : circle.strength === "clear" ? "●" : "○", circle.oneDay ? `A party, not a circle? ${labels[circle.index].label}` : labels[circle.index].label, sub, task.sorted);
			}
		}
	}

	function untangleHtml() {
		const list = tasks();
		selected = nextSelectedTask(list, selected, pendingSelect);
		pendingSelect = null;
		const first = list.filter((task) => task.stage === "first");
		const then = list.filter((task) => task.stage === "then");
		const bridges = list.filter((task) => task.stage === "bridge");
		const done = then.filter((task) => task.sorted).length;
		const hasActiveFaces = list.some((task) => task.kind === "faces");
		const moreFaces = !hasActiveFaces && facesCohort?.length
			? recurringFaces(data, MOST_RECURRING, facesHandled)
			: [];
		const nav = (first.length ? `<h3>Clean up first</h3>${first.map(taskRow).join("")}` : "")
			+ (then.length ? `<h3>Sort the groups <span>${fmt(done)} of ${fmt(then.length)} sorted</span></h3>${then.map(taskRow).join("")}` : "")
			+ (bridges.length ? `<h3>People linking groups</h3>${bridges.map(taskRow).join("")}` : "")
			+ (moreFaces.length ? `<button type="button" class="linkbtn pw-back" data-act="more-faces">Name ${fmt(moreFaces.length)} more recurring ${moreFaces.length === 1 ? "face" : "faces"}</button>` : "")
			+ (aside.size ? `<button type="button" class="linkbtn pw-back" data-act="unaside">Show the ${fmt(aside.size)} set aside again</button>` : "");
		const task = list.find((entry) => entry.id === selected);
		return `<div class="pw-untangle"><div class="hscroll-wrap pw-list-wrap" data-key="pw-list-wrap"><nav class="pw-list" aria-label="What to sort">${nav || '<p class="pp-note">Nothing to sort now.</p>'}</nav></div><section class="pw-detail" data-detail>${task ? detailHtml(task) : ""}</section></div>`;
	}

	function detailHtml(task) {
		switch (task.kind) {
			case "faces": return facesHtml(task);
			case "collages": return collagesHtml();
			case "split": return splitHtml(task);
			case "bridge": return bridgeHtml(task);
			default: return groupHtml(task);
		}
	}

	function facesHtml(task) {
		const cohortTotal = Math.max(task.faces.length, facesCohort?.length ?? task.faces.length);
		const remaining = task.faces.length;
		const overallTotal = Math.max(remaining, data.recurringUnnamedTotal ?? remaining);
		const remainingOverall = Math.max(remaining, overallTotal - (cohortTotal - remaining));
		const totalNote = overallTotal > cohortTotal
			? ` · ${fmt(remainingOverall)} unnamed recurring ${remainingOverall === 1 ? "face" : "faces"} total in People`
			: "";
		const cards = task.faces.map((node) => `<div class="pw-face-item"><button type="button" class="pw-face" data-name-group="${esc(node.groupId)}"><span class="pp-av" style="--pp-size:5rem">${pictures.faceImage(node.coverFaceId ?? node.groupId)}</span><span>${fmt(node.moments)} photos</span></button><button type="button" class="pw-face-skip" data-skip-face="${esc(node.groupId)}" aria-label="Skip this face" title="Skip this face">×</button></div>`).join("");
		return `<h2>Name top recurring faces</h2><p class="pw-why">Showing the ${fmt(cohortTotal)} most frequent unnamed ${cohortTotal === 1 ? "face" : "faces"} in group photos (${fmt(remaining)} left in this pass${totalNote}). Naming the ones you recognize sharpens the groups below.</p>`
			+ `<div class="pw-faces">${cards}</div>`
			+ footer("faces", "", "", false, `<button type="button" class="btn" data-aside="faces">Done naming faces</button>`);
	}

	function collagesHtml() {
		const photos = data.maybeCollages.photos;
		const batchKey = photos.map((photo) => photo.minnexItemId).join(",");
		if (batchKey !== lastCollageBatchKey) {
			lastCollageBatchKey = batchKey;
			if (!picks.has("collages")) {
				picks.set("collages", new Set(photos.filter((photo) => photo.suggested).map((photo) => photo.minnexItemId)));
			}
		}
		const picked = picks.get("collages") ?? new Set();
		picks.set("collages", picked);
		const suggestedCount = photos.filter((photo) => photo.suggested).length;
		const more = data.maybeCollages.total - photos.length;
		const why = (photo) => {
			if (photo.twicePersonId) {
				const count = photo.twiceCount && photo.twiceCount >= 2 ? photo.twiceCount : 2;
				const base = `${shortOf(photo.twicePersonId)} on ${fmt(count)} faces`;
				return count === 2 && photo.notCamera && photo.suggested ? `${base} · no camera EXIF` : base;
			}
			return `${fmt(photo.faces)} faces`;
		};
		let primary = "Pick the collages";
		let primaryDisabled = "disabled";
		let primaryAttr = 'data-apply="collages"';
		let extra = "";
		if (picked.size > 0 && picked.size < photos.length) {
			const other = photos.length - picked.size;
			primary = `Mark ${fmt(picked.size)} ${picked.size === 1 ? "collage" : "collages"} & clear other ${fmt(other)}`;
			primaryDisabled = "";
			primaryAttr = "data-resolve-collages";
			extra = `<button type="button" class="btn" data-apply="collages">Mark ${fmt(picked.size)} only</button>`
				+ `<button type="button" class="btn" data-not-collages>${picked.size === 1 ? "Not a collage" : `${fmt(picked.size)} are not collages`}</button>`;
		} else if (picked.size === photos.length && photos.length > 0) {
			primary = `Mark all ${fmt(picked.size)} as collages`;
			primaryDisabled = "";
			extra = `<button type="button" class="btn" data-not-collages>All ${fmt(picked.size)} are not collages</button>`;
		} else if (photos.length > 0) {
			extra = `<button type="button" class="btn" data-none-collages>None of these ${fmt(photos.length)} are collages</button>`;
		}
		return `<h2>Which of these are collages?</h2><p class="pw-why">${COLLAGE_TEXT} These photos may be collages: one person is named on two or more faces, or there are many faces. A big group photo can look the same, so say which they are.</p>`
			+ `<div class="pw-sel"><b>${fmt(picked.size)} of ${fmt(photos.length)} picked</b>${suggestedCount > 0 ? `<span class="pp-note">(${fmt(suggestedCount)} suggested)</span>` : ""}<span class="pp-note">Click a photo to see it large. Pick with its corner, Ctrl and a click, Shift and a click for all between, or drag over many; Ctrl+A for all, Esc for none.</span><span class="spacer"></span>${suggestedCount > 0 ? '<button type="button" class="linkbtn" data-suggested="collages">Pick suggested</button>' : ""}<button type="button" class="linkbtn" data-all="collages">Pick all</button><button type="button" class="linkbtn" data-none="collages">Pick none</button></div>`
			+ `<div class="pw-photos ${picked.size ? "choosing" : ""}" data-pickset="collages">${photos.map(({ minnexItemId: id, ...photo }) => `<span class="pw-photo"><button type="button" class="pw-pick ${picked.has(id) ? "sel" : ""}" data-face="${esc(id)}" aria-pressed="${picked.has(id)}" aria-label="A collage: ${esc(why(photo))}"><i><img ${photoSrc(context.engine.items.thumbnailUrl(id, "medium"))} alt="" loading="lazy" draggable="false"></i><span class="pw-mark" aria-hidden="true" title="${picked.has(id) ? "Unpick" : "Pick as collage"}">✓</span>${photo.suggested ? '<span class="pw-sug-pill">Suggested</span>' : ""}<span class="pw-zoom-ico" aria-hidden="true">⤢</span></button><span class="pw-pw">${esc(why(photo))} · <button type="button" class="linkbtn" data-open-photo="${esc(id)}">${photo.twicePersonId ? "Check its faces" : "Name its faces"}</button></span></span>`).join("")}</div>`
			+ (more > 0 ? `<p class="pp-note">${fmt(more)} more after these, as you answer.</p>` : "")
			+ footer("collages", primary, primaryDisabled, false, extra, primaryAttr);
	}

	function chipsHtml(id, choices, suggested) {
		const set = chosen.get(id) ?? new Set(suggested.slice(0, 1));
		chosen.set(id, set);
		// A circle typed here is not one of yours yet: it shows with the others until the answer is given.
		return [...new Set([...choices, ...set])].map((name) => `<button type="button" class="pw-chip ${set.has(name) ? "on" : ""} ${suggested.includes(name) ? "sug" : ""}" data-chip="${esc(id)}" data-circle="${esc(name)}" aria-pressed="${set.has(name)}">${set.has(name) ? "✓ " : ""}${esc(name)}${suggested.includes(name) && !set.has(name) ? " · suggested" : ""}</button>`).join("")
			+ newCircleField(id);
	}

	/** The field for a new circle at the end of the chips, the same as on a person's page: Enter adds it. */
	const newCircleField = (id) => `<input class="pp-newcircle" data-new-for="${esc(id)}" placeholder="+ New circle" aria-label="Add a new circle" autocomplete="off" maxlength="200">`;

	function barsHtml(years, color, range) {
		const bars = yearBars(years, range);
		const max = Math.max(1, ...bars.map((bar) => bar.count));
		return `<div class="pw-bars">${bars.map((bar) => `<i title="${bar.year} · ${fmt(bar.count)} ${bar.count === 1 ? "photo" : "photos"}" style="height:${bar.count ? Math.max(8, (bar.count / max) * 100) : 3}%;background:${bar.count ? color : "var(--line-2)"}"></i>`).join("")}</div>`
			+ (bars.length ? `<div class="pw-axis"><span>${bars[0].year}</span><span>${bars.at(-1).year}</span></div>` : "");
	}

	function groupHtml(task) {
		const circle = task.circle;
		const named = namedMembers(circle, data);
		const unnamed = unnamedMembers(circle);
		const picked = picks.get(task.id) ?? defaultPicks(circle, data);
		picks.set(task.id, picked);
		const suggested = suggestedCircles(circle, data, circlesOf);
		const choices = circleChoices(ownCircles(), suggested);
		const already = new Map();
		for (const member of named) for (const name of circlesOf(member.personId)) already.set(name, (already.get(name) ?? 0) + 1);
		const alreadyText = [...already].sort((a, b) => b[1] - a[1]).slice(0, 2).map(([name, n]) => `${n} of ${named.length} are in “${name}”`).join("; ");
		const why = [`In ${fmt(circle.moments)} photos together${circle.firstYear ? `, ${yearsText(circle.firstYear, circle.lastYear)}` : ""}.`,
			circle.oneDay ? `Most of them are from one day, ${circle.oneDay}: maybe a party or a wedding, not a circle.` : "",
			unnamed.length ? `${fmt(unnamed.length)} ${unnamed.length === 1 ? "face has" : "faces have"} no name yet.` : "", alreadyText ? `${alreadyText}.` : "", "Collages are not counted."].filter(Boolean).join(" ");
		const rel = relation.get(task.id) ?? "";
		const relHtml = meId() ? `<span class="pw-rel"><span class="pp-note">Their relation to you</span>${RELATIONS.map(([key, word]) => `<button type="button" class="pw-chip sm ${rel === key ? "on" : ""}" data-relation="${esc(task.id)}" data-kind="${key}" aria-pressed="${rel === key}">${word}</button>`).join("")}</span>` : "";
		const count = named.filter((member) => picked.has(member.personId)).length;
		return `<div class="pw-top"><div><h2>${esc(labels[circle.index].label)}</h2><p class="pw-why">${esc(why)}</p></div><span class="pw-strength ${esc(circle.strength)}"><b>${STRENGTH_WORDS[circle.strength] ?? ""}</b><small>${Math.round((circle.share ?? 0) * 100)}% of their photos with others are with each other</small></span></div>`
			+ `<div class="pw-put"><span class="pw-putl">Put them in</span>${chipsHtml(task.id, choices, suggested)}${relHtml}</div>`
			+ `<div class="pw-years"><div class="pw-yh"><b>When they were together</b></div>${barsHtml(circle.years, colorOf(circle.index))}</div>`
			+ `<div class="pw-sel"><b>${fmt(count)} of ${fmt(named.length)} picked</b><span class="pp-note">Click or drag to include or exclude people. Faded people are in this group’s photos only once or twice.</span><span class="spacer"></span><button type="button" class="linkbtn" data-all="${esc(task.id)}">Pick all</button><button type="button" class="linkbtn" data-none="${esc(task.id)}">Pick none</button></div>`
			+ `<div class="pw-people" data-pickset="${esc(task.id)}">${named.map((member) => personCard(member, picked.has(member.personId))).join("")}${unnamed.map((member) => unnamedCard(member)).join("")}</div>`
			+ footer(task.id, putText(count, [...chosen.get(task.id)]), count && chosen.get(task.id).size ? "" : "disabled", true);
	}

	function personCard(member, on) {
		const tags = circlesOf(member.personId).map((name) => `<span class="pw-tag">${esc(name)}</span>`).join("");
		return `<button type="button" class="pw-person ${on ? "sel" : ""}" data-face="${esc(member.personId)}" aria-pressed="${on}">${pictures.avatar(index.get(member.personId) ?? { name: "?" }, 2.5)}`
			+ `<span class="pw-pt"><b>${esc(nameOf(member.personId))}</b><small>${fmt(member.moments)} ${member.moments === 1 ? "photo" : "photos"}${member.firstYear ? ` · ${yearsText(member.firstYear, member.lastYear)}` : ""}</small><span class="pw-tags">${tags}</span></span><span class="pw-ck" aria-hidden="true">✓</span></button>`;
	}

	function unnamedCard(member) {
		const node = nodes.get(member.key);
		return `<button type="button" class="pw-person unk" data-name-group="${esc(node?.groupId ?? "")}"><span class="pp-av" style="--pp-size:2.5rem">${pictures.faceImage(node?.coverFaceId ?? node?.groupId ?? "")}</span><span class="pw-pt"><b>Not named yet</b><small>${fmt(member.moments)} ${member.moments === 1 ? "photo" : "photos"} · name them</small></span></button>`;
	}

	function splitHtml(task) {
		const circle = task.circle;
		const [a, b] = circle.periods;
		const both = a.keys.filter((key) => b.keys.includes(key));
		const suggested = suggestedCircles(circle, data, circlesOf);
		const choices = circleChoices(ownCircles(), suggested);
		const period = (part, at) => {
			const id = `${task.id}|${at}`;
			const years = Object.fromEntries(Object.entries(circle.years ?? {}).filter(([year]) => Number(year) >= part.firstYear && Number(year) <= part.lastYear));
			return `<div class="pw-part"><div class="pw-ph"><span class="dot" style="background:${colorOf(circle.index + at)}"></span><b>${yearsText(part.firstYear, part.lastYear)}</b><span class="pp-note">${fmt(part.moments)} photos together</span></div>`
				+ barsHtml(years, colorOf(circle.index + at), { from: a.firstYear, to: b.lastYear })
				+ `<div class="pw-pfaces">${part.keys.map((key) => `<span class="pw-pf ${both.includes(key) ? "both" : ""}">${faceOf(key, 2.6)}<small>${esc(personOf(key) ? shortOf(personOf(key)) : "Not named")}</small></span>`).join("")}</div>`
				+ `<div class="pw-put">${chipsHtml(id, choices, at === 0 ? suggested : [])}</div></div>`;
		};
		const ready = [0, 1].every((at) => chosen.get(`${task.id}|${at}`)?.size);
		return `<h2>One group or two?</h2><p class="pw-why">${esc(labels[circle.index].label)}: these people are in photos together in two periods, with a gap from ${a.lastYear + 1} to ${b.firstYear - 1}. Only some are in both. It may be one circle that met again, or two circles. Choose circles for each period; people in both go in both.</p>`
			+ `<div class="pw-split">${period(a, 0)}${period(b, 1)}</div>`
			+ (both.length ? `<p class="pw-both">${both.map((key) => faceOf(key, 1.6)).join("")} <span><b>In both periods:</b> ${esc(both.map((key) => (personOf(key) ? shortOf(personOf(key)) : "a face")).join(", "))}. They will be in the circles of both.</span></p>` : "")
			+ footer(task.id, "Put each period in its circles", ready ? "" : "disabled", false, `<button type="button" class="btn" data-one="${esc(groupId(circle))}">It is one group</button>`);
	}

	function bridgeHtml(task) {
		const personId = personOf(task.bridge.key);
		const now = circlesOf(personId);
		const groups = task.bridge.links.map((link) => data.circles[link.circle]).filter(Boolean);
		const suggested = [...new Set(groups.flatMap((circle) => suggestedCircles(circle, data, circlesOf)))];
		const missingSuggested = suggested.filter((name) => !now.includes(name));
		if (!bridgeTouched.has(task.id)) chosen.set(task.id, new Set(missingSuggested));
		const choices = circleChoices(ownCircles(), suggested).filter((name) => !now.includes(name));
		const rows = task.bridge.links.map((link) => {
			const circle = data.circles[link.circle];
			if (!circle) return "";
			const gId = `group:${groupId(circle)}`;
			const groupCircles = suggestedCircles(circle, data, circlesOf);
			const sortedGroup = isSorted(circle, data, circlesOf);
			const tagsHtml = groupCircles.map((name) => `<span class="pw-tag">${esc(name)}</span>`).join("");
			const sortLink = sortedGroup ? "" : `<button type="button" class="linkbtn" data-task="${esc(gId)}">Sort group first →</button>`;
			const facesHtmlStr = circle.keys.filter((key) => key !== task.bridge.key).slice(0, 6).map((key) => {
				const pid = personOf(key);
				if (pid) {
					const pname = nameOf(pid);
					return `<button type="button" class="pw-lf-btn" data-task="${esc(gId)}" title="${esc(pname)} — open group" aria-label="${esc(pname)}">${faceOf(key, 1.6)}</button>`;
				}
				const gid = nodes.get(key)?.groupId ?? key.slice(6);
				return `<button type="button" class="pw-lf-btn" data-name-group="${esc(gid)}" title="Not named yet — click to name" aria-label="Name this face">${faceOf(key, 1.6)}</button>`;
			}).join("");
			return `<div class="pw-link"><span class="dot" style="background:${colorOf(circle.index)}"></span><button type="button" class="linkbtn pw-link-name" data-task="${esc(gId)}"><b>${esc(labels[circle.index].label)}</b></button><span class="pp-note">${fmt(link.moments)} photos with them${link.firstYear ? ` · ${yearsText(link.firstYear, link.lastYear)}` : ""}</span>${tagsHtml}${sortLink}<span class="pw-lf">${facesHtmlStr}</span></div>`;
		}).join("");
		const pickedCircles = [...chosen.get(task.id)];
		const primaryLabel = pickedCircles.length > 0
			? `Put ${nameOf(personId)} in ${listText(pickedCircles)}`
			: "Select circles above";
		return `<div class="pw-top"><div><h2>${pictures.avatar(index.get(personId) ?? { name: "?" }, 2.5)} ${esc(nameOf(personId))}</h2><p class="pw-why">${esc(shortOf(personId))} is often in photos with ${task.bridge.links.length} groups, each in its own years. A person can be in many circles: choose all that fit.${now.length ? ` Now in: ${now.join(", ")}.` : ""}</p></div></div>`
			+ `<div class="pw-links">${rows}</div><div class="pw-put"><span class="pw-putl">Put ${esc(shortOf(personId))} in</span>${chipsHtml(task.id, choices, missingSuggested)}</div>`
			+ footer(task.id, primaryLabel, pickedCircles.length ? "" : "disabled");
	}

	function footer(taskId, primary, disabled, notGroup = false, extra = "", primaryAttr = `data-apply="${esc(taskId)}"`) {
		return `<div class="pw-foot"><span class="pp-note">Each answer can be undone.</span><span class="spacer"></span>${extra}${notGroup ? `<button type="button" class="btn" data-aside="${esc(taskId)}">Not a group</button>` : ""}<button type="button" class="btn" data-aside="${esc(taskId)}">Skip for now</button>${primary ? `<button type="button" class="btn primary" ${primaryAttr} ${disabled}>${esc(primary)}</button>` : ""}</div>`;
	}

	// ---------- Seasons ----------
	function seasonsHtml() {
		const view = seasonLanes(data, index.all(), circlesOf);
		if (view.lanes.length === 0) return '<p class="pp-wait">These photos have no dates yet.</p>';
		const span = Math.max(1, view.last - view.first + 1);
		const x = (year) => ((year - view.first) / span) * 100;
		const filters = [["all", "All"], ...CIRCLES.map((name) => [name, name]), ["other", "Other circles"], ["found", "Not sorted yet"]];
		const shown = view.lanes.filter((lane) => laneFilter === "all" || (laneFilter === "found" ? lane.kind === "found" : laneFilter === "other" ? lane.kind === "circle" && !CIRCLES.includes(lane.name) : lane.name === laneFilter));
		const ticks = [];
		for (let year = view.first; year <= view.last; year++) if (year === view.first || year === view.last || year % 5 === 0) ticks.push(`<span style="left:${x(year + 0.5)}%">’${String(year).slice(2)}</span>`);
		const lanes = shown.map((lane) => {
			const found = lane.kind === "found";
			const color = found ? colorOf(lane.circle.index) : laneColor(lane.name);
			const title = found ? labels[lane.circle.index].label : lane.name;
			const bands = lane.bands.map((band, at) => `<div class="pw-band ${found ? "sug" : ""}" style="left:${x(band.first)}%;width:${x(band.last + 1) - x(band.first)}%;--c:${color}">`
				+ band.keys.slice(0, FACES_IN_BAND).map((key) => (personOf(key) ? `<button type="button" class="pw-bf ${seasonPicks.has(personOf(key)) ? "on" : ""}" data-season-pick="${esc(personOf(key))}" aria-pressed="${seasonPicks.has(personOf(key))}" aria-label="${esc(nameOf(personOf(key)))}">${faceOf(key, 1.75)}</button>` : `<button type="button" class="pw-bf unk" data-name-group="${esc(nodes.get(key)?.groupId ?? "")}" aria-label="Not named yet">${faceOf(key, 1.75)}</button>`)).join("")
				+ `<button type="button" class="pw-bt" data-band="${esc(lane.id)}|${at}" title="${esc(bandText(band))}">${esc(bandText(band))}</button></div>`).join("");
			return `<div class="pw-lane ${found ? "found" : ""}"><div class="pw-ln"><b>${esc(title)}</b>${found ? '<span class="pp-note">suggested · pick a circle for them</span>' : `<span class="pw-tag">${CIRCLES.includes(lane.name) ? lane.name : "Your circle"}</span>`}</div><div class="pw-track">${bands}</div></div>`;
		}).join("");
		return `<div class="pw-sbar"><div class="hscroll-wrap pw-sseg-wrap" data-key="pw-sbar-seg"><span class="seg" role="group" aria-label="Which lanes">${filters.map(([key, label]) => `<button type="button" data-lanes="${esc(key)}" class="${laneFilter === key ? "on" : ""}" aria-pressed="${laneFilter === key}">${label}</button>`).join("")}</span></div><span class="pp-note">Click faces in any lane to pick them, or a band’s line to pick all its people. Dashed bands are groups found in the photos.</span></div>`
			+ `<div class="hscroll-wrap pw-lanes-wrap" data-key="pw-lanes-wrap"><div class="pw-lanes-scroll"><div class="pw-lanes"><div class="pw-ticks">${ticks.join("")}</div>${lanes || '<p class="pp-note">No lanes here.</p>'}</div></div></div>${trayHtml()}`;
	}

	/** "6 people · 2009–2015", with the faces not named yet: "1 person, 3 not named · 2016–2020". */
	function bandText(band) {
		const named = band.personIds.length;
		const unnamed = band.keys.length - named;
		const who = `${named === 1 ? "1 person" : `${fmt(named)} people`}${unnamed ? `, ${fmt(unnamed)} not named` : ""}`;
		return `${who} · ${yearsText(band.first, band.last)}`;
	}

	function laneColor(name) {
		const at = CIRCLES.indexOf(name);
		return at === 0 ? "#b08a3e" : at === 1 ? "#5f7f64" : at === 2 ? "#4f6f8f" : "#7d5e86";
	}

	function trayHtml() {
		if (seasonPicks.size === 0) return "";
		const ids = [...seasonPicks];
		const one = ids.length === 1 ? ` · in ${circlesOf(ids[0]).join(", ") || "no circle yet"}` : "";
		const choices = circleChoices(ownCircles(), []);
		return `<div class="pw-tray"><span class="pw-tf">${ids.slice(0, 8).map((id) => pictures.avatar(index.get(id) ?? { name: "?" }, 1.6)).join("")}</span><b>${ids.length === 1 ? esc(nameOf(ids[0])) : `${fmt(ids.length)} people picked`}</b><span class="pw-tn">${esc(one)}</span><span class="spacer"></span>`
			+ choices.map((name) => `<button type="button" class="btn" data-season-put="${esc(name)}">${esc(name)}</button>`).join("")
			+ newCircleField("season") + '<button type="button" class="btn" data-season-clear>Clear</button></div>';
	}

	// ---------- Answers ----------
	function setAside(taskId) {
		rememberTransition(taskId, { stayIfActive: false });
		aside.add(taskId);
		writeJson(ASIDE_KEY, [...aside]);
		render();
	}

	/** Puts people in circles (and gives them a relation to the user) as one answer that can be undone. */
	async function putIn(personIds, circles, kind, message, onUndo = null) {
		if (busy || personIds.length === 0 || circles.length === 0) return false;
		busy = true;
		const group = people.newGroup();
		try {
			for (const id of personIds) {
				const next = withCircles(circlesOf(id), circles);
				if (next.length !== circlesOf(id).length) await people.update(id, { circles: next }, "people_page", group);
				if (kind && meId() && !index.get(id)?.relationToMe?.kind) await people.addLink(id, meId(), kind, "circle_offer", "people_page", group);
			}
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
			busy = false;
			return false;
		}
		busy = false;
		env.say(message, async () => {
			onUndo?.();
			await people.undoGroup(group);
			await index.load();
			load();
		});
		await index.load();
		return true;
	}

	const listText = (names) => (names.length === 1 ? names[0] : `${names.slice(0, -1).join(", ")} and ${names.at(-1)}`);

	/** The picked photos are collages, or are not: one answer for all of them that can be undone. */
	async function answerCollages(collage, explicitIds = null) {
		const ids = explicitIds ? [...explicitIds] : [...(picks.get("collages") ?? [])];
		if (ids.length === 0) return false;
		try {
			const result = collage ? await people.setCollages(ids, true, "people_page") : await people.setNotCollages(ids, "people_page");
			const photos = `${fmt(ids.length)} ${ids.length === 1 ? "photo" : "photos"}`;
			env.say(collage ? `${photos} marked as ${ids.length === 1 ? "a collage" : "collages"}` : `${photos} marked as not ${ids.length === 1 ? "a collage" : "collages"}`, async () => {
				await people.undo(result.changeSetId, "people_page");
				load();
			});
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
			return false;
		}
		picks.delete("collages");
		return true;
	}

	/** Marks picked photos as collages and clears the remaining unpicked photos in one batch with combined Undo. */
	async function resolveCollages() {
		const photos = data?.maybeCollages?.photos ?? [];
		const pickedSet = picks.get("collages") ?? new Set();
		const pickedIds = photos.map((photo) => photo.minnexItemId).filter((id) => pickedSet.has(id));
		const unpickedIds = photos.map((photo) => photo.minnexItemId).filter((id) => !pickedSet.has(id));
		if (pickedIds.length === 0 || unpickedIds.length === 0) return false;
		const changeSets = [];
		try {
			const marked = await people.setCollages(pickedIds, true, "people_page");
			if (marked?.changeSetId) changeSets.push(marked.changeSetId);
			const cleared = await people.setNotCollages(unpickedIds, "people_page");
			if (cleared?.changeSetId) changeSets.push(cleared.changeSetId);
			env.say(`${fmt(pickedIds.length)} marked as ${pickedIds.length === 1 ? "a collage" : "collages"}, ${fmt(unpickedIds.length)} cleared`, async () => {
				for (const changeSetId of [...changeSets].reverse()) {
					await people.undo(changeSetId, "people_page");
				}
				picks.delete("collages");
				load();
			});
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
			if (changeSets.length > 0) {
				picks.delete("collages");
				load();
			}
			return false;
		}
		picks.delete("collages");
		return true;
	}

	async function apply(taskId) {
		const task = tasks().find((entry) => entry.id === taskId);
		if (!task) return;
		rememberTransition(taskId, { stayIfActive: task.kind === "collages" });
		if (task.kind === "collages") {
			if (!await answerCollages(true)) {
				pendingSelect = null;
				return;
			}
		} else if (task.kind === "split") {
			const [a, b] = task.circle.periods;
			const first = [...chosen.get(`${taskId}|0`)];
			const second = [...chosen.get(`${taskId}|1`)];
			const people0 = a.keys.map(personOf).filter((id) => id && id !== meId());
			const people1 = b.keys.map(personOf).filter((id) => id && id !== meId());
			if (!await putIn(people0, first, null, `${fmt(people0.length)} people put in ${listText(first)}`)) {
				pendingSelect = null;
				return;
			}
			if (!await putIn(people1, second, null, `${fmt(people1.length)} people put in ${listText(second)}`)) {
				pendingSelect = null;
				return;
			}
		} else if (task.kind === "bridge") {
			const personId = personOf(task.bridge.key);
			const circles = [...chosen.get(taskId)];
			const undoBridge = () => {
				answered.delete(taskId);
				writeJson(ANSWERED_KEY, [...answered]);
			};
			if (!await putIn([personId], circles, null, `${nameOf(personId)} put in ${listText(circles)}`, undoBridge)) {
				pendingSelect = null;
				return;
			}
			answered.add(taskId);
			writeJson(ANSWERED_KEY, [...answered]);
		} else if (task.kind === "group") {
			const picked = [...(picks.get(taskId) ?? [])];
			const circles = [...chosen.get(taskId)];
			if (!await putIn(picked, circles, relation.get(taskId), `${picked.length === 1 ? nameOf(picked[0]) : `${fmt(picked.length)} people`} put in ${listText(circles)}`)) {
				pendingSelect = null;
				return;
			}
		}
		load();
	}

	// ---------- Clicks ----------
	/** A new circle typed at the end of the chips is chosen there; in the Seasons tray the people picked are put in it. */
	async function addCircle(forId, name) {
		const typed = name.trim();
		if (!typed) return;
		// A name like a circle there is already is that circle.
		const value = [...ownCircles(), ...CIRCLES].find((circle) => circle.toLowerCase() === typed.toLowerCase()) ?? typed;
		if (forId !== "season") {
			if (forId.startsWith("bridge:")) bridgeTouched.add(forId);
			chosen.get(forId)?.add(value);
			return render();
		}
		const ids = [...seasonPicks];
		if (await putIn(ids, [value], null, `${ids.length === 1 ? nameOf(ids[0]) : `${fmt(ids.length)} people`} put in ${value}`)) {
			seasonPicks.clear();
			load();
		}
	}

	el.addEventListener("change", (event) => {
		if (event.target.matches("[data-new-for]")) {
			const value = event.target.value;
			event.target.value = "";
			addCircle(event.target.dataset.newFor, value);
			return;
		}
		if (!event.target.matches("[data-camera]")) return;
		cameraOnly = event.target.checked;
		viewPrefs.set(CAMERA_PREF, cameraOnly);
		viewPrefs.flush();
		load();
	});

	el.addEventListener("click", async (event) => {
		const button = event.target.closest("button");
		if (!button || button.disabled) return;
		const d = button.dataset;
		if (d.mode) {
			mode = d.mode;
			viewPrefs.set(MODE_PREF, mode);
			viewPrefs.flush();
			render();
			if (mode === "untangle" || mode === "seasons") load();
		} else if (d.task) {
			if (aside.delete(d.task)) writeJson(ASIDE_KEY, [...aside]);
			pendingSelect = null;
			selected = d.task;
			render();
		} else if (d.nameGroup) {
			const groupIdNamed = d.nameGroup;
			openReviewFacesModal({
				groupId: groupIdNamed,
				env,
				onClosed: (changed) => {
					if (!changed) return;
					if (selected === "faces") rememberTransition("faces", { stayIfActive: true });
					facesHandled.add(groupIdNamed);
					writeJson(FACES_HANDLED_KEY, [...facesHandled]);
					load();
				},
			});
		} else if (d.skipFace) {
			rememberTransition("faces", { stayIfActive: true });
			facesHandled.add(d.skipFace);
			writeJson(FACES_HANDLED_KEY, [...facesHandled]);
			render();
		} else if (d.openPhoto) {
			openPhotoFaces(context, d.openPhoto, { allowNamed: true, onClosed: (didChange) => { if (didChange) load(); } });
		} else if (d.face && button.closest('[data-pickset="collages"]') && !event.target.closest(".pw-mark") && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
			const list = button.closest("[data-pickset]");
			context.openPhoto(d.face, { sequence: pickOrder(list) });
		} else if (d.face && button.closest("[data-pickset]")) {
			pickClick(button, event);
		} else if (d.resolveCollages !== undefined) {
			rememberTransition("collages", { stayIfActive: true });
			if (await resolveCollages()) load();
			else pendingSelect = null;
		} else if (d.notCollages !== undefined) {
			rememberTransition("collages", { stayIfActive: true });
			if (await answerCollages(false)) load();
			else pendingSelect = null;
		} else if (d.noneCollages !== undefined) {
			const ids = (data?.maybeCollages?.photos ?? []).map((photo) => photo.minnexItemId).filter(Boolean);
			rememberTransition("collages", { stayIfActive: true });
			if (await answerCollages(false, ids)) load();
			else pendingSelect = null;
		} else if (d.suggested === "collages") {
			picks.set("collages", new Set((data?.maybeCollages?.photos ?? []).filter((photo) => photo.suggested).map((photo) => photo.minnexItemId)));
			render();
		} else if (d.chip) {
			if (d.chip.startsWith("bridge:")) bridgeTouched.add(d.chip);
			const set = chosen.get(d.chip);
			set.has(d.circle) ? set.delete(d.circle) : set.add(d.circle);
			render();
		} else if (d.relation) {
			relation.set(d.relation, relation.get(d.relation) === d.kind ? "" : d.kind);
			render();
		} else if (d.all || d.none) {
			const list = el.querySelector(`[data-pickset="${CSS.escape(d.all ?? d.none)}"]`);
			if (list) picks.set(list.dataset.pickset, new Set(d.all ? pickOrder(list) : []));
			render();
		} else if (d.aside) {
			setAside(d.aside);
		} else if (d.act === "more-faces") {
			const nextBatch = recurringFaces(data, MOST_RECURRING, facesHandled).map((node) => node.groupId);
			if (nextBatch.length > 0) {
				facesCohort = nextBatch;
				writeJson(FACES_COHORT_KEY, facesCohort);
				aside.delete("faces");
				writeJson(ASIDE_KEY, [...aside]);
				pendingSelect = null;
				selected = "faces";
				render();
			}
		} else if (d.act === "unaside") {
			aside.clear();
			writeJson(ASIDE_KEY, []);
			render();
		} else if (d.one) {
			aside.add(`split:${d.one}`);
			writeJson(ASIDE_KEY, [...aside]);
			pendingSelect = null;
			selected = `group:${d.one}`;
			render();
		} else if (d.apply) {
			apply(d.apply);
		} else if (d.lanes) {
			laneFilter = d.lanes;
			render();
		} else if (d.seasonPick) {
			seasonPicks.has(d.seasonPick) ? seasonPicks.delete(d.seasonPick) : seasonPicks.add(d.seasonPick);
			render();
		} else if (d.band) {
			const [laneId, at] = [d.band.slice(0, d.band.lastIndexOf("|")), Number(d.band.slice(d.band.lastIndexOf("|") + 1))];
			const lane = seasonLanes(data, index.all(), circlesOf).lanes.find((entry) => entry.id === laneId);
			for (const id of lane?.bands[at]?.personIds ?? []) if (id !== meId()) seasonPicks.add(id);
			render();
		} else if (d.seasonPut !== undefined) {
			const name = d.seasonPut;
			const ids = [...seasonPicks];
			if (await putIn(ids, [name], null, `${ids.length === 1 ? nameOf(ids[0]) : `${fmt(ids.length)} people`} put in ${name}`)) {
				seasonPicks.clear();
				load();
			}
		} else if (d.seasonClear !== undefined) {
			seasonPicks.clear();
			render();
		}
	});

	function setMode(nextMode) {
		if (!validMode(nextMode) || nextMode === mode) return Promise.resolve();
		mode = nextMode;
		if (data) render();
		if (!data || mode === "untangle" || mode === "seasons") return load();
		return Promise.resolve();
	}

	return {
		el,
		load,
		setMode,
		destroy() {
			destroyed = true;
			stopSweeps();
			destroyHorizontalScrolls(el);
			document.removeEventListener("keydown", onKey);
			network.destroy();
			el.remove();
		},
	};
}

