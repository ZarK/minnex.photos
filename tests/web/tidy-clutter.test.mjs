import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

installDocument();

const { clutterRows, mountOut } = await import("../../apps/web/src/tidy/out-room.mjs");
const { mount: mountTidyPage } = await import("../../apps/web/src/tidy/tidy-page.mjs");

const settle = () => new Promise((resolve) => setTimeout(resolve, 15));

function makeApp(outAnswer, { onShowPile = () => {}, onGo = () => {} } = {}) {
	return {
		tidy: {
			needs: async () => outAnswer,
			scans: async () => ({ counts: { waitingScans: 0, waitingSessions: 0 }, cover: [] }),
			undo: async () => ({}),
		},
		engine: {
			items: {
				thumbnailUrl: (id, size) => `/api/app/minnex-items/${id}/thumbnail?size=${size}`,
			},
			folders: {
				answerReturned: async () => ({ photos: 0, minnexItemIds: [] }),
				keepPhotos: async () => ({}),
			},
			library: {
				picks: async () => ({ tiles: [] }),
			},
			client: {
				get: async () => outAnswer,
				post: async () => ({}),
			},
			events: {
				on: () => () => {},
			},
		},
		showPile: onShowPile,
		said() {},
		saidWith() {},
		context: {
			go: onGo,
			status() {},
			showPhotos: onShowPile,
			engine: {
				client: { get: async () => outAnswer, post: async () => ({}) },
				events: { on: () => () => {} },
				items: { thumbnailUrl: (id, size) => `/api/app/minnex-items/${id}/thumbnail?size=${size}` },
				library: { picks: async () => ({ tiles: [] }) },
			},
		},
	};
}

test("Clutter breaks out social apps with >= 10 items, groups smaller apps into Other social media and saved images, and opens exact filters on Review", async () => {
	const answer = {
		room: "out",
		piles: {
			screenshots: { count: 42, minnexItemIds: ["s1", "s2"] },
			documents: { count: 18, minnexItemIds: ["d1"] },
			blurred: { count: 7, minnexItemIds: ["b1"] },
			smallerCopies: { count: 5, minnexItemIds: ["c1"] },
			stayThroughACopy: { count: 0, minnexItemIds: [] },
			cameBack: { count: 0, minnexItemIds: [] },
		},
		socialApps: [
			{ slug: "whatsapp", app: "WhatsApp", node: "tidy:out:social:whatsapp", count: 25, minnexItemIds: ["w1", "w2"] },
			{ slug: "snapchat", app: "Snapchat", node: "tidy:out:social:snapchat", count: 10, minnexItemIds: ["sn1"] },
		],
		otherSocial: {
			count: 14,
			nodes: ["tidy:out:social:instagram", "tidy:out:social:telegram", "tidy:out:social:other"],
			apps: [
				{ slug: "instagram", app: "Instagram", count: 8 },
				{ slug: "telegram", app: "Telegram", count: 4 },
			],
			minnexItemIds: ["o1"],
		},
		total: 121,
		leftOut: 9,
	};

	const opened = [];
	const host = new Element("div");
	const view = mountOut(host, makeApp(answer, { onShowPile: (payload) => opened.push(payload) }));
	view.show(new URLSearchParams(), true);
	await settle();

	const html = host.innerHTML;
	assert.doesNotMatch(html, /memes|Go through them|Leave out\?|—/i, "no memes, old CTA, old title, or em-dash");
	assert.match(html, /<h1>Clutter<\/h1>/);

	const rows = clutterRows(answer);
	assert.deepEqual(
		rows.map((row) => [row.label, row.badge, row.count]),
		[
			["Screenshots", "", 42],
			["Receipts, documents, and slides", "", 18],
			["WhatsApp", "Social media", 25],
			["Snapchat", "Social media", 10],
			["Other social media and saved images", "", 14],
			["Blurry repeats", "", 7],
			["Smaller duplicate files", "", 5],
		],
	);
	assert.match(html, /Instagram \(8\), Telegram \(4\), and other saved images/);

	// Click Review on WhatsApp row -> exact per-app facet node
	const waSection = host.querySelector('[data-clutter-key="social:whatsapp"]');
	assert.ok(waSection, "WhatsApp row renders");
	click(waSection.querySelector("[data-row-index]"));
	assert.deepEqual(opened.at(-1), {
		title: "WhatsApp",
		selections: { tidy: { selected: ["tidy:out:social:whatsapp"], excluded: [] } },
	});

	// Click Review on Other social media and saved images -> exact grouped nodes
	const otherSection = host.querySelector('[data-clutter-key="otherSocial"]');
	click(otherSection.querySelector("[data-row-index]"));
	assert.deepEqual(opened.at(-1), {
		title: "Other social media and saved images",
		selections: { tidy: { selected: ["tidy:out:social:instagram", "tidy:out:social:telegram", "tidy:out:social:other"], excluded: [] } },
	});

	// Bottom dashed summary bar with View hidden photos -> export:out
	const bar = host.querySelector('[data-testid="clutter-hidden-bar"]');
	assert.ok(bar, "hidden photos summary bar renders when leftOut > 0");
	assert.match(bar.textContent, /9 photos are hidden from your default library view and default exports\./);
	click(bar.querySelector("[data-left]"));
	assert.deepEqual(opened.at(-1), {
		title: "Hidden photos",
		selections: { export: { selected: ["export:out"], excluded: [] } },
	});
});

test("Clutter labels social media as 'Social media and saved images' when no app reaches 10 and omits hidden bar when leftOut is 0", async () => {
	const answer = {
		room: "out",
		piles: { screenshots: { count: 0, minnexItemIds: [] } },
		socialApps: [],
		otherSocial: {
			count: 7,
			nodes: ["tidy:out:social:signal", "tidy:out:social:messenger"],
			apps: [
				{ slug: "signal", app: "Signal", count: 4 },
				{ slug: "messenger", app: "Messenger", count: 3 },
			],
			minnexItemIds: ["m1"],
		},
		total: 7,
		leftOut: 0,
	};

	const opened = [];
	const host = new Element("div");
	const view = mountOut(host, makeApp(answer, { onShowPile: (payload) => opened.push(payload) }));
	view.show(new URLSearchParams(), true);
	await settle();

	const rows = clutterRows(answer);
	assert.equal(rows.length, 1);
	assert.equal(rows[0].label, "Social media and saved images");
	assert.deepEqual(rows[0].nodes, ["tidy:out:social"]);
	assert.equal(host.querySelector('[data-testid="clutter-hidden-bar"]'), null, "no hidden summary bar when leftOut is 0");
	click(host.querySelector("[data-row-index]"));
	assert.deepEqual(opened[0], {
		title: "Social media and saved images",
		selections: { tidy: { selected: ["tidy:out:social"], excluded: [] } },
	});
});

test("Tidy router redirects /tidy/leave-out to /tidy/clutter and drops /tidy/sort, /tidy/sensitive, and /tidy/export", () => {
	const redirects = [];
	const host = new Element("div");
	const page = mountTidyPage(host, {
		engine: {
			client: { get: async () => ({ counts: {}, piles: {}, socialApps: [], otherSocial: { count: 0, nodes: [], apps: [], minnexItemIds: [] }, total: 0, leftOut: 0 }), post: async () => ({}) },
			events: { on: () => () => {} },
			items: { thumbnailUrl: (id) => `/thumb/${id}` },
			library: { picks: async () => ({ tiles: [] }) },
		},
		go: (path, options) => redirects.push([path, options]),
		status() {},
		showPhotos() {},
	});

	page.show({ rest: ["leave-out"], params: new URLSearchParams() });
	assert.deepEqual(redirects, [["/tidy/clutter", { replace: true }]]);

	// Removed rooms fall back to the Tidy overview (no crash, no sort/sensitive/export view).
	for (const removed of ["sort", "sensitive", "export"]) {
		page.show({ rest: [removed], params: new URLSearchParams() });
		assert.equal(host.querySelector(`.td-view-${removed}`), null, `${removed} room is not mounted`);
		assert.ok(host.querySelector(".td-view-overview"), `${removed} falls back to overview`);
	}
	page.destroy();
});
