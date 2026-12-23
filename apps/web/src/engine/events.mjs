// The engine's change events (engine contract 3.7), from its long poll. After a gap or an engine restart,
// subscribers hear that the whole library changed.
//
// The poll asks only for the events that have handlers (names=a,b), and asks again at once when a handler
// for a new name comes. The events of one page that only say "something changed" (library.changed,
// intent.applied, people.changed) reach each handler as one merged call per name, so a burst costs one
// refresh, not one per event. Tallies and arrivals go one by one: their readers apply each in turn.
import { query } from "./client.mjs";

/** The events whose handlers read "this changed, maybe these items": a page's events of one name merge into one. */
const MERGED = new Set(["library.changed", "intent.applied", "people.changed"]);

/** A merged event lists its minnex items when there are at most this many, as the engine does. */
const LISTED = 200;

export function createEvents(client, { waitMs = 25_000, retryMs = 1_000 } = {}) {
	const handlers = new Map();
	let controller = null;
	// The names the request in flight asked for, and how to cancel it when a handler for another name comes.
	let asking = null;
	// Resolves a sleeping retry/quiet pause early when connectivity recovers.
	let wakePause = null;
	let stopConnectionWatch = null;

	function emit(name, payload) {
		for (const handler of handlers.get(name) ?? []) {
			try {
				handler(payload);
			} catch (error) {
				console.error(error);
			}
		}
	}

	function wanted() {
		return [...handlers].filter(([, set]) => set.size > 0).map(([name]) => name).sort();
	}

	function wake() {
		const resolve = wakePause;
		wakePause = null;
		resolve?.();
	}

	async function follow(signal) {
		let cursor = null;
		let bootId = null;
		let failures = 0;
		let missed = false;
		// The handlers a page sets up together are asked for in one request.
		await null;
		while (!signal.aborted) {
			const names = wanted();
			const request = new AbortController();
			const cancel = () => request.abort();
			signal.addEventListener("abort", cancel, { once: true });
			asking = { names: new Set(names), request };
			try {
				const page = await client.get(
					`/events${query({
						after: cursor ?? undefined,
						bootId: bootId ?? undefined,
						waitMs: cursor === null ? 0 : waitMs,
						names: names.join(","),
					})}`,
					{ signal: request.signal },
				);
				const nextBootId = typeof page.bootId === "string" && page.bootId.length > 0 ? page.bootId : null;
				const bootChanged = bootId !== null && nextBootId !== null && nextBootId !== bootId;
				if (missed || bootChanged || ((cursor !== null || bootId !== null) && page.reset === true)) {
					missed = false;
					emit("library.changed", { scope: "library", minnexItemIds: [], dimensions: [], causes: ["reset"] });
				}
				if (nextBootId !== null) bootId = nextBootId;
				for (const { name, payload } of deliveries(page.events ?? [])) emit(name, payload);
				const quiet = cursor !== null && !(page.events?.length > 0);
				cursor = page.cursor;
				failures = 0;
				if (quiet) await pause(250, signal, (resolve) => { wakePause = resolve; });
			} catch {
				if (signal.aborted) return;
				// A handler for a new name came: ask again with it, from the same cursor.
				if (request.signal.aborted) continue;
				failures += 1;
				missed = missed || cursor !== null || bootId !== null;
				cursor = null;
				await pause(Math.min(retryMs * failures, 5 * retryMs), signal, (resolve) => { wakePause = resolve; });
			} finally {
				signal.removeEventListener("abort", cancel);
				if (asking?.request === request) asking = null;
				wakePause = null;
			}
		}
	}

	return Object.freeze({
		/** Wakes a sleeping retry or quiet pause immediately after connectivity recovers. */
		reconnect() {
			wake();
		},
		/** @returns {() => void} unsubscribe */
		on(name, handler) {
			const set = handlers.get(name) ?? new Set();
			set.add(handler);
			handlers.set(name, set);
			if (controller === null) {
				controller = new AbortController();
				stopConnectionWatch = client.onConnection?.(({ recovered }) => {
					if (recovered) wake();
				}) ?? null;
				follow(controller.signal);
			} else if (asking !== null && !asking.names.has(name)) {
				asking.request.abort();
			}
			return () => {
				set.delete(handler);
				if ([...handlers.values()].every((s) => s.size === 0)) {
					stopConnectionWatch?.();
					stopConnectionWatch = null;
					controller?.abort();
					controller = null;
				}
			};
		},
	});
}

/**
 * What a page of events delivers, in the order each name first appears: one merged payload per name that
 * merges, every event of the others.
 * @param {{ event: string, payload?: object }[]} events
 * @returns {{ name: string, payload: object }[]}
 */
export function deliveries(events) {
	const out = [];
	const merging = new Map();
	for (const entry of events) {
		const name = entry.event;
		const payload = entry.payload ?? {};
		if (!MERGED.has(name)) {
			out.push({ name, payload });
			continue;
		}
		const group = merging.get(name);
		if (group) group.payloads.push(payload);
		else {
			const fresh = { name, payloads: [payload] };
			merging.set(name, fresh);
			out.push(fresh);
		}
	}
	return out.map((item) => (item.payloads ? { name: item.name, payload: merge(item.name, item.payloads) } : item));
}

function merge(name, payloads) {
	if (payloads.length === 1) return payloads[0];
	const merged = {};
	for (const payload of payloads) {
		for (const [key, value] of Object.entries(payload)) {
			merged[key] = Array.isArray(value) && Array.isArray(merged[key]) ? [...merged[key], ...value] : value;
		}
	}
	for (const [key, value] of Object.entries(merged)) {
		if (Array.isArray(value) && value.every((v) => typeof v === "string")) merged[key] = [...new Set(value)];
	}
	if (payloads.some((p) => "minnexItemIds" in p)) Object.assign(merged, items(payloads));
	if (name === "library.changed") merged.scope = payloads.some((p) => p.scope === "library") ? "library" : "items";
	if (name === "intent.applied") {
		const commands = [...new Set(payloads.map((p) => p.command).filter((c) => typeof c === "string"))];
		merged.commands = commands;
		if (commands.length === 1) merged.command = commands[0];
		else delete merged.command;
	}
	return merged;
}

// An event that lists no minnex items may be about any of them (too many to list, the whole library, or none
// named): the merged event then lists none either, so a reader that looks for one item still refreshes.
function items(payloads) {
	const count = (p) => p.minnexItemCount ?? p.minnexItemIds?.length ?? 0;
	if (payloads.some((p) => p.scope === "library")) return { minnexItemIds: [], minnexItemCount: Math.max(...payloads.map(count)) };
	if (payloads.some((p) => !(p.minnexItemIds?.length > 0))) return { minnexItemIds: [], minnexItemCount: payloads.reduce((sum, p) => sum + count(p), 0) };
	const ids = [...new Set(payloads.flatMap((p) => p.minnexItemIds))];
	return { minnexItemIds: ids.length <= LISTED ? ids : [], minnexItemCount: ids.length };
}

function pause(ms, signal, onWait = null) {
	return new Promise((resolve) => {
		let done = false;
		const finish = () => {
			if (done) return;
			done = true;
			clearTimeout(timer);
			signal?.removeEventListener("abort", finish);
			resolve();
		};
		const timer = setTimeout(finish, ms);
		signal?.addEventListener("abort", finish, { once: true });
		onWait?.(finish);
	});
}
