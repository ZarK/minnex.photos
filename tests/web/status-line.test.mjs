import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument, pressWithKeys } from "./mini-dom.mjs";

installDocument();
const { createStatusLine } = await import("../../apps/web/src/shell/status-line.mjs");

function line() {
	const el = document.createElement("div");
	el.className = "app-status";
	document.body.append(el);
	return { el, status: createStatusLine(el) };
}

test("Undo is a button that keys and pointers press, and it says the undo is under way, then done", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { el, status } = line();
	let undone = 0;
	status.say("Moved 3 photos.", async () => undone++);
	const button = el.querySelector("button.app-status-undo");
	assert.equal(button.getAttribute("type"), "button");
	assert.equal(button.textContent, "Undo");
	await pressWithKeys(button);
	assert.equal(undone, 1, "Enter or Space on the button undoes");
	assert.equal(el.textContent, "Undone.");
	assert.equal(el.querySelector("button"), null);
	status.say("Left out.", async () => undone++);
	await click(el.querySelector("[data-undo]"));
	assert.equal(undone, 2, "a click undoes too");
});

test("a plain notice that comes while an Undo is up shows under it and never takes its place", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { el, status } = line();
	status.say("Moved 3 photos.", () => {});
	t.mock.timers.tick(2000);
	status.say("Saved.");
	const rows = el.querySelectorAll(".app-status-row");
	assert.equal(rows.length, 2);
	assert.equal(rows[0].textContent, "Moved 3 photos.Undo", "the Undo stays first");
	assert.equal(rows[1].textContent, "Saved.");
	t.mock.timers.tick(5000);
	assert.equal(el.querySelectorAll(".app-status-row").length, 1, "the notice goes after its own time");
	assert.ok(el.querySelector("[data-undo]"), "the Undo is still there within its 12 seconds");
	t.mock.timers.tick(5100);
	assert.equal(el.textContent, "", "the Undo goes after 12 seconds");
});

test("only another Undo takes an Undo's place, and the button keeps the focus while notices come", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { el, status } = line();
	status.say("Moved 3 photos.", () => {});
	const button = el.querySelector("[data-undo]");
	button.focus();
	status.say("Saved.");
	assert.equal(document.activeElement, button, "a notice below does not take the focus from Undo");
	status.say("Left out 2 photos.", () => {});
	assert.equal(el.querySelectorAll("[data-undo]").length, 1);
	assert.match(el.textContent, /^Left out 2 photos\.Undo$/);
});

test("Undo is at least 44 pixels wide and 32 tall, 44 by 44 for a finger, with a visible focus ring", () => {
	const css = readFileSync(new URL("../../apps/web/src/app.css", import.meta.url), "utf8");
	const rule = css.match(/\.app-status \.app-status-undo \{([^}]*)\}/)[1];
	assert.match(rule, /min-width: 2\.75rem/);
	assert.match(rule, /min-height: 2rem/);
	assert.match(css, /@media \(pointer: coarse\) \{ \.app-status \.app-status-undo \{ min-width: 2\.75rem; min-height: 2\.75rem; \} \}/);
	assert.match(css, /\.app-status \.app-status-undo:focus-visible \{ outline: 2px solid/);
});

test("status line renders an optional action button alongside Undo and invokes its callback", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { el, status } = line();
	let jumped = 0;
	status.say("2 photos marked as scans.", async () => {}, {
		action: { label: "Open in Tidy →", onClick: () => { jumped += 1; } },
	});
	const actBtn = el.querySelector("[data-status-action]");
	assert.equal(actBtn?.textContent, "Open in Tidy →");
	assert.ok(el.querySelector("[data-undo]"));
	await click(actBtn);
	assert.equal(jumped, 1);
	assert.equal(el.textContent, "");
});

test("status line honors durationMs and pauses dismissal while hovered or focused", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { el, status } = line();
	status.say("Sent 3 photos to Rough sort.", null, {
		durationMs: 12_000,
		action: { label: "Open in Tidy →", onClick: () => {} },
	});
	const rowEl = el.querySelector(".app-status-row");
	assert.ok(rowEl);

	// Still visible at 9s (exceeds default 5s plain note duration)
	t.mock.timers.tick(9000);
	assert.ok(el.querySelector("[data-status-action]"), "extended durationMs keeps action toast visible past 5s");

	// Hovering pauses auto-dismiss indefinitely while hovered
	for (const fn of rowEl.listeners.get("mouseenter") ?? []) fn({ type: "mouseenter", target: rowEl });
	t.mock.timers.tick(20_000);
	assert.ok(el.querySelector("[data-status-action]"), "hovering keeps toast open");

	// Leaving resumes with remaining time (3s)
	for (const fn of rowEl.listeners.get("mouseleave") ?? []) fn({ type: "mouseleave", target: rowEl });
	t.mock.timers.tick(2000);
	assert.ok(el.querySelector("[data-status-action]"), "toast stays briefly after pointer leaves");
	t.mock.timers.tick(1500);
	assert.equal(el.textContent, "", "toast dismisses once resumed countdown expires");
});
