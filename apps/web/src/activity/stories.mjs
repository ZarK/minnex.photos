// What was done, told as pictures: a band of the week's numbers, then each day as a story of cards. The people
// named or added show their faces, photos placed show on a small map where they went, photos given a time sit on a
// line through the years, and other photos changed show in a strip. Only what needs no picture stays a line.
import { appUrl } from "../engine/base-path.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { createMap } from "../map/base-map.mjs";
import { dayText } from "./model.mjs";

/** The kinds a card of their own tells, and the kinds that stay small lines. */
const PEOPLE = ["names", "people", "me", "named", "peopleChanged", "links", "linksRemoved", "notThem", "strangers", "takenAway"];
const STRIP = ["turned", "copiesAdded", "albums", "putBack"];
const PORTRAITS = 14;
const STRIP_PHOTOS = 12;
const TIMELINE_PHOTOS = 16;
const MAP_PHOTOS = 400;

/** The numbers of the band, from the days shown: what grew, in the words of its kind. */
export function weekNumbers(days) {
	const sum = (kind) => days.reduce((total, day) => total + (day.lines.find((line) => line.kind === kind)?.n ?? 0), 0);
	return [
		[sum("named"), "faces named"],
		[sum("people") + sum("names"), "people added"],
		[sum("links"), "family links"],
		[sum("placed"), "photos placed"],
		[sum("timed"), "dates set"],
		[sum("places"), "homes and places"],
	].filter(([n]) => n > 0);
}

/**
 * The stories of the days, as markup; `fillStories` then draws the faces, maps, lines and strips into it.
 * @param {Array<{ day: string, lines: object[] }>} days
 */
export function storiesHtml(days) {
	return bandHtml(days) + days.map(dayHtml).join("");
}

/** The band of the numbers of the days shown, and a bar for each day. */
export function bandHtml(days) {
	const numbers = weekNumbers(days);
	const most = Math.max(1, ...days.map((day) => day.lines.reduce((total, line) => total + line.n, 0)));
	const bars = [...days].reverse().map((day) => {
		const n = day.lines.reduce((total, line) => total + line.n, 0);
		return `<span class="st-bar" title="${esc(dayText(day.day))}: ${fmt(n)} changes"><i style="height:${Math.max(6, (n / most) * 100)}%"></i><small>${esc(shortDay(day.day))}</small></span>`;
	}).join("");
	return numbers.length === 0 ? "" : `<div class="st-band"><div class="st-nums">${numbers.map(([n, label]) => `<span><b>${fmt(n)}</b>${esc(label)}</span>`).join("")}</div><div class="st-bars" aria-hidden="true">${bars}</div></div>`;
}

/** One day as a story of cards. */
export function dayHtml(day) {
	const by = new Map(day.lines.map((line) => [line.kind, line]));
	const people = day.lines.filter((line) => PEOPLE.includes(line.kind));
	const strip = day.lines.filter((line) => STRIP.includes(line.kind) && line.minnexItemIds.length > 0);
	const rest = day.lines.filter((line) => !PEOPLE.includes(line.kind) && !STRIP.includes(line.kind) && line.kind !== "placed" && line.kind !== "timed");
	const cards = [];
	if (people.length > 0) {
		const ids = [...new Set(people.flatMap((line) => line.people.map((person) => person.personId)))].slice(0, PORTRAITS);
		cards.push(`<section class="st-card st-people"><h4>People</h4><ul class="st-lines">${people.map(lineHtml).join("")}</ul>`
			+ (ids.length ? `<div class="st-faces" data-faces="${esc(ids.join(","))}"></div>` : "") + "</section>");
	}
	const placed = by.get("placed");
	if (placed) cards.push(`<section class="st-card st-map"><h4>Places</h4><ul class="st-lines">${lineHtml(placed)}</ul><div class="st-mapbox" data-map="${esc(placed.minnexItemIds.slice(0, MAP_PHOTOS).join(","))}"></div></section>`);
	const timed = by.get("timed");
	if (timed) cards.push(`<section class="st-card st-time"><h4>Time</h4><ul class="st-lines">${lineHtml(timed)}</ul><div class="st-timeline" data-timeline="${esc(timed.minnexItemIds.slice(0, TIMELINE_PHOTOS).join(","))}" data-set="${esc(timed.changeSetIds.join(","))}"></div></section>`);
	for (const line of strip) cards.push(`<section class="st-card st-photos"><ul class="st-lines">${lineHtml(line)}</ul><div class="st-strip" data-strip="${esc(line.minnexItemIds.slice(0, STRIP_PHOTOS).join(","))}"></div></section>`);
	const small = rest.length ? `<ul class="st-small">${rest.map(lineHtml).join("")}</ul>` : "";
	return `<article class="st-day"><h3>${esc(dayText(day.day))}</h3><div class="st-cards">${cards.join("")}</div>${small}</article>`;
}

/**
 * One change in words, its people's names opening them, with a way to its photos. It names its change sets, so the
 * Details of the work that follows them can show it.
 */
function lineHtml(line) {
	let text = esc(line.text);
	for (const person of line.people) {
		const name = esc(person.name);
		text = text.replace(name, `<button type="button" class="act-name" data-person="${esc(person.personId)}">${name}</button>`);
	}
	const see = line.minnexItemIds.length > 0
		? ` <button type="button" class="act-link" data-ids="${esc(line.minnexItemIds.join(","))}" data-title="${esc(line.text)}" data-see>See ${line.minnexItemIds.length === 1 ? "it" : "them"}</button>`
		: "";
	return `<li data-sets="${esc(line.changeSetIds.join(" "))}">${text}${see}</li>`;
}

const shortDay = (day) => String(Number(day.slice(8, 10)));

/**
 * Draws the pictures of the stories in `root`: faces, maps, time lines and strips. Each is drawn when it comes near
 * the screen, not before, so a week of days asks for what is in sight.
 * @param {HTMLElement} root
 * @param {object} engine
 */
export function fillStories(root, engine) {
	for (const box of root.querySelectorAll("[data-faces]")) whenNear(box, () => faces(box, engine));
	for (const box of root.querySelectorAll("[data-strip]")) whenNear(box, () => strip(box, engine));
	for (const box of root.querySelectorAll("[data-timeline]")) whenNear(box, () => timeline(box, engine));
	for (const box of root.querySelectorAll("[data-map]")) whenNear(box, () => placesMap(box, engine));
}

/** How far outside the screen a picture is drawn already. */
const NEAR = "400px";
const draws = new WeakMap();
/** What lets go of the live map of a box (its watcher and its map), by box. */
const maps = new WeakMap();
const nearby = typeof IntersectionObserver === "function"
	? new IntersectionObserver((entries) => {
		for (const entry of entries) {
			if (!entry.isIntersecting) continue;
			nearby.unobserve(entry.target);
			draws.get(entry.target)?.();
			draws.delete(entry.target);
		}
	}, { rootMargin: NEAR })
	: null;

/**
 * Lets go of what the pictures in `root` still wait for: a day that is drawn again or taken away must not stay watched
 * for a picture nobody will see, nor keep its map.
 * @param {HTMLElement} root
 */
export function forgetStories(root) {
	for (const box of root.querySelectorAll("[data-faces], [data-strip], [data-timeline], [data-map]")) {
		nearby?.unobserve(box);
		draws.delete(box);
		maps.get(box)?.();
		maps.delete(box);
	}
}

/** Runs `draw` once `box` is near the screen (at once without the means to tell). */
function whenNear(box, draw) {
	if (!nearby) {
		draw();
		return;
	}
	draws.set(box, draw);
	nearby.observe(box);
}

async function faces(box, engine) {
	const ids = box.dataset.faces.split(",");
	const found = (await engine.personCards.many(ids).catch(() => [])).filter((person) => person?.portrait?.faceId && !person.hidden);
	box.innerHTML = found.map((person) => `<button type="button" class="st-face" data-person="${esc(person.id)}" title="${esc(person.name)}">`
		+ `<img alt="" loading="lazy" src="${esc(appUrl(`/api/app/faces/${encodeURIComponent(person.portrait.faceId)}/crop?size=160&personId=${encodeURIComponent(person.id)}`))}"><span>${esc(person.shortName || person.name)}</span></button>`).join("");
}

/** The tiles the library shows of some photos: a blurred or veiled one is left out. */
async function shown(engine, ids) {
	try {
		return (await engine.items.tiles(ids)).filter((tile) => !tile.blurred && !tile.veiled && tile.thumbnailUrl);
	} catch {
		return [];
	}
}

async function strip(box, engine) {
	const tiles = await shown(engine, box.dataset.strip.split(","));
	box.innerHTML = tiles.map((tile) => `<button type="button" class="st-photo" data-open="${esc(tile.minnexItemId)}"><img alt="" loading="lazy" src="${esc(tile.thumbnailUrl)}"></button>`).join("");
}

/** Photos given a time, each where it now lies on a line through the years they span. */
async function timeline(box, engine) {
	const ids = box.dataset.timeline.split(",");
	const sets = new Set(box.dataset.set.split(","));
	const tiles = new Map((await shown(engine, ids)).map((tile) => [tile.minnexItemId, tile]));
	const dated = (await Promise.all(ids.filter((id) => tiles.has(id)).map(async (id) => {
		try {
			const answer = await engine.items.get(id, ["history"]);
			const item = answer.minnexItem ?? answer;
			// The time this change gave, else the time the photo shows now.
			const set = item.history?.find((entry) => sets.has(entry.changeSetId) && entry.field === "capture_time")?.after;
			const at = set?.localDateTime ?? set?.date ?? item.listing?.capturedAt;
			return at ? { id, at: Date.parse(`${String(at).slice(0, 19)}Z`), tile: tiles.get(id) } : null;
		} catch {
			return null;
		}
	}))).filter((entry) => entry && Number.isFinite(entry.at)).sort((a, b) => a.at - b.at);
	if (dated.length === 0) {
		box.remove();
		return;
	}
	const first = new Date(dated[0].at).getUTCFullYear();
	const last = new Date(dated.at(-1).at).getUTCFullYear() + 1;
	const from = Date.UTC(first, 0, 1);
	const span = Date.UTC(last, 0, 1) - from;
	const years = Array.from({ length: last - first + 1 }, (_, i) => first + i);
	const step = Math.max(1, Math.ceil(years.length / 8));
	box.innerHTML = `<div class="st-axis">${years.filter((_, i) => i % step === 0).map((year) => `<span style="left:${((Date.UTC(year, 0, 1) - from) / span) * 100}%">${year}</span>`).join("")}</div>`
		+ laidOut(dated.map((entry) => ({ ...entry, x: (entry.at - from) / span })), (2.6 * parseFloat(getComputedStyle(document.documentElement).fontSize)) / Math.max(1, box.clientWidth)).map((entry) =>
			`<button type="button" class="st-tpin" data-open="${esc(entry.id)}" style="left:${entry.x * 100}%;--lift:${entry.lift}" title="${esc(new Date(entry.at).toLocaleDateString("en-GB", { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" }))}">`
			+ `<img alt="" loading="lazy" src="${esc(entry.tile.thumbnailUrl)}">${entry.more ? `<b>+${entry.more}</b>` : ""}</button>`).join("");
}

/**
 * Pins along a line, none over another: each goes on the lowest of three levels with room at its place, and a pin
 * with no room counts on the pin before it.
 * @param {Array<{ x: number }>} pins  in order along the line, x from 0 to 1
 * @param {number} width  a pin's width, as a share of the line
 * @returns {Array<{ x: number, lift: number, more: number }>}
 */
export function laidOut(pins, width, levels = 3) {
	const ends = Array(levels).fill(-Infinity);
	const shown = [];
	for (const pin of pins) {
		const lift = ends.findIndex((end) => pin.x - end >= width);
		if (lift < 0) {
			if (shown.length) shown.at(-1).more += 1;
			continue;
		}
		ends[lift] = pin.x;
		shown.push({ ...pin, lift, more: 0 });
	}
	return shown;
}

/** Photos placed, on a small map: one picture of each place they went to, with how many went there. */
async function placesMap(box, engine) {
	const ids = box.dataset.map.split(",");
	let answer;
	try {
		answer = await engine.client.post("/map/clusters", { query: { scope: { minnexItemIds: ids } }, bbox: { south: -85, west: -180, north: 85, east: 180 }, zoom: 9, radiusPx: 40, representatives: 1 });
	} catch {
		box.remove();
		return;
	}
	const clusters = answer.clusters ?? [];
	if (clusters.length === 0) {
		box.remove();
		return;
	}
	const tiles = new Map((await shown(engine, clusters.map((cluster) => cluster.representatives?.[0] ?? cluster.minnexItemId).filter(Boolean))).map((tile) => [tile.minnexItemId, tile]));
	const names = [...new Set(clusters.map((cluster) => cluster.name).filter(Boolean))].slice(0, 4);
	if (names.length) box.insertAdjacentHTML("afterend", `<p class="st-where">${names.map(esc).join(" · ")}${clusters.length > names.length ? " …" : ""}</p>`);

	/** The live map of the box, while the box is near the screen: a map out of sight is let go (it holds a GL context). */
	let live = null;
	const draw = async () => {
		if (live) return;
		const pending = (live = { map: null });
		const made = await createMap(box, { interactive: false, controls: false }).catch(() => null);
		if (!made) {
			live = null;
			return;
		}
		if (live !== pending) {
			made.map.remove();
			return;
		}
		const { map, maplibregl } = made;
		pending.map = map;
		for (const cluster of clusters) {
			const tile = tiles.get(cluster.representatives?.[0] ?? cluster.minnexItemId);
			const el = document.createElement("div");
			el.className = "st-pin";
			el.title = `${cluster.name ?? ""}${cluster.count > 1 ? ` · ${fmt(cluster.count)} photos` : ""}`;
			el.innerHTML = `${tile ? `<img alt="" src="${esc(tile.thumbnailUrl)}">` : ""}${cluster.count > 1 ? `<b>${fmt(cluster.count)}</b>` : ""}`;
			new maplibregl.Marker({ element: el }).setLngLat([cluster.lon, cluster.lat]).addTo(map);
		}
		const lons = clusters.map((cluster) => cluster.lon);
		const lats = clusters.map((cluster) => cluster.lat);
		map.fitBounds([[Math.min(...lons), Math.min(...lats)], [Math.max(...lons), Math.max(...lats)]], { padding: 56, maxZoom: 12, duration: 0 });
	};
	const release = () => {
		const gone = live;
		live = null;
		gone?.map?.remove();
		box.replaceChildren();
	};
	if (!nearby) {
		draw();
		return;
	}
	const watcher = new IntersectionObserver((entries) => {
		if (!box.isConnected) {
			watcher.disconnect();
			release();
			return;
		}

		for (const entry of entries) (entry.isIntersecting ? draw : release)();
	}, { rootMargin: NEAR });
	maps.set(box, () => {
		watcher.disconnect();
		release();
	});
	watcher.observe(box);
}
