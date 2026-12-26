// "Same person?" on the People page: records the library may hold twice, such as a person you named and the same
// person named a little otherwise in the files of an import. The People page shows at most two compact rows with an
// "All N" link to open the full list in a modal sheet where every pair shows all reasons, name choices, and face crops
// on demand. "Same person" merges them at once and "Not the same" puts the pair aside for good; both can be undone.
import { esc, fmt } from "../ui/format.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { yearsText } from "./model.mjs";
import { photoSrc } from "../ui/veil.mjs";
import { openSamePersonSheet } from "./same-person-sheet.mjs";

/** The most pairs one read gives. */
const PAIRS_PAGE = 100;
/** Compact pairs shown directly on the People page. */
export const SHOWN = 2;
/** Typical faces requested per person; kept identical between the section and sheet so the engine's face cache stays warm. */
export const FACES = 4;
/** How long to wait before asking again while the engine is still working out the pairs, and how many times in a row. */
const PENDING_RETRY_MS = 2000;
const PENDING_TRIES = 5;

/** "8 photos", "1 photo", or "No photos". */
const photoCountText = (count) => (count ? `${fmt(count)} ${count === 1 ? "photo" : "photos"}` : "No photos");

/** The small line under a record's name: "12 photos · 2008–2019 · named by you". */
export function sideLine(side) {
	const photos = photoCountText(side.photoCount);
	const made = side.createdBy === "user" ? "named by you" : "from the files";
	return [photos, yearsText(side.firstYear, side.lastYear), made].filter(Boolean).join(" · ");
}

/** The names a card offers to keep, the suggested one first; one name when both records are spelt alike. */
export function nameChoices(pair) {
	const names = [pair.keep.name, pair.a.name, pair.b.name].filter(Boolean);
	return names.filter((name, at) => names.indexOf(name) === at);
}

/** What "Same person" asks of the engine: the record that goes, the one that stays, and the name it keeps. */
export function mergeOf(pair, name = pair.keep.name) {
	const into = pair.keep.personId;
	const from = pair.a.personId === into ? pair.b.personId : pair.a.personId;
	return { from, into, name };
}

/**
 * The main reason a pair is offered: a face named both ways first, else the first agreeing reason.
 * @param {object} pair
 */
export function mainReason(pair) {
	return pair?.agree?.find((reason) => reason.dimension === "sameFace") ?? pair?.agree?.[0] ?? null;
}

/**
 * The order the cards show in: the ones already shown keep their place, answered ones leave, new ones follow in the
 * engine's order. Returns the keys.
 * @param {string[]} shown  the keys in the order they show now
 * @param {{ key: string }[]} pairs  the engine's pairs, strongest first
 * @param {Set<string> | Map<string, unknown>} answered  pairs answered here that the engine may not have caught up with yet
 */
export function arrange(shown, pairs, answered = new Set()) {
	const present = new Set(pairs.map((pair) => pair.key));
	const kept = shown.filter((key) => present.has(key) && !answered.has(key));
	const known = new Set(kept);
	return [...kept, ...pairs.map((pair) => pair.key).filter((key) => !known.has(key) && !answered.has(key))];
}

/** "3 people may be in the library twice". */
export const countLine = (total) => `${fmt(total)} ${total === 1 ? "person" : "people"} may be in the library twice`;

/** Whether a pair has any face crops or together photos to reveal on demand. */
function hasDeferredFaces(pair) {
	return Boolean(
		pair.a?.faces?.length
		|| pair.b?.faces?.length
		|| pair.agree?.some((reason) => reason.faceIds?.length)
		|| pair.disagree?.some((reason) => reason.minnexItemIds?.length),
	);
}

/**
 * Deferred face crops and together photos for a pair card inside the full-list sheet.
 * @param {object} pair
 * @param {{ pictures: { faceImage: Function }, thumbnail: (minnexItemId: string) => string }} options
 */
export function pairFacesHtml(pair, { pictures, thumbnail }) {
	const sideFaces = (person) => (person.faces?.length
		? `<div class="pp-pair-fgroup"><span class="pp-pair-flabel">${esc(person.name)}</span><span class="pp-pair-faces">${person.faces.slice(0, FACES).map((faceId) => `<i>${pictures.faceImage(faceId)}</i>`).join("")}</span></div>`
		: "");
	const sides = pair.a?.faces?.length || pair.b?.faces?.length
		? `<div class="pp-pair-fwho">${sideFaces(pair.a)}${sideFaces(pair.b)}</div>`
		: "";
	const agreeFaces = (pair.agree ?? [])
		.filter((reason) => reason.faceIds?.length)
		.map((reason) => `<div class="pp-pair-freason"><span>${esc(reason.words)}</span><span class="pp-pair-faces small">${reason.faceIds.slice(0, FACES).map((faceId) => `<i>${pictures.faceImage(faceId)}</i>`).join("")}</span></div>`)
		.join("");
	const disagreePhotos = (pair.disagree ?? [])
		.filter((reason) => reason.minnexItemIds?.length)
		.map((reason) => `<div class="pp-pair-freason"><span>${esc(reason.words)}</span><span class="pp-pair-photos">${reason.minnexItemIds.map((id) => `<img ${photoSrc(thumbnail(id))} alt="" loading="lazy">`).join("")}</span></div>`)
		.join("");
	return `${sides}${agreeFaces}${disagreePhotos}`;
}

/**
 * One compact row's markup for the People page.
 * @param {object} pair  a pair as the engine gives it
 * @param {{ chosen?: string, pictures: { avatar: Function } }} options
 */
export function pairRow(pair, { chosen = pair.keep.name, pictures }) {
	const side = (person) => `<div class="pp-pair-rside">${pictures.avatar({ id: person.personId, name: person.name, portrait: person.portrait }, 2.5, "pp-pair-av")}`
		+ `<span class="pp-pair-rid"><b class="pp-pair-rname" title="${esc(person.name)}">${esc(person.name)}</b>`
		+ `<span class="pp-pair-rmeta">${esc(photoCountText(person.photoCount))}</span></span></div>`;
	const reasonText = mainReason(pair)?.words ?? "";
	const choices = nameChoices(pair);
	const keep = choices.length < 2
		? '<span class="pp-pair-rkeep"></span>'
		: `<label class="pp-pair-rkeep"><span class="pp-pair-rklabel">Keep</span><select class="pp-pair-select" data-keep="${esc(pair.key)}" aria-label="Keep the name">${choices.map((name) => `<option value="${esc(name)}"${name === chosen ? " selected" : ""}>${esc(name)}</option>`).join("")}</select></label>`;
	return `<article class="pp-pair-row" data-pair="${esc(pair.key)}">${side(pair.a)}${side(pair.b)}`
		+ `<span class="pp-pair-rwhy" title="${esc(reasonText)}">${esc(reasonText)}</span>`
		+ `${keep}`
		+ `<span class="pp-pair-rbtns"><button type="button" class="btn primary" data-same="${esc(pair.key)}">Same person</button><button type="button" class="btn" data-not="${esc(pair.key)}">Not the same</button></span></article>`;
}

/**
 * One card's markup.
 * @param {object} pair  a pair as the engine gives it
 * @param {{ chosen?: string, pictures: { avatar: Function, faceImage: Function }, thumbnail: (minnexItemId: string) => string, facesOpen?: boolean, expanded?: boolean, keepPrefix?: string }} options
 */
export function pairCard(pair, { chosen = pair.keep.name, pictures, thumbnail, facesOpen = true, expanded = false, keepPrefix = "keep" }) {
	const side = (person) => `<div class="pp-pair-side">${pictures.avatar({ id: person.personId, name: person.name, portrait: person.portrait }, facesOpen ? 4.5 : 3.25, "pp-pair-av")}`
		+ `<span class="pp-pair-id"><b class="pp-pair-name">${esc(person.name)}</b><span class="pp-pair-meta">${esc(sideLine(person))}</span></span>`
		+ `${facesOpen ? `<span class="pp-pair-faces">${(person.faces ?? []).slice(0, FACES).map((faceId) => `<i>${pictures.faceImage(faceId)}</i>`).join("")}</span>` : ""}</div>`;
	const faces = (reason) => (facesOpen && reason.faceIds?.length ? `<span class="pp-pair-faces small">${reason.faceIds.slice(0, FACES).map((faceId) => `<i>${pictures.faceImage(faceId)}</i>`).join("")}</span>` : "");
	const photos = (reason) => (facesOpen && reason.minnexItemIds?.length ? `<span class="pp-pair-photos">${reason.minnexItemIds.map((id) => `<img ${photoSrc(thumbnail(id))} alt="" loading="lazy">`).join("")}</span>` : "");
	const agree = (pair.agree ?? []).map((reason) => `<li>${esc(reason.words)}${faces(reason)}</li>`).join("");
	const disagree = (pair.disagree ?? []).map((reason) => `<li>${esc(reason.words)}${photos(reason)}</li>`).join("");
	const deferred = !facesOpen && hasDeferredFaces(pair)
		? `<details class="pp-pair-details" data-faces-for="${esc(pair.key)}"${expanded ? ' open data-loaded="1"' : ""}><summary>Show faces</summary><div class="pp-pair-deferred" data-faces-body>${expanded ? pairFacesHtml(pair, { pictures, thumbnail }) : ""}</div></details>`
		: "";
	const choices = nameChoices(pair);
	const keep = choices.length < 2 ? "" : `<fieldset class="pp-pair-keep"><legend>Keep the name</legend>${choices.map((name) => `<label><input type="radio" name="${esc(keepPrefix)}-${esc(pair.key)}" value="${esc(name)}" data-keep="${esc(pair.key)}"${name === chosen ? " checked" : ""}> ${esc(name)}</label>`).join("")}</fieldset>`;
	return `<article class="pp-pair" data-pair="${esc(pair.key)}"><div class="pp-pair-who">${side(pair.a)}${side(pair.b)}</div>`
		+ `${agree ? `<ul class="pp-pair-why">${agree}</ul>` : ""}${disagree ? `<ul class="pp-pair-why pp-pair-not">${disagree}</ul>` : ""}`
		+ `${deferred}`
		+ `<div class="pp-pair-acts">${keep}<span class="pp-pair-btns"><button type="button" class="btn primary" data-same="${esc(pair.key)}">Same person</button><button type="button" class="btn" data-not="${esc(pair.key)}">Not the same</button></span></div></article>`;
}

/**
 * @param {import("./people-page.mjs").Env} env
 * @param {{ onCount?: (count: number) => void }} [options]
 */
export function createSamePerson(env, { onCount } = {}) {
	const { people, index, pictures, context } = env;
	const el = document.createElement("div");
	el.className = "pp-slot";
	let total = 0;
	let order = [];
	const byKey = new Map();
	/** Pairs answered here: they never come back while the engine catches up. */
	const answered = new Map();
	/** The name chosen on a row or card, by pair. */
	const chosen = new Map();
	let tries = 0;
	let retry = 0;
	let reading = 0;
	let destroyed = false;
	let sheet = null;

	const thumbnail = (minnexItemId) => context.engine.items.thumbnailUrl(minnexItemId, "small");

	/** Compact page for the People page: two shown, one ready to move up, plus headroom for unanswered lag. */
	async function readCompact() {
		const limit = Math.min(PAIRS_PAGE, SHOWN + 1 + answered.size);
		return people.samePerson({ offset: 0, limit, faces: FACES });
	}

	/** Every pair, a read of the engine's most at a time (for the full-list sheet). */
	async function readAllPairs() {
		const first = await people.samePerson({ offset: 0, limit: PAIRS_PAGE, faces: FACES });
		const pairs = [...(first.pairs ?? [])];
		while (pairs.length < (first.total ?? 0)) {
			const page = await people.samePerson({ offset: pairs.length, limit: PAIRS_PAGE, faces: FACES });
			if (!page.pairs?.length) break;
			pairs.push(...page.pairs);
		}
		return { ...first, pairs };
	}

	function applyAnswer(answer, allLoaded) {
		clearTimeout(retry);
		// Pending: the first pairs, or new ones after a change, are being worked out; the pairs answered are older.
		if (!answer.pending) tries = 0;
		else if (tries < PENDING_TRIES) {
			tries += 1;
			retry = setTimeout(() => { reload(); }, PENDING_RETRY_MS);
		}
		const rawPairs = answer.pairs ?? [];
		const engineTotal = answer.total ?? 0;
		const rawKeys = new Set(rawPairs.map((pair) => pair.key));
		const complete = allLoaded || rawPairs.length >= engineTotal;
		for (const [key, meta] of answered) {
			if (rawKeys.has(key)) {
				if (answer.pending) meta.sawPending = true;
			} else if (complete || (!answer.pending && meta.sawPending) || (meta.rank >= 0 && meta.rank < rawPairs.length)) {
				answered.delete(key);
			} else if (answer.pending) {
				meta.sawPending = true;
			}
		}
		const pairs = rawPairs.filter((pair) => !answered.has(pair.key));
		total = Math.max(0, engineTotal - answered.size);
		byKey.clear();
		for (const pair of pairs) byKey.set(pair.key, pair);
		order = arrange(order, pairs, answered);
		renderAll();
	}

	async function loadCompact() {
		const read = ++reading;
		let answer;
		try {
			answer = await readCompact();
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			return;
		}
		if (destroyed || read !== reading) return;
		applyAnswer(answer, false);
	}

	async function loadAll() {
		const read = ++reading;
		const answer = await readAllPairs();
		if (destroyed || read !== reading) return;
		applyAnswer(answer, true);
	}

	function reload() {
		if (sheet) {
			return loadAll().catch((error) => {
				if (error?.name !== "AbortError") console.error(error);
			});
		}
		return loadCompact();
	}

	let drawnHtml = "";

	function render() {
		const active = document.activeElement;
		const activeInSection = active && el.contains?.(active) ? active : null;
		const focusAct = activeInSection?.dataset?.act ?? null;
		const focusKind = activeInSection?.dataset?.same ? "same" : activeInSection?.dataset?.not ? "not" : null;
		const focusRow = focusKind ? [...(el.querySelectorAll?.(".pp-pair-row") ?? [])].findIndex((row) => row.contains?.(activeInSection)) : -1;
		const shown = order.slice(0, SHOWN).map((key) => byKey.get(key)).filter(Boolean);
		if (shown.length === 0) {
			if (drawnHtml !== "") {
				drawnHtml = "";
				patchHtml(el, "");
			}
			return;
		}
		const more = total > SHOWN ? `<button type="button" class="linkbtn pp-pairs-all" data-act="all">All ${esc(fmt(total))}</button>` : "";
		const nextHtml = `<section class="pp-sec pp-same"><div class="pp-h"><h2 class="pg-h">Same person?</h2><span class="pp-count">${esc(countLine(total))}</span>${more}</div>`
			+ `<div class="pp-pairs pp-pairs-compact">${shown.map((pair) => pairRow(pair, { chosen: chosen.get(pair.key), pictures })).join("")}</div></section>`;
		if (nextHtml === drawnHtml) return;
		drawnHtml = nextHtml;
		patchHtml(el, nextHtml);
		if (focusAct === "all") {
			el.querySelector?.('[data-act="all"]')?.focus?.({ preventScroll: true });
		} else if (focusKind && focusRow >= 0) {
			const rows = el.querySelectorAll?.(".pp-pair-row") ?? [];
			const nextRow = rows[Math.min(focusRow, rows.length - 1)];
			const target = nextRow?.querySelector?.(`[data-${focusKind}]`) ?? el.querySelector?.('[data-act="all"]');
			target?.focus?.({ preventScroll: true });
		}
	}

	function renderAll() {
		onCount?.(total);
		render();
		sheet?.render();
	}

	function choose(key, name) {
		chosen.set(key, name);
		for (const control of el.querySelectorAll?.("[data-keep]") ?? []) {
			if (control.dataset?.keep === key && control.value !== name) control.value = name;
		}
		sheet?.syncChoice(key, name);
	}

	function restoreOrder(pair, rank) {
		byKey.set(pair.key, pair);
		const without = order.filter((key) => key !== pair.key);
		const at = rank >= 0 ? Math.min(rank, without.length) : 0;
		without.splice(at, 0, pair.key);
		order = without;
	}

	/** The row/card leaves at once; the answer is written, and taken back when the engine refuses it. */
	async function answer(pair, write, message) {
		if (answered.has(pair.key)) return null;
		const rank = order.indexOf(pair.key);
		answered.set(pair.key, { rank, sawPending: false });
		order = order.filter((key) => key !== pair.key);
		total = Math.max(0, total - 1);
		renderAll();
		let result;
		try {
			result = await write();
		} catch (error) {
			answered.delete(pair.key);
			restoreOrder(pair, rank);
			total += 1;
			renderAll();
			env.say(`Not saved. ${error.message}`);
			await reload();
			return null;
		}
		env.say(message, async () => {
			await people.undo(result.changeSetId);
			answered.delete(pair.key);
			restoreOrder(pair, rank);
			total += 1;
			renderAll();
			index.load();
			await reload();
		});
		await reload();
		return result;
	}

	async function decide(key, kind) {
		const pair = byKey.get(key);
		if (!pair) return null;
		if (kind === "same") {
			const { from, into, name } = mergeOf(pair, chosen.get(pair.key));
			const merged = await answer(pair, () => people.mergeKeeping(from, into, name, "people_page"), `Merged into ${name}`);
			if (merged) index.load();
			return merged;
		}
		return answer(pair, () => people.rejectSame(pair.a.personId, pair.b.personId, "people_page"), "Not offered as one person again");
	}

	const model = {
		total: () => total,
		pairs: () => order.map((key) => byKey.get(key)).filter(Boolean),
		getPair: (key) => byKey.get(key),
		chosenName: (key) => chosen.get(key),
		thumbnail,
		choose,
		decide,
		loadAll,
	};

	function openSheet() {
		if (sheet) return;
		sheet = openSamePersonSheet({
			env,
			model,
			onClosed: () => {
				sheet = null;
				if (!destroyed && (!document.activeElement || document.activeElement === document.body)) {
					const target = el.querySelector?.('[data-act="all"]') ?? el.querySelector?.(".pp-pair-row button");
					target?.focus?.({ preventScroll: true });
				}
				env.refresh?.();
			},
		});
	}

	el.addEventListener("change", (event) => {
		const control = event.target.closest("[data-keep]");
		if (control) choose(control.dataset.keep, control.value);
	});

	el.addEventListener("click", async (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		if (button.dataset.act === "all") {
			openSheet();
			return;
		}
		if (button.dataset.same) {
			await decide(button.dataset.same, "same");
		} else if (button.dataset.not) {
			await decide(button.dataset.not, "not");
		}
	});

	return {
		el,
		load: reload,
		openSheet,
		destroy: () => {
			destroyed = true;
			clearTimeout(retry);
			sheet?.close();
		},
	};
}
