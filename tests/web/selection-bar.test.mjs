import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();

const { mountSelectionBar } = await import("../../apps/web/src/library/selection-bar.mjs");

test("selection bar sensitive actions offer only Sensitive, Not sensitive, and Reset", async () => {
	const host = new Element("div");
	body.append(host);
	const chosen = new Set([1, 2]);
	const selection = {
		choosing: true,
		ordinals: () => [...chosen],
		clear() { chosen.clear(); },
		add() {},
	};
	const bar = mountSelectionBar(host, {
		selection,
		inView: () => 5,
		allOrdinals: () => [1, 2, 3, 4, 5],
		sensitiveActions: () => true,
		onDone() {},
	});
	bar.render(chosen);
	const buttons = host.querySelectorAll("button").map((b) => ({
		text: b.textContent,
		sens: b.dataset.selsens ?? null,
		restore: "selrestore" in b.dataset,
	}));
	const sensitiveButtons = buttons.filter((b) => b.sens !== null || b.restore);
	assert.deepEqual(sensitiveButtons, [
		{ text: "Sensitive", sens: "sensitive", restore: false },
		{ text: "Not sensitive", sens: "not", restore: false },
		{ text: "Reset", sens: null, restore: true },
	]);
	assert.doesNotMatch(host.outerHTML, /Keep blurred|Always show|\bHide\b|nudity/i);
	host.remove();
});

test("selection bar hides sensitive choices when the setting is off", () => {
	const host = new Element("div");
	body.append(host);
	const chosen = new Set([1]);
	const bar = mountSelectionBar(host, {
		selection: { choosing: true, ordinals: () => [1], clear() {}, add() {} },
		inView: () => 2,
		allOrdinals: () => [1, 2],
		sensitiveActions: () => false,
		onDone() {},
	});
	bar.render(chosen);
	assert.equal(host.querySelector("[data-selsens]"), null);
	assert.equal(host.querySelector("[data-selrestore]"), null);
	host.remove();
});

test("selection bar offers Send to Rough sort and Not a scan actions", async () => {
	const writes = [];
	const origFetch = globalThis.fetch;
	globalThis.fetch = async (url, init = {}) => {
		const path = String(url);
		if (path.includes("/library/tiles")) {
			const bodyObj = JSON.parse(init.body ?? "{}");
			return new Response(JSON.stringify({
				tiles: (bodyObj.ordinals ?? []).map((o) => ({ ordinal: o, minnexItemId: `minnex_item_${o}` })),
			}), { status: 200, headers: { "content-type": "application/json" } });
		}
		if (path.includes("/intent/")) {
			const command = decodeURIComponent(path.split("/intent/")[1].split("?")[0]);
			const req = JSON.parse(init.body ?? "{}");
			writes.push({ command, ...req });
			return new Response(JSON.stringify({ changeSetId: `cs_${writes.length}` }), { status: 200, headers: { "content-type": "application/json" } });
		}
		return new Response("{}", { status: 200, headers: { "content-type": "application/json" } });
	};
	const origNow = performance.now;
	let fakeNow = 1000;
	performance.now = () => fakeNow;
	try {
		const host = new Element("div");
		body.append(host);
		const chosen = new Set([1, 2]);
		const messages = [];
		const openedTidy = [];
		const selection = {
			choosing: true,
			ordinals: () => [...chosen],
			clear() { chosen.clear(); },
			add() {},
		};
		const bar = mountSelectionBar(host, {
			selection,
			inView: () => 5,
			allOrdinals: () => [1, 2, 3, 4, 5],
			onOpenTidyScans(ids) { openedTidy.push(ids); },
			onDone(msg, undo, options) { messages.push({ msg, hasUndo: typeof undo === "function", options }); },
		});
		bar.render(chosen);
		const markBtn = host.querySelector('[data-selscan="mark"]');
		const notBtn = host.querySelector('[data-selscan="not"]');
		assert.match(host.outerHTML, /<span>Rough sort<\/span>/);
		assert.equal(markBtn?.textContent, "Send to Rough sort");
		assert.equal(markBtn?.dataset.tip, "Add selected photos to Tidy → Rough sort to date by age or memory");
		assert.equal(notBtn?.textContent, "Not a scan");

		fakeNow = 2000;
		click(markBtn);
		await new Promise((r) => setTimeout(r, 10));
		assert.equal(writes.length, 1);
		assert.equal(writes[0].command, "markScan");
		assert.deepEqual(writes[0].targets, ["minnex_item_1", "minnex_item_2"]);
		assert.equal(messages[0].msg, "Sent 2 photos to Rough sort.");
		assert.equal(messages[0].hasUndo, true);
		assert.ok((messages[0].options?.durationMs ?? 0) >= 10_000, "Send to Rough sort toast uses extended linger duration >= 10000 ms");
		assert.equal(messages[0].options?.action?.label, "Open in Tidy →");
		messages[0].options.action.onClick();
		assert.deepEqual(openedTidy, [["minnex_item_1", "minnex_item_2"]], "Open in Tidy → passes sent photo IDs captured before selection cleared");

		chosen.add(3);
		bar.render(chosen);
		fakeNow = 3000;
		click(host.querySelector('[data-selscan="not"]'));
		await new Promise((r) => setTimeout(r, 10));
		assert.equal(writes.length, 2);
		assert.equal(writes[1].command, "markNotScan");
		assert.deepEqual(writes[1].targets, ["minnex_item_3"]);
		assert.equal(messages[1].msg, "1 photo marked as not a scan.");
		assert.equal(messages[1].hasUndo, true);

		host.remove();
	} finally {
		globalThis.fetch = origFetch;
		performance.now = origNow;
	}
});
