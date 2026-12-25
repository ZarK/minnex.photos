// The Tidy overview: Where, When, Who, and Clutter (plus Rough sort when undated scans or queued shares wait).
// Drawn at once; each room's count and cover arrive independently.
import { withBasePath } from "../engine/base-path.mjs";
import { createPeople } from "../engine/people.mjs";
import { personOf, workList } from "../people/with-model.mjs";
import { esc, fmt } from "../ui/format.mjs";

/** The rooms in order. Rough sort stays hidden until undated scans or manually queued photos wait. */
export const OVERVIEW_ROOMS = [
	{ key: "where", title: "Where", path: "where" },
	{ key: "when", title: "When", path: "when" },
	{ key: "who", title: "Who", href: "/people/with?mode=untangle" },
	{ key: "scans", title: "Rough sort", path: "rough-sort", hidden: true },
	{ key: "out", title: "Clutter", path: "clutter" },
];

const plural = (n, one, many) => (n === 1 ? one : many);

/**
 * @param {HTMLElement} el
 * @param {object} app  the section's shared parts (tidy-page.mjs)
 */
export function mountOverview(el, app) {
	const { tidy, engine } = app;
	const peopleClient = engine?.client ? createPeople(engine.client) : null;
	let generation = 0;
	/** The photos each cover was last drawn from: the same photos are not asked for again. */
	const drawn = new Map();
	/** Latest loaded item count per room; null before first answer. */
	const roomCounts = { where: null, when: null, who: null, scans: null, out: null };

	el.innerHTML = `<header class="td-head"><h1>Tidy</h1><p class="td-sub">Fix missing dates and places, untangle social circles, or hide screenshots, social media saves, and clutter from your main library.</p></header><div class="td-imp-status" data-import-status hidden></div><div class="td-rooms">${OVERVIEW_ROOMS.map((room) => card(room)).join("")}</div>`;

	function updateImportStatus() {
		const slot = el.querySelector("[data-import-status]");
		if (!slot) return;
		const active = Boolean(app.context?.importWatch?.isActive?.());
		const counts = Object.values(roomCounts);
		const anyKnown = counts.some((value) => value !== null);
		const allZero = counts.every((value) => value === null || value === 0);
		const show = active && anyKnown && allZero;
		slot.hidden = !show;
		slot.innerHTML = show
			? '<p class="imp-shim-note" role="status">Import in progress. Tidy suggestions appear here as dates, locations, and clutter checks finish. <button type="button" class="linkbtn" data-open-activity>Open Activity</button></p>'
			: "";
	}

	function card(room) {
		const target = room.href ?? `/tidy/${room.path}`;
		const inner = `<span class="td-cover" data-cover="${room.key}"></span>`
			+ `<span class="td-rt">${esc(room.title)}</span><span class="td-rs" data-line="${room.key}"><span class="td-ph" aria-hidden="true"></span></span>`;
		return `<a class="td-room" href="${esc(withBasePath(target))}" data-go="${esc(target)}"${room.hidden ? " hidden" : ""}>${inner}</a>`;
	}

	const line = (key) => el.querySelector(`[data-line="${key}"]`);
	const cover = (key) => el.querySelector(`[data-cover="${key}"]`);

	/** One summary block under a room's title: bold count + detail, or a quiet line when nothing waits. */
	function setLine(key, count, rest, quiet, sub = "") {
		const subHtml = sub ? `<span class="td-rs-sub">${esc(sub)}</span>` : "";
		const target = line(key);
		target.innerHTML = count > 0
			? `<span class="td-rs-main"><b>${fmt(count)}</b> ${esc(rest)}</span>${subHtml}`
			: `<span class="td-rs-main">${esc(quiet)}</span>${subHtml}`;
		target?.closest?.(".td-room")?.classList?.toggle("is-empty", count === 0);
	}

	/** A cover of up to four of the best photos among `ids`; sensitive ones never appear. */
	async function setCover(key, ids, run) {
		const wanted = ids.join(",");
		if (ids.length === 0 || drawn.get(key) === wanted) return;
		try {
			const { tiles } = await engine.library.picks({ view: { scope: { minnexItemIds: ids } }, n: 4 });
			if (run !== generation || tiles.length === 0) return;
			drawn.set(key, wanted);
			const target = cover(key);
			const sig = tiles.map((tile) => tile.thumbnailUrl).join("|");
			if (target.dataset.coverSig === sig) return;
			target.dataset.coverSig = sig;
			target.className = `td-cover n${tiles.length}`;
			target.innerHTML = tiles.map((tile) => `<img src="${esc(tile.thumbnailUrl)}" alt="" loading="lazy" decoding="async">`).join("");
		} catch {
			// A room without a cover still opens.
		}
	}

	/** Draws up to four face crops into a room's cover without redundant DOM churn. */
	function setFaceCover(key, urls) {
		const target = cover(key);
		if (!target || urls.length === 0) return;
		const sig = urls.join("|");
		if (target.dataset?.coverSig === sig) return;
		if (target.dataset) target.dataset.coverSig = sig;
		target.className = `td-cover n${urls.length}`;
		target.innerHTML = urls.map((url) => `<img src="${esc(url)}" alt="" loading="lazy" decoding="async">`).join("");
	}

	const failed = (key) => {
		line(key).innerHTML = 'Could not be read. <button type="button" class="linkbtn" data-retry>Try again</button>';
	};

	/** Whether the engine is still working out a room's first list: its line says so, and fills in by itself. */
	const working = (key, answer) => {
		if (answer.working) line(key).textContent = "Analyzing…";
		return Boolean(answer.working);
	};

	const loaders = {
		async where(run) {
			const answer = await tidy.needs("place", { order: "easiest", limit: 6, from: "camera", surface: "tidy:overview:place" });
			if (run !== generation || working("where", answer)) return;
			const c = answer.counts;
			roomCounts.where = c.photos ?? 0;
			updateImportStatus();
			const sub = c.moments > 0 ? `${fmt(c.moments)} ${plural(c.moments, "group", "groups")} with nearby GPS photos` : "";
			setLine("where", c.photos, `${plural(c.photos, "photo", "photos")} missing a location`, "No missing locations with nearby GPS", sub);
			setCover("where", (answer.moments ?? []).flatMap((m) => m.minnexItemIds).slice(0, 60), run);
		},
		async when(run) {
			const answer = await tidy.needs("time", { limit: 8, from: "camera", surface: "tidy:overview:time" });
			if (run !== generation || working("when", answer)) return;
			const c = answer.counts;
			roomCounts.when = c.waiting ?? 0;
			updateImportStatus();
			const parts = [
				c.onlyTheDate > 0 ? `${fmt(c.onlyTheDate)} date-only` : "",
				c.dateFromTheFile > 0 ? `${fmt(c.dateFromTheFile)} from file timestamp` : "",
			].filter(Boolean);
			setLine("when", c.waiting, `${plural(c.waiting, "photo", "photos")} with an approximate date`, "No approximate dates to refine", parts.join(" · "));
			setCover("when", (answer.days ?? []).flatMap((d) => [...d.onlyTheDate, ...d.dateFromTheFile]).slice(0, 60), run);
		},
		async who(run) {
			if (!peopleClient) {
				roomCounts.who = 0;
				updateImportStatus();
				setLine("who", 0, "", "No social circles to untangle yet");
				return;
			}
			const [circlesData, listData] = await Promise.all([
				peopleClient.circles("untangle", { cameraOnly: false }),
				peopleClient.list({ group: "everyone", offset: 0, limit: 500 }, "tidy:overview:who"),
			]);
			if (run !== generation) return;
			if (!circlesData || (circlesData.nodes?.length ?? 0) < 3 || (circlesData.circles?.length ?? 0) === 0) {
				roomCounts.who = 0;
				updateImportStatus();
				setLine("who", 0, "", "No social circles to untangle yet");
				return;
			}
			const persons = listData?.people ?? listData?.persons ?? [];
			const circlesMap = new Map(persons.map((p) => [p.id, p.circles ?? []]));
			const byId = new Map(persons.map((p) => [p.id, p]));
			const tasks = workList(circlesData, { circlesOf: (id) => circlesMap.get(id) ?? [] });
			const pending = tasks.filter((t) => !t.sorted);
			const groups = pending.filter((t) => t.kind === "group");
			const facesTask = pending.find((t) => t.kind === "faces");
			const recurringCount = circlesData.recurringUnnamedTotal ?? facesTask?.faces?.length ?? 0;
			const collagesCount = pending.some((t) => t.kind === "collages") ? (circlesData.maybeCollages?.total ?? 0) : 0;
			const bridgesCount = pending.filter((t) => t.kind === "bridge").length;
			roomCounts.who = pending.length;
			updateImportStatus();
			if (pending.length === 0) {
				const totalCircles = (circlesData.circles ?? []).filter((c) => c.rule !== "unnamed").length;
				setLine("who", 0, "", "Social circles organized", totalCircles > 0 ? `${fmt(totalCircles)} ${plural(totalCircles, "circle", "circles")}` : "");
			} else {
				const subParts = [
					recurringCount > 0 ? `${fmt(recurringCount)} recurring ${plural(recurringCount, "face", "faces")} to name` : "",
					collagesCount > 0 ? `${fmt(collagesCount)} possible ${plural(collagesCount, "collage", "collages")}` : "",
					bridgesCount > 0 ? `${fmt(bridgesCount)} ${plural(bridgesCount, "person", "people")} linking groups` : "",
				].filter(Boolean);
				if (groups.length > 0) {
					setLine("who", groups.length, `${plural(groups.length, "social circle", "social circles")} to organize`, "Social circles organized", subParts.join(" · "));
				} else {
					setLine("who", pending.length, `circle ${plural(pending.length, "detail", "details")} to review`, "Social circles organized", subParts.join(" · "));
				}
			}
			const seenPeople = new Set();
			const faceUrls = [];
			const addPersonFace = (personId) => {
				if (!personId || faceUrls.length >= 4 || seenPeople.has(personId)) return;
				seenPeople.add(personId);
				const person = byId.get(personId);
				if (!person || person.hidden) return;
				const faceId = person.portrait?.faceId ?? person.coverFaceId;
				if (!faceId) return;
				const url = peopleClient.cropUrl(faceId, 240, person.id);
				if (!faceUrls.includes(url)) faceUrls.push(url);
			};
			const meId = personOf(circlesData.me);
			for (const task of groups) {
				for (const id of task.circle.leadPersonIds ?? []) {
					if (id !== meId) addPersonFace(id);
				}
				for (const member of task.circle.members ?? []) {
					const id = personOf(member.key);
					if (id && id !== meId) addPersonFace(id);
				}
			}
			for (const task of pending) {
				if (task.kind === "bridge") {
					const id = personOf(task.bridge?.key);
					if (id && id !== meId) addPersonFace(id);
				}
			}
			if (faceUrls.length > 0) {
				setFaceCover("who", faceUrls);
			} else if (circlesData.maybeCollages?.photos?.length > 0) {
				setCover("who", circlesData.maybeCollages.photos.map((p) => p.minnexItemId).filter(Boolean).slice(0, 16), run);
			} else if (facesTask?.faces?.length > 0) {
				const unnamedUrls = facesTask.faces
					.map((node) => node.coverFaceId ?? node.groupId)
					.filter(Boolean)
					.slice(0, 4)
					.map((faceId) => peopleClient.cropUrl(faceId, 240));
				if (unnamedUrls.length > 0) setFaceCover("who", unnamedUrls);
			}
		},
		/** The Rough sort tile appears while undated scans or manually queued photos wait. */
		async scans(run) {
			const answer = await tidy.scans({ limit: 1, surface: "tidy:overview:scans" });
			if (run !== generation) return;
			const c = answer.counts;
			const waiting = c.waitingScans ?? 0;
			roomCounts.scans = waiting;
			updateImportStatus();
			const tile = el.querySelector('[data-go="/tidy/rough-sort"]');
			tile.hidden = waiting === 0;
			if (waiting === 0) return;
			setLine("scans", waiting, `${plural(waiting, "photo", "photos")} waiting for a date`, "", "Scans, saved shares, and old photos to date by memory or age");
			setCover("scans", answer.cover ?? [], run);
		},
		async out(run) {
			const answer = await tidy.needs("out", { surface: "tidy:overview:out" });
			// While the engine still builds its view of the library the piles are not counted yet: the line waits.
			if (run !== generation || answer.stale) return;
			const piles = Object.values(answer.piles ?? {});
			const socialApps = answer.socialApps ?? [];
			const otherIds = answer.otherSocial?.minnexItemIds ?? [];
			const union = answer.total ?? (piles.reduce((n, pile) => n + pile.count, 0) + socialApps.reduce((n, app) => n + app.count, 0) + (answer.otherSocial?.count ?? 0));
			roomCounts.out = union;
			updateImportStatus();
			const hiddenNote = answer.leftOut > 0 ? `${fmt(answer.leftOut)} currently hidden from the library` : "";
			setLine("out", union, "screenshots, documents, social media saves, and blurry repeats", "No clutter to review", hiddenNote);
			const coverIds = [
				...piles.flatMap((pile) => pile.minnexItemIds ?? []),
				...socialApps.flatMap((app) => app.minnexItemIds ?? []),
				...otherIds,
			].slice(0, 60);
			setCover("out", coverIds, run);
		},
	};

	/** Reads every count and cover; done when all of them arrived or failed. */
	function load() {
		const run = ++generation;
		const jobs = Object.entries(loaders).map(([key, fn]) => [key, () => fn(run)]);
		return Promise.all(jobs.map(([key, job]) => job().catch((error) => {
			if (error?.name === "AbortError" || run !== generation) return;
			failed(key);
		})));
	}

	el.addEventListener("click", (e) => {
		if (e.target.closest("[data-open-activity]")) app.context.go("/activity");
		else if (e.target.closest("[data-retry]")) load();
	});

	let stopImportWatch = null;

	return {
		show(params, first) {
			if (!stopImportWatch) {
				stopImportWatch = app.context?.importWatch?.subscribe?.(() => updateImportStatus()) ?? null;
			}
			if (first || el.dataset.loaded !== "1") {
				el.dataset.loaded = "1";
				load();
			}
			updateImportStatus();
		},
		hide() {
			stopImportWatch?.();
			stopImportWatch = null;
			generation += 1;
			el.dataset.loaded = "";
		},
		refresh: load,
	};
}
