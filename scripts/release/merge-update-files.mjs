#!/usr/bin/env node
/**
 * Deterministically stages release artifacts and merges multi-architecture electron-updater
 * YAML manifests (`latest.yml`, `beta.yml`, `rc.yml`, `latest-mac.yml`, `beta-mac.yml`, `rc-mac.yml`)
 * across x64 and arm64 desktop builds while failing closed on non-manifest filename collisions,
 * version mismatches, path traversal filenames, conflicting digests, or missing/mismatched
 * target files in the staged release bundle.
 *
 * Kept as a zero-dependency Node.js stdlib script (aligned with `mergeUpdateFiles` in
 * `ZarK/minnex.core` `packages/desktop/src/release.ts`) because the `finalize-release` job in
 * `.github/workflows/release.yml` runs on a clean runner without `pnpm install` or `.minnex-core`.
 */
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

export const UPDATER_YAML_PATTERN = /^(latest|beta|rc)(-mac)?\.yml$/;
const SKIPPED_PER_TARGET_FILES = /^(SHA256SUMS|UPDATE-FILES)-.+\.txt$/;

export function isUpdaterYamlFilename(name) {
	return typeof name === "string" && UPDATER_YAML_PATTERN.test(name);
}

/** Parses `version`, `path`, `sha512`, `files` (`url`, `sha512`, `size`, `blockMapSize`), and `releaseDate` from an updater YAML file. */
export function parseUpdateFileDetailed(text) {
	if (typeof text !== "string") {
		throw new Error("Update file content must be a string.");
	}
	const unquote = (value) => value.trim().replace(/^(['"])(.*)\1$/, "$2");
	let version;
	let topPath;
	let topSha512;
	let releaseDate;
	const files = [];
	let current;
	let inFiles = false;
	const flush = () => {
		if (current !== undefined) {
			if (!current.url || current.sha512 === undefined || current.sha512.length === 0) {
				throw new Error(`Update file entry '${current.url ?? "<empty>"}' is missing sha512.`);
			}
			files.push({
				url: current.url,
				sha512: current.sha512,
				...(current.size !== undefined ? { size: current.size } : {}),
				...(current.blockMapSize !== undefined ? { blockMapSize: current.blockMapSize } : {}),
			});
		}
		current = undefined;
	};

	for (const line of text.split(/\r?\n/)) {
		if (/^\S/.test(line)) {
			flush();
			inFiles = line.startsWith("files:");
			const top = /^version:\s*(.+)$/.exec(line);
			if (top) version = unquote(top[1]);
			const pathMatch = /^path:\s*(.+)$/.exec(line);
			if (pathMatch) topPath = unquote(pathMatch[1]);
			const shaMatch = /^sha512:\s*(.+)$/.exec(line);
			if (shaMatch) topSha512 = unquote(shaMatch[1]);
			const dateMatch = /^releaseDate:\s*(.+)$/.exec(line);
			if (dateMatch) releaseDate = unquote(dateMatch[1]);
			continue;
		}
		if (!inFiles) continue;
		const entry = /^\s*-\s+url:\s*(.+)$/.exec(line);
		if (entry) {
			flush();
			current = { url: unquote(entry[1]) };
			continue;
		}
		const digest = /^\s+sha512:\s*(.+)$/.exec(line);
		if (digest && current !== undefined) {
			current.sha512 = unquote(digest[1]);
			continue;
		}
		const sizeMatch = /^\s+size:\s*(\d+)\s*$/.exec(line);
		if (sizeMatch && current !== undefined) {
			current.size = Number(sizeMatch[1]);
			continue;
		}
		const blockMapSizeMatch = /^\s+blockMapSize:\s*(\d+)\s*$/.exec(line);
		if (blockMapSizeMatch && current !== undefined) {
			current.blockMapSize = Number(blockMapSizeMatch[1]);
		}
	}
	flush();

	if (!version) {
		throw new Error("The update file has no version.");
	}
	if (files.length === 0) {
		throw new Error("The update file lists no files.");
	}
	return { version, files, path: topPath, sha512: topSha512, releaseDate };
}

function assertSafeReleaseFilename(filename) {
	if (
		typeof filename !== "string" ||
		filename.length === 0 ||
		filename !== path.posix.basename(filename) ||
		filename !== path.win32.basename(filename) ||
		filename.includes("/") ||
		filename.includes("\\") ||
		filename.includes("..")
	) {
		throw new Error(`Update file names a path outside the release: ${String(filename)}`);
	}
}

/**
 * Merges one or more per-architecture updater YAML files into one deterministic combined YAML.
 * - Validates every input agrees on `version` (and matches `expectedVersion` if provided).
 * - Rejects unsafe relative/traversal URLs and conflicting `sha512` (or `size` / `blockMapSize`) for the same filename.
 * - Sorts `files:` deterministically and selects `.zip` over `.dmg` when `.zip` entries exist for top-level `path:`.
 */
export function mergeUpdateFiles(texts, expectedVersion) {
	if (!Array.isArray(texts) || texts.length === 0) {
		throw new Error("At least one update file is required to merge.");
	}
	const merged = new Map();
	let version = expectedVersion;
	let releaseDate;

	for (const text of texts) {
		const parsed = parseUpdateFileDetailed(text);
		if (version !== undefined && parsed.version !== version) {
			throw new Error(`Update files disagree on version: ${version} and ${parsed.version}.`);
		}
		version = parsed.version;
		if (parsed.releaseDate && (!releaseDate || parsed.releaseDate > releaseDate)) {
			releaseDate = parsed.releaseDate;
		}
		for (const file of parsed.files) {
			assertSafeReleaseFilename(file.url);
			const existing = merged.get(file.url);
			if (existing) {
				if (existing.sha512 !== file.sha512) {
					throw new Error(`Conflicting sha512 digests for ${file.url} in update files.`);
				}
				if (existing.size !== undefined && file.size !== undefined && existing.size !== file.size) {
					throw new Error(`Conflicting file size for ${file.url} in update files.`);
				}
				if (
					existing.blockMapSize !== undefined &&
					file.blockMapSize !== undefined &&
					existing.blockMapSize !== file.blockMapSize
				) {
					throw new Error(`Conflicting blockMapSize for ${file.url} in update files.`);
				}
				merged.set(file.url, {
					...existing,
					...(file.size !== undefined ? { size: file.size } : {}),
					...(file.blockMapSize !== undefined ? { blockMapSize: file.blockMapSize } : {}),
				});
			} else {
				merged.set(file.url, file);
			}
		}
	}

	const ordered = [...merged.values()].sort((a, b) => (a.url < b.url ? -1 : a.url > b.url ? 1 : 0));
	const candidates = ordered.some((f) => f.url.toLowerCase().endsWith(".zip"))
		? ordered.filter((f) => f.url.toLowerCase().endsWith(".zip"))
		: ordered;
	const primary = candidates.find((f) => f.url.includes("-x64.")) ?? candidates[0];

	const lines = [`version: ${version}`, "files:"];
	for (const entry of ordered) {
		lines.push(`  - url: ${entry.url}`);
		lines.push(`    sha512: ${entry.sha512}`);
		if (entry.size !== undefined) lines.push(`    size: ${entry.size}`);
		if (entry.blockMapSize !== undefined) lines.push(`    blockMapSize: ${entry.blockMapSize}`);
	}
	lines.push(`path: ${primary.url}`);
	lines.push(`sha512: ${primary.sha512}`);
	if (releaseDate) lines.push(`releaseDate: '${releaseDate}'`);
	return `${lines.join("\n")}\n`;
}

/** Atomically writes merged updater YAML to `targetOut` via a temporary sibling file. */
export function writeMergedUpdateFile(targetOut, texts, expectedVersion) {
	const merged = mergeUpdateFiles(texts, expectedVersion);
	const resolvedOut = path.resolve(targetOut);
	fs.mkdirSync(path.dirname(resolvedOut), { recursive: true });
	const tempOut = `${resolvedOut}.${process.pid}-${crypto.randomBytes(4).toString("hex")}.tmp`;
	try {
		fs.writeFileSync(tempOut, merged, "utf8");
		fs.renameSync(tempOut, resolvedOut);
	} catch (err) {
		fs.rmSync(tempOut, { force: true });
		throw err;
	}
	return merged;
}

function collectRegularFilesSorted(rootDir) {
	const results = [];
	const walk = (dir) => {
		const entries = fs
			.readdirSync(dir, { withFileTypes: true })
			.sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
		for (const entry of entries) {
			const fullPath = path.join(dir, entry.name);
			if (entry.isDirectory()) {
				walk(fullPath);
			} else if (entry.isFile()) {
				results.push(fullPath);
			}
		}
	};
	walk(rootDir);
	return results;
}

/**
 * Verifies every updater YAML manifest in `releaseDir` against the staged release files on disk:
 * every `files[].url` and top-level `path` must exist in `releaseDir`, match `expectedVersion` (if set),
 * and match its base64 SHA-512 digest (and byte `size` when present).
 */
export function verifyStagedUpdaterManifests(releaseDir, expectedVersion) {
	const resolvedDir = path.resolve(releaseDir);
	if (!fs.existsSync(resolvedDir)) {
		throw new Error(`Release bundle directory '${releaseDir}' does not exist.`);
	}
	const names = fs
		.readdirSync(resolvedDir, { withFileTypes: true })
		.filter((e) => e.isFile() && (isUpdaterYamlFilename(e.name) || /^(latest|beta|rc)-linux(-arm64)?\.yml$/.test(e.name)))
		.map((e) => e.name)
		.sort();

	const digestCache = new Map();
	const inspectTarget = (filename) => {
		assertSafeReleaseFilename(filename);
		let cached = digestCache.get(filename);
		if (!cached) {
			const targetPath = path.join(resolvedDir, filename);
			if (!fs.existsSync(targetPath) || !fs.statSync(targetPath).isFile()) {
				throw new Error(`Updater manifest references missing release artifact '${filename}' in '${releaseDir}'.`);
			}
			const bytes = fs.readFileSync(targetPath);
			cached = {
				sha512: crypto.createHash("sha512").update(bytes).digest("base64"),
				size: bytes.length,
			};
			digestCache.set(filename, cached);
		}
		return cached;
	};

	for (const yamlName of names) {
		const parsed = parseUpdateFileDetailed(fs.readFileSync(path.join(resolvedDir, yamlName), "utf8"));
		if (expectedVersion !== undefined && parsed.version !== expectedVersion) {
			throw new Error(`${yamlName} declares version ${parsed.version}, expected ${expectedVersion}.`);
		}
		for (const entry of parsed.files) {
			const actual = inspectTarget(entry.url);
			if (actual.sha512 !== entry.sha512) {
				throw new Error(`${yamlName} sha512 mismatch for '${entry.url}': expected ${entry.sha512}, actual ${actual.sha512}.`);
			}
			if (entry.size !== undefined && actual.size !== entry.size) {
				throw new Error(`${yamlName} size mismatch for '${entry.url}': expected ${entry.size}, actual ${actual.size}.`);
			}
		}
		if (parsed.path !== undefined) {
			const actualPrimary = inspectTarget(parsed.path);
			if (parsed.sha512 !== undefined && actualPrimary.sha512 !== parsed.sha512) {
				throw new Error(`${yamlName} top-level sha512 mismatch for '${parsed.path}': expected ${parsed.sha512}, actual ${actualPrimary.sha512}.`);
			}
		}
	}
	return names;
}

/**
 * Deterministically stages files from `collectedDir` into `releaseDir`:
 * - Ignores per-target `SHA256SUMS-*.txt` and `UPDATE-FILES-*.txt` scratch lists.
 * - Fails closed on any non-updater-YAML filename collision (`Artifact filename collision while staging release bundle`).
 * - Merges colliding `^(latest|beta|rc)(-mac)?\.yml$` manifests via `writeMergedUpdateFile`.
 * - Verifies every staged updater YAML's referenced artifact files and SHA-512 digests in `releaseDir`.
 */
export function stageReleaseBundle(collectedDir, releaseDir, { expectedVersion } = {}) {
	const resolvedCollected = path.resolve(collectedDir);
	const resolvedRelease = path.resolve(releaseDir);
	if (!fs.existsSync(resolvedCollected)) {
		throw new Error(`Collected artifacts directory '${collectedDir}' does not exist.`);
	}
	fs.mkdirSync(resolvedRelease, { recursive: true });

	const sources = collectRegularFilesSorted(resolvedCollected);
	let stagedCount = 0;
	for (const src of sources) {
		const base = path.basename(src);
		if (SKIPPED_PER_TARGET_FILES.test(base)) {
			continue;
		}
		const dest = path.join(resolvedRelease, base);
		if (isUpdaterYamlFilename(base)) {
			const texts = fs.existsSync(dest)
				? [fs.readFileSync(dest, "utf8"), fs.readFileSync(src, "utf8")]
				: [fs.readFileSync(src, "utf8")];
			writeMergedUpdateFile(dest, texts, expectedVersion);
			stagedCount++;
			continue;
		}
		if (fs.existsSync(dest)) {
			throw new Error(`Artifact filename collision while staging release bundle: ${base} (${src})`);
		}
		fs.copyFileSync(src, dest);
		stagedCount++;
	}

	const verifiedManifests = verifyStagedUpdaterManifests(resolvedRelease, expectedVersion);
	return { stagedCount, verifiedManifests };
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
	const args = process.argv.slice(2);
	if (args[0] === "stage") {
		const collectedDir = args[1];
		const releaseDir = args[2];
		let expectedVersion;
		for (let i = 3; i < args.length; i++) {
			if (args[i] === "--version" && i + 1 < args.length) {
				expectedVersion = args[++i];
			} else {
				console.error(`Unknown option '${args[i]}'. Usage: node scripts/release/merge-update-files.mjs stage <collectedDir> <releaseDir> [--version <ver>]`);
				process.exit(2);
			}
		}
		if (!collectedDir || !releaseDir) {
			console.error("Usage: node scripts/release/merge-update-files.mjs stage <collectedDir> <releaseDir> [--version <ver>]");
			process.exit(2);
		}
		try {
			const res = stageReleaseBundle(collectedDir, releaseDir, { expectedVersion });
			console.log(`Staged ${res.stagedCount} artifact source(s) into ${releaseDir} (verified ${res.verifiedManifests.length} updater manifest(s)).`);
			process.exit(0);
		} catch (err) {
			const msg = err instanceof Error ? err.message : String(err);
			console.error(`::error::${msg}`);
			process.exit(1);
		}
	}

	let targetOut;
	let expectedVersion;
	const inputs = [];
	for (let i = 0; i < args.length; i++) {
		if (args[i] === "--out" && i + 1 < args.length) {
			targetOut = args[++i];
		} else if (args[i] === "--version" && i + 1 < args.length) {
			expectedVersion = args[++i];
		} else if (args[i].startsWith("-")) {
			console.error(`Unknown option '${args[i]}'. Expected --out <file> [--version <ver>] <file1.yml> [file2.yml ...].`);
			process.exit(2);
		} else {
			inputs.push(args[i]);
		}
	}
	if (!targetOut || inputs.length === 0) {
		console.error("Usage: node scripts/release/merge-update-files.mjs --out <file> [--version <ver>] <file1.yml> [file2.yml ...]");
		process.exit(2);
	}
	try {
		const texts = inputs.map((file) => fs.readFileSync(path.resolve(file), "utf8"));
		writeMergedUpdateFile(targetOut, texts, expectedVersion);
		console.log(`Merged ${inputs.length} update file(s) into ${targetOut}`);
	} catch (err) {
		console.error(err instanceof Error ? err.message : String(err));
		process.exit(1);
	}
}
