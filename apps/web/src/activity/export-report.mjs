// The report of an export (FR-32-013, FR-32-025): how many of its files are written, each file the latest run could
// not write with the reason, and each file left out because the import could not read it. "Try these again" runs the
// export's failed photos again, as a job of their own that the report then tells. While the export runs, the report
// follows it.
import { createImports } from "../engine/imports.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { BUSY_MS, count, exportReport, hasEnded } from "./model.mjs";

/**
 * Opens the report of one export.
 * @param {object} context  see shell/areas.mjs
 * @param {string} jobId  the export job, or a run of it
 * @param {{ onChange?: () => void }} [options]  onChange: after its failed files were sent to be tried again
 */
export function openExportReport(context, jobId, { onChange } = {}) {
	let closed = false;
	let timer = 0;
	let report = null;
	const drawn = { body: null, foot: null };
	const modal = openModal({
		title: "Export",
		size: "narrow",
		className: "exr-sheet",
		onClose: () => {
			closed = true;
			clearTimeout(timer);
		},
	});
	modal.body.innerHTML = '<p class="exr-dim">Loading…</p>';

	/** Puts `html` in the part when it is not what the part shows already, so a button keeps the focus across reads. */
	function put(part, html) {
		if (drawn[part] === html) return;
		drawn[part] = html;
		modal[part].innerHTML = html;
	}

	function draw(view) {
		modal.setTitle(view.title, view.sub);
		const list = (heading, rows, more) => (rows.length === 0 ? ""
			: `<section class="exr-sec"><h3>${esc(heading)}</h3><ul class="exr-files">${rows.join("")}</ul>${more > 0 ? `<p class="exr-dim">and ${fmt(more)} more</p>` : ""}</section>`);
		const lines = view.lines.map((line) => `<li>${esc(line)}</li>`).join("");
		const failures = list("Failed files", view.failures.map((failure) => `<li><span class="exr-path">${esc(failure.path)}</span><span class="exr-why">${esc(failure.message)}</span></li>`), view.more);
		const unread = list("Not exported", view.notExported.map((path) => `<li><span class="exr-path">${esc(path)}</span></li>`), view.moreNotExported);
		put("body", `<ul class="exr-lines">${lines}</ul>${failures}${unread}<p class="exr-bad" role="alert" hidden></p>`);
		const retry = view.canRetry ? '<button type="button" class="btn primary" data-retry>Retry failed</button>' : "";
		put("foot", `<button type="button" class="btn" data-modal-close>Close</button>${retry}`);
	}

	async function read() {
		let answer;
		try {
			answer = await context.engine.exports.get(jobId);
		} catch (error) {
			if (!closed && !report) put("body", `<p class="exr-bad" role="alert">${esc(error.message)}</p>`);
			if (!closed && report) timer = setTimeout(read, BUSY_MS);
			return;
		}
		if (closed) return;
		report = answer;
		draw(exportReport(answer));
		// An export that runs moves by itself: the report follows it until it ended or the sheet closes.
		if (!hasEnded(answer)) timer = setTimeout(read, BUSY_MS);
	}

	modal.foot.addEventListener("click", async (e) => {
		const button = e.target.closest("[data-retry]");
		if (!button || !report) return;
		button.disabled = true;
		try {
			// Always the export job, never a run of it: the run then covers every photo still not written.
			await createImports(context.engine.client).retryFailed(report.jobId);
		} catch (error) {
			button.disabled = false;
			const bad = modal.body.querySelector(".exr-bad");
			if (bad) {
				bad.textContent = error.message;
				bad.hidden = false;
			}
			return;
		}
		modal.close();
		context.status(`Trying ${count(report.counts?.notWritten ?? 0, "file")} again.`);
		onChange?.();
	});

	read();
	return modal;
}
