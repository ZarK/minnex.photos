// Which of the engine's change events can change what a page shows. A change the engine names by its dimensions is
// told by them. A user's write is told by its command: its intent.applied comes first without it (when the write is
// taken) and then with it (when the library reads the write), and its library.changed names neither, so it is told
// by the commands of its photos' recent writes. A reset, and an import, a sweep or a removal no write explains, may
// change anything.

/** The commands that change which photos the library shows: a veil, a hidden, merged or removed person, an undo. */
export const VEILS = Object.freeze(["setSensitivity", "clearSensitivity", "setPersonHidden", "people.merge", "people.remove", "undo", "putBack"]);

/** The commands that change when photos were taken. */
export const TIMES = Object.freeze(["setCaptureTime", "setCaptureDate", "setRoughDate", "keepDateOnly", "clearCaptureTime", "rejectCopyTime"]);

/** The commands that change where photos were taken. */
export const PLACES = Object.freeze(["setPlace", "clearPlace", "rejectInferredPlace"]);

/** The commands of a workout's page: a photo moved along the route or kept where it puts it, left out, brought back. */
export const ROUTES = Object.freeze(["setRoutePosition", "keepRoutePosition", "leaveOutOfActivity", "restoreActivityItems"]);

/** How long a write's command explains the library's changes to its photos. */
const WRITE_MS = 60_000;

/** How many photos' writes are remembered before the old ones are let go. */
const WRITES_KEPT = 20_000;

/**
 * The photos of recent writes and their commands, from the intent.applied events: a write's own library.changed is
 * told by them. A photo whose write has not said its command yet stands for a write still to be told.
 * @param {{ now?: () => number }} [options]
 */
export function createWrites({ now = Date.now } = {}) {
	const recent = new Map();
	return {
		/** Notes an intent.applied; a write that says its command is never forgotten for one that does not. */
		note(payload) {
			const at = now();
			const command = payload?.command ?? null;
			for (const id of payload?.minnexItemIds ?? []) {
				const known = recent.get(id);
				if (!command && known?.command && at - known.at < WRITE_MS) continue;
				recent.delete(id);
				recent.set(id, { command, at });
			}
			if (recent.size <= WRITES_KEPT) return;
			for (const [id, write] of recent) {
				if (recent.size <= WRITES_KEPT && at - write.at < WRITE_MS) break;
				recent.delete(id);
			}
		},
		/** The commands of these photos' recent writes (null for one still to be told), or null when a photo has none. */
		commandsOf(ids) {
			if (ids.length === 0) return null;
			const at = now();
			const commands = new Set();
			for (const id of ids) {
				const write = recent.get(id);
				if (!write || at - write.at >= WRITE_MS) return null;
				commands.add(write.command);
			}
			return [...commands];
		},
	};
}

/**
 * Whether a library.changed may change something made of these dimensions or changed by these commands. A write's
 * change is told by its photos' recent writes; one no write explains (an import undone) may change anything.
 * @param {ReturnType<typeof createWrites> | null} [writes]
 */
export function touches(payload, dimensions, commands = [], writes = null) {
	const causes = payload?.causes ?? [];
	if (causes.includes("reset")) return true;
	const named = payload?.dimensions ?? [];
	if (named.length > 0) return named.some((dimension) => dimensions.includes(dimension));
	if (causes.length === 0 || causes.some((cause) => cause !== "write")) return true;
	const told = writes?.commandsOf(payload?.minnexItemIds ?? []);
	if (!told) return true;
	return told.some((command) => command !== null && isCommand({ command }, commands));
}

/**
 * Whether an intent.applied is one of these commands; a name ending in a dot stands for every command it begins.
 * An intent.applied that does not say its command is none: the library says it again with its command.
 */
export function isCommand(payload, commands) {
	const command = payload?.command;
	if (!command) return false;
	return commands.some((name) => (name.endsWith(".") ? command.startsWith(name) : command === name));
}

/** Whether an event is the whole library changing at once (the engine restarted, or events were missed). */
export const isReset = (name, payload) => name === "library.changed" && (payload?.causes ?? []).includes("reset");

/**
 * The test a page's live updates use (shell/live.mjs `matters`): library.changed by its dimensions or by the commands
 * of its photos' writes, intent.applied by its command (the veils always count), people.changed when the page shows
 * people.
 * @param {{ dimensions?: string[], commands?: string[], people?: boolean }} what
 */
export function changesOf({ dimensions = [], commands = [], people = false }) {
	const all = [...VEILS, ...commands];
	const writes = createWrites();
	return (name, payload) => {
		if (name === "library.changed") return touches(payload, dimensions, all, writes);
		if (name === "intent.applied") {
			writes.note(payload);
			return isCommand(payload, all);
		}
		if (name === "people.changed") return people;
		return true;
	};
}

/** The events each Places page follows, and the test of each. */
export const PLACES_CHANGES = Object.freeze({
	names: Object.freeze(["library.changed", "intent.applied", "people.changed"]),
	trips: changesOf({ dimensions: ["trip", "sensitive"] }),
	workouts: changesOf({ dimensions: ["workout", "sensitive"], commands: ROUTES }),
	map: changesOf({ dimensions: ["place", "sensitive"], commands: PLACES }),
	counts: changesOf({ dimensions: ["trip", "workout", "sensitive"] }),
	/** The people map reads only people and their homes and workplaces: the library's photos do not change it. */
	people: (name, payload) => name === "people.changed" || isReset(name, payload)
		|| (name === "intent.applied" && isCommand(payload, ["people.", "homes.", "workplaces.", "setPersonHidden", "undo", "putBack"])),
});
