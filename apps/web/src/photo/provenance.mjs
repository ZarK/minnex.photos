// "Metadata sources": one click behind a source line. It shows every candidate value found across embedded tags,
// sidecars, file names, folders, and disk timestamps, explains which source won, and lets the user adopt any valid
// date candidate in one click with Undo.
import { engine } from "../engine/index.mjs";
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { isStandInTime, note, roughLabel, splitLocal, whenText } from "./words.mjs";

export const CATEGORY = Object.freeze({
	composite: "Calculated from tags in the file",
	exif: "Camera tag in the file",
	makernotes: "Camera maker notes",
	quicktime: "Video metadata tag",
	riff: "AVI or WAV container tag",
	matroska: "Matroska video tag",
	asf: "Windows Media container tag",
	flashpix: "Embedded FlashPix tag",
	xmp: "App metadata tag in the file",
	iptc: "IPTC tag in the file",
	xmp_sidecar: "XMP sidecar file",
	video_thm_sidecar: "Camera thumbnail sidecar",
	osxphotos: "Apple Photos export",
	takeout: "Google Takeout sidecar",
	apple_plist: "Apple property list sidecar",
	apple_aae: "Apple edits sidecar",
	exiftool_json: "ExifTool JSON sidecar",
	aperture_library: "Apple Aperture library",
	filename: "File name",
	folder: "Folder name",
	filesystem: "File date on disk",
	container: "Video container",
	file: "File header",
});

/** Human-readable plain-English label for a metadata source category. */
export function categoryLabel(category) {
	return CATEGORY[category] ?? "File metadata";
}

/** Formats one candidate value for display in the Metadata sources list. */
export function formatCandidateValue(candidate, field) {
	if (field !== "captured_at") {
		return candidate?.value ?? candidate?.rawValue ?? "No value";
	}
	const parts = splitLocal(candidate?.value);
	if (!candidate?.valid || !parts) {
		return candidate?.value || candidate?.rawValue || "Invalid date";
	}
	const precision = candidate.precision || "datetime";
	if (precision === "month") return roughLabel({ precision: "month", year: parts.year, month: parts.month });
	if (precision === "year") return String(parts.year);
	if (precision === "date" || isStandInTime(candidate.value)) return whenText(candidate.value, false);
	return whenText(candidate.value, true);
}

/**
 * Builds the intent write command for adopting one capture-date candidate, or null if the candidate cannot be written.
 * @returns {{ command: string, payload: object, label: string } | null}
 */
export function candidateWriteSpec(candidate) {
	if (!candidate?.valid) return null;
	const parts = splitLocal(candidate.value);
	if (!parts) return null;
	const precision = candidate.precision || "datetime";
	if (precision === "month") {
		if (parts.year < 1850 || parts.month < 1 || parts.month > 12) return null;
		const label = roughLabel({ precision: "month", year: parts.year, month: parts.month });
		return { command: "setRoughDate", payload: { precision: "month", year: parts.year, month: parts.month }, label };
	}
	if (precision === "year") {
		if (parts.year < 1850) return null;
		return { command: "setRoughDate", payload: { precision: "year", year: parts.year }, label: String(parts.year) };
	}
	if (precision === "date" || isStandInTime(candidate.value)) {
		if (parts.year < 1826) return null;
		const date = candidate.value.slice(0, 10);
		return { command: "setCaptureDate", payload: { date }, label: whenText(date, false) };
	}
	if (parts.year < 1826 || parts.time === null) return null;
	const local19 = `${candidate.value.slice(0, 10)}T${parts.time}:${parts.seconds ?? "00"}`;
	const payload = candidate.fileCopyId ? { at: local19, from: candidate.fileCopyId } : { at: local19 };
	return { command: "setCaptureTime", payload, label: whenText(local19, true) };
}

/** Whether a candidate represents the same date, time, and precision as the photo's current effective capture time. */
export function matchesCurrentEffective(candidate, current) {
	if (!current || !candidate?.valid) return false;
	const parts = splitLocal(candidate.value);
	if (!parts) return false;
	const precision = candidate.precision || "datetime";
	if (precision === "month") {
		const eff = current.roughDate ?? splitLocal(current.local);
		return current.precision === "month" && eff?.year === parts.year && eff?.month === parts.month;
	}
	if (precision === "year") {
		const eff = current.roughDate ?? splitLocal(current.local);
		return current.precision === "year" && eff?.year === parts.year;
	}
	if (precision === "date" || isStandInTime(candidate.value)) {
		return (current.precision === "date" || current.dateOnly === true) && current.local?.slice(0, 10) === candidate.value.slice(0, 10);
	}
	if (parts.time === null) return false;
	const local19 = `${candidate.value.slice(0, 10)}T${parts.time}:${parts.seconds ?? "00"}`;
	return current.precision === "datetime" && current.dateOnly !== true && current.local?.slice(0, 19) === local19;
}

/** Renders one candidate item for the Metadata sources dialog. */
export function renderCandidateRow(candidate, index, { field, minnexItemId, currentEffective }) {
	const badges = [];
	if (candidate.selected) badges.push('<span class="pv-prov-badge chosen">Chosen</span>');
	if (candidate.countsAsConflict) badges.push('<span class="pv-prov-badge conflict">Disagrees</span>');
	if (candidate.sourceCategory === "filesystem") badges.push('<span class="pv-prov-badge filedate">File date</span>');
	if (!candidate.valid) badges.push('<span class="pv-prov-badge invalid">Invalid</span>');
	if (field === "captured_at" && candidate?.ageCheck?.label) {
		const cls = candidate.ageCheck.status === "matches" ? "age-match" : "age-conflict";
		badges.push(`<span class="pv-prov-badge ${cls}" data-testid="prov-age-check-${index}">${esc(candidate.ageCheck.label)}</span>`);
	}

	const canUse = field === "captured_at"
		&& Boolean(minnexItemId)
		&& candidateWriteSpec(candidate) !== null
		&& !matchesCurrentEffective(candidate, currentEffective);
	const classes = ["pv-prov-row", candidate.selected ? "chosen" : "", !candidate.valid ? "invalid" : ""].filter(Boolean).join(" ");

	const formattedValue = formatCandidateValue(candidate, field);
	const sourceLabel = categoryLabel(candidate.sourceCategory);
	const useLabel = `Use this date: ${formattedValue} from ${sourceLabel}`;

	return `<li class="${classes}" data-testid="prov-candidate-${index}">`
		+ '<div class="pv-prov-main">'
		+ `<div class="pv-prov-head"><strong class="pv-prov-cval">${esc(formattedValue)}</strong>`
		+ (badges.length ? `<span class="pv-prov-badges">${badges.join("")}</span>` : "")
		+ "</div>"
		+ `<div class="pv-prov-csrc">${esc(sourceLabel)}</div>`
		+ `<div class="pv-prov-ctag"><code>${esc(candidate.source)}</code>${candidate.sourceFile ? `<span>${esc(candidate.sourceFile)}</span>` : ""}</div>`
		+ "</div>"
		+ (canUse ? `<div class="pv-prov-act"><button type="button" class="btn pv-prov-use" data-use-cand="${index}" data-testid="prov-use-date-${index}" aria-label="${esc(useLabel)}">Use this date</button></div>` : "")
		+ "</li>";
}

/**
 * @param {object} what
 * @param {string} what.label        the row: "Taken", "Place"…
 * @param {string} what.value        the value as the row shows it
 * @param {string} what.field        the resolved field: "captured_at", "latitude", "title", "description", "keywords", "camera_model"
 * @param {string | null} what.fileCopyId  the file the value came from
 * @param {string} what.fileName
 * @param {{ at: string, surface: string } | null} what.setBy  when and where the user set it
 * @param {string} what.merged       the value the library would use without the user's choice
 * @param {string | null} [what.minnexItemId]  item id to enable one-click date adoption and multi-copy candidate inspection
 * @param {boolean} [what.multiCopy]           whether the item has multiple file copies
 * @param {object | null} [what.currentEffective]  current effective capture time ({ local, precision, dateOnly, roughDate })
 * @param {(answer: object, message: string) => Promise<void> | void} [what.onApplied]  invoked after adopting a date
 */
export function openProvenance(what) {
	const controller = new AbortController();
	const sheet = openModal({
		title: "Metadata sources",
		sub: what.label,
		size: "narrow",
		className: "pv-prov",
		onClose: () => controller.abort(),
	});
	const line = (text) => `<p>${text}</p>`;
	sheet.body.innerHTML = `<p class="pv-provvalue">${esc(what.value)}</p>`
		+ (what.setBy ? line(`You set this on ${esc(new Date(what.setBy.at).toLocaleDateString("en-GB", { day: "numeric", month: "long", year: "numeric" }))}.`) : "")
		+ (what.setBy && what.merged ? line(`Without your change the library would use ${esc(what.merged)}.`) : "")
		+ '<p class="vnote" data-prov>Loading metadata sources…</p>';
	if (!what.fileCopyId) {
		sheet.body.querySelector("[data-prov]")?.remove();
		return sheet;
	}

	let loadedCandidates = [];
	let applying = false;

	const showError = (message) => {
		let err = sheet.body.querySelector("[data-prov-err]");
		if (!err) {
			err = document.createElement("p");
			err.className = "pv-prov-err";
			err.setAttribute("role", "alert");
			err.dataset.provErr = "";
			sheet.body.prepend(err);
		}
		err.textContent = message;
	};

	sheet.body.addEventListener("click", async (e) => {
		const button = e.target.closest?.("[data-use-cand]");
		if (!button || applying || !what.minnexItemId) return;
		const index = Number(button.dataset.useCand);
		const candidate = loadedCandidates[index];
		const spec = candidateWriteSpec(candidate);
		if (!spec) return;
		applying = true;
		const buttons = [...sheet.body.querySelectorAll("[data-use-cand]")];
		for (const item of buttons) item.disabled = true;
		const originalText = button.textContent;
		button.textContent = "Saving…";
		sheet.body.querySelector("[data-prov-err]")?.remove();
		try {
			const answer = await engine.items.write(spec.command, { targets: [what.minnexItemId], payload: spec.payload });
			const message = `Date set to ${spec.label}.`;
			if (sheet.el.isConnected) sheet.close();
			await what.onApplied?.(answer, message);
		} catch (error) {
			applying = false;
			if (!sheet.el.isConnected) return;
			for (const item of buttons) item.disabled = false;
			button.textContent = originalText;
			showError(error?.message ?? "Could not update the date. Please try again.");
		}
	});

	const options = {
		include: "candidates",
		minnexItemId: what.multiCopy && what.minnexItemId ? what.minnexItemId : undefined,
		signal: controller.signal,
	};
	engine.items.provenance(what.fileCopyId, what.field, options).then((answer) => {
		if (controller.signal.aborted || !sheet.el.isConnected) return;
		const entry = answer?.provenance;
		const target = sheet.body.querySelector("[data-prov]");
		if (!target || !entry) return;
		const candidates = Array.isArray(answer.candidates) ? answer.candidates : [];
		loadedCandidates = candidates;
		if (candidates.length > 1) sheet.el.classList.add("pv-prov-many");

		if (candidates.length > 0) {
			const kind = what.field === "captured_at" ? "date" : "metadata";
			const summary = candidates.length > 1
				? `Found ${candidates.length} ${kind} candidates in the files${entry.hadConflicts ? ", and not all of them agree" : ""}.`
				: "Only one source found in the files.";
			const rows = candidates.map((candidate, index) => renderCandidateRow(candidate, index, {
				field: what.field,
				minnexItemId: what.minnexItemId ?? null,
				currentEffective: what.currentEffective ?? null,
			})).join("");
			target.outerHTML = `<p class="pv-prov-summary">${esc(summary)}</p><ul class="pv-prov-list" data-testid="prov-candidates">${rows}</ul>`;
			return;
		}

		const found = entry.candidateCount > 1
			? `Found ${entry.candidateCount} candidates in the files${entry.hadConflicts ? ", and not all of them agree" : ""}.`
			: "Only one source found in the files.";
		target.outerHTML = line(`Read from ${esc(what.fileName || entry.sourceFile || "the file")} (${esc(categoryLabel(entry.sourceCategory))}).`)
			+ (entry.source ? note(`Tag: ${esc(entry.source)}`) : "")
			+ line(esc(found));
	}).catch((error) => {
		if (error?.name === "AbortError" || controller.signal.aborted || !sheet.el.isConnected) return;
		sheet.body.querySelector("[data-prov]")?.replaceChildren("The files could not be read for this just now.");
	});
	return sheet;
}
