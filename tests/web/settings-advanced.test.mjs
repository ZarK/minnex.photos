import assert from "node:assert/strict";
import test from "node:test";

import { Element, installDocument } from "./mini-dom.mjs";

installDocument();
const { mount } = await import("../../apps/web/src/settings/settings-page.mjs");

test("Settings omits developer copy-detection weights, Advanced: copy detection, and standalone Contacts prose", async () => {
	const engine = {
		client: { get: async () => ({}), post: async () => ({}) },
		libraryFolders: async () => ({
			library: "/home/anna/Minnex/Photos",
			previews: "/home/anna/.cache/minnex/photos/library-1111222233334444/thumbnails",
			previewsInLibrary: false,
			previewsInLibraryNextStart: false,
			databaseBytes: 4096,
			thumbnailCacheBytes: 0,
			thumbnailCacheFiles: 0,
			canOpenFolder: true,
			warnings: [],
		}),
		contactsStatus: async () => ({ connected: false }),
		library: { dimensions: async () => ({ dimensions: [] }), counts: async () => ({ counts: {} }) },
		personCards: { get: async () => null },
		geodata: { detail: { status: async () => ({ state: "off" }) } },
		intent: { settings: async () => ({ library: {}, viewer: {} }), setSetting: async () => ({}) },
	};
	const host = new Element("div");
	mount(host, { engine, status: () => {} }).show({});
	await new Promise((resolve) => setTimeout(resolve, 25));

	assert.equal(host.querySelector('[data-testid="settings-copy-thresholds"]'), null);
	assert.equal(host.querySelector('[data-testid="settings-score-weights"]'), null);
	assert.equal(host.querySelector('[id="contacts"]'), null);
	assert.equal(host.querySelectorAll(".st-sec").find((entry) => entry.querySelector("h2")?.textContent === "Contacts"), undefined);
	assert.doesNotMatch(host.textContent, /Advanced: copy detection|dHash distance|Score of the file that shows a photo|Likeness of a smaller copy/);
});
