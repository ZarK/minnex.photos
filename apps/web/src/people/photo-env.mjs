// What the sheets that other sections open (the faces of one photo) need of the People section: its engine
// module, everyone's names, and the pictures of faces, made once for the app and kept up to date.
import { appUrl } from "../engine/base-path.mjs";
import { createPeople } from "../engine/people.mjs";
import { createLive } from "../shell/live.mjs";
import { createPictures } from "./faces.mjs";
import { createIndex } from "./index.mjs";
import { LONG_LIST_PACE, PEOPLE_EVENTS, peopleMatter } from "./page-events.mjs";

const made = new WeakMap();
const SHEET = "/people/people.css";

/** The People styles, for a sheet opened before the People section ever was; resolves once they are in (or cannot be). */
export function ensureStyles() {
	const href = appUrl(SHEET);
	const found = document.querySelector(`link[href="${href}"]`);
	if (found) return found.sheet ? Promise.resolve() : new Promise((resolve) => { found.addEventListener("load", resolve, { once: true }); found.addEventListener("error", resolve, { once: true }); setTimeout(resolve, 1500); });
	return new Promise((resolve) => {
		const link = document.createElement("link");
		link.rel = "stylesheet";
		link.href = href;
		link.onload = link.onerror = () => resolve();
		document.head.append(link);
	});
}

/**
 * The parts of the People section a sheet opened from another section works with.
 * @param {object} context  see shell/areas.mjs
 * @returns {import("./people-page.mjs").Env}
 */
export function envOf(context) {
	const client = context.engine.client;
	if (!made.has(client)) {
		const people = createPeople(client);
		const index = createIndex(people);
		index.load();
		// Changes to people are followed at the pace a long list allows; a sheet's own write reads them at once.
		createLive(context.engine.events, PEOPLE_EVENTS, () => index.load(), { matters: peopleMatter, ...LONG_LIST_PACE });
		made.set(client, {
			people,
			pets: context.engine.pets,
			index,
			pictures: createPictures(people, context.engine.items),
			context,
			say: (message, undo, options) => context.status(message, undo, options),
			go: (path) => context.go(path),
			refresh: () => index.load(),
		});
	}
	return made.get(client);
}
