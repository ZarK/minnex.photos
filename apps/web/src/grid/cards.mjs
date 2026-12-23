// The Years and Months layouts (AM30 Part 2): one card per year,
// month or group. A card shows the best photos of its period, picked by the engine's pick score, never
// simply the first ones; sensitive photos never stand on a card.
import { engine, TILE } from "../engine/index.mjs";
import { countText, dayToDate, esc, fmt, MONTHS } from "../ui/format.mjs";

/**
 * @typedef {{ key: string, label: string, firstTile: number, tileCount: number, itemCount: number, year: string | null }} CardSection
 */

/**
 * The sections a card layout shows: the years or the months of a result by date, or its groups.
 * @param {object} header  the grid index header
 * @param {"years" | "months"} level
 * @returns {CardSection[]}
 */
export function cardSections(header, level) {
	const lists = header.sections ?? {};
	if (header.sectionLevel !== "months") {
		return (lists[header.sectionLevel] ?? []).map((group) => ({
			key: group.key,
			label: group.label ?? group.key,
			firstTile: group.firstTile,
			tileCount: group.tileCount,
			itemCount: group.itemCount,
			year: null,
		}));
	}
	return (lists[level] ?? []).map((section) => ({
		key: section.key,
		label: periodLabel(section.key),
		firstTile: section.firstTile,
		tileCount: section.tileCount,
		itemCount: section.itemCount,
		year: section.key === "none" ? null : section.key.slice(0, 4),
	}));
}

/** "2023", "December 2023" or "No date" for a year or month key. */
export function periodLabel(key) {
	if (key === "none") return "No date";
	const [year, month] = key.split("-").map(Number);
	return month ? `${MONTHS[month - 1]} ${year}` : String(year);
}

/**
 * @param {CardSection[]} sections
 * @param {"years" | "months"} level
 * @param {number} target  the photo size; cards scale with it
 * @param {{ flags: ArrayLike<number>, date: ArrayLike<number> }} columns
 */
export function cardsHtml(sections, level, target, columns, { cached = null } = {}) {
	const width = level === "years" ? Math.max(260, target * 2.1) : Math.max(190, target * 1.35);
	const cardWidth = Math.round(width);
	if (level === "years") {
		return `<div class="zcards zc-years" data-key="zc-g:years" style="--cardw:${cardWidth}px">${sections.map((section, index) => yearCard(section, index, columns, cached?.(section) ?? null)).join("")}</div>`;
	}
	// Years become headings between the month cards.
	const parts = [];
	let year;
	let run = [];
	const flush = () => {
		if (run.length) parts.push(`<div class="zcards zc-months" data-key="zc-g:${esc(year ?? "none")}" style="--cardw:${cardWidth}px">${run.join("")}</div>`);
		run = [];
	};
	sections.forEach((section, index) => {
		if (section.year !== year) {
			flush();
			year = section.year;
			if (section.year !== null || section.key === "none") parts.push(`<h2 class="zc-year" data-key="zc-h:${esc(section.year ?? "none")}">${esc(section.year ?? "No date")}</h2>`);
		}
		run.push(monthCard(section, index, columns, cached?.(section) ?? null));
	});
	flush();
	return parts.join("");
}

function counts(section, columns) {
	let videos = 0;
	for (let t = section.firstTile; t < section.firstTile + section.tileCount; t++) if ((columns.flags[t] & TILE.video) !== 0) videos++;
	return countText(Math.max(0, section.itemCount - videos), videos);
}

const bgValue = (url) => (url ? `url("${url.replace(/"/g, "%22")}")` : "");
const bgAttr = (url) => (url ? ` style="background-image:${esc(bgValue(url))}"` : "");

function yearCard(section, index, columns, media = null) {
	const heroUrl = media?.urls?.[0] ?? "";
	const story = media?.story ? ` · ${esc(media.story)}` : "";
	return `<button type="button" class="zcard year" data-card="${index}" data-key="${esc(section.key)}">`
		+ `<span class="zc-hero"${bgAttr(heroUrl)}></span>`
		+ `<span class="zc-over"><b>${esc(section.label)}</b><span><span class="zc-count">${counts(section, columns)}</span><span class="zc-story">${story}</span></span></span></button>`;
}

function monthCard(section, index, columns, media = null) {
	const urls = media?.urls ?? [];
	let collage;
	if (section.tileCount >= 3) {
		// The collage's large cell is its second element: the best photo goes there.
		const slots = [urls[1] ?? "", urls[0] ?? "", urls[2] ?? ""];
		collage = `<span class="zc-collage">${slots.map((url) => `<i${bgAttr(url)}></i>`).join("")}</span>`;
	} else {
		collage = `<span class="zc-collage one"><i${bgAttr(urls[0] ?? "")}></i></span>`;
	}
	const span = spanText(section, columns);
	const storyHtml = media?.story ? `<em>${esc(media.story)}</em> · ${esc(span)}` : esc(span);
	return `<button type="button" class="zcard month" data-card="${index}" data-key="${esc(section.key)}">`
		+ collage
		+ `<span class="zc-t"><b>${esc(section.label)}</b><span class="zc-n">${fmt(section.itemCount)}</span></span>`
		+ `<span class="zc-s" data-span="${esc(span)}">${storyHtml}</span></button>`;
}

/** "3 – 28 Dec 2023" from the first and last tile of a section. */
function spanText(section, columns) {
	if (section.tileCount === 0) return "";
	const a = dayToDate(columns.date[section.firstTile]);
	const b = dayToDate(columns.date[section.firstTile + section.tileCount - 1]);
	if (!a || !b) return "";
	const [from, to] = a <= b ? [a, b] : [b, a];
	const md = (d) => `${d.getUTCDate()} ${MONTHS[d.getUTCMonth()].slice(0, 3)}`;
	if (from.getUTCFullYear() !== to.getUTCFullYear()) return `${from.getUTCFullYear()}–${to.getUTCFullYear()}`;
	if (from.getTime() === to.getTime()) return `${md(from)} ${from.getUTCFullYear()}`;
	return `${md(from)} – ${md(to)} ${from.getUTCFullYear()}`;
}

/** Applies resolved pick URLs and story text to a card only where values changed. */
export function applyCardMedia(card, { urls = [], story = "" }, level) {
	const slots = level === "years" ? [card.querySelector(".zc-hero")] : [...card.querySelectorAll(".zc-collage i")];
	// The collage's large cell is its second element: the best photo goes there.
	const order = slots.length === 3 ? [1, 0, 2] : [0];
	order.forEach((slotIndex, i) => {
		const slot = slots[slotIndex];
		if (!slot) return;
		const nextBg = bgValue(urls[i] ?? "");
		if (slot.style.backgroundImage !== nextBg) slot.style.backgroundImage = nextBg;
	});
	if (level === "years") {
		const el = card.querySelector(".zc-story");
		const nextText = story ? ` · ${story}` : "";
		if (el && el.textContent !== nextText) el.textContent = nextText;
	} else {
		const el = card.querySelector(".zc-s");
		if (el) {
			const baseSpan = el.dataset.span ?? el.textContent;
			const nextHtml = story ? `<em>${esc(story)}</em> · ${esc(baseSpan)}` : esc(baseSpan);
			if (el.innerHTML !== nextHtml) el.innerHTML = nextHtml;
		}
	}
}

/**
 * Reorders pick tiles so the highest-scoring photo leads at index 0 (for single-photo year cards and the large hero
 * cell of 3-photo collages), keeping the remaining picks in their chronological order.
 * @param {Array<{ thumbnailUrl: string, pickScore?: number | null }>} tiles
 * @returns {string[]}
 */
export function orderPicksHeroFirst(tiles) {
	if (!Array.isArray(tiles) || tiles.length === 0) return [];
	let bestIndex = 0;
	let bestScore = typeof tiles[0]?.pickScore === "number" ? tiles[0].pickScore : Number.NEGATIVE_INFINITY;
	for (let i = 1; i < tiles.length; i++) {
		const score = typeof tiles[i]?.pickScore === "number" ? tiles[i].pickScore : Number.NEGATIVE_INFINITY;
		if (score > bestScore) {
			bestScore = score;
			bestIndex = i;
		}
	}
	const ordered = [tiles[bestIndex]];
	for (let i = 0; i < tiles.length; i++) {
		if (i !== bestIndex) ordered.push(tiles[i]);
	}
	return ordered.map((tile) => tile.thumbnailUrl);
}

/**
 * Fills a card that came near the view: its best photos from the engine, shown only when they are not
 * sensitive, and the trip or event that stands out in its period.
 * @param {HTMLElement} card
 * @param {CardSection} section
 * @param {{ level: "years" | "months", coverOrdinal: (tile: number) => number, stories: Promise<Array<{ firstDay: string, lastDay: string, title: string | null, photos: number }>>, cache?: Map<string, object> | null, cacheKey?: string, force?: boolean }} context
 */
export async function fillCard(card, section, { level, coverOrdinal, stories, cache = null, cacheKey = "", force = false }) {
	if (!force && card.dataset.filled) return;
	card.dataset.filled = "1";
	const wanted = level === "years" ? 1 : section.tileCount >= 3 ? 3 : 1;
	const step = Math.max(1, Math.floor(section.tileCount / 60));
	const ordinals = [];
	for (let t = section.firstTile; t < section.firstTile + section.tileCount && ordinals.length < 60; t += step) ordinals.push(coverOrdinal(t));
	let urls = cacheKey && cache?.has(cacheKey) ? [...(cache.get(cacheKey).urls ?? [])] : [];
	try {
		const { tiles } = await engine.library.picks({ ordinals, n: wanted });
		urls = orderPicksHeroFirst(tiles);
	} catch {
		// A card without pictures still names its period and count.
	}
	const story = storyOf(section, await stories, level);
	if (cache && cacheKey) cache.set(cacheKey, { urls, story, tileCount: section.tileCount, stale: false });
	if (card.isConnected) applyCardMedia(card, { urls, story }, level);
}

/** The titled chapters (trips, events) of a period that hold the most photos: two for a year, one for a month. */
function storyOf(section, chapters, level) {
	if (section.key === "none" || section.year === null) return "";
	const inPeriod = chapters.filter((chapter) => chapter.title && chapter.firstDay.startsWith(section.key));
	const top = inPeriod.sort((a, b) => b.photos - a.photos).slice(0, level === "years" ? 2 : 1);
	return top.map((chapter) => chapter.title).join(" · ");
}
