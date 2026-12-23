// The blocks of the facet bar as HTML, one function per block, from what facet-model.mjs worked out. Every
// value that comes from the engine goes through esc().
import { captureGlyph, GLYPHS, KIND_GLYPH } from "../ui/glyphs.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { segmentDetail } from "./facet-model.mjs";

const WEATHER_GLYPH = { clear: "wxClear", cloudy: "wxCloudy", fog: "wxFog", rain: "wxRain", snow: "wxSnow", thunder: "wxThunder", unknown: "wxUnknown" };
const NEUTRAL_CHIP = { white: "#f4f1ea", gray: "#9a9690", black: "#2a2620" };
const colour = (value) => (/^#[0-9a-f]{3,8}$/i.test(String(value ?? "")) ? value : "transparent");
const ref = (dimension, id) => `data-facet="${esc(dimension)}|${esc(id)}"`;
const initials = (name) => String(name ?? "?").split(/\s+/).filter(Boolean).slice(0, 2).map((part) => part[0]).join("").toUpperCase();
const seeAll = (dimension) => `<button type="button" class="fbmore" data-see-all="${esc(dimension)}">See all</button>`;
const photos = (n) => (n === 1 ? "1 photo" : `${fmt(n)} photos`);

/** A value that holds every photo in view: shown, but it cannot narrow anything. It stays focusable so its tooltip can be read. */
const disabled = (tip) => `aria-disabled="true" data-tip="${esc(tip)}"`;

export function whenBlock(when) {
	if (!when) return "";
	const { buckets } = when;
	const max = Math.max(...buckets.map((bucket) => bucket.n), 1);
	const every = Math.max(1, Math.ceil(buckets.length / 7));
	const bars = buckets.map((bucket, i) => {
		const height = bucket.n ? Math.max(8, (Math.sqrt(bucket.n) / Math.sqrt(max)) * 100) : 3;
		return `<button type="button" class="hb ${bucket.n ? "" : "zero"}" data-bucket="${esc(bucket.id)}" ${bucket.n ? ref("date", bucket.id) : "disabled"} aria-label="${esc(bucket.name)}, ${photos(bucket.n)}"><i style="height:${height.toFixed(1)}%"></i><span>${i % every === 0 ? esc(bucket.short) : ""}</span></button>`;
	}).join("");
	return `<div class="fb fb-when" data-key="when"><div class="fbh">When</div><div class="hist">${bars}</div></div>`;
}

export function peopleBlock(people, pictures) {
	if (!people) return "";
	const faces = people.values.map((person) => {
		const url = pictures.portrait(person.id);
		const face = url ? `<img src="${esc(url)}" alt="">` : esc(initials(person.label));
		return `<button type="button" class="fperson" ${ref("person", person.id)} aria-label="${esc(person.label)}, ${photos(person.n)}"><span class="fp" data-portrait="${esc(person.id)}" style="${url ? "" : `background:${tint(person.id)}`}">${face}</span><span class="fn">${esc(person.label.split(" ")[0])}</span><span class="fc">${fmt(person.n)}</span></button>`;
	}).join("");
	return `<div class="fb fb-people" data-key="people"><div class="fbh">People${people.more ? seeAll("person") : ""}</div><div class="faces-row">${faces}</div></div>`;
}

/** A soft colour for a person without a face picture, the same for the same person. */
function tint(id) {
	let hash = 0;
	for (const ch of String(id)) hash = (hash * 31 + ch.charCodeAt(0)) >>> 0;
	return `hsl(${hash % 360} 38% 84%)`;
}

/**
 * The Places block; the small map is drawn into `.fmap` after the bar is on the page. The heading holds only what
 * fits over the map; the count of photos without a place sits on the map's corner, where it cannot run into the
 * block beside.
 */
export function placesBlock(places, map) {
	if (!places || !map || map.located === 0) return "";
	const unplaced = places.unplaced > 0 && places.unplacedId ? `<button type="button" class="fmeta fmap-un" ${ref("place", places.unplacedId)}>${fmt(places.unplaced)} unplaced</button>` : "";
	const head = `<div class="fbh">Places${places.more ? seeAll("place") : ""}<button type="button" class="fbmore" data-larger-map>Larger map</button></div>`;
	return `<div class="fb fb-places" data-key="places">${head}<div class="fmapbox"><div class="map fmap" data-fmap></div>${unplaced}</div></div>`;
}

export function eventsBlock(events, pictures) {
	if (!events) return "";
	const cards = events.values.map((event) => {
		const url = pictures.cover(event.id);
		return `<button type="button" class="pcardlet" ${ref("trip", event.id)} aria-label="${esc(event.label)}, ${photos(event.n)}"><span class="cv" data-cover="${esc(event.id)}">${url ? `<img src="${esc(url)}" alt="" loading="lazy">` : ""}<b>${fmt(event.n)}</b></span><span class="tt">${esc(event.label)}</span></button>`;
	}).join("");
	return `<div class="fb fb-events" data-key="events"><div class="fbh">Events${events.more ? seeAll("trip") : ""}</div><div class="cards">${cards}</div></div>`;
}

export function seenBlock(seen) {
	if (!seen) return "";
	const chips = seen.map((word) => `<button type="button" class="kwchip" ${ref("ai", word.id)}>${esc(word.label)} <b>${fmt(word.n)}</b></button>`).join("");
	return `<div class="fb fb-keywords" data-key="seen"><div class="fbh">Seen</div><div class="kwcloud">${chips}</div></div>`;
}

export function ageBlock(age) {
	if (!age || age.length === 0) return "";
	const chips = age.map((stage) => `<button type="button" class="kwchip" ${ref("age", stage.id)} data-testid="facet-age-${esc(stage.id.replace(/^age:/, ""))}">${esc(stage.label)} <b>${fmt(stage.n)}</b></button>`).join("");
	return `<div class="fb fb-age" data-key="age" data-testid="facet-block-age"><div class="fbh">Age</div><div class="kwcloud">${chips}</div></div>`;
}

const point = (angle, radius, centre) => [centre + radius * Math.sin((angle * Math.PI) / 180), centre - radius * Math.cos((angle * Math.PI) / 180)];
const pair = (xy) => `${xy[0].toFixed(1)} ${xy[1].toFixed(1)}`;

/** The hue wheel on a 100 × 100 canvas: 36 segments of 10°, stronger where there are more photos, the neutrals in the middle. */
export function wheelSvg(wheel) {
	const R = 50;
	const inner = R * 0.44;
	const hues = wheel.filter((seg) => !seg.neutral);
	const max = Math.max(1, ...hues.map((seg) => seg.n));
	let out = "";
	for (let i = 0; i < 36; i++) {
		const seg = hues.find((s) => s.index === i);
		const a0 = i * 10 + 0.6;
		const a1 = i * 10 + 9.4;
		const has = seg && seg.n > 0;
		const reach = has ? inner + (R - inner) * (0.45 + 0.55 * Math.sqrt(seg.n / max)) : R * 0.62;
		const d = `M${pair(point(a0, inner, R))}L${pair(point(a0, reach, R))}A${reach.toFixed(1)} ${reach.toFixed(1)} 0 0 1 ${pair(point(a1, reach, R))}L${pair(point(a1, inner, R))}A${inner.toFixed(1)} ${inner.toFixed(1)} 0 0 0 ${pair(point(a0, inner, R))}Z`;
		out += has
			? `<path d="${d}" fill="${colour(seg.swatch)}" fill-opacity="${(0.2 + 0.8 * (seg.n / max)).toFixed(2)}" ${ref("hue", seg.id)} tabindex="0" role="button" aria-label="${esc(seg.name)}, ${photos(seg.n)}"/>`
			: `<path d="${d}" class="empty" fill="hsl(${i * 10 + 5} 45% 70%)" aria-hidden="true"/>`;
	}
	const neutrals = wheel.filter((seg) => seg.neutral && seg.n > 0).sort((a, b) => a.index - b.index);
	const nmax = Math.max(1, ...neutrals.map((seg) => seg.n));
	const rr = inner - 1.5;
	neutrals.forEach((seg, k) => {
		const label = `aria-label="${esc(seg.name)}, ${photos(seg.n)}"`;
		const fill = colour(seg.swatch === undefined ? NEUTRAL_CHIP[seg.id.split(":")[1]] : seg.swatch);
		if (neutrals.length === 1) {
			out += `<circle cx="${R}" cy="${R}" r="${rr.toFixed(1)}" fill="${fill}" ${ref("hue", seg.id)} tabindex="0" role="button" ${label}/>`;
			return;
		}
		const a0 = (k * 360) / neutrals.length;
		const a1 = ((k + 1) * 360) / neutrals.length;
		out += `<path d="M${R} ${R}L${pair(point(a0, rr, R))}A${rr.toFixed(1)} ${rr.toFixed(1)} 0 ${a1 - a0 > 180 ? 1 : 0} 1 ${pair(point(a1, rr, R))}Z" fill="${fill}" fill-opacity="${(0.35 + 0.65 * (seg.n / nmax)).toFixed(2)}" ${ref("hue", seg.id)} tabindex="0" role="button" ${label}/>`;
	});
	return `<svg class="wheel" viewBox="0 0 100 100" role="group" aria-label="Hues">${out}</svg>`;
}

export function colorsBlock(colors) {
	if (!colors) return "";
	const list = colors.swatches.map((swatch) =>
		`<button type="button" class="cswatch" ${ref("color", swatch.id)} aria-label="${esc(swatch.label)}, ${fmt(swatch.n)}"><i class="sw" style="background:${colour(swatch.swatch)}"></i><span class="cs-l">${esc(swatch.label)}</span><b>${fmt(swatch.n)}</b></button>`).join("");
	return `<div class="fb fb-colors" data-key="colors"><div class="fbh">Colors</div><div class="cbody">${wheelSvg(colors.wheel)}<div class="clist">${list}</div></div></div>`;
}

export function weatherBlock(weather) {
	if (!weather) return "";
	const tiles = weather.tiles.map((tile) => {
		const glyph = GLYPHS[WEATHER_GLYPH[tile.name]] ?? "";
		return `<button type="button" class="dtile wx wx-${esc(tile.name)}" ${tile.all ? disabled(`All ${fmt(tile.n)}`) : ref("weather", tile.id)} aria-label="${esc(tile.label)}, ${fmt(tile.n)}">${glyph}<b>${fmt(tile.n)}</b><span>${esc(tile.label)}</span></button>`;
	}).join("");
	let side = "";
	if (weather.strip) {
		const max = Math.max(1, ...weather.strip.map((band) => band.n));
		const bars = weather.strip.map((band) =>
			`<button type="button" class="tb ${esc(band.name)}" style="--h:${band.n ? Math.max(12, (band.n / max) * 100).toFixed(0) : 0}%" ${band.active ? ref("weather", band.id) : "disabled"} aria-label="${esc(band.label)}, ${fmt(band.n)}"><i></i></button>`).join("");
		const without = weather.without ? `<button type="button" class="fmeta" ${ref("weather", weather.without.id)}>${fmt(weather.without.n)} without</button>` : "";
		side = `<div class="wxside"><div class="tstrip">${bars}</div>${without ? `<div class="trange">${without}</div>` : ""}</div>`;
	}
	return `<div class="fb fb-weather" data-key="weather"><div class="fbh">Weather</div><div class="wxbody"><div class="dtiles">${tiles}</div>${side}</div></div>`;
}

function tileButtons(tiles, extra = "") {
	return tiles.map((tile) => {
		const tip = tile.dimension === "detail" || tile.dimension === "file" ? `All ${fmt(tile.n)} are ${tile.short.toLowerCase()}` : `All ${fmt(tile.n)}`;
		return `<button type="button" class="dtile ${extra}" ${tile.all ? disabled(tip) : ref(tile.dimension, tile.id)} aria-label="${esc(tile.short)}, ${fmt(tile.n)}">${captureGlyph(tile.glyph)}<b>${fmt(tile.n)}</b><span>${esc(tile.short)}</span></button>`;
	}).join("");
}

export function captureBlock(tiles) {
	return tiles.length ? `<div class="fb fb-capture" data-key="capture"><div class="fbh">Capture</div><div class="dtiles">${tileButtons(tiles, "cap")}</div></div>` : "";
}

export function detailsBlock(tiles) {
	return tiles.length ? `<div class="fb fb-details" data-key="details"><div class="fbh">Details</div><div class="dtiles">${tileButtons(tiles)}</div></div>` : "";
}

export function sourcesBlock(sources) {
	if (!sources || sources.segs.length === 0) return "";
	const sum = sources.segs.reduce((acc, seg) => acc + seg.n, 0);
	const segs = sources.segs.map((seg) => {
		const glyph = GLYPHS[KIND_GLYPH[seg.kind] ?? "other"] ?? "";
		const detail = segmentDetail(seg.n / sum, sources.devices);
		const inner = detail === "full" ? `${glyph}<span class="kl">${esc(seg.label)}</span><b>${fmt(seg.n)}</b>` : detail === "count" ? `${glyph}<b>${fmt(seg.n)}</b>` : detail === "glyph" ? glyph : "";
		const tip = disabled(`All ${fmt(seg.n)} are from ${seg.label}`);
		return `<button type="button" class="kseg k-${esc(seg.kind)} ${sources.devices ? "dev" : ""}" style="flex:${seg.n}" ${seg.all ? tip : ref("source", seg.id)} aria-label="${esc(seg.label)}, ${photos(seg.n)}">${inner}</button>`;
	}).join("");
	const below = sources.below.map((seg) => `<button type="button" ${ref("source", seg.id)}>${esc(seg.label)} <b>${fmt(seg.n)}</b></button>`).join("<span>·</span>");
	const path = sources.path.length ? `<span class="fbpath">${esc(sources.path.join(" › "))}</span>` : "";
	return `<div class="fb fb-sources" data-key="sources"><div class="fbh">Sources${path}</div><div class="kbar">${segs}</div><div class="kdev">${below}</div></div>`;
}
