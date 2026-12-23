// User intent writes (engine contract 4): every decision is a command the engine stores with its history.

/** How long a read of the settings answers the next readers. A write made here ends it at once. */
const SETTINGS_KEPT_MS = 30_000;

/** The commands that change what the settings read answers: the settings themselves, who "You" is, and an undo of either. */
const SETTINGS_COMMANDS = new Set(["settings.set", "people.setMe", "undo"]);

export function createIntent(client, { now = () => Date.now() } = {}) {
	/** The last read of the settings: its promise (so readers meanwhile share one request) and when it was asked. */
	let read = null;

	const forget = () => {
		read = null;
	};

	function settings({ fresh = false } = {}) {
		if (!fresh && read && now() - read.at < SETTINGS_KEPT_MS) return read.promise;
		const entry = { at: now(), promise: client.get("/settings") };
		read = entry;
		entry.promise.catch(() => {
			if (read === entry) read = null;
		});
		return entry.promise;
	}

	/** A write that may change a setting is not answered from the settings read before it. */
	const afterWrite = (command, request) => {
		if (SETTINGS_COMMANDS.has(command)) forget();
		return request.then((answer) => {
			if (SETTINGS_COMMANDS.has(command)) forget();
			return answer;
		});
	};

	return Object.freeze({
		/**
		 * @param {string} command  for example "leaveOut", "setSensitivity", "turn"
		 * @param {{ targets?: string[], payload?: Record<string, unknown>, surface: string, label?: string }} envelope
		 */
		write: (command, envelope) => afterWrite(command, client.post(`/intent/${encodeURIComponent(command)}`, envelope)),
		undo: (changeSetId, surface) => client.post("/intent/undo", { payload: { changeSetId }, surface }).then((answer) => {
			forget();
			return answer;
		}),
		/**
		 * The library and viewer settings. Readers within a moment share one request and its answer; `fresh` asks again,
		 * for a change another window may have made.
		 */
		settings,
		invalidateSettings: forget,
		/**
		 * Ends the memory of the settings when the engine announces a change that may move them, whoever made it (another
		 * page, another window, an undo). The announcement that names no command is one too.
		 */
		follow: (events) => events.on("intent.applied", (payload) => {
			if (payload?.command === undefined || SETTINGS_COMMANDS.has(payload.command)) forget();
		}),
		setSetting: (key, value, surface = "settings", options = undefined) =>
			afterWrite("settings.set", client.post("/intent/settings.set", { payload: { key, value }, surface }, { keepalive: true, ...options })),
	});
}
