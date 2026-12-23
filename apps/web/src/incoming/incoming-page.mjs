// The Incoming section (FR-13, FR-02-015): the library filling up, as it happens. It shows one import: what
// was found, read, previewed, analyzed, placed and recognized so far, where the photos come from, and the
// years they belong to, with each photo that arrives flying into its year. Photos appear as they are read;
// nothing waits for the import to end. A photo the engine finds sensitive never shows here. An import that was
// undone, or is being undone, says what became of it and shows nothing of its photos.
import { appUrl } from "../engine/base-path.mjs";
import { createImports } from "../engine/imports.mjs";
import { createLive } from "../shell/live.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { mayDraw } from "../ui/veil.mjs";
import { tilesThatFit, tracksHtml, tracksReadAgainIn } from "./tracks.mjs";
import { animatedOf, dropGap, importLabel, isFinished, leaveAt, levelFor, mergeSummary, periodKey, periodLabel, periodSpan, periodsOf, periodValue, pickImport, settledArrivals, STREAM_MOST, spread, stagesOf, subText, takeArrivals, undoneLine, undoneOrUndoing, weakest } from "./model.mjs";

const SOURCES_SHOWN = 14;
const PILE_MOST = 120;
const WANTED_RETRY_MS = 700;
const WANTED_TRIES = 20;
const rand = (a, b) => a + Math.random() * (b - a);
const rem = () => parseFloat(getComputedStyle(document.documentElement).fontSize);
const dayOf = (capturedAt) => (capturedAt ? Date.parse(`${capturedAt.slice(0, 19)}Z`) / 864e5 : null);
/** No motion: the reader asked for none, or nobody is looking (a page in the background does not animate). */
const still = () => document.hidden || matchMedia("(prefers-reduced-motion: reduce)").matches;

/** Runs `done` when an animation ends, or after its time has passed if the browser never ran it. */
function after(animation, ms, done) {
	let ran = false;
	const once = () => {
		if (ran) return;
		ran = true;
		done();
	};
	animation.onfinish = once;
	setTimeout(once, ms + 250);
}

/**
 * @param {HTMLElement} host
 * @param {object} context  see shell/areas.mjs
 */
export function mount(host, context) {
	const { engine } = context;
	const imports = createImports(engine.client);
	/** The newest imports, each with a summary of where it stands: the whole digest is read for the one shown. */
	let list = [];
	let jobId = null;
	let tallies = null;
	let wanted = null;
	let visible = false;
	/** The newest arrival taken in: what is at or before it is drawn, never animated again. */
	let seq = 0;
	/** The arrivals that are on their way to their year (by sequence number). */
	const onTheWay = new Set();
	/** The arrivals waiting to drop on the pile, one after another. */
	const stream = [];
	let dropTimer = 0;
	const flyTimers = new Set();
	let asked = 0;
	let retry = 0;
	let tries = 0;
	/** The workouts and location histories of the import shown, and the routes already drawn. */
	let tracks = null;
	let tracksTimer = 0;
	const tracksSeen = new Set();
	/** The rows of the periods: period → { el, ts, cnt, labels, cap }. */
	let rows = new Map();
	/** What a row is: a year, a month or a day; the finest whose rows all fit, coarser as the import fills them. */
	let level = "year";
	/** The row a photo lands in, at the level shown. */
	const rowOf = (photo) => rows.get(periodKey(photo, level)) ?? rows.get("none");
	/** How many photos a row's period has so far. */
	const photosOf = (row) => (tallies ? periodValue(tallies, level, row.el.dataset.year)?.photos : 0);
	const keys = { years: null, sources: null, places: null, people: null, stages: null, picker: null, tracks: null };
	const hasShellHeader = typeof context.setHeader === "function";
	const headingHtml = hasShellHeader ? "" : "<h1>Incoming</h1>";

	// ---------- Loading state ----------
	function showLoading() {
		if (host.querySelector(".stages")) return;
		host.innerHTML = `<div class="incoming in-page" data-loading aria-busy="true"><div class="inc-head"><div>${headingHtml}<p class="inc-sub">Loading import…</p></div>`
			+ '<div class="inc-ctl"><button type="button" class="btn" data-activity>All activity</button></div></div>'
			+ '<div class="in-loading-body" role="status" aria-label="Loading import"><div class="in-loading-stages">'
			+ '<div class="ad-sk in-sk-stage"></div>'.repeat(4)
			+ '</div></div></div>';
	}

	// ---------- Which import ----------
	async function load() {
		const request = ++asked;
		if (!tallies) showLoading();
		try {
			list = await imports.recent();
		} catch (error) {
			if (request === asked) host.innerHTML = `<div class="incoming in-page">${hasShellHeader ? "" : '<div class="inc-head"><h1>Incoming</h1></div>'}<p class="inc-empty">${esc(error.message)}</p></div>`;
			return;
		}
		if (request !== asked || !visible) return;
		// An import that just started has no folders in its tallies yet: it is asked for in a moment.
		clearTimeout(retry);
		if (wanted && !list.some((entry) => entry.job.jobId === wanted) && tries < WANTED_TRIES) {
			retry = setTimeout(waitForWanted, WANTED_RETRY_MS);
			if (!jobId) return;
		}
		const pick = pickImport(list, wanted);
		if (!pick) {
			jobId = null;
			tallies = null;
			host.innerHTML = `<div class="incoming in-page"><div class="inc-head">${headingHtml}<div class="inc-ctl"><button type="button" class="btn primary" data-add>Add to library</button></div></div><p class="inc-empty">Nothing has been imported yet.</p></div>`;
			return;
		}
		const fresh = pick.job.jobId !== jobId;
		// The list says where each import stands; the one shown is read whole.
		let digest;
		try {
			digest = await imports.tallies(pick.job.jobId);
		} catch (error) {
			if (request === asked && (fresh || !tallies)) host.innerHTML = `<div class="incoming in-page">${hasShellHeader ? "" : '<div class="inc-head"><h1>Incoming</h1></div>'}<p class="inc-empty">${esc(error.message)}</p></div>`;
			return;
		}
		if (request !== asked || !visible) return;
		jobId = pick.job.jobId;
		tallies = digest;
		if (fresh || !host.querySelector(".stages")) skeleton();
		paint(fresh);
		if (fresh) {
			tracks = null;
			tracksSeen.clear();
			loadTracks(jobId, true);
		} else if (!tracksTimer) loadTracks(jobId, false);
		const newest = tallies.arrivalSeq ?? 0;
		if (fresh) {
			// The first look draws what is there; what arrives after it flies in.
			seq = newest;
			stream.length = 0;
		} else if (newest > seq) {
			// Coming back: what arrived while the page was away is put in its year at once, and only what arrives
			// from now on flies in.
			const from = seq;
			seq = newest;
			settle(from, newest, jobId);
		}
	}

	/** Asks for the import that was asked for until it has its folders, then shows it; the list is not read in between. */
	async function waitForWanted() {
		if (!visible || !wanted) return;
		tries++;
		try {
			if ((await imports.tallies(wanted)).sourceFolders?.length > 0) {
				load();
				return;
			}
		} catch {
			// Not known yet: asked again in a moment.
		}
		if (tries < WANTED_TRIES) retry = setTimeout(waitForWanted, WANTED_RETRY_MS);
	}

	/** Puts the photos that arrived after `from` (up to `to`) in their years, without animation. */
	async function settle(from, to, job) {
		let feed;
		try {
			feed = await imports.arrivals(job, from);
		} catch {
			return;
		}
		if (job !== jobId || !visible) return;
		landSilently(settledArrivals(feed.arrivals ?? [], from, to));
	}

	/**
	 * Puts photos in their years without a flight: each row takes the best of its photos that its width holds, so a
	 * crowd of arrivals costs a few places, not one for each.
	 */
	function landSilently(photos) {
		const byRow = new Map();
		for (const photo of photos) {
			const row = rowOf(photo);
			if (row) byRow.set(row, [...(byRow.get(row) ?? []), photo]);
		}

		for (const [row, group] of byRow) {
			const best = group.sort((a, b) => (b.pickScore ?? 40) - (a.pickScore ?? 40)).slice(0, capOf(row));
			for (const photo of best) {
				const target = land(row, photo, false);
				if (target) target.style.visibility = "";
			}

			count(row, photosOf(row));
		}
	}

	function skeleton() {
		host.innerHTML = `<div class="incoming in-page" data-arrivals><div class="inc-head"><div>${headingHtml}<p class="inc-sub" data-sub></p></div>`
			+ '<div class="tally"><span data-files>0</span><small>files</small></div>'
			+ '<div class="inc-ctl"><button type="button" class="btn" data-activity>All activity</button><label class="in-pick" hidden>Import<select data-pick aria-label="Import to show"></select></label><button type="button" class="btn primary" data-openlib hidden>Open library</button></div></div>'
			+ '<p class="in-undone" data-undone hidden></p><div class="stages" data-stages></div><div class="in-band" data-tracks hidden></div>'
			+ '<div class="inc-body"><div class="sources"><h4>Sources</h4><div data-srcs></div></div><div class="years" data-years></div>'
			+ '<div class="pile"><h4>Arriving</h4><div class="area" data-area></div>'
			+ '<div class="known"><h4>Places</h4><div class="kpl placechips" data-places></div><p class="kc" data-countries></p><h4 class="kph">People</h4><div class="kp" data-people></div></div></div></div></div>';
		rows = new Map();
		for (const key of Object.keys(keys)) keys[key] = null;
	}

	function paint(first = false) {
		if (!tallies || !host.querySelector(".stages")) return;
		paintHead();
		// An import undone, or being undone, says what became of it: its steps, years, places and people are of photos
		// that are gone or going.
		const gone = undoneOrUndoing(tallies);
		const line = host.querySelector("[data-undone]");
		line.hidden = !gone;
		line.textContent = undoneLine(tallies);
		host.querySelector("[data-stages]").hidden = gone;
		host.querySelector(".inc-body").hidden = gone;
		if (gone) return;
		paintStages();
		paintSources();
		paintYears(first);
		paintKnown();
	}

	function paintHead() {
		const gone = undoneOrUndoing(tallies);
		host.querySelector("[data-files]").textContent = fmt(tallies.found ?? 0);
		host.querySelector(".tally").hidden = gone;
		host.querySelector("[data-sub]").textContent = subText(tallies);
		// Nothing of an undone import is in the library to open.
		host.querySelector("[data-openlib]").hidden = !isFinished(tallies) || gone;
		// The list is drawn again when an import comes or goes, ends, or is undone; not at every file a running one finds.
		const key = list.map((entry) => `${entry.job.jobId}:${isFinished(entry.tallies) ? importLabel(entry) : ""}`).join("|") + jobId;
		if (key === keys.picker) return;
		keys.picker = key;
		const pick = host.querySelector(".in-pick");
		pick.hidden = list.length < 2;
		pick.querySelector("select").innerHTML = list.map((entry) => `<option value="${esc(entry.job.jobId)}" ${entry.job.jobId === jobId ? "selected" : ""}>${esc(importLabel(entry))}</option>`).join("");
	}

	function paintStages() {
		const stages = stagesOf(tallies);
		const box = host.querySelector("[data-stages]");
		const key = stages.map((stage) => stage.key).join("|");
		if (key !== keys.stages) {
			keys.stages = key;
			box.style.setProperty("--in-stages", stages.length);
			box.innerHTML = stages.map((stage) => `<div class="stagebox" data-stage="${stage.key}"><div class="lbl"><span>${esc(stage.label)}</span><small class="left"></small><b>0</b></div><div class="track"><div class="fill"></div><div class="head" style="left:0"></div></div><div class="note"></div></div>`).join("");
		}
		for (const stage of stages) {
			const el = box.querySelector(`[data-stage="${stage.key}"]`);
			el.querySelector("b").textContent = fmt(stage.count);
			// What the step still has to do, of the same total its line runs to.
			el.querySelector(".left").textContent = stage.left > 0 ? `${fmt(stage.left)} left` : "";
			const width = `${stage.fraction * 100}%`;
			el.querySelector(".fill").style.width = width;
			el.querySelector(".head").style.left = width;
			el.querySelector(".note").textContent = stage.note;
		}
	}

	function paintSources() {
		const all = tallies.devices ?? [];
		const devices = all.slice(0, SOURCES_SHOWN);
		const box = host.querySelector("[data-srcs]");
		const key = devices.map((device) => device.label).join("|");
		if (key !== keys.sources) {
			keys.sources = key;
			box.innerHTML = devices.map((device, index) => `<div class="src" data-dev="${index}"><div class="top"><span>${esc(device.label)}</span><span data-c></span></div><div class="bar"><i></i></div></div>`).join("") + '<p class="src-more"></p>';
		}
		const most = devices[0]?.count ?? 1;
		devices.forEach((device, index) => {
			const el = box.querySelector(`[data-dev="${index}"]`);
			el.querySelector("[data-c]").textContent = fmt(device.count);
			el.querySelector("i").style.width = `${(device.count / most) * 100}%`;
		});
		const otherDevices = (tallies.otherDevices ?? 0) + all.length - devices.length;
		const otherFiles = (tallies.otherDeviceFiles ?? 0) + all.slice(devices.length).reduce((sum, device) => sum + device.count, 0);
		box.querySelector(".src-more").textContent = otherDevices ? `and ${fmt(otherDevices)} more, ${fmt(otherFiles)} files` : "";
	}

	// ---------- Workouts and location histories ----------
	async function loadTracks(job, first) {
		clearTimeout(tracksTimer);
		tracksTimer = 0;
		let answer;
		try {
			answer = await imports.tracks(job);
		} catch {
			return;
		}
		if (job !== jobId || !visible) return;
		tracks = answer;
		paintTracks(first);
		// The import's own jobs start a moment after it: they are looked for until the import is over.
		const again = tracksReadAgainIn(answer, !tallies || isFinished(tallies));
		if (again > 0) tracksTimer = setTimeout(() => loadTracks(job, false), again);
	}

	/** Draws the band of workouts with as many routes as its width holds; the first look draws them without motion. */
	function paintTracks(first = false) {
		const box = host.querySelector("[data-tracks]");
		if (!box || !tracks) return;
		const sig = `${Math.round(box.clientWidth)}:${JSON.stringify(tracks)}`;
		if (sig === keys.tracks) return;
		keys.tracks = sig;
		const baseHtml = tracksHtml(tracks, tracksSeen, 0, true);
		box.hidden = !baseHtml;
		if (box.hidden) {
			box.innerHTML = "";
			return;
		}
		box.innerHTML = baseHtml;
		// The routes take the width the words leave: one row of them.
		const words = [...box.children].reduce((sum, el) => sum + el.offsetWidth, 0);
		const tile = 3.25 * rem();
		const gap = 0.3125 * rem();
		const room = Math.max(0, tilesThatFit(box.clientWidth - words - 3 * rem(), tile, tile, gap) - 1);
		box.innerHTML = tracksHtml(tracks, tracksSeen, room, first || still());
		for (const route of (tracks.workouts?.routes ?? []).slice(0, room)) tracksSeen.add(route.id);
	}

	// ---------- Years: each row runs through its year in date order ----------
	const capOf = (row) => Math.max(1, Math.floor((row.ts.clientWidth + 0.1875 * rem()) / (2.3125 * rem())));
	const thumbs = (row) => [...row.ts.children].filter((img) => !img.dataset.gone);
	const spanOf = (key) => periodSpan(key);

	/** Attaches a bounded 404 retry handler so thumbnails arriving just before flush recover without broken icons. */
	function attachThumbRetry(img, baseUrl) {
		let retries = 0;
		img.onerror = () => {
			if (!img.isConnected || !visible || retries >= 2) return;
			retries += 1;
			const sep = baseUrl.includes("?") ? "&" : "?";
			setTimeout(() => {
				if (img.isConnected && visible) img.src = `${baseUrl}${sep}r=${retries}`;
			}, retries * 600);
		};
	}

	function thumbOf(photo) {
		const thumbUrl = appUrl(photo.thumbnailUrl);
		const img = document.createElement("img");
		img.src = thumbUrl;
		img.alt = "";
		img.dataset.id = photo.minnexItemId;
		if (photo.capturedAt) img.dataset.t = photo.capturedAt;
		img.dataset.pick = String(photo.pickScore ?? 40);
		attachThumbRetry(img, thumbUrl);
		return img;
	}
	function insertByDate(row, img) {
		const after = thumbs(row).find((other) => (other.dataset.t ?? "9999") > (img.dataset.t ?? "9999"));
		row.ts.insertBefore(img, after ?? null);
	}
	function giveWay(row, keep, animate) {
		const shown = thumbs(row);
		const at = weakest(shown.map((img) => ({ day: dayOf(img.dataset.t), pick: Number(img.dataset.pick) })), shown.indexOf(keep), spanOf(row.el.dataset.year));
		if (at < 0) return;
		const out = shown[at];
		out.dataset.gone = "1";
		if (!animate || still()) out.remove();
		else after(out.animate([{ width: getComputedStyle(out).width, opacity: 1 }, { width: "0px", opacity: 0 }], { duration: 380, easing: "ease-in" }), 380, () => out.remove());
	}
	/** A photo lands in its year: the gap it lands in, or null when the row keeps what it has. */
	function land(row, photo, animate = true) {
		if ([...row.ts.children].some((img) => img.dataset.id === photo.minnexItemId)) return null;
		const cap = capOf(row);
		// Screenshots and documents do not push a photo out of a full row.
		if (thumbs(row).length >= cap && (photo.contentType ?? "photo") !== "photo") return null;
		const img = thumbOf(photo);
		img.style.visibility = "hidden";
		insertByDate(row, img);
		if (animate && !still()) img.animate([{ width: "0px" }, { width: getComputedStyle(img).width }], { duration: 380, easing: "ease-out" });
		while (thumbs(row).length > cap) giveWay(row, img, animate);
		row.el.classList.add("live");
		clearTimeout(row.liveTimer);
		row.liveTimer = setTimeout(() => row.el.classList.remove("live"), 3000);
		return img;
	}
	function count(row, photos) {
		const more = (photos ?? 0) - thumbs(row).length;
		row.cnt.textContent = more > 0 ? `+${fmt(more)}` : "";
	}

	/** How many rows fit in the box without scrolling. */
	/** How many rows one column holds without scrolling. */
	function rowsPerColumn(box) {
		const rowHeight = box.querySelector(".yrow")?.offsetHeight || 4.75 * rem();
		return Math.max(1, Math.floor((box.clientHeight - rem()) / rowHeight));
	}

	/** How many rows fit in the box: two columns of them, one on a phone. */
	const roomForRows = (box) => rowsPerColumn(box) * (document.body.classList.contains("mobile") ? 1 : 2);

	function paintYears(first) {
		const box = host.querySelector("[data-years]");
		const next = levelFor(tallies, roomForRows(box));
		if (next !== level) {
			// Another level: the rows start again from the photos the engine keeps for each period.
			level = next;
			for (const row of rows.values()) row.el.remove();
			rows = new Map();
			keys.years = null;
			first = true;
		}
		const years = periodsOf(tallies, level) ?? [];
		const key = years.join(",");
		if (key !== keys.years) {
			keys.years = key;
			// Rows that fit in one column get the whole width, and with it room for more photos each.
			const perColumn = rowsPerColumn(box);
			const one = years.length <= perColumn;
			box.style.gridTemplateColumns = one ? "minmax(0, 1fr)" : "";
			box.style.setProperty("--yrows", one ? Math.max(1, years.length) : Math.max(perColumn, Math.ceil(years.length / 2)));
			for (const year of years) {
				if (rows.has(year)) continue;
				const el = document.createElement("div");
				el.className = "yrow";
				el.dataset.year = year;
				const label = periodLabel(year);
				el.innerHTML = `<div class="y">${esc(label.big)}${label.small ? `<small>${esc(label.small)}</small>` : ""}</div><div class="ts"></div><div class="cnt"></div><div class="labels"></div>`;
				rows.set(year, { el, ts: el.querySelector(".ts"), cnt: el.querySelector(".cnt"), labels: el.querySelector(".labels"), labelKey: "", cap: 0 });
			}
			for (const year of years) box.append(rows.get(year).el);
		}
		for (const year of years) {
			const row = rows.get(year);
			const value = periodValue(tallies, level, year) ?? { photos: 0, samples: [], towns: [] };
			row.el.classList.toggle("lit", value.photos > 0);
			const cap = capOf(row);
			while (thumbs(row).length > cap) giveWay(row, null, false);
			if (first || cap > row.cap) {
				const have = new Set(thumbs(row).map((img) => img.dataset.id));
				for (const photo of spread((value.samples ?? []).filter((sample) => !have.has(sample.minnexItemId)), cap - have.size)) insertByDate(row, thumbOf(photo));
			}
			row.cap = cap;
			count(row, value.photos);
			const towns = (value.towns ?? []).map((town) => town.name).filter((name) => !name.startsWith("Photo area near")).slice(0, 3);
			const labelKey = towns.join("|");
			if (labelKey !== row.labelKey) {
				row.labelKey = labelKey;
				row.labels.innerHTML = towns.map((town) => `<span>${esc(town)}</span>`).join("");
			}
		}
	}

	function paintKnown() {
		const named = (tallies.places ?? []).filter((place) => !String(place.placeId).startsWith("area:")).slice(0, 10);
		const placeKey = named.map((place) => place.placeId).join("|");
		if (placeKey !== keys.places) {
			keys.places = placeKey;
			host.querySelector("[data-places]").innerHTML = named.map((place) => `<span class="chip">${esc(place.name)}</span>`).join("");
		}
		const countries = (tallies.countries ?? []).filter((country) => country.name !== "Unnamed areas");
		host.querySelector("[data-countries]").textContent = tallies.placeCount && countries.length
			? `${fmt(tallies.placeCount)} places in ${countries.length === 1 ? countries[0].name : `${countries.length} countries: ${countries.slice(0, 4).map((country) => country.name).join(", ")}${countries.length > 4 ? "…" : ""}`}`
			: "";
		paintPeople();
	}

	/** People as their faces are found: the ones already named, recognized in the new photos, then new people who keep turning up. */
	function paintPeople() {
		const box = host.querySelector("[data-people]");
		const faces = tallies.faces;
		if (!faces) {
			const names = (tallies.namesInFiles ?? []).slice(0, 12);
			const key = `names:${names.map((entry) => entry.name).join("|")}`;
			if (key === keys.people) return;
			keys.people = key;
			box.innerHTML = names.length ? `<p class="kc">Named in the files themselves</p><div class="in-names">${names.map((entry) => `<span class="chip">${esc(entry.name)}</span>`).join("")}</div>` : "";
			return;
		}
		const known = (faces.recognized ?? []).slice(0, 8);
		const fresh = (faces.groups ?? []).slice(0, 12);
		const face = (id, size) => (id ? `<img class="kp-face in-face" src="${esc(imports.faceUrl(id))}" alt="" style="width:${size}rem;height:${size}rem">` : "");

		if (!known.length && !fresh.length) {
			const emptyKey = `empty:${(faces.photosLooked ?? 0) === 0 ? 1 : 0}`;
			if (keys.people !== emptyKey) {
				keys.people = emptyKey;
				box.innerHTML = (faces.photosLooked ?? 0) === 0 ? '<p class="kc">Faces appear after thumbnails finish.</p>' : "";
			}
			return;
		}

		// Ensure stable containers exist so individual face crop <img> elements stay mounted across live polls.
		if (!box.querySelector("[data-kp-known]")) {
			keys.people = "faces";
			box.innerHTML = '<div class="kp-known" data-kp-known hidden></div><p class="kc" data-kp-new-head hidden>New people</p><div class="kp-new" data-kp-new hidden></div>';
		}
		const knownBox = box.querySelector("[data-kp-known]");
		const newHead = box.querySelector("[data-kp-new-head]");
		const newBox = box.querySelector("[data-kp-new]");

		knownBox.hidden = known.length === 0;
		const existingKnown = new Map([...knownBox.children].map((el) => [el.dataset.knownKey, el]));
		const wantedKnown = new Set(known.map((person) => String(person.personId ?? person.name)));
		for (const [k, el] of existingKnown) {
			if (!wantedKnown.has(k)) {
				el.remove();
				existingKnown.delete(k);
			}
		}
		let prevKnown = null;
		for (const person of known) {
			const k = String(person.personId ?? person.name);
			let row = existingKnown.get(k);
			if (!row) {
				row = document.createElement("div");
				row.className = "kp-row";
				row.dataset.knownKey = k;
				row.innerHTML = `${face(person.faceId ?? person.face?.faceId, 1.875)}<span class="kp-name">${esc(person.name)}</span><span class="kp-n"></span>`;
			}
			const countText = `${fmt(person.photos ?? 0)} photos`;
			const nEl = row.querySelector(".kp-n");
			if (nEl && nEl.textContent !== countText) nEl.textContent = countText;
			if (!row.isConnected || row.previousElementSibling !== prevKnown) {
				knownBox.insertBefore(row, prevKnown ? prevKnown.nextSibling : knownBox.firstChild);
			}
			prevKnown = row;
		}

		newHead.hidden = fresh.length === 0;
		newBox.hidden = fresh.length === 0;
		const existingFresh = new Map([...newBox.children].map((el) => [el.dataset.groupKey, el]));
		const wantedFresh = new Set(fresh.map((group) => String(group.groupId)));
		for (const [k, el] of existingFresh) {
			if (!wantedFresh.has(k)) {
				el.remove();
				existingFresh.delete(k);
			}
		}
		let prevFresh = null;
		for (const group of fresh) {
			const k = String(group.groupId);
			let chip = existingFresh.get(k);
			if (!chip) {
				chip = document.createElement("span");
				chip.className = "kp-g";
				chip.dataset.groupKey = k;
				chip.innerHTML = `${face(group.groupId, 2.375)}<b></b>`;
			}
			const countText = fmt(group.photos ?? 0);
			const bEl = chip.querySelector("b");
			if (bEl && bEl.textContent !== countText) bEl.textContent = countText;
			if (!chip.isConnected || chip.previousElementSibling !== prevFresh) {
				newBox.insertBefore(chip, prevFresh ? prevFresh.nextSibling : newBox.firstChild);
			}
			prevFresh = chip;
		}
	}

	// ---------- Arrivals: a photo drops on the pile, then flies to its year ----------
	function arrive(photo) {
		const area = host.querySelector("[data-area]");
		const row = rowOf(photo);
		if (!area || !row || !visible) return;
		if (still() || area.offsetParent === null) {
			onTheWay.delete(photo.seq);
			const target = land(row, photo);
			if (target) target.style.visibility = "";
			count(row, photosOf(row));
			return;
		}
		const thumbUrl = appUrl(photo.thumbnailUrl);
		const img = document.createElement("img");
		img.className = "pi";
		img.src = thumbUrl;
		img.alt = "";
		img.style.left = `${rand(8, Math.max(10, area.clientWidth - 86))}px`;
		img.style.top = `${rand(4, Math.max(10, area.clientHeight - 66))}px`;
		img.style.transform = `rotate(${rand(-14, 14)}deg)`;
		img.onload = () => img.classList.add("sharp");
		attachThumbRetry(img, thumbUrl);
		area.append(img);
		while (area.childElementCount > PILE_MOST) area.firstElementChild.remove();
		const id = setTimeout(() => {
			flyTimers.delete(id);
			fly(img, row, photo);
		}, rand(900, 1600));
		flyTimers.add(id);
	}

	/** Drops the next photo waiting on the pile, and the one after it in a moment: a steady stream, however they came. */
	function drop() {
		dropTimer = 0;
		const photo = stream.shift();
		if (!photo || !visible) return;
		arrive(photo);
		if (stream.length > 0) dropTimer = setTimeout(drop, dropGap(stream.length));
	}

	function fly(from, row, photo) {
		// A photo still flying when the page was left is put in its year when the page comes back.
		if (!from.isConnected || !visible) return;
		onTheWay.delete(photo.seq);
		const target = land(row, photo);
		count(row, photosOf(row));
		const start = from.getBoundingClientRect();
		// The gap is still opening from nothing, so only its position counts, not its size.
		const end = (target ?? row.cnt).getBoundingClientRect();
		from.remove();
		// The photo flies outside the section, where no blur reaches: one not cleared just lands.
		if (!start.width || !visible || still() || !mayDraw(photo.minnexItemId)) {
			if (target) target.style.visibility = "";
			return;
		}
		const flying = document.createElement("img");
		flying.className = "flying";
		flying.src = appUrl(photo.thumbnailUrl);
		flying.alt = "";
		Object.assign(flying.style, { left: `${start.left}px`, top: `${start.top}px`, width: `${start.width}px`, height: `${start.height}px`, transformOrigin: "0 0" });
		document.body.append(flying);
		const size = target ? rem() * 2.125 : 12;
		after(flying.animate([
			{ transform: "translate(0,0) scale(1,1)", opacity: 1 },
			{ transform: `translate(${end.left - start.left}px, ${end.top - start.top}px) scale(${size / start.width}, ${size / start.height})`, opacity: target ? 1 : 0 },
		], { duration: 520, easing: "cubic-bezier(.4,.0,.2,1)", fill: "forwards" }), 520, () => {
			flying.remove();
			if (target) target.style.visibility = "";
		});
	}

	function arrived(payload) {
		if (!visible || payload.jobId !== jobId || !tallies || undoneOrUndoing(tallies)) return;
		const taken = takeArrivals(seq, payload);
		seq = taken.seq;
		// A photo arrives as soon as its preview exists; the veil blurs it by the library's settings until its check has
		// run. The engine sends photos in batches. They wait to drop on the pile one by one, a few seconds' worth at most;
		// the rest of a crowd take their place in their years at once.
		const { animated, silent } = animatedOf(taken.news, Math.max(0, STREAM_MOST - stream.length));
		for (const photo of animated) onTheWay.add(photo.seq);
		landSilently(silent);
		stream.push(...animated);
		if (!dropTimer) drop();
	}

	// ---------- The engine's pushes ----------
	// The list is read again after a gap in the events, and when another import becomes the one to show.
	const live = createLive(engine.events, ["library.changed"], () => load(), { matters: (_, change) => change.causes?.includes("reset"), shown: false });
	engine.events.on("jobs.tallies", (changed) => {
		if (!visible) return;
		// What the list says of the import is brought up to date, also of the one shown: it can be undone meanwhile.
		const entry = list.find((candidate) => candidate.job.jobId === changed.jobId);
		if (entry) entry.tallies = mergeSummary(entry.tallies, changed);
		if (changed.jobId !== jobId) {
			// Another import started or moved on: it is shown when nothing was asked for, this one is over, and it is
			// now the one to show.
			if (!wanted && (!tallies || isFinished(tallies)) && (!entry || pickImport(list, wanted).job.jobId !== jobId)) live.poke();
			return;
		}
		tallies = { ...tallies, ...changed };
		paint();
		// Undoing can take out the workouts and location histories too, also without the photos: they are read again with
		// what it took out.
		if (changed.undone || changed.tracksUndone) loadTracks(jobId, false);
	});
	engine.events.on("library.arrivals", arrived);
	addEventListener("resize", () => {
		if (visible && tallies) {
			if (!undoneOrUndoing(tallies)) paintYears(false);
			paintTracks(false);
		}
	});

	host.addEventListener("click", (e) => {
		if (e.target.closest("[data-openlib]")) context.go("/");
		else if (e.target.closest("[data-activity]")) context.go("/activity");
		else if (e.target.closest("[data-add]")) import("../activity/add-photos.mjs").then(({ openAddPhotos }) => openAddPhotos(context));
	});
	host.addEventListener("change", (e) => {
		if (e.target.matches("[data-pick]")) context.go(`/incoming?job=${encodeURIComponent(e.target.value)}`);
	});

	return {
		show({ params }) {
			visible = true;
			context.setHeader?.({ title: "Incoming", back: { label: "Activity", path: "/activity" } });
			wanted = params.get("job");
			tries = 0;
			showLoading();
			live.show();
			load();
		},
		hide() {
			visible = false;
			live.hide();
			clearTimeout(retry);
			clearTimeout(tracksTimer);
			tracksTimer = 0;
			clearTimeout(dropTimer);
			dropTimer = 0;
			for (const id of flyTimers) clearTimeout(id);
			flyTimers.clear();
			host.querySelector("[data-area]")?.replaceChildren();
			// Arrivals still on their way are put in their years when the page comes back.
			seq = leaveAt(seq, onTheWay);
			onTheWay.clear();
			stream.length = 0;
			for (const img of document.querySelectorAll(".flying")) img.remove();
		},
	};
}
