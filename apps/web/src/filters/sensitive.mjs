// The Sensitive section's intro: how many photos the check flags now and what happens to them, with the way to
// Settings, where how strict the check is and what happens to flagged photos are chosen (library settings).
import { createLive } from "../shell/live.mjs";
import { esc, fmt } from "../ui/format.mjs";

const ENABLED_KEY = "sensitive.enabled";
const LEVEL_KEY = "sensitive.level";
const FLAGGED_KEY = "sensitive.flagged";
const FLAGGED_NODE = "sensitive:category";

const ENDING = { hide: ", kept out of the library until you pick a row below", blur: ", shown blurred", show: ", shown as they are" };

/** "N flagged" and what happens to those photos; null while the number is not known. */
export function flaggedLine(count, mode) {
	return count == null ? null : `${fmt(count)} flagged${ENDING[mode] ?? ""}`;
}

/**
 * @param {ReturnType<typeof import("../engine/index.mjs").createEngine>} engine
 */
export function createSensitivity(engine) {
	let enabled = null;
	let level = null;
	let mode = null;
	let count = null;

	async function load({ fresh = false } = {}) {
		const settings = (await engine.intent.settings({ fresh })).library ?? {};
		enabled = settings[ENABLED_KEY]?.value === true;
		level = settings[LEVEL_KEY]?.value ?? "standard";
		mode = settings[FLAGGED_KEY]?.value ?? "blur";
		if (!enabled) count = null;
	}

	/** The number of photos the check flags: the photos that have a flagged category, whatever was decided for them. */
	async function refreshCount() {
		if (!enabled) {
			count = null;
			return;
		}
		const answer = await engine.library.counts({}, [{ dimension: "sensitive", nodes: [FLAGGED_NODE] }], "flagged");
		count = answer.counts?.sensitive?.nodes?.[FLAGGED_NODE] ?? 0;
	}

	/**
	 * Follows the engine's intents for a change of the choices. Only a settings write or an undo can move them, so the intents
	 * of a face confirmed or a photo left out read nothing; the engine's second announcement of a change set does not
	 * name its command, and is answered from the settings read a moment ago.
	 * @param {{ on: Function }} events
	 * @param {() => void} onDiffers  the choices changed: what is shown follows
	 * @returns {ReturnType<typeof createLive>}
	 */
	function follow(events, onDiffers) {
		let fresh = false;
		return createLive(events, ["intent.applied"], async () => {
			const asFresh = fresh;
			fresh = false;
			// Nothing to compare with before the first read.
			if (enabled == null || level == null || mode == null) return;
			if (await reload({ fresh: asFresh }).catch(() => false)) onDiffers();
		}, {
			quietMs: 400,
			everyMs: 2000,
			matters: (_name, payload) => {
				if (payload.command === "settings.set" || payload.command === "undo") {
					engine.intent.invalidateSettings?.();
					fresh = true;
					return true;
				}
				return payload.command === undefined;
			},
		});
	}

	/** Reads the choices again after a change in Settings (`fresh`: not from the settings read a moment ago); true when they differ from what was shown. */
	async function reload({ fresh = false } = {}) {
		const before = `${enabled}/${level}/${mode}`;
		await load({ fresh });
		return `${enabled}/${level}/${mode}` !== before;
	}

	return Object.freeze({
		load,
		refreshCount,
		follow,
		reload,
		/** Whether the settings have been read. */
		get loaded() {
			return enabled != null && level != null && mode != null;
		},
		/** Whether sensitivity detection is enabled in library settings. */
		get enabled() {
			return enabled === true;
		},
		/** How flagged photos are displayed when sensitivity detection is enabled. */
		get flagged() {
			return mode ?? "blur";
		},
		/** What the panel's other counts depend on: a new level or mode makes different photos count. */
		get key() {
			return `${enabled}/${level}/${mode}`;
		},
		/** The Sensitive filter group uses the standard rail chrome without extra status/link text. */
		html() {
			return "";
		},
	});
}
