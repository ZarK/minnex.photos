// The editor of a photo: a sheet with the photo and a crop box on it, the aspect locks, the turns and the straighten
// slider, and the exposure slider. The photo drawn is the engine's preview of the original with the turn and the
// exposure (a new one for each change, after a short rest, and a newer one cancels the older); the crop box is drawn
// here, on top, so dragging it never waits for the engine. Saving keeps the recipe as a new version of the photo, or
// in place of the version being edited. The original never changes. An edit that is not saved is not lost without a
// word: closing the sheet asks first. All of the arithmetic is in edit-model.mjs.
import { engine } from "../engine/index.mjs";
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import {
	ASPECTS, buildRecipe, dragBox, EXPOSURE_STEP, fitRatio, frameSize, HANDLES, initialState, isChanged, isFull, MAX_EXPOSURE, MAX_STRAIGHTEN,
	nextAspect, nudgeBox, previewRecipe, ratioOf, recipeKey, resultSize, sameEdit, signed, stateFromRecipe, STRAIGHTEN_STEP, stepValue, turn,
} from "./edit-model.mjs";
import { isNotConnectedError, offlineActionMessage } from "./media-load.mjs";

/** How long the sliders rest before the engine is asked for a new preview. */
const PREVIEW_REST_MS = 180;
const HANDLE_WORDS = { nw: "top left corner", n: "top side", ne: "top right corner", e: "right side", se: "bottom right corner", s: "bottom side", sw: "bottom left corner", w: "left side" };

const icon = (body) => `<svg class="pe-i" viewBox="0 0 20 20" aria-hidden="true">${body}</svg>`;
const TURN_LEFT = icon('<path d="M5.2 8.2a5.6 5.6 0 1 1 .9 6.4"/><path d="M4.6 4.4v4h4"/>');
const TURN_RIGHT = icon('<path d="M14.8 8.2a5.6 5.6 0 1 0-.9 6.4"/><path d="M15.4 4.4v4h-4"/>');

/**
 * Opens the editor.
 * @param {object} options
 * @param {string} options.minnexItemId  the photo
 * @param {{ width: number, height: number } | null} options.original  its size in pixels in the frame the edit is drawn on, when known
 * @param {number} options.aspect  its shape in that frame, width over height
 * @param {{ id: string, recipe: object } | null} [options.version]  the version being edited again: the editor starts from its recipe, on its frame, and can replace it
 * @param {(saved: { derivativeId: string, changeSetId: string, replaced: boolean }) => void} [options.onSaved]
 * @param {(message: string, undo: (() => Promise<void>) | null) => void} [options.onStatus]
 * @param {() => void} [options.onUndone]  after the undo of a save made here
 */
export function openEditor({ minnexItemId, original = null, aspect, version = null, onSaved, onStatus, onUndone }) {
	const start = version ? stateFromRecipe(version.recipe) : { state: initialState(), exact: true };
	let state = start.state;
	let frameAspect = original ? aspectOf(original, state) : aspect > 0 ? aspect : 1.5;
	/** The size in pixels of the picture the crop is drawn on, for the arrow keys: from the photo, else from the preview. */
	let framePixels = original ? frameSize(original.width, original.height, state) : null;
	let sentKey = null;
	let shownKey = null;
	let timer = 0;
	let pending = null;
	let objectUrl = "";
	let saving = false;
	/** The sheet may close now: the edit was saved, or the user chose to discard it. */
	let leaving = false;
	let gone = false;
	let watch = null;

	const modal = openModal({ title: "Edit", sub: version ? "An edited version" : "", size: "wide", className: "pe-sheet", mayClose, onClose: () => {
		gone = true;
		clearTimeout(timer);
		pending?.abort();
		watch?.disconnect();
		if (objectUrl) URL.revokeObjectURL(objectUrl);
	} });
	modal.body.innerHTML = `<div class="pe">
		<div class="pe-stage"><div class="pe-frame" aria-busy="true">
			<div class="pe-clip">
				<img class="pe-img" alt="" draggable="false" hidden>
				<p class="pe-wait" role="status">Loading image…</p>
				<div class="pe-shade" aria-hidden="true"></div>
			</div>
			<div class="pe-crop" data-box tabindex="0" role="group" aria-label="Crop area" aria-describedby="pe-crop-help">
				${HANDLES.map((handle) => `<button type="button" class="pe-h ${handle}" data-handle="${handle}" aria-label="Resize from the ${HANDLE_WORDS[handle]}"></button>`).join("")}
			</div>
		</div></div>
		<div class="pe-side">
			<section class="pe-sec" aria-labelledby="pe-crop-h">
				<h3 id="pe-crop-h">Crop</h3>
				<div class="seg pe-aspects" role="radiogroup" aria-label="Aspect ratio">
					${ASPECTS.map((item) => `<button type="button" role="radio" data-aspect="${item.key}" aria-checked="false" tabindex="-1">${esc(item.label)}</button>`).join("")}
				</div>
				<div class="pe-row"><button type="button" class="btn" data-swap>Swap orientation</button><button type="button" class="btn" data-reset="crop">Reset crop</button></div>
				<p class="pe-size" aria-live="polite"></p>
				<p id="pe-crop-help" class="pe-help">Drag the crop or its handles.<span class="pe-kbd-help"> With the keys: arrows move it by one pixel, Shift by ten; on a handle they resize.</span></p>
			</section>
			<section class="pe-sec" aria-labelledby="pe-rotate-h">
				<h3 id="pe-rotate-h">Rotate</h3>
				<div class="pe-row">
					<button type="button" class="btn pe-turn" data-turn="-1">${TURN_LEFT}<span>Rotate left</span></button>
					<button type="button" class="btn pe-turn" data-turn="1">${TURN_RIGHT}<span>Rotate right</span></button>
				</div>
				<label class="pe-slider"><span class="pe-lab"><span>Straighten</span><output data-out="straighten"></output></span>
					<input type="range" data-slider="straighten" min="${-MAX_STRAIGHTEN}" max="${MAX_STRAIGHTEN}" step="${STRAIGHTEN_STEP}" value="0"></label>
				<div class="pe-row"><button type="button" class="btn" data-reset="rotate">Reset the rotation</button></div>
			</section>
			<section class="pe-sec" aria-labelledby="pe-light-h">
				<h3 id="pe-light-h">Exposure</h3>
				<label class="pe-slider"><span class="pe-lab"><span>Exposure</span><output data-out="ev"></output></span>
					<input type="range" data-slider="ev" min="${-MAX_EXPOSURE}" max="${MAX_EXPOSURE}" step="${EXPOSURE_STEP}" value="0"></label>
				<div class="pe-row"><button type="button" class="btn" data-reset="ev">Reset the exposure</button></div>
			</section>
		</div>
	</div>`;
	modal.foot.innerHTML = `<p class="pe-note" role="alert" hidden></p>
		<div class="pe-confirm" role="group" aria-labelledby="pe-confirm-q" hidden>
			<p id="pe-confirm-q">Discard your changes?</p>
			<button type="button" class="btn primary" data-keep>Keep editing</button>
			<button type="button" class="btn" data-discard>Discard</button>
		</div>
		<div class="pe-acts">
			<button type="button" class="btn" data-modal-close data-cancel>Cancel</button>
			${version ? '<button type="button" class="btn" data-save="replace">Replace this version</button>' : ""}
			<button type="button" class="btn primary" data-save="new">Save as new version</button>
		</div>`;

	const $ = (selector) => modal.el.querySelector(selector);
	const stage = $(".pe-stage");
	const frame = $(".pe-frame");
	const image = $(".pe-img");
	const wait = $(".pe-wait");
	const shade = $(".pe-shade");
	const box = $("[data-box]");
	const note = $(".pe-note");
	const confirm = $(".pe-confirm");
	const actions = $(".pe-acts");
	const sizeLine = $(".pe-size");
	const aspects = $(".pe-aspects");

	// ---------- closing ----------
	/** Whether the sheet may close: always once saved or discarded; never while a save is on its way; else ask first. */
	function mayClose() {
		if (leaving) return true;
		if (saving) return false;
		if (sameEdit(state, start.state)) return true;
		if (confirm.hidden) {
			confirm.hidden = false;
			actions.hidden = true;
			$("[data-keep]").focus();
		} else keepEditing();
		return false;
	}

	function keepEditing() {
		confirm.hidden = true;
		actions.hidden = false;
		box.focus({ preventScroll: true });
	}

	// ---------- the frame and the crop box ----------
	const ratio = () => ratioOf(state.aspect, frameAspect, state.swapped);

	/** The frame takes the largest size of the picture's shape that the stage has room for. */
	function fitFrame() {
		const room = stage.getBoundingClientRect();
		const style = getComputedStyle(stage);
		const across = room.width - (parseFloat(style.paddingLeft) || 0) - (parseFloat(style.paddingRight) || 0);
		const down = room.height - (parseFloat(style.paddingTop) || 0) - (parseFloat(style.paddingBottom) || 0);
		if (!(across > 0 && down > 0)) return;
		const width = Math.min(across, down * frameAspect);
		frame.style.width = `${Math.floor(width)}px`;
		frame.style.height = `${Math.floor(width / frameAspect)}px`;
	}

	function draw() {
		const crop = state.crop;
		const place = { left: `${crop.x * 100}%`, top: `${crop.y * 100}%`, width: `${crop.w * 100}%`, height: `${crop.h * 100}%` };
		Object.assign(box.style, place);
		Object.assign(shade.style, place);
		box.classList.toggle("whole", isFull(crop));
		shade.classList.toggle("whole", isFull(crop));
		// One radio group: the lock chosen is the one stop of the keyboard in it, the arrows move the choice.
		for (const button of aspects.querySelectorAll("[data-aspect]")) {
			const on = button.dataset.aspect === state.aspect;
			button.setAttribute("aria-checked", String(on));
			button.setAttribute("tabindex", on ? "0" : "-1");
		}
		$("[data-swap]").disabled = state.aspect === "free" || state.aspect === "1:1";
		const slider = (name, value, text) => {
			$(`[data-slider="${name}"]`).value = String(value);
			$(`[data-out="${name}"]`).textContent = text;
		};
		slider("straighten", state.straighten, signed(state.straighten, "°"));
		slider("ev", state.ev, signed(state.ev, " EV"));
		$('[data-reset="crop"]').disabled = isFull(state.crop) && state.aspect === "free";
		$('[data-reset="rotate"]').disabled = state.quarterTurns === 0 && state.straighten === 0;
		$('[data-reset="ev"]').disabled = state.ev === 0;
		const result = original ? resultSize(original.width, original.height, state) : null;
		sizeLine.textContent = result ? `${result.width} × ${result.height} pixels` : "";
		const changed = isChanged(state) && !saving;
		for (const button of modal.foot.querySelectorAll("[data-save]")) button.disabled = !changed;
		$("[data-cancel]").disabled = saving;
	}

	function setCrop(next) {
		state = { ...state, crop: next };
		draw();
	}

	function frameChanged(width, height) {
		if (!(width > 0 && height > 0)) return;
		frameAspect = width / height;
		framePixels = original ? frameSize(original.width, original.height, state) : { width, height };
		fitFrame();
	}

	// ---------- the preview ----------
	function schedule() {
		clearTimeout(timer);
		frame.setAttribute("aria-busy", "true");
		timer = setTimeout(preview, PREVIEW_REST_MS);
	}

	/** A picture decoded on its own, with its own handlers: a newer preview never takes them over. */
	function decoded(url) {
		return new Promise((resolve) => {
			const probe = new Image();
			probe.onload = () => resolve(probe);
			probe.onerror = () => resolve(null);
			probe.src = url;
		});
	}

	/** Asks the engine for the picture of the turn and the exposure; a newer ask cancels this one. */
	async function preview() {
		const recipe = previewRecipe(state);
		const key = recipeKey(recipe);
		if (key === shownKey) {
			// The picture shown is this one already: a preview still on its way is of another state, and is not wanted.
			pending?.abort();
			pending = null;
			sentKey = shownKey;
			frame.setAttribute("aria-busy", "false");
			return;
		}
		pending?.abort();
		const mine = new AbortController();
		pending = mine;
		sentKey = key;
		const current = () => !gone && !mine.signal.aborted && sentKey === key;
		let url = "";
		try {
			const bytes = await engine.derivatives.preview(minnexItemId, recipe, { signal: mine.signal, from: version?.id });
			if (!current()) return;
			url = URL.createObjectURL(new Blob([bytes], { type: "image/jpeg" }));
			const picture = await decoded(url);
			if (!current()) return;
			if (!picture) throw new Error("The picture could not be shown.");
			image.src = url;
			if (objectUrl) URL.revokeObjectURL(objectUrl);
			objectUrl = url;
			url = "";
			shownKey = key;
			image.hidden = false;
			wait.hidden = true;
			say("");
			frame.setAttribute("aria-busy", "false");
			frameChanged(picture.naturalWidth, picture.naturalHeight);
			draw();
		} catch (error) {
			if (error?.name === "AbortError" || gone) return;
			const offline = isNotConnectedError(error);
			wait.hidden = !image.hidden;
			wait.textContent = offline ? "Drive not connected" : "Could not render image";
			say(offline ? offlineActionMessage("edit it") : (error?.message ?? "Could not render image."));
			frame.setAttribute("aria-busy", "false");
		} finally {
			// A picture that is not shown lets its bytes go.
			if (url) URL.revokeObjectURL(url);
			if (pending === mine) pending = null;
		}
	}

	function say(text) {
		note.textContent = text;
		note.hidden = !text;
	}

	// ---------- the controls ----------
	function change(next, { picture = true, refit = false } = {}) {
		const turned = next.quarterTurns !== state.quarterTurns;
		state = next;
		// The frame has the shape of the turned picture until the preview says its own.
		if (original) {
			framePixels = frameSize(original.width, original.height, state);
			frameAspect = framePixels.width / framePixels.height;
			fitFrame();
		} else if (turned) {
			frameAspect = 1 / frameAspect;
			fitFrame();
		}
		if (refit && ratio()) state = { ...state, crop: fitRatio(state.crop, ratio(), frameAspect) };
		draw();
		if (picture) schedule();
	}

	function chooseAspect(key) {
		state = { ...state, aspect: key, swapped: false };
		if (ratio()) state = { ...state, crop: fitRatio(state.crop, ratio(), frameAspect) };
		draw();
	}

	aspects.addEventListener("keydown", (e) => {
		if (e.ctrlKey || e.metaKey || e.altKey) return;
		const key = nextAspect(state.aspect, e.key);
		if (key === null) return;
		e.preventDefault();
		chooseAspect(key);
		aspects.querySelector(`[data-aspect="${key}"]`)?.focus();
	});

	modal.el.addEventListener("click", (e) => {
		if (e.target.closest("[data-keep]")) {
			keepEditing();
			return;
		}
		if (e.target.closest("[data-discard]")) {
			leaving = true;
			modal.close();
			return;
		}
		const aspectButton = e.target.closest("[data-aspect]");
		if (aspectButton) {
			chooseAspect(aspectButton.dataset.aspect);
			return;
		}
		if (e.target.closest("[data-swap]")) {
			state = { ...state, swapped: !state.swapped };
			if (ratio()) state = { ...state, crop: fitRatio(state.crop, ratio(), frameAspect) };
			draw();
			return;
		}
		const turnButton = e.target.closest("[data-turn]");
		if (turnButton) {
			change(turn(state, Number(turnButton.dataset.turn)), { refit: true });
			return;
		}
		const reset = e.target.closest("[data-reset]")?.dataset.reset;
		if (reset === "crop") change({ ...state, crop: { x: 0, y: 0, w: 1, h: 1 }, aspect: "free", swapped: false }, { picture: false });
		else if (reset === "rotate") change({ ...state, quarterTurns: 0, straighten: 0, crop: { x: 0, y: 0, w: 1, h: 1 } }, { refit: true });
		else if (reset === "ev") change({ ...state, ev: 0 });
		const save = e.target.closest("[data-save]")?.dataset.save;
		if (save) persist(save === "replace");
	});

	for (const slider of modal.el.querySelectorAll("[data-slider]")) {
		const name = slider.dataset.slider;
		const options = name === "ev" ? { min: -MAX_EXPOSURE, max: MAX_EXPOSURE, step: EXPOSURE_STEP, big: 1 } : { min: -MAX_STRAIGHTEN, max: MAX_STRAIGHTEN, step: STRAIGHTEN_STEP, big: 1 };
		slider.addEventListener("input", () => change({ ...state, [name]: Number(slider.value) }, { refit: name === "straighten" }));
		// Shift with an arrow, and the page keys, take the larger step; the arrows alone take the fine one.
		slider.addEventListener("keydown", (e) => {
			if (e.ctrlKey || e.metaKey || e.altKey) return;
			const next = e.shiftKey || e.key.startsWith("Page") ? stepValue(state[name], e.key, { ...options, shift: e.shiftKey }) : null;
			if (next === null) return;
			e.preventDefault();
			change({ ...state, [name]: next }, { refit: name === "straighten" });
		});
	}

	// The crop box and its handles: pointers drag them, the arrow keys move them a pixel.
	let drag = null;
	box.addEventListener("pointerdown", (e) => {
		if (e.button > 0) return;
		const handle = e.target.closest("[data-handle]")?.dataset.handle ?? "move";
		const rect = frame.getBoundingClientRect();
		if (!(rect.width > 0 && rect.height > 0)) return;
		drag = { handle, x: e.clientX, y: e.clientY, from: state.crop, rect, pointer: e.pointerId };
		box.setPointerCapture(e.pointerId);
		box.classList.add("dragging");
		e.preventDefault();
	});
	box.addEventListener("pointermove", (e) => {
		if (!drag || e.pointerId !== drag.pointer) return;
		const dx = (e.clientX - drag.x) / drag.rect.width;
		const dy = (e.clientY - drag.y) / drag.rect.height;
		setCrop(dragBox(drag.from, drag.handle, dx, dy, { ratio: ratio(), frameAspect }));
	});
	const letGo = (e) => {
		if (!drag || e.pointerId !== drag.pointer) return;
		drag = null;
		box.classList.remove("dragging");
	};
	box.addEventListener("pointerup", letGo);
	box.addEventListener("pointercancel", letGo);
	box.addEventListener("keydown", (e) => {
		if (e.ctrlKey || e.metaKey || e.altKey) return;
		const handle = e.target.closest("[data-handle]")?.dataset.handle ?? "move";
		const pixels = framePixels ?? { width: image.naturalWidth || 1000, height: image.naturalHeight || 1000 };
		const next = nudgeBox(state.crop, handle, e.key, { shift: e.shiftKey, frame: pixels, ratio: ratio() });
		if (next === state.crop) return;
		e.preventDefault();
		setCrop(next);
	});

	// ---------- saving ----------
	async function persist(replace) {
		const recipe = buildRecipe(state);
		if (!recipe || saving) return;
		saving = true;
		say("");
		draw();
		try {
			const answer = await engine.derivatives.create(minnexItemId, recipe, version ? { from: version.id, ...(replace ? { replaces: version.id } : {}) } : {});
			const derivativeId = answer?.created?.derivativeId;
			const changeSetId = answer?.changeSetId;
			leaving = true;
			gone = true;
			modal.close();
			onStatus?.(replace ? "Edited version replaced." : "Edited version saved.", changeSetId ? async () => {
				await engine.derivatives.undo(changeSetId);
				onUndone?.();
			} : null);
			onSaved?.({ derivativeId, changeSetId, replaced: replace });
		} catch (error) {
			saving = false;
			say(isNotConnectedError(error) ? offlineActionMessage("save your edits") : (error?.message ?? "Could not save changes."));
			draw();
		}
	}

	watch = new ResizeObserver(fitFrame);
	watch.observe(stage);
	if (!start.exact) say("Editing preserves your existing crop, rotation, and exposure.");
	fitFrame();
	draw();
	schedule();
	box.focus({ preventScroll: true });
	return modal;
}

/** The shape of the picture after its turns, from its size as it is shown. */
function aspectOf(original, state) {
	const frame = frameSize(original.width, original.height, state);
	return frame.width / frame.height;
}
