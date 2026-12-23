// The removable similarity filter bar (FR-08-012, M8 Section 4.4): stays completely hidden when no
// similarity filter is active. Invoked from a photo action ("Find similar / nearby") or restored from a
// saved smart album, it exposes plain-language likeness presets and a percentage slider (never raw cosine
// distances), optional capture time and position constraints, "Add as a copy", and "Clear".
import { sameDistance } from "../albums/model.mjs";
import { esc } from "../ui/format.mjs";

/** Default copy-descriptor distance (1 - cosine, M8 Section 5.5). */
export const DEFAULT_PICTURE_DISTANCE = 0.598908;

/** Plain-language likeness presets mapped to internal descriptor distances (1 - cosine). */
export const LIKENESS_PRESETS = Object.freeze([
	{ key: "close", label: "Exact & close", picture: 0.25, likeness: 75 },
	{ key: "similar", label: "Similar", picture: DEFAULT_PICTURE_DISTANCE, likeness: 40 },
	{ key: "broad", label: "Broad", picture: 0.85, likeness: 15 },
]);

/** Converts an internal picture distance (0 = identical, 1+ = unrelated) to an integer likeness percentage (0-100). */
export function pictureDistanceToLikeness(picture) {
	const value = Number(picture);
	if (!Number.isFinite(value)) return 40;
	const clamped = Math.max(0, Math.min(1, 1 - value));
	return Math.round(clamped * 100);
}

/** Converts an integer likeness percentage (0-100) to an internal picture distance (0-1). */
export function likenessToPictureDistance(likeness) {
	const value = Number(likeness);
	if (!Number.isFinite(value)) return DEFAULT_PICTURE_DISTANCE;
	const clamped = Math.max(0, Math.min(100, Math.round(value)));
	return Math.round((1 - clamped / 100) * 1000) / 1000;
}

/** Returns the matching preset key for an internal picture distance, or null for a custom slider value. */
export function presetForPictureDistance(picture) {
	const value = Number(picture);
	if (!Number.isFinite(value)) return "similar";
	for (const preset of LIKENESS_PRESETS) {
		if (Math.abs(value - preset.picture) <= 0.005) return preset.key;
	}
	return null;
}

/**
 * Splits a whole number of seconds into days, hours and minutes strings for the Capture time inputs.
 * @param {number | null | undefined} seconds
 * @returns {{ days: string, hours: string, minutes: string }}
 */
export function splitDurationSeconds(seconds) {
	if (seconds == null || !Number.isFinite(seconds) || seconds < 0) return { days: "", hours: "", minutes: "" };
	const totalMinutes = Math.floor(seconds / 60);
	const days = Math.floor(totalMinutes / (24 * 60));
	const hours = Math.floor((totalMinutes % (24 * 60)) / 60);
	const minutes = totalMinutes % 60;
	return { days: String(days), hours: String(hours), minutes: String(minutes) };
}

/**
 * Parses the days, hours and minutes input strings into seconds, or undefined when all three are empty,
 * or null when a typed value is invalid.
 * @param {string} daysText
 * @param {string} hoursText
 * @param {string} minutesText
 * @returns {number | undefined | null}
 */
export function parseDurationSeconds(daysText, hoursText, minutesText) {
	const d = String(daysText ?? "").trim();
	const h = String(hoursText ?? "").trim();
	const m = String(minutesText ?? "").trim();
	if (d === "" && h === "" && m === "") return undefined;
	const parsePart = (text) => {
		if (text === "") return 0;
		const value = Number(text);
		return Number.isFinite(value) && value >= 0 ? value : null;
	};
	const days = parsePart(d);
	const hours = parsePart(h);
	const minutes = parsePart(m);
	if (days === null || hours === null || minutes === null) return null;
	return Math.round(days * 86400 + hours * 3600 + minutes * 60);
}

/**
 * Mounts the removable similarity filter bar. Stays hidden with empty markup whenever no similarity filter is active.
 * @param {HTMLElement} host
 * @param {{ selected: () => string[], apply: (distance: object | null) => void | Promise<void>, addCopies: (anchorId: string, ids: string[]) => Promise<void>, thumbnailUrl?: (id: string) => string }} hooks
 */
export function mountDistanceFilter(host, hooks) {
	let anchor = null;
	let pictureValue = DEFAULT_PICTURE_DISTANCE;
	let showTime = false;
	let daysText = "";
	let hoursText = "";
	let minutesText = "";
	let showPosition = false;
	let positionText = "";
	let error = "";
	let busy = false;
	let lastApplied = null;

	const selectedIds = () => hooks.selected?.() ?? [];
	const joinableIds = () => (anchor ? selectedIds().filter((id) => id !== anchor) : []);

	/** Builds the distance payload from current controls, or undefined if an active numeric field is invalid. */
	function buildDistance() {
		if (!anchor) return null;
		if (!Number.isFinite(pictureValue) || pictureValue < 0 || pictureValue > 2) return undefined;
		const out = { minnexItemId: anchor, picture: pictureValue };
		if (showTime) {
			const seconds = parseDurationSeconds(daysText, hoursText, minutesText);
			if (seconds === null) return undefined;
			if (seconds !== undefined) out.timeSeconds = seconds;
		}
		if (showPosition) {
			const posTrim = String(positionText ?? "").trim();
			if (posTrim !== "") {
				const metres = Number(posTrim);
				if (!Number.isFinite(metres) || metres < 0) return undefined;
				out.positionMetres = metres;
			}
		}
		return out;
	}

	function emit(force = false) {
		const next = buildDistance();
		if (next === undefined) return;
		if (!force && sameDistance(next, lastApplied)) return;
		lastApplied = next;
		hooks.apply?.(next);
	}

	function updateAlert() {
		const el = host.querySelector("[data-dist-alert]");
		if (!el) return;
		el.textContent = error;
		el.hidden = !error;
	}

	function updateJoinButton() {
		const button = host.querySelector('[data-testid="distance-filter-add-as-copy"]');
		if (!button) return;
		button.disabled = busy || joinableIds().length === 0;
	}

	function updateLikenessDisplay() {
		const likeness = pictureDistanceToLikeness(pictureValue);
		const activePreset = presetForPictureDistance(pictureValue);
		const valueEl = host.querySelector("[data-dist-likeness-value]");
		if (valueEl) valueEl.textContent = `${likeness}%`;
		for (const button of host.querySelectorAll("[data-dist-preset]")) {
			const on = button.dataset.distPreset === activePreset;
			button.classList.toggle("on", on);
			button.setAttribute("aria-checked", String(on));
		}
	}

	function render() {
		if (!anchor) {
			host.hidden = true;
			host.innerHTML = "";
			return;
		}
		host.hidden = false;
		const likeness = pictureDistanceToLikeness(pictureValue);
		const activePreset = presetForPictureDistance(pictureValue);
		const joinDisabled = busy || joinableIds().length === 0;
		const thumbUrl = typeof hooks.thumbnailUrl === "function" ? hooks.thumbnailUrl(anchor) : "";
		const thumbHtml = thumbUrl ? `<img class="simbar-thumb" src="${esc(thumbUrl)}" alt="" width="36" height="36">` : "";
		const presetsHtml = `<div class="simbar-presets" role="radiogroup" aria-label="Likeness level">${LIKENESS_PRESETS.map((preset) => {
			const on = preset.key === activePreset;
			return `<button type="button" role="radio" class="simbar-preset${on ? " on" : ""}" data-dist-preset="${preset.key}" aria-checked="${on}">${esc(preset.label)}</button>`;
		}).join("")}</div>`;
		const sliderHtml = `<label class="simbar-slider" data-testid="distance-filter-picture"><span class="simbar-lbl">Likeness</span><input type="range" name="likeness" min="0" max="100" step="1" value="${likeness}" aria-label="Likeness percentage"><span class="simbar-pct" data-dist-likeness-value>${likeness}%</span></label>`;
		const addButtons = (!showTime || !showPosition)
			? `<div class="simbar-adds">${!showTime ? '<button type="button" class="linkbtn" data-dist-add="time">Add capture time</button>' : ""}${!showPosition ? '<button type="button" class="linkbtn" data-dist-add="position">Add position</button>' : ""}</div>`
			: "";
		const timeRow = showTime
			? `<div class="simbar-constraint" data-testid="distance-filter-time"><span id="fdist-time-label" class="simbar-lbl">Capture time</span><div class="simbar-time" role="group" aria-labelledby="fdist-time-label"><label class="simbar-num"><input type="number" name="dd" min="0" step="1" value="${esc(daysText)}" aria-label="Days"><span>days</span></label><label class="simbar-num"><input type="number" name="hh" min="0" step="1" value="${esc(hoursText)}" aria-label="Hours"><span>hours</span></label><label class="simbar-num"><input type="number" name="mm" min="0" step="1" value="${esc(minutesText)}" aria-label="Minutes"><span>min</span></label></div><button type="button" class="linkbtn" data-dist-remove="time">Remove</button></div>`
			: "";
		const positionRow = showPosition
			? `<div class="simbar-constraint" data-testid="distance-filter-position"><label class="simbar-lbl" for="fdist-position">Position</label><div class="simbar-pos"><input id="fdist-position" class="simbar-input" type="number" name="position" min="0" step="1" value="${esc(positionText)}" aria-label="Position in metres"><span class="simbar-unit">m</span></div><button type="button" class="linkbtn" data-dist-remove="position">Remove</button></div>`
			: "";
		const extraRow = showTime || showPosition ? `<div class="simbar-extra">${timeRow}${positionRow}</div>` : "";
		const alertHtml = `<p class="simbar-alert" role="alert" data-dist-alert${error ? "" : " hidden"}>${esc(error)}</p>`;

		host.innerHTML = `<section class="simbar" data-testid="distance-filter" aria-label="Similar and nearby photos">`
			+ `<div class="simbar-main">${thumbHtml}<div class="simbar-title"><b>Similar &amp; nearby</b></div>${presetsHtml}${sliderHtml}${addButtons}`
			+ `<div class="simbar-actions"><button type="button" class="btn primary" data-testid="distance-filter-add-as-copy" data-dist-join${joinDisabled ? " disabled" : ""}>Add as a copy</button><button type="button" class="linkbtn" data-dist-clear>Clear</button></div></div>`
			+ `${extraRow}${alertHtml}</section>`;
	}

	function handleFieldChange(target) {
		if (!target?.getAttribute) return;
		const name = target.getAttribute("name");
		if (name === "likeness") {
			const pct = Number(target.value);
			if (!Number.isFinite(pct) || pct < 0 || pct > 100) return;
			pictureValue = likenessToPictureDistance(pct);
			updateLikenessDisplay();
		} else if (name === "dd") daysText = target.value;
		else if (name === "hh") hoursText = target.value;
		else if (name === "mm") minutesText = target.value;
		else if (name === "position") positionText = target.value;
		else return;
		error = "";
		updateAlert();
		emit();
	}

	host.addEventListener("input", (e) => handleFieldChange(e.target));
	host.addEventListener("change", (e) => handleFieldChange(e.target));

	host.addEventListener("click", async (e) => {
		const presetBtn = e.target.closest("[data-dist-preset]");
		if (presetBtn && anchor) {
			const preset = LIKENESS_PRESETS.find((entry) => entry.key === presetBtn.dataset.distPreset);
			if (!preset) return;
			pictureValue = preset.picture;
			const slider = host.querySelector('input[name="likeness"]');
			if (slider) slider.value = String(preset.likeness);
			updateLikenessDisplay();
			error = "";
			updateAlert();
			emit();
			return;
		}

		const add = e.target.closest("[data-dist-add]");
		if (add) {
			const which = add.dataset.distAdd;
			if (which === "time") {
				showTime = true;
				daysText = "";
				hoursText = "";
				minutesText = "";
				render();
				host.querySelector('input[name="dd"]')?.focus();
			} else if (which === "position") {
				showPosition = true;
				positionText = "";
				render();
				host.querySelector('input[name="position"]')?.focus();
			}
			return;
		}

		const remove = e.target.closest("[data-dist-remove]");
		if (remove) {
			const which = remove.dataset.distRemove;
			if (which === "time") {
				showTime = false;
				daysText = "";
				hoursText = "";
				minutesText = "";
			} else if (which === "position") {
				showPosition = false;
				positionText = "";
			}
			error = "";
			render();
			host.querySelector(`[data-dist-add="${which}"]`)?.focus();
			emit();
			return;
		}

		if (e.target.closest("[data-dist-clear]")) {
			anchor = null;
			showTime = false;
			daysText = "";
			hoursText = "";
			minutesText = "";
			showPosition = false;
			positionText = "";
			error = "";
			lastApplied = null;
			render();
			hooks.apply?.(null);
			return;
		}

		if (e.target.closest("[data-dist-join]")) {
			if (busy || !anchor) return;
			const ids = joinableIds();
			if (ids.length === 0) return;
			busy = true;
			error = "";
			updateAlert();
			updateJoinButton();
			try {
				await hooks.addCopies?.(anchor, ids);
			} catch (failure) {
				error = failure?.message ?? "Could not add copies.";
				updateAlert();
			} finally {
				busy = false;
				updateJoinButton();
			}
		}
	});

	render();

	return Object.freeze({
		/** Starts the similarity filter anchored on a single photo with the default "Similar" likeness. */
		start(minnexItemId) {
			if (!minnexItemId) return;
			anchor = minnexItemId;
			pictureValue = DEFAULT_PICTURE_DISTANCE;
			showTime = false;
			daysText = "";
			hoursText = "";
			minutesText = "";
			showPosition = false;
			positionText = "";
			error = "";
			render();
			emit(true);
		},
		/** Updates the Add as a copy button when grid selection changes without disturbing focused inputs. */
		sync() {
			if (anchor) updateJoinButton();
		},
		/** Sets or clears the distance filter from saved state (smart album, undo, header chip). */
		setDistance(distance) {
			error = "";
			if (!distance) {
				anchor = null;
				showTime = false;
				daysText = "";
				hoursText = "";
				minutesText = "";
				showPosition = false;
				positionText = "";
				lastApplied = null;
				render();
				return;
			}
			anchor = distance.minnexItemId;
			pictureValue = typeof distance.picture === "number" && Number.isFinite(distance.picture) ? distance.picture : DEFAULT_PICTURE_DISTANCE;
			if (distance.timeSeconds != null) {
				showTime = true;
				const parts = splitDurationSeconds(distance.timeSeconds);
				daysText = parts.days;
				hoursText = parts.hours;
				minutesText = parts.minutes;
			} else {
				showTime = false;
				daysText = "";
				hoursText = "";
				minutesText = "";
			}
			if (distance.positionMetres != null) {
				showPosition = true;
				positionText = String(distance.positionMetres);
			} else {
				showPosition = false;
				positionText = "";
			}
			lastApplied = { ...distance };
			render();
		},
		/** Shows or clears an alert message (e.g. distance_not_available) without rebuilding inputs. */
		setError(message, revertTo = undefined) {
			error = message ? String(message) : "";
			if (revertTo !== undefined) lastApplied = revertTo;
			updateAlert();
		},
		/** Returns the current filter's anchor minnex item id, or null when off. */
		anchor: () => anchor,
	});
}
