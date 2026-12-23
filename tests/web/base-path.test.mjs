import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { afterEach, test } from "node:test";

import { appBasePath, appUrl, stripBasePath, withBasePath } from "../../apps/web/src/engine/base-path.mjs";
import { createClient } from "../../apps/web/src/engine/client.mjs";
import { createItems } from "../../apps/web/src/engine/items.mjs";
import { createPeople } from "../../apps/web/src/engine/people.mjs";
import { faceCropUrl } from "../../apps/web/src/engine/places.mjs";
import { clipUrl } from "../../apps/web/src/grid/live-hover.mjs";
import { personCard } from "../../apps/web/src/people/everyone.mjs";

const WEB_SRC = path.resolve(import.meta.dirname, "../../apps/web/src");

function setEnv({ baseHref = null, pathname = "/" } = {}) {
	globalThis.location = { pathname, search: "", origin: "http://127.0.0.1:8080" };
	globalThis.document = baseHref === null
		? { querySelector: () => null }
		: { querySelector: (sel) => (sel === "base" ? { getAttribute: (name) => (name === "href" ? baseHref : null) } : null) };
}

afterEach(() => {
	delete globalThis.document;
	delete globalThis.location;
});

test("base-path resolves cleanly at root and under /photos/", () => {
	setEnv({ baseHref: "/", pathname: "/people/p1" });
	assert.equal(appBasePath(), "");
	assert.equal(appUrl("/api/app/health"), "/api/app/health");
	assert.equal(stripBasePath("/people/p1?tab=faces"), "/people/p1?tab=faces");
	assert.equal(withBasePath("/"), "/");
	assert.equal(withBasePath("/people/p1"), "/people/p1");

	setEnv({ baseHref: "/photos/", pathname: "/photos/people/p1" });
	assert.equal(appBasePath(), "/photos");
	assert.equal(appUrl("/api/app/health"), "/photos/api/app/health");
	assert.equal(appUrl("/photos/api/app/health"), "/photos/api/app/health");
	assert.equal(appUrl("https://example.com/x"), "https://example.com/x");
	assert.equal(stripBasePath("/photos"), "/");
	assert.equal(stripBasePath("/photos/"), "/");
	assert.equal(stripBasePath("/photos/people/p1?tab=faces"), "/people/p1?tab=faces");
	assert.equal(withBasePath("/"), "/photos/");
	assert.equal(withBasePath("/?q=sun"), "/photos/?q=sun");
	assert.equal(withBasePath("/people/p1?tab=faces"), "/photos/people/p1?tab=faces");
	assert.equal(withBasePath("/photos/people/p1"), "/photos/people/p1");
});

test("base-path falls back to location.pathname when no <base> tag exists", () => {
	setEnv({ baseHref: null, pathname: "/photos/tidy/clutter" });
	assert.equal(appBasePath(), "/photos");
	assert.equal(appUrl("/api/app/ready"), "/photos/api/app/ready");
});

test("engine client and media URL helpers honor /photos/ mount prefix", async () => {
	setEnv({ baseHref: "/photos/", pathname: "/photos/" });
	const seen = [];
	const client = createClient({
		fetchImpl: async (url) => {
			seen.push(url);
			return new Response(JSON.stringify({ ok: true }), { status: 200, headers: { "content-type": "application/json" } });
		},
	});
	await client.get("/ready");
	assert.deepEqual(seen, ["/photos/api/app/ready"]);

	const items = createItems(client);
	const people = createPeople(client);
	assert.equal(items.thumbnailUrl("m1", "small"), "/photos/api/app/minnex-items/m1/thumbnail?size=small");
	assert.equal(items.displayUrl("m1"), "/photos/api/app/minnex-items/m1/display");
	assert.equal(items.contentUrl("m1"), "/photos/api/app/minnex-items/m1/content");
	assert.equal(people.cropUrl("f1", 160), "/photos/api/app/faces/f1/crop?size=160");
	assert.equal(faceCropUrl("f1", 96), "/photos/api/app/faces/f1/crop?size=96");
	assert.equal(clipUrl("m1"), "/photos/api/app/minnex-items/m1/motion");
});

test("manifest.webmanifest and index.html use subpath-safe relative references", () => {
	const manifest = JSON.parse(fs.readFileSync(path.join(WEB_SRC, "manifest.webmanifest"), "utf8"));
	assert.equal(manifest.start_url, "./");
	assert.equal(manifest.scope, "./");
	assert.equal(manifest.display, "standalone");
	assert.ok(Array.isArray(manifest.icons) && manifest.icons.length > 0);
	for (const icon of manifest.icons) {
		assert.ok(icon.src.startsWith("./"), `Icon src should be relative: ${icon.src}`);
		assert.ok(fs.existsSync(path.join(WEB_SRC, icon.src.slice(2))), `Icon file should exist: ${icon.src}`);
	}

	const html = fs.readFileSync(path.join(WEB_SRC, "index.html"), "utf8");
	assert.match(html, /<link\s+rel="manifest"\s+href="\.\/manifest\.webmanifest"/);
	assert.doesNotMatch(html, /(?:href|src)="\//, "index.html must not hardcode root-absolute asset URLs");
});

const PNG_SIGNATURE = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

function readPngDimensions(filePath) {
	const buf = fs.readFileSync(filePath);
	assert.ok(buf.length >= 24, `PNG file too small: ${filePath}`);
	assert.ok(buf.subarray(0, 8).equals(PNG_SIGNATURE), `Invalid PNG signature: ${filePath}`);
	assert.equal(buf.subarray(12, 16).toString("ascii"), "IHDR", `Missing PNG IHDR chunk: ${filePath}`);
	return { width: buf.readUInt32BE(16), height: buf.readUInt32BE(20) };
}

test("PWA Home Screen icons, manifest, and theme colors are valid and consistent", () => {
	const manifest = JSON.parse(fs.readFileSync(path.join(WEB_SRC, "manifest.webmanifest"), "utf8"));
	assert.equal(manifest.background_color, "#faf8f3");
	assert.equal(manifest.theme_color, "#faf8f3");

	const bySrc = new Map(manifest.icons.map((icon) => [icon.src, icon]));
	assert.equal(bySrc.get("./icon.svg")?.type, "image/svg+xml");
	assert.deepEqual(
		{ sizes: bySrc.get("./icon-192.png")?.sizes, type: bySrc.get("./icon-192.png")?.type },
		{ sizes: "192x192", type: "image/png" },
	);
	assert.deepEqual(
		{ sizes: bySrc.get("./icon-512.png")?.sizes, type: bySrc.get("./icon-512.png")?.type },
		{ sizes: "512x512", type: "image/png" },
	);

	assert.deepEqual(readPngDimensions(path.join(WEB_SRC, "apple-touch-icon.png")), { width: 180, height: 180 });
	assert.deepEqual(readPngDimensions(path.join(WEB_SRC, "icon-192.png")), { width: 192, height: 192 });
	assert.deepEqual(readPngDimensions(path.join(WEB_SRC, "icon-512.png")), { width: 512, height: 512 });

	const html = fs.readFileSync(path.join(WEB_SRC, "index.html"), "utf8");
	assert.match(html, /<meta\s+name="theme-color"\s+content="#faf8f3">/);
	assert.match(html, /<meta\s+name="apple-mobile-web-app-status-bar-style"\s+content="default">/);
	assert.match(html, /<link\s+rel="apple-touch-icon"\s+sizes="180x180"\s+href="\.\/apple-touch-icon\.png">/);
});

test("no web module hardcodes unprefixed root-absolute /api/app/ URLs", () => {
	const offenders = [];
	function walk(dir) {
		for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
			if (entry.name === "vendor") continue;
			const full = path.join(dir, entry.name);
			if (entry.isDirectory()) {
				walk(full);
				continue;
			}
			if (!entry.name.endsWith(".mjs")) continue;
			const rel = path.relative(WEB_SRC, full).replace(/\\/g, "/");
			if (rel === "engine/client.mjs") continue;
			const lines = fs.readFileSync(full, "utf8").split(/\r?\n/);
			lines.forEach((line, index) => {
				const trimmed = line.trim();
				if (trimmed.startsWith("//") || trimmed.startsWith("*")) return;
				if (!line.includes("/api/app/")) return;
				// Allow appUrl("/api/app/...") and CSS attribute selectors like img[src*="/api/app/..."]
				if (line.includes('appUrl("/api/app/') || line.includes("appUrl(`/api/app/") || line.includes('src*="/api/app/')) return;
				offenders.push(`${rel}:${index + 1}: ${trimmed}`);
			});
		}
	}
	walk(WEB_SRC);
	assert.deepEqual(offenders, [], `Found unprefixed /api/app/ URLs:\n${offenders.join("\n")}`);
	const baseMap = fs.readFileSync(path.join(WEB_SRC, "map/base-map.mjs"), "utf8");
	assert.match(baseMap, /appUrl\(`\$\{VENDOR\.maplibre\}\/maplibre-gl\.css`\)/);
	assert.match(baseMap, /appUrl\(VENDOR\.pmtiles\)/);
	assert.match(baseMap, /appUrl\(VENDOR\.basemaps\)/);
});

test("internal SPA anchors and arrival thumbnails honor /photos/ mount prefix", () => {
	setEnv({ baseHref: "/photos/", pathname: "/photos/people" });
	const env = { pictures: { avatar: () => "<span class=\"av\"></span>" } };
	const html = personCard(env, { id: "p1", name: "Ada", kind: "person", photoCount: 4 });
	assert.match(html, /href="\/photos\/people\/p1" data-go="\/people\/p1"/);
	assert.match(html, /href="\/photos\/people\/p1\?tab=about" data-go="\/people\/p1\?tab=about"/);

	setEnv({ baseHref: "/", pathname: "/people" });
	const rootHtml = personCard(env, { id: "p1", name: "Ada", kind: "person", photoCount: 4 });
	assert.match(rootHtml, /href="\/people\/p1" data-go="\/people\/p1"/);

	// Guard against unprefixed internal <a href="/..."> links in non-vendor web modules.
	const unprefixedAnchors = [];
	function walkAnchors(dir) {
		for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
			if (entry.name === "vendor") continue;
			const full = path.join(dir, entry.name);
			if (entry.isDirectory()) {
				walkAnchors(full);
				continue;
			}
			if (!entry.name.endsWith(".mjs")) continue;
			const rel = path.relative(WEB_SRC, full).replace(/\\/g, "/");
			const lines = fs.readFileSync(full, "utf8").split(/\r?\n/);
			lines.forEach((line, index) => {
				const trimmed = line.trim();
				if (trimmed.startsWith("//") || trimmed.startsWith("*")) return;
				if (/<a\b[^>]*\bhref=["']\/[^/]/.test(line)) {
					unprefixedAnchors.push(`${rel}:${index + 1}: ${trimmed}`);
				}
			});
		}
	}
	walkAnchors(WEB_SRC);
	assert.deepEqual(unprefixedAnchors, [], `Found unprefixed internal <a href="/..."> links:\n${unprefixedAnchors.join("\n")}`);

	// Arrival/import thumbnail consumers must wrap root-relative photo.thumbnailUrl with appUrl(...).
	for (const rel of [
		"incoming/incoming-page.mjs",
		"activity/activity-page.mjs",
		"activity/import-details.mjs",
	]) {
		const src = fs.readFileSync(path.join(WEB_SRC, rel), "utf8");
		assert.match(src, /appUrl\(photo\.thumbnailUrl\)/, `${rel} must wrap photo.thumbnailUrl with appUrl(...)`);
		assert.doesNotMatch(src, /=\s*photo\.thumbnailUrl\b/, `${rel} must not assign raw photo.thumbnailUrl directly`);
	}
});
