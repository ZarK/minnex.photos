// View preferences (FR-21-001, AM20 decision: per host): kept by the engine as the viewer settings of this
// computer; the browser keeps a copy so the first frame already uses them.
import { engine } from "../engine/index.mjs";

const CACHE_KEY = "minnex.photos.viewer";
/** The preferences the engine has not confirmed yet: a page that closed before its write arrived leaves them here. */
const UNSENT_KEY = "minnex.photos.viewer.unsent";
/** How long a preference waits for the next change of the same one before it is written to the engine. */
const WRITE_DELAY_MS = 500;
/** Delay before retrying a failed preference write while the page remains open. */
const RETRY_DELAY_MS = 1500;
/** Maximum automatic retries for a failed preference write before waiting for the next change or reload. */
const MAX_RETRIES = 3;
const DEFAULTS = {
	"ui.textScale": 1, "ui.theme": "system", "ui.scrubberMode": "slim", "ui.photoSize": 176, "ui.photoLayout": "days", "ui.gridSort": "new", "ui.stackLevel": "moments",
	"ui.filterStyle": "list", "ui.filterOrder": [], "ui.filterHidden": [],
	"ui.photoDetails": false, "ui.sensitiveActions": false, "ui.detailsOrder": [], "ui.detailsHidden": [], "ui.detailsStart": "closed", "ui.videoAutoplay": true,
	"ui.peopleWithMode": "untangle", "ui.peopleWithCameraOnly": false,
};

function browserStorage() {
	try {
		return globalThis.localStorage ?? null;
	} catch {
		return null;
	}
}

/**
 * @param {{ intent: { settings: () => Promise<object>, setSetting: (key: string, value: unknown) => Promise<unknown> }, storage?: Storage | null, delayMs?: number, retryDelayMs?: number, maxRetries?: number }} options
 */
export function createPrefs({ intent, storage = browserStorage(), delayMs = WRITE_DELAY_MS, retryDelayMs = RETRY_DELAY_MS, maxRetries = MAX_RETRIES }) {
	function readCache() {
		try {
			return JSON.parse(storage?.getItem(CACHE_KEY) ?? "{}") ?? {};
		} catch {
			return {};
		}
	}

	function writeCache() {
		try {
			storage?.setItem(CACHE_KEY, JSON.stringify(values));
		} catch {
			// Storage can be off (private windows); the engine still has the preferences.
		}
	}

	function readUnsent() {
		try {
			const keys = JSON.parse(storage?.getItem(UNSENT_KEY) ?? "[]");
			return Array.isArray(keys) ? keys : [];
		} catch {
			return [];
		}
	}

	function writeUnsent() {
		try {
			storage?.setItem(UNSENT_KEY, JSON.stringify([...unsent]));
		} catch {
			// As for the copy: the engine still has what it was told.
		}
	}

	let values = { ...DEFAULTS, ...readCache() };
	const unsent = new Set(readUnsent());
	/** The writes waiting for a calm moment (or scheduled retry): key to its timer. The value written is the one `values` has then. */
	const waiting = new Map();
	/** Consecutive transient write failures per key, reset on success or a newer value. */
	const retries = new Map();
	/** Monotonic write sequence per key so older promises never clear a newer pending change. */
	const writeSeq = new Map();

	function write(key) {
		clearTimeout(waiting.get(key));
		waiting.delete(key);
		const seq = (writeSeq.get(key) ?? 0) + 1;
		writeSeq.set(key, seq);
		const sent = values[key];
		intent.setSetting(key, sent).then(() => {
			if (writeSeq.get(key) !== seq) return;
			retries.delete(key);
			// Another change of the same preference is on its way and keeps it unsent.
			if (!waiting.has(key) && unsent.delete(key)) writeUnsent();
		}, (error) => {
			if (writeSeq.get(key) !== seq) return;
			if (!unsent.has(key)) {
				unsent.add(key);
				writeUnsent();
			}
			// Permanent 4xx validation errors will not succeed on retry; keep locally unsent without looping.
			if (typeof error?.status === "number" && error.status >= 400 && error.status < 500) return;
			if (waiting.has(key)) return;
			const attempt = (retries.get(key) ?? 0) + 1;
			if (attempt > maxRetries) return;
			retries.set(key, attempt);
			waiting.set(key, setTimeout(() => write(key), retryDelayMs));
		});
	}

	/** Writes what is waiting now, for a page that is going away. */
	function flush() {
		for (const key of [...waiting.keys()]) write(key);
	}

	if (typeof addEventListener === "function") {
		addEventListener("pagehide", flush);
		globalThis.document?.addEventListener?.("visibilitychange", () => {
			if (document.visibilityState === "hidden") flush();
		});
	}

	return Object.freeze({
		get: (key) => values[key] ?? DEFAULTS[key],
		/** Loads the engine's copy; returns true when it differed from the browser's. */
		async load() {
			try {
				const settings = await intent.settings();
				const next = { ...DEFAULTS };
				// The view preferences only.
				for (const [key, entry] of Object.entries(settings.viewer ?? {})) if (key.startsWith("ui.") && entry?.value != null) next[key] = entry.value;
				// A change made here that the engine has not confirmed yet is newer than what it answers.
				for (const key of unsent) next[key] = values[key];
				const resend = [...unsent].filter((key) => !waiting.has(key));
				const changed = JSON.stringify(next) !== JSON.stringify(values);
				values = next;
				writeCache();
				for (const key of resend) write(key);
				return changed;
			} catch {
				return false;
			}
		},
		/** The browser's copy changes at once; the engine is told once the same preference has stayed as it is for a moment (a pinch changes the size many times a second). */
		set(key, value) {
			if (values[key] === value) return;
			values = { ...values, [key]: value };
			retries.delete(key);
			writeCache();
			if (!unsent.has(key)) {
				unsent.add(key);
				writeUnsent();
			}
			clearTimeout(waiting.get(key));
			waiting.set(key, setTimeout(() => write(key), delayMs));
		},
		flush,
	});
}

export const prefs = createPrefs({ intent: { settings: (...args) => engine.intent.settings(...args), setSetting: (...args) => engine.intent.setSetting(...args) } });
