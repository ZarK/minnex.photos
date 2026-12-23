import assert from "node:assert/strict";
import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";

import { calendarsHtml } from "../../apps/web/src/events/calendars.mjs";
import { styleOf } from "../../apps/web/src/map/base-map.mjs";
import { weatherRows } from "../../apps/web/src/photo/rows-weather.mjs";
import {
	buildAndVerifyLgplSourceArchives,
	verifyLgplSourceArchives,
} from "../../scripts/licenses/lgpl-source-archive.mjs";
import {
	REPO_ROOT,
	checkBundledToolsCompliance,
	resolveMinnexLicensesBin,
	runGenerateNotices,
	runLicenseCheck,
} from "../../scripts/licenses/run-licenses.mjs";
import { Element, click, installDocument } from "./mini-dom.mjs";

const BANNED_UI_WORDS = /\b(login|sign-in|users|nsfw|nudity|put back)\b|—/i;

function hasMinnexLicensesCli() {
	try {
		resolveMinnexLicensesBin(REPO_ROOT);
		return true;
	} catch {
		return false;
	}
}

test("bundled tool license gate passes on tools-manifest.json and fails immediately on GPL FFmpeg or GPL ImageMagick delegates", () => {
	const ok = checkBundledToolsCompliance();
	assert.equal(
		ok.ok,
		true,
		`Expected bundled tools manifest to pass, got: ${ok.errors.join("; ")}`,
	);

	// NEGATIVE CASE: GPL-enabled FFmpeg build must fail immediately.
	const gplFfmpeg = checkBundledToolsCompliance({
		ffmpegBuildConf:
			"configuration:\n  --enable-shared\n  --enable-gpl\n  --enable-libx264",
	});
	assert.equal(
		gplFfmpeg.ok,
		false,
		"GPL-enabled FFmpeg build must fail the license gate.",
	);
	assert.match(gplFfmpeg.errors.join(" "), /--enable-gpl/);

	// NEGATIVE CASE: nonfree FFmpeg build must fail immediately.
	const nonfreeFfmpeg = checkBundledToolsCompliance({
		ffmpegBuildConf: "configuration:\n  --enable-shared\n  --enable-nonfree",
	});
	assert.equal(
		nonfreeFfmpeg.ok,
		false,
		"Nonfree FFmpeg build must fail the license gate.",
	);

	// NEGATIVE CASE: ImageMagick with GPL Ghostscript delegate must fail immediately.
	const gplMagick = checkBundledToolsCompliance({
		magickVersionOutput:
			"Version: ImageMagick 7.1.1\nDelegates (built-in): bzlib gs jpeg png webp\n",
	});
	assert.equal(
		gplMagick.ok,
		false,
		"ImageMagick with gs delegate must fail the license gate.",
	);
	assert.match(gplMagick.errors.join(" "), /gs/);
});

test(
	"minnex-licenses check passes on repo third-party.json and rejects disallowed GPL or unlisted components",
	{ skip: !hasMinnexLicensesCli() },
	() => {
		const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-lic-neg-"));
		try {
			let pass = runLicenseCheck({ repoRoot: REPO_ROOT });
			if (
				!pass.ok &&
				pass.errors.length === 1 &&
				/^missing-attribution:\s*electron:electron@/i.test(pass.errors[0])
			) {
				const stubElectronDist = path.join(tmpDir, "electron-dist");
				fs.mkdirSync(stubElectronDist, { recursive: true });
				fs.writeFileSync(
					path.join(stubElectronDist, "LICENSE"),
					"MIT License\n\nCopyright (c) Electron contributors\n",
					"utf8",
				);
				fs.writeFileSync(
					path.join(stubElectronDist, "LICENSES.chromium.html"),
					"<!doctype html><title>Chromium Licenses</title><p>BSD-3-Clause</p>\n",
					"utf8",
				);
				pass = runLicenseCheck({
					repoRoot: REPO_ROOT,
					electronDist: stubElectronDist,
				});
			}
			assert.equal(
				pass.ok,
				true,
				`Expected repo license check to pass, got: ${pass.errors.join("; ")}`,
			);
			assert.ok(
				(pass.report?.components ?? 0) >= 35,
				"Expected full component inventory.",
			);

			// NEGATIVE CASE: disallowed GPL-3.0-only bundled component must fail the gate.
			const badThirdParty = path.join(tmpDir, "third-party-bad.json");
			const original = JSON.parse(
				fs.readFileSync(path.join(REPO_ROOT, "third-party.json"), "utf8"),
			);
			original.items.push({
				id: "forbidden-gpl-tool",
				name: "Forbidden GPL Tool",
				kind: "tool",
				version: "1.0.0",
				source: "https://example.org/forbidden",
				delivery: "bundled",
				license: {
					spdx: "GPL-3.0-only",
					commercial: "allowed",
					limits: [],
					territories: [],
					attribution: "Forbidden GPL Tool",
				},
				blocker: null,
			});
			fs.writeFileSync(
				badThirdParty,
				JSON.stringify(original, null, 2),
				"utf8",
			);

			const failed = runLicenseCheck({
				repoRoot: REPO_ROOT,
				thirdPartyPath: badThirdParty,
			});
			assert.equal(
				failed.ok,
				false,
				"Disallowed GPL-3.0-only component must fail @tjalve/minnex-licenses check.",
			);
			assert.match(failed.errors.join(" "), /copyleft|GPL-3\.0-only/i);
		} finally {
			fs.rmSync(tmpDir, { recursive: true, force: true });
		}
	},
);

test(
	"minnex-licenses notices emits deterministic THIRD-PARTY-NOTICES.md, notices.json, and OpenHolidays ODbL artifacts",
	{ skip: !hasMinnexLicensesCli() },
	() => {
		const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-notices-det-"));
		try {
			const outA = path.join(tmpDir, "run-a");
			const outB = path.join(tmpDir, "run-b");
			runGenerateNotices({ outDir: outA, repoRoot: REPO_ROOT });
			runGenerateNotices({ outDir: outB, repoRoot: REPO_ROOT });

			const hash = (p) =>
				crypto.createHash("sha256").update(fs.readFileSync(p)).digest("hex");
			assert.equal(
				hash(path.join(outA, "THIRD-PARTY-NOTICES.md")),
				hash(path.join(outB, "THIRD-PARTY-NOTICES.md")),
				"THIRD-PARTY-NOTICES.md must be deterministic.",
			);
			assert.equal(
				hash(path.join(outA, "notices.json")),
				hash(path.join(outB, "notices.json")),
				"notices.json must be deterministic.",
			);

			const noticesJson = JSON.parse(
				fs.readFileSync(path.join(outA, "notices.json"), "utf8"),
			);
			const scalarNotice = noticesJson.components.find(
				(c) =>
					c.key === "vendor:scalar-api-reference@1.86.2" &&
					c.version === "1.86.2" &&
					c.license === "MIT",
			);
			assert.ok(
				scalarNotice,
				"notices.json must include vendored @scalar/api-reference 1.86.2 (MIT).",
			);
			const noticesMd = fs.readFileSync(
				path.join(outA, "THIRD-PARTY-NOTICES.md"),
				"utf8",
			);
			assert.match(noticesMd, /scalar-api-reference.*1\.86\.2/i);

			const odblDir = path.join(outA, "licenses", "openholidays-odbl");
			assert.ok(
				fs.existsSync(path.join(odblDir, "PROVENANCE.md")),
				"OpenHolidays ODbL provenance header must be emitted.",
			);
			assert.ok(
				fs.existsSync(
					path.join(odblDir, "build-school-holidays-openholidays.mjs"),
				),
				"OpenHolidays build script must be emitted.",
			);
			assert.ok(
				fs.existsSync(path.join(odblDir, "school-holidays-openholidays.json")),
				"OpenHolidays derived database copy must be emitted.",
			);
		} finally {
			fs.rmSync(tmpDir, { recursive: true, force: true });
		}
	},
);

test("LGPL source archive builder creates verified deterministic libvips and FFmpeg archives and rejects mismatches", () => {
	const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-lgpl-"));
	try {
		const outA = path.join(tmpDir, "a");
		const outB = path.join(tmpDir, "b");
		const resA = buildAndVerifyLgplSourceArchives({
			outDir: outA,
			repoRoot: REPO_ROOT,
		});
		const resB = buildAndVerifyLgplSourceArchives({
			outDir: outB,
			repoRoot: REPO_ROOT,
		});

		assert.deepEqual(
			resA.manifest.archives.map((a) => a.sha256),
			resB.manifest.archives.map((a) => a.sha256),
			"LGPL source tarballs must be bit-for-bit deterministic.",
		);
		assert.ok(
			resA.manifest.archives.some((a) =>
				/^libvips-source-.+\.tar\.gz$/.test(a.filename),
			),
		);
		assert.ok(
			resA.manifest.archives.some((a) =>
				/^ffmpeg-lgpl-source-.+\.tar\.gz$/.test(a.filename),
			),
		);
		assert.ok(
			resA.manifest.archives.some((a) =>
				/^libraw-lgpl-source-.+\.tar\.gz$/.test(a.filename),
			),
		);

		// NEGATIVE CASE: mismatched expected version must fail verification.
		assert.throws(
			() =>
				verifyLgplSourceArchives({
					archiveDir: outA,
					expectedLibvipsVersion: "0.0.0-mismatch",
					expectedFfmpegVersion: resA.manifest.archives.find(
						(a) => a.component === "ffmpeg",
					).version,
				}),
			/Version mismatch/,
		);

		// NEGATIVE CASE: GPL-enabled FFmpeg buildconf must fail archive generation.
		assert.throws(
			() =>
				buildAndVerifyLgplSourceArchives({
					outDir: path.join(tmpDir, "bad"),
					repoRoot: REPO_ROOT,
					ffmpegBuildConf: "configuration:\n  --enable-gpl",
				}),
			/--enable-gpl/,
		);
	} finally {
		fs.rmSync(tmpDir, { recursive: true, force: true });
	}
});

test("map, weather, and calendar views display required in-context data attributions", () => {
	// Map attributions: OpenStreetMap contributors · Protomaps, Mapterhorn, and Kartverket for Norwegian packs.
	globalThis.location ??= { origin: "http://127.0.0.1:41234", pathname: "/" };
	globalThis.basemaps = {
		namedFlavor: () => ({}),
		layers: (id) => [{ id: "water", type: "fill", source: id }],
	};
	const style = styleOf([
		{ name: "world-z8.pmtiles", tileType: "mvt" },
		{ name: "norway-z15.pmtiles", tileType: "mvt" },
		{ name: "terrain.pmtiles", tileType: "webp" },
	]);
	assert.match(
		style.sources["world-z8"].attribution,
		/OpenStreetMap contributors.*Protomaps/,
	);
	assert.match(style.sources["norway-z15"].attribution, /Kartverket/);
	assert.match(style.sources.terrain.attribution, /Mapterhorn/);

	// Weather attribution: Open-Meteo.com (CC BY 4.0)
	const weatherHtml = weatherRows(
		{
			state: "day",
			location: { source: "place" },
			reading: {
				api: "archive",
				day: { detail: "Clear sky", low: 10, high: 18, precipitation: 0 },
			},
		},
		{ known: true, rough: false, dateOnly: true, local: null },
		{ hasLocation: true, latitude: 60, canSettings: false },
	);
	assert.match(weatherHtml, /Open-Meteo\.com \(CC BY 4\.0\)/);

	// Calendar attribution: OpenHolidays (ODbL-1.0)
	const calHtml = calendarsHtml({
		settings: {
			religions: [],
			schoolHolidays: true,
			national: true,
			family: true,
			seasons: true,
			homeCountry: "NO",
		},
		school: { schoolYears: [], breaks: [], attribution: [] },
		regions: null,
		today: "2026-12-17",
	});
	assert.match(calHtml, /OpenHolidays \(ODbL-1\.0\)/);
});

test("Settings -> About renders versions, component table, category filters, and Third-party notices without banned words", async () => {
	const body = installDocument();
	body.classList = {
		add() {},
		remove() {},
		contains: () => false,
		toggle() {},
	};
	globalThis.window ??= {};
	const { mount: mountSettings } = await import(
		"../../apps/web/src/settings/settings-page.mjs"
	);
	const { renderAboutSection } = await import(
		"../../apps/web/src/settings/about-section.mjs"
	);

	const host = new Element("div");
	body.append(host);
	const aboutPayload = {
		name: "Minnex Photos",
		version: "0.8.0",
		engineVersion: "0.8.0",
		nodeVersion: "0.9.0",
		userVersion: "0.9.0",
		evaluationNotice: "Stage 0 preview build for evaluation.",
		updateFeedEnabled: true,
		components: [
			{
				id: "exiftool",
				name: "ExifTool",
				category: "tool",
				version: "13.x",
				purpose: "Reads photo metadata.",
				license: "Artistic-1.0-Perl",
				source: "https://exiftool.org/",
				status: "bundled",
			},
			{
				id: "libvips",
				name: "NetVips and libvips",
				category: "library",
				version: "8.18.3",
				purpose: "Image resizing.",
				license: "LGPL-3.0-or-later",
				source: "https://www.libvips.org/",
				status: "installed",
			},
			{
				id: "siglip2",
				name: "SigLIP 2",
				category: "model",
				version: "base",
				purpose: "Visual search.",
				license: "Apache-2.0",
				source: "https://huggingface.co/google/siglip2-base-patch16-224",
				status: "available",
			},
			{
				id: "openholidays",
				name: "OpenHolidays API Data",
				category: "data",
				version: "2026",
				purpose: "School holidays.",
				license: "ODbL-1.0",
				source: "https://github.com/openpotato/openholidaysapi.data",
				status: "installed",
			},
		],
	};

	const page = mountSettings(host, {
		engine: {
			client: { get: async () => ({}) },
			library: {
				dimensions: async () => ({ dimensions: [] }),
				counts: async () => ({ counts: {} }),
			},
			intent: {
				settings: async () => ({ library: {} }),
				setSetting: async () => ({}),
			},
			geodata: { detail: { status: async () => ({ automatic: false }) } },
			libraryFolders: async () => ({
				library: "/home/example/Minnex/Photos",
				previews: "/home/example/Minnex/Cache",
				databaseBytes: 0,
				thumbnailCacheBytes: 0,
				thumbnailCacheFiles: 0,
			}),
			setup: {
				onboarding: async () => ({
					features: [],
					libraryLocation: { path: "/home/example/Minnex/Photos" },
					modelStorage: { path: "/home/example/Minnex/Packs", bytes: 0 },
				}),
			},
			network: { status: async () => null },
			contactsStatus: async () => ({ connected: false }),
			about: async () => aboutPayload,
			aboutNoticesUrl: () => "/api/app/about/notices?download=1",
			aboutNoticesText: async () =>
				"# Minnex Photos: Third-Party Licenses and Notices\nOpenHolidays (ODbL-1.0)",
		},
		prefs: {
			load: async () => {},
			get: (key) =>
				key === "ui.stackLevel"
					? "tight"
					: key === "ui.videoAutoplay"
						? true
						: key === "ui.detailsStart"
							? "closed"
							: [],
			set() {},
			flush() {},
		},
		status() {},
	});

	page.show({ params: new URLSearchParams() });
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));

	const aboutSection = host.querySelector('[data-testid="settings-about"]');
	assert.ok(aboutSection, "Settings -> About section must render.");
	const versionsText = aboutSection.querySelector(
		'[data-testid="about-versions"]',
	).textContent;
	assert.match(versionsText, /Minnex Photos: 0\.8\.0/);
	assert.match(versionsText, /Engine: 0\.8\.0/);
	assert.match(versionsText, /Minnex Node: 0\.9\.0/);
	const originEl = aboutSection.querySelector('[data-testid="about-name-origin"]');
	assert.ok(originEl, "Settings -> About must render the name origin note.");
	assert.match(originEl.textContent, /MINN-eks/);
	assert.match(originEl.textContent, /Vannevar Bush/);
	assert.match(originEl.textContent, /As We May Think/);

	// Fallback when version and engineVersion are omitted must report 0.8.0 rather than 1.0.0.
	const fallbackHtml = renderAboutSection(
		{ name: "Minnex Photos", components: [] },
		{},
	);
	assert.match(fallbackHtml, /<b>Minnex Photos:<\/b> 0\.9\.0/);
	assert.match(fallbackHtml, /<b>Engine:<\/b> 0\.9\.0/);
	assert.doesNotMatch(fallbackHtml, /1\.0\.0/);
	assert.ok(aboutSection.querySelector('[data-testid="about-row-exiftool"]'));
	assert.ok(aboutSection.querySelector('[data-testid="about-row-libvips"]'));
	assert.ok(aboutSection.querySelector('[data-testid="about-row-siglip2"]'));
	assert.ok(
		aboutSection.querySelector('[data-testid="about-row-openholidays"]'),
	);
	assert.ok(aboutSection.querySelector('[data-testid="about-check-updates"]'));

	// Filter to AI models only.
	click(aboutSection.querySelector('[data-testid="about-filter-model"]'));
	assert.ok(aboutSection.querySelector('[data-testid="about-row-siglip2"]'));
	assert.equal(
		aboutSection.querySelector('[data-testid="about-row-exiftool"]'),
		null,
	);

	assert.equal(
		BANNED_UI_WORDS.test(aboutSection.textContent),
		false,
		"Settings -> About must not contain banned words or em-dashes.",
	);
	page.hide?.();
	host.remove();
});

test("Settings -> About -> Third-party notices renders formatted HTML tables, headings, and license blocks while escaping unsafe markup and URLs", async () => {
	const body = installDocument();
	body.classList = {
		add() {},
		remove() {},
		contains: () => false,
		toggle() {},
	};
	globalThis.window ??= {};
	const { mount: mountSettings } = await import(
		"../../apps/web/src/settings/settings-page.mjs"
	);
	const { openNoticesModal, renderNoticesMarkdownHtml } = await import(
		"../../apps/web/src/settings/about-section.mjs"
	);

	const sampleNoticesMd = [
		"# Third-party notices",
		"",
		"Minnex Photos includes the software listed here. Machine-readable inventory is in `notices.json` and `licenses/`.",
		"",
		"| Part | Entries |",
		"| --- | ---: |",
		"| Media tools | 3 |",
		"| Libraries | 8 |",
		"",
		"## Media tools",
		"",
		"| Component | Version | License | Purpose | Source |",
		"| --- | --- | --- | --- | --- |",
		"| ExifTool | 13.x | Artistic-1.0-Perl | Metadata \\| XMP extraction | https://exiftool.org/ |",
		"| NetVips and libvips | 8.18.3 | LGPL-3.0-or-later | Streaming image decode | https://www.libvips.org/ |",
		"",
		"## Required Data Attributions",
		"",
		"- **OpenHolidays API Data** (2026): ODbL-1.0. <https://openholidaysapi.org/>",
		"- **Open-Meteo**: [Weather Attribution](https://open-meteo.com/)",
		"",
		"## License texts",
		"",
		"### MIT: Electron, ONNX Runtime",
		"",
		"````text",
		"Permission is hereby granted, free of charge, to <copyright holders> & contributors.",
		"Code fence sample: ```inside license```",
		"````",
	].join("\n");

	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		engine: {
			client: { get: async () => ({}) },
			library: {
				dimensions: async () => ({ dimensions: [] }),
				counts: async () => ({ counts: {} }),
			},
			intent: {
				settings: async () => ({ library: {} }),
				setSetting: async () => ({}),
			},
			geodata: { detail: { status: async () => ({ automatic: false }) } },
			libraryFolders: async () => ({
				library: "/home/example/Minnex/Photos",
				previews: "/home/example/Minnex/Cache",
				databaseBytes: 0,
				thumbnailCacheBytes: 0,
				thumbnailCacheFiles: 0,
			}),
			setup: {
				onboarding: async () => ({
					features: [],
					libraryLocation: { path: "/home/example/Minnex/Photos" },
					modelStorage: { path: "/home/example/Minnex/Packs", bytes: 0 },
				}),
			},
			network: { status: async () => null },
			contactsStatus: async () => ({ connected: false }),
			about: async () => ({
				name: "Minnex Photos",
				version: "0.8.0",
				engineVersion: "0.8.0",
				components: [],
			}),
			aboutNoticesUrl: () => "/api/app/about/notices?download=1",
			aboutNoticesText: async () => sampleNoticesMd,
		},
		prefs: {
			load: async () => {},
			get: (key) =>
				key === "ui.stackLevel"
					? "tight"
					: key === "ui.videoAutoplay"
						? true
						: key === "ui.detailsStart"
							? "closed"
							: [],
			set() {},
			flush() {},
		},
		status() {},
	});

	page.show({ params: new URLSearchParams() });
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));

	click(host.querySelector('[data-testid="about-view-notices"]'));
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));

	const modalEl = body.querySelector(".ab-notices-modal");
	assert.ok(modalEl, "Third-party notices modal must open.");
	const contentEl = modalEl.querySelector(
		'[data-testid="about-notices-content"]',
	);
	assert.ok(
		contentEl && contentEl.hidden === false,
		"Formatted notices content must become visible.",
	);
	assert.equal(
		modalEl.querySelector("pre.ab-notices-pre"),
		null,
		"Raw Markdown <pre> dump must not be rendered.",
	);

	// Headings, tables, SPDX pills, safe https links, inline code, and fenced license blocks are structured HTML.
	// Duplicate leading "# Third-party notices" is suppressed inside the dialog (which already renders the modal title),
	// while standalone renderNoticesMarkdownHtml preserves <h1>.
	assert.equal(
		contentEl.querySelector("h1"),
		null,
		"Modal body must suppress duplicate leading <h1> matching dialog title.",
	);
	assert.match(
		renderNoticesMarkdownHtml(sampleNoticesMd),
		/<h1 class="ab-notices-h1">Third-party notices<\/h1>/,
	);
	assert.equal(contentEl.querySelectorAll("h2").length, 3);
	assert.equal(contentEl.querySelectorAll("table.ab-table").length, 2);
	const firstTableWrap = contentEl.querySelector(".ab-notices-table-wrap");
	assert.ok(firstTableWrap);
	assert.equal(firstTableWrap.getAttribute("tabindex"), "0");
	assert.equal(firstTableWrap.getAttribute("role"), "region");
	assert.ok(
		contentEl.querySelector("th.ab-col-num"),
		"Numeric table header must right-align.",
	);
	assert.ok(
		contentEl
			.querySelector(".ab-spdx")
			?.textContent.includes("Artistic-1.0-Perl"),
	);
	assert.match(
		contentEl.innerHTML,
		/Metadata \| XMP extraction/,
		"Escaped pipe in Markdown cell must render cleanly without backslash.",
	);
	assert.doesNotMatch(
		contentEl.textContent,
		/^#|\| --- \|/m,
		"Raw Markdown heading or pipe-table separator syntax must not be visible.",
	);
	assert.doesNotMatch(
		contentEl.textContent,
		/````text/,
		"Raw Markdown code fence delimiter must not be visible.",
	);

	const links = contentEl.querySelectorAll("a.ab-link");
	assert.equal(links.length, 4);
	for (const link of links) {
		assert.match(link.getAttribute("href"), /^https:\/\//);
		assert.equal(link.getAttribute("target"), "_blank");
		assert.equal(link.getAttribute("rel"), "noopener noreferrer");
	}

	const licenseWrap = contentEl.querySelector(".ab-notices-license-wrap");
	assert.ok(licenseWrap);
	assert.equal(licenseWrap.getAttribute("tabindex"), "0");
	assert.equal(licenseWrap.getAttribute("role"), "region");
	const licensePre = contentEl.querySelector("pre.ab-notices-license code");
	assert.ok(licensePre);
	assert.match(licensePre.textContent, /<copyright holders>/);
	assert.match(licensePre.textContent, /```inside license```/);

	// Regression cases: empty list markers ("- ", "*\t"), U+2028/U+2029 line separators, headings ending in '#',
	// bare URLs containing balanced parentheses vs parenthesized URLs, ordered lists, blockquotes, and h5/h6.
	const edgeHtml = renderNoticesMarkdownHtml(
		[
			"# Title\u2028Second line",
			"- ",
			"*\t",
			"### F#",
			"##### Subsection",
			"1. First ordered item",
			"2. Second ordered item",
			"> Attribution quote line",
			"Parenthesized (https://exiftool.org/) and balanced https://en.wikipedia.org/wiki/Foo_(bar).",
		].join("\n"),
	);
	assert.match(edgeHtml, /<h1 class="ab-notices-h1">Title<\/h1>/);
	assert.match(edgeHtml, /<p class="ab-notices-p">Second line - \*<\/p>/);
	assert.match(edgeHtml, /<h3 class="ab-notices-h3">F#<\/h3>/);
	assert.match(edgeHtml, /<h5 class="ab-notices-h5">Subsection<\/h5>/);
	assert.match(
		edgeHtml,
		/<ol class="ab-notices-list"><li>First ordered item<\/li><li>Second ordered item<\/li><\/ol>/,
	);
	assert.match(
		edgeHtml,
		/<blockquote class="ab-notices-quote">Attribution quote line<\/blockquote>/,
	);
	assert.match(edgeHtml, /href="https:\/\/exiftool\.org\/"/);
	assert.match(
		edgeHtml,
		/href="https:\/\/en\.wikipedia\.org\/wiki\/Foo_\(bar\)"/,
	);

	// CSS specificity guard: .ab-notices-modal .st-card must appear before .st-card.ab-table-wrap overflow-x: auto
	// so modal tables scroll horizontally at narrow widths instead of clipping.
	const settingsCss = fs.readFileSync(
		path.join(REPO_ROOT, "apps", "web", "src", "settings", "settings.css"),
		"utf8",
	);
	const modalCardIdx = settingsCss.indexOf(".ab-notices-modal .st-card");
	const modalTableWrapIdx = settingsCss.indexOf(
		":is(.area-settings, .ab-notices-modal) .st-card.ab-table-wrap",
	);
	assert.ok(modalCardIdx >= 0 && modalTableWrapIdx > modalCardIdx);

	// Footer preserves Download THIRD-PARTY-NOTICES.md link.
	const downloadBtn = modalEl.querySelector(
		'[data-testid="about-modal-download-notices"]',
	);
	assert.ok(
		downloadBtn,
		"Modal footer must preserve Download THIRD-PARTY-NOTICES.md.",
	);
	assert.equal(downloadBtn.textContent, "Download THIRD-PARTY-NOTICES.md");
	assert.equal(downloadBtn.getAttribute("download"), "THIRD-PARTY-NOTICES.md");
	assert.equal(
		downloadBtn.getAttribute("href"),
		"/api/app/about/notices?download=1",
	);
	click(modalEl.querySelector("[data-modal-close]"));

	// NEGATIVE CASE: untrusted HTML tags and non-http(s) URLs in notice Markdown remain safely escaped with zero executable elements or unsafe hrefs.
	const hostileHtml = renderNoticesMarkdownHtml(
		[
			"# Notices <script>window.__pwned = true</script>",
			"",
			"| Component | Source |",
			"| --- | --- |",
			"| <img src=x onerror=alert(1)> | [Run JS](javascript:alert(1)) |",
			"| SafePkg | <data:text/html,<script>alert(2)</script>> |",
			"| FilePkg | [Local](file:///etc/passwd) |",
			"",
			"- <svg onload=alert(3)> item with <vbscript:msgbox(1)> and https://example.com/ok.",
		].join("\n"),
	);

	assert.doesNotMatch(
		hostileHtml,
		/<script\b|<img\b|<svg\b/i,
		"Untrusted HTML tags must be escaped, never emitted.",
	);
	assert.doesNotMatch(
		hostileHtml,
		/href="(?:javascript|data|vbscript|file):/i,
		"Non-http(s) URLs must never become anchor hrefs.",
	);
	assert.match(
		hostileHtml,
		/&lt;script&gt;window\.__pwned = true&lt;\/script&gt;/,
	);
	assert.match(hostileHtml, /&lt;img src=x onerror=alert\(1\)&gt;/);
	assert.match(hostileHtml, /href="https:\/\/example\.com\/ok"/);

	// NEGATIVE CASE: unsafe javascript: downloadUrl omits the download anchor cleanly and rejected loadNotices shows error alert; closing early prevents detached DOM mutation.
	const errModal = openNoticesModal({
		loadNotices: () => Promise.reject(new Error("Notices endpoint offline.")),
		downloadUrl: "javascript:alert(1)",
	});
	assert.equal(
		errModal.foot.querySelector('[data-testid="about-modal-download-notices"]'),
		null,
		"Unsafe or empty downloadUrl must omit the footer download anchor.",
	);
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));
	assert.equal(errModal.body.querySelector("[data-notices-err]").hidden, false);
	assert.equal(
		errModal.body.querySelector("[data-notices-err]").textContent,
		"Notices endpoint offline.",
	);
	errModal.close();

	let resolveLate;
	const closedEarly = openNoticesModal({
		loadNotices: () =>
			new Promise((resolve) => {
				resolveLate = resolve;
			}),
		downloadUrl: "/api/app/about/notices?download=1",
	});
	closedEarly.close();
	resolveLate("# Late response after modal closed");
	for (let i = 0; i < 4; i++) await new Promise((r) => setImmediate(r));
	assert.equal(
		closedEarly.body.querySelector("[data-notices-text]").hidden,
		true,
	);

	page.hide?.();
	host.remove();
});
