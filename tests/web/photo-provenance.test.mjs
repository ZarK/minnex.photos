import assert from "node:assert/strict";
import test from "node:test";
import { click, installDocument } from "./mini-dom.mjs";

installDocument();

const { CATEGORY, candidateWriteSpec, categoryLabel, formatCandidateValue, matchesCurrentEffective, openProvenance } = await import("../../apps/web/src/photo/provenance.mjs");
const { createDetails } = await import("../../apps/web/src/photo/details.mjs");

const json = (body, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => body,
});
const tick = () => new Promise((resolve) => setTimeout(resolve, 15));

test("CATEGORY covers all metadata source categories in plain English without middot chains", () => {
	const required = [
		"composite", "exif", "makernotes", "quicktime", "riff", "matroska", "asf", "flashpix",
		"xmp", "iptc", "xmp_sidecar", "video_thm_sidecar", "osxphotos", "takeout",
		"apple_plist", "apple_aae", "exiftool_json", "aperture_library",
		"filename", "folder", "filesystem", "container", "file",
	];
	for (const key of required) {
		assert.ok(CATEGORY[key], `CATEGORY must define ${key}`);
		assert.doesNotMatch(CATEGORY[key], /·/, `${key} must not contain middots`);
	}
	assert.equal(categoryLabel("osxphotos"), "Apple Photos export");
	assert.equal(categoryLabel("unknown_future_category"), "File metadata");
});

test("candidateWriteSpec and matchesCurrentEffective handle datetime, date, month, year, and reject invalid dates", () => {
	const dt = { value: "2019-06-15T14:32:05+02:00", precision: "datetime", valid: true, fileCopyId: "fc_1" };
	assert.deepEqual(candidateWriteSpec(dt), {
		command: "setCaptureTime",
		payload: { at: "2019-06-15T14:32:05", from: "fc_1" },
		label: "Sat 15 Jun 2019, 14:32",
	});
	assert.equal(matchesCurrentEffective(dt, { local: "2019-06-15T14:32:05", precision: "datetime", dateOnly: false }), true);
	assert.equal(matchesCurrentEffective(dt, { local: "2019-06-15T14:32:05", precision: "date", dateOnly: true }), false);

	const day = { value: "2019-06-15T00:00:00", precision: "date", valid: true, fileCopyId: "fc_1" };
	assert.deepEqual(candidateWriteSpec(day), {
		command: "setCaptureDate",
		payload: { date: "2019-06-15" },
		label: "Sat 15 Jun 2019",
	});
	assert.equal(matchesCurrentEffective(day, { local: "2019-06-15", precision: "date", dateOnly: true }), true);

	const month = { value: "2019-06-01T00:00:00", precision: "month", valid: true, fileCopyId: "fc_1" };
	assert.deepEqual(candidateWriteSpec(month), {
		command: "setRoughDate",
		payload: { precision: "month", year: 2019, month: 6 },
		label: "June 2019",
	});
	assert.equal(matchesCurrentEffective(month, { local: "2019-06-15T12:00:00", precision: "month", roughDate: { precision: "month", year: 2019, month: 6 } }), true);

	const year = { value: "2018-01-01T00:00:00", precision: "year", valid: true, fileCopyId: "fc_1" };
	assert.deepEqual(candidateWriteSpec(year), {
		command: "setRoughDate",
		payload: { precision: "year", year: 2018 },
		label: "2018",
	});

	assert.equal(candidateWriteSpec({ value: "1970-01-01T00:00:00Z", precision: "datetime", valid: false }), null);
	assert.equal(candidateWriteSpec({ value: "1800-01-01", precision: "year", valid: true }), null);
	assert.equal(formatCandidateValue({ value: null, rawValue: "0000:00:00 00:00:00", valid: false }, "captured_at"), "0000:00:00 00:00:00");
});

test("openProvenance widens for multiple candidates, shows badges, applies Use this date for datetime/date/month/year with Undo, and handles errors", async () => {
	const writes = [];
	const candidates = [
		{ fieldId: "1//ExifIFD:DateTimeOriginal#0", value: "2019-06-15T14:32:00", rawValue: "2019:06:15 14:32:00", precision: "datetime", source: "ExifIFD:DateTimeOriginal", sourceCategory: "exif", sourceFile: "IMG_1.JPG", rulePriority: 2, valid: true, selected: true, countsAsConflict: false, fileCopyId: "fc_1" },
		{ fieldId: "1/IMG_1.JPG.osxphotos.json/osxphotos:date#0", value: "2023-05-01T10:00:00+02:00", rawValue: "2023-05-01T10:00:00+02:00", precision: "datetime", source: "osxphotos:date", sourceCategory: "osxphotos", sourceFile: "IMG_1.JPG.osxphotos.json", rulePriority: 30, valid: true, selected: false, countsAsConflict: true, fileCopyId: "fc_1" },
		{ fieldId: "1//IPTC:DateCreated#0", value: "2019-06-14T00:00:00", rawValue: "2019:06:14", precision: "date", source: "IPTC:DateCreated", sourceCategory: "iptc", sourceFile: "IMG_1.JPG", rulePriority: 25, valid: true, selected: false, countsAsConflict: false, fileCopyId: "fc_1" },
		{ fieldId: "1//folder:year_month#0", value: "2019-05-01T00:00:00", rawValue: "2019/05", precision: "month", source: "folder:year_month", sourceCategory: "folder", sourceFile: "IMG_1.JPG", rulePriority: 32, valid: true, selected: false, countsAsConflict: false, fileCopyId: "fc_1" },
		{ fieldId: "1//folder:year#0", value: "2018-01-01T00:00:00", rawValue: "2018", precision: "year", source: "folder:year", sourceCategory: "folder", sourceFile: "IMG_1.JPG", rulePriority: 32, valid: true, selected: false, countsAsConflict: false, fileCopyId: "fc_1" },
		{ fieldId: "1//filesystem:modified#0", value: "2026-01-01T08:00:00Z", rawValue: "2026-01-01T08:00:00Z", precision: "datetime", source: "filesystem:modified", sourceCategory: "filesystem", sourceFile: "IMG_1.JPG", rulePriority: 38, valid: true, selected: false, countsAsConflict: false, fileCopyId: "fc_1" },
		{ fieldId: "1//QuickTime:CreateDate#0", value: "1970-01-01T00:00:00Z", rawValue: "1970:01:01 00:00:00", precision: "datetime", source: "QuickTime:CreateDate", sourceCategory: "quicktime", sourceFile: "IMG_1.JPG", rulePriority: 13, valid: false, selected: false, countsAsConflict: false, fileCopyId: "fc_1" },
	];
	let failNextWrite = false;
	const requests = [];
	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		const method = options.method ?? "GET";
		requests.push(`${method} ${path}`);
		if (path.startsWith("/file-copies/fc_1/resolution/provenance/captured_at")) {
			return json({
				fileCopyId: "fc_1",
				provenance: { fieldName: "captured_at", selectedValue: "2019-06-15T14:32:00", source: "ExifIFD:DateTimeOriginal", sourceCategory: "exif", sourceFile: "IMG_1.JPG", selectedBy: "rule:captured_at:exif:ExifIFD:DateTimeOriginal", candidateCount: candidates.length, hadConflicts: true, resolvedAt: "2026-01-01T00:00:00Z" },
				candidates,
			});
		}
		if (method === "POST" && path.startsWith("/intent/")) {
			if (failNextWrite) {
				failNextWrite = false;
				return json({ error: { code: "write_failed", message: "Storage busy." } }, 500);
			}
			const body = JSON.parse(options.body);
			writes.push({ command: path.replace("/intent/", ""), body });
			return json({ changeSetId: `cs_${writes.length}` });
		}
		throw new Error(`unexpected ${method} ${path}`);
	};

	// Open with currentEffective matching candidate 0: candidate 0 gets Chosen and no Use button; candidates 1..5 get Use this date; invalid candidate 6 gets Invalid and no Use button.
	let applied = [];
	const openSheet = () => openProvenance({
		label: "Taken",
		value: "Sat 15 Jun 2019, 14:32",
		field: "captured_at",
		fileCopyId: "fc_1",
		fileName: "IMG_1.JPG",
		setBy: null,
		merged: "",
		minnexItemId: "m_1",
		multiCopy: false,
		currentEffective: { local: "2019-06-15T14:32:00", precision: "datetime", dateOnly: false },
		onApplied: (answer, message) => applied.push({ answer, message }),
	});

	let sheet = openSheet();
	await tick();
	assert.ok(requests[0].includes("include=candidates"), "requests include=candidates");
	assert.ok(sheet.el.classList.contains("pv-prov-many"), "widens modal when multiple candidates exist");
	const html = sheet.body.innerHTML;
	assert.match(html, /Chosen/);
	assert.match(html, /Disagrees/);
	assert.match(html, /File date/);
	assert.match(html, /Invalid/);
	assert.match(html, /Apple Photos export/);
	assert.equal(sheet.body.querySelector('[data-use-cand="0"]'), null, "current effective candidate has no Use this date button");
	assert.equal(sheet.body.querySelector('[data-use-cand="6"]'), null, "invalid candidate has no Use this date button");
	assert.match(sheet.body.querySelector('[data-use-cand="1"]').getAttribute("aria-label") ?? "", /^Use this date:/, "Use this date button aria-label preserves visible label text (WCAG Label in Name)");

	// Negative: write failure surfaces inline alert and re-enables buttons without closing.
	failNextWrite = true;
	await click(sheet.body.querySelector('[data-use-cand="1"]'));
	await tick();
	assert.ok(sheet.el.isConnected, "modal stays open on write error");
	assert.match(sheet.body.innerHTML, /role="alert"/);
	assert.match(sheet.body.innerHTML, /Storage busy/);
	assert.equal(sheet.body.querySelector('[data-use-cand="1"]').disabled, false, "buttons re-enable after error");

	// Click datetime candidate (1) -> setCaptureTime with local19 and from.
	await click(sheet.body.querySelector('[data-use-cand="1"]'));
	await tick();
	assert.equal(sheet.el.isConnected, false, "modal closes after successful adoption");
	assert.deepEqual(writes.at(-1), { command: "setCaptureTime", body: { targets: ["m_1"], payload: { at: "2023-05-01T10:00:00", from: "fc_1" }, surface: "photo_view" } });
	assert.equal(applied.at(-1).answer.changeSetId, "cs_1");

	// Click date candidate (2) -> setCaptureDate.
	sheet = openSheet();
	await tick();
	await click(sheet.body.querySelector('[data-use-cand="2"]'));
	await tick();
	assert.deepEqual(writes.at(-1), { command: "setCaptureDate", body: { targets: ["m_1"], payload: { date: "2019-06-14" }, surface: "photo_view" } });

	// Click month candidate (3) -> setRoughDate month.
	sheet = openSheet();
	await tick();
	await click(sheet.body.querySelector('[data-use-cand="3"]'));
	await tick();
	assert.deepEqual(writes.at(-1), { command: "setRoughDate", body: { targets: ["m_1"], payload: { precision: "month", year: 2019, month: 5 }, surface: "photo_view" } });

	// Click year candidate (4) -> setRoughDate year.
	sheet = openSheet();
	await tick();
	await click(sheet.body.querySelector('[data-use-cand="4"]'));
	await tick();
	assert.deepEqual(writes.at(-1), { command: "setRoughDate", body: { targets: ["m_1"], payload: { precision: "year", year: 2018 }, surface: "photo_view" } });
});

test("closing the Metadata sources modal aborts the in-flight provenance request cleanly", async () => {
	let aborted = false;
	globalThis.fetch = async (_url, options = {}) => new Promise((_resolve, reject) => {
		options.signal?.addEventListener("abort", () => {
			aborted = true;
			const err = new Error("aborted");
			err.name = "AbortError";
			reject(err);
		});
	});
	const sheet = openProvenance({
		label: "Taken",
		value: "Sat 15 Jun 2019",
		field: "captured_at",
		fileCopyId: "fc_abort",
		fileName: "IMG.JPG",
		setBy: null,
		merged: "",
	});
	sheet.close();
	await tick();
	assert.equal(aborted, true, "closing modal aborts in-flight fetch");
});

test("inline Taken Change form fetches non-filesystem candidates asynchronously for a 1-copy photo, supports 1-click adoption + Undo, and ignores stale responses", async () => {
	const requests = [];
	const statusCalls = [];
	let refreshCount = 0;
	let releaseProvenance = null;
	globalThis.fetch = async (url, options = {}) => {
		const path = String(url).replace("/api/app", "");
		const method = options.method ?? "GET";
		if (path.startsWith("/events")) return new Promise(() => {});
		requests.push(`${method} ${path}`);
		if (path.startsWith("/minnex-items/m_single")) {
			return json({
				minnexItem: {
					state: "active",
					canonicalFileCopyId: "fc_single",
					listing: { minnexItemId: "m_single" },
					faces: { people: [], faces: [], unnamed: [] },
					history: [],
					historyTotal: 0,
					fileCopies: [{ fileCopyId: "fc_single", fileName: "20190615_143200.jpg", capturedAt: { local: "2023-05-01T10:00:00", precision: "datetime", source: "sidecar", sourceKey: "osxphotos:date", standIn: false } }],
					values: {
						effective: { capturedAt: { local: "2023-05-01T10:00:00", precision: "datetime", source: "sidecar", from: "fc_single", roughDate: null, keepDateOnly: false } },
						capturedAtRule: "osxphotos:date",
						sources: { capturedAt: { fileCopyId: "fc_single" } },
					},
				},
			});
		}
		if (path.startsWith("/file-copies/fc_single/resolution/provenance/captured_at")) {
			if (releaseProvenance) await releaseProvenance;
			return json({
				fileCopyId: "fc_single",
				provenance: { fieldName: "captured_at", selectedValue: "2023-05-01T10:00:00", source: "osxphotos:date", sourceCategory: "osxphotos", sourceFile: "20190615_143200.jpg.osxphotos.json", selectedBy: "rule:captured_at:osxphotos:osxphotos:date", candidateCount: 3, hadConflicts: true, resolvedAt: "2026-01-01T00:00:00Z" },
				candidates: [
					{ fieldId: "1//osxphotos:date#0", value: "2023-05-01T10:00:00+02:00", rawValue: "2023-05-01T10:00:00+02:00", precision: "datetime", source: "osxphotos:date", sourceCategory: "osxphotos", sourceFile: "20190615_143200.jpg.osxphotos.json", rulePriority: 30, valid: true, selected: true, countsAsConflict: false, fileCopyId: "fc_single" },
					{ fieldId: "1//filename:compact_datetime#0", value: "2019-06-15T14:32:00", rawValue: "20190615_143200", precision: "datetime", source: "filename:compact_datetime", sourceCategory: "filename", sourceFile: "20190615_143200.jpg", rulePriority: 29, valid: true, selected: false, countsAsConflict: true, fileCopyId: "fc_single" },
					{ fieldId: "1//filesystem:modified#0", value: "2025-11-11T09:00:00Z", rawValue: "2025-11-11T09:00:00Z", precision: "datetime", source: "filesystem:modified", sourceCategory: "filesystem", sourceFile: "20190615_143200.jpg", rulePriority: 38, valid: true, selected: false, countsAsConflict: false, fileCopyId: "fc_single" },
				],
			});
		}
		if (method === "POST" && path === "/intent/setCaptureTime") {
			return json({ changeSetId: "cs_inline_1" });
		}
		if (method === "POST" && path === "/intent/undo") {
			return json({ ok: true });
		}
		throw new Error(`unexpected ${method} ${path}`);
	};

	const aside = document.createElement("aside");
	document.body.append(aside);
	const details = createDetails(aside, {
		hooks: { onStatus: (message, undo) => statusCalls.push({ message, undo }) },
		veiled: () => false,
		close() {},
		follow() {},
		changed: () => { refreshCount++; },
		detailChanged() {},
		isStackTile: () => false,
		stackCount: () => 0,
		layout: () => ({ order: [], hidden: [], start: "open" }),
	});
	await details.show("m_single", {});
	assert.match(aside.innerHTML, /From Apple Photos/, "honest Apple Photos label shown in Taken row");

	// Open inline Taken Change form.
	await click(aside.querySelector('[data-act="edit"][data-arg="taken"]'));
	await tick();
	assert.match(aside.innerHTML, /Other times in its files/, "1-copy photo loads provenance quick-picks");
	assert.match(aside.innerHTML, /Sat 15 Jun 2019, 14:32/);
	assert.doesNotMatch(aside.innerHTML, /Nov 2025/, "filesystem timestamps are excluded from Taken quick-picks");

	// Click quick-pick -> issues setCaptureTime + Undo toast + refresh.
	await click(aside.querySelector('[data-act="usetime"]'));
	await tick();
	assert.ok(requests.includes("POST /intent/setCaptureTime"));
	assert.equal(refreshCount, 1);
	assert.equal(statusCalls.length, 1);
	assert.equal(typeof statusCalls[0].undo, "function");
	await statusCalls[0].undo();
	assert.ok(requests.includes("POST /intent/undo"));
	assert.equal(refreshCount, 2);

	// Negative: provenance 500 error in inline Taken Change surfaces a non-blocking status note.
	let failProvenance = true;
	const origFetch = globalThis.fetch;
	globalThis.fetch = async (url, options = {}) => {
		if (failProvenance && String(url).includes("/resolution/provenance/captured_at")) {
			return json({ error: { code: "internal_error", message: "Unavailable." } }, 500);
		}
		return origFetch(url, options);
	};
	await click(aside.querySelector('[data-act="edit"][data-arg="taken"]'));
	await tick();
	assert.match(aside.innerHTML, /class="pv-cands-err"[^>]*data-testid="taken-times-error"/, "provenance fetch failure shows high-contrast inline status note");
	assert.match(aside.innerHTML, /Other times in its files could not be loaded\./);
	assert.ok(aside.querySelector('form[data-form="taken"] input[name="d"]'), "manual date input remains usable after provenance fetch failure");
	failProvenance = false;
	globalThis.fetch = origFetch;
	await click(aside.querySelector('[data-act="cancel"]'));

	// Negative: closing the form before async provenance arrives discards the stale response.
	let unlock = () => {};
	releaseProvenance = new Promise((resolve) => (unlock = resolve));
	await click(aside.querySelector('[data-act="edit"][data-arg="taken"]'));
	await click(aside.querySelector('[data-act="cancel"]'));
	unlock();
	await tick();
	assert.equal(details.hasForm(), false, "stale provenance response must not reopen closed form");
	details.destroy();
	aside.remove();
});
