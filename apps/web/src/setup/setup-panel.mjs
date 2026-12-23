// Words about a missing pack, drawn into a place, with a Copy button for the install command and a Check again
// button that asks the engine to look for the packs again (no restart).
import { engine } from "../engine/index.mjs";
import { needHtml } from "./setup-words.mjs";

/** Check again had the focus when it was pressed: the button drawn again in its place takes it back. */
let refocus = false;

/** Puts text on the clipboard; false when the browser does not let the page. */
export async function copyText(text) {
	try {
		await navigator.clipboard.writeText(text);
		return true;
	} catch {
		const area = document.createElement("textarea");
		area.value = text;
		area.style.cssText = "position:fixed;opacity:0";
		document.body.append(area);
		area.select();
		const copied = document.execCommand("copy");
		area.remove();
		return copied;
	}
}

/** Says something in a line that screen readers read out when it changes. */
function announce(line, text) {
	line.textContent = "";
	// The line is in the page before its words come, so they are read out.
	setTimeout(() => {
		if (line.isConnected) line.textContent = text;
	}, 0);
}

/**
 * Draws words into `host`. `onChecked(status)` is told the engine's new answer after Check again; the caller
 * draws what follows (the words again, or the thing that was waiting for the packs). Drawn again after a check that
 * found nothing new, Check again keeps the focus it had and the page says it looked.
 * @param {HTMLElement} host
 * @param {ReturnType<typeof import("./setup-words.mjs").needWords>} words
 * @param {(status: object) => void | Promise<void>} onChecked
 * @param {{ checked?: boolean }} [options]  `checked`: the words are drawn again after a check that found nothing new
 */
export function showSetup(host, words, onChecked, { checked = false } = {}) {
	host.innerHTML = needHtml(words);
	host.querySelector(".setup-acts").insertAdjacentHTML("afterend", '<p class="setup-checked" role="status"></p>');
	if (checked) announce(host.querySelector(".setup-checked"), "Checked just now. Nothing new was found.");
	const copy = host.querySelector("[data-setup-copy]");
	copy?.addEventListener("click", async () => {
		const copied = await copyText(words.commands.join("\n"));
		copy.textContent = copied ? "Copied" : "Select the command and copy it";
		setTimeout(() => {
			if (copy.isConnected) copy.textContent = "Copy";
		}, 2000);
	});
	const check = host.querySelector("[data-setup-check]");
	if (checked && refocus) check.focus();
	refocus = false;
	check.addEventListener("click", async () => {
		const focused = document.activeElement === check;
		check.disabled = true;
		check.textContent = "Checking…";
		try {
			const answer = await engine.setup.check();
			refocus = focused;
			await onChecked(answer);
			refocus = false;
		} catch (error) {
			refocus = false;
			if (!check.isConnected) return;
			check.disabled = false;
			check.textContent = "Check again";
			if (focused) check.focus();
			host.querySelector(".setup-error")?.remove();
			host.insertAdjacentHTML("beforeend", '<p class="setup-error" role="alert"></p>');
			host.querySelector(".setup-error").textContent = error.message;
		}
	});
}
