#!/usr/bin/env node
/**
 * Deterministically merges multi-architecture electron-updater YAML manifests
 * (`latest.yml`, `beta.yml`, `rc.yml`, `latest-mac.yml`, `beta-mac.yml`, `rc-mac.yml`)
 * across x64 and arm64 desktop builds while failing closed on version mismatches,
 * path traversal filenames, or conflicting sha512 digests.
 */
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

export const UPDATER_YAML_PATTERN = /^(latest|beta|rc)(-mac)?\.yml$/;

export function isUpdaterYamlFilename(name) {
	return typeof name === "string" && UPDATER_YAML_PATTERN.test(name);
}

/** Parses `version`, `files` (`url`, `sha512`, `size`, `blockMapSize`), and `releaseDate` from an updater YAML file. */
export function parseUpdateFileDetailed(text) {
	if (typeof text !== "string") {
		throw new Error("Update file content must be a string.");
	}
	const unquote = (value) => value.trim().replace(/^(['"])(.*)\1$/, "$2");
	let version;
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
	return { version, files, releaseDate };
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
			if (
				file.url !== path.posix.basename(file.url) ||
				file.url !== path.win32.basename(file.url) ||
				file.url.includes("/") ||
				file.url.includes("\\") ||
				file.url.includes("..")
			) {
				throw new Error(`Update file names a path outside the release: ${file.url}`);
			}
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

/** Atomically writes `content` to `targetOut` via a temporary sibling file. */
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

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
	const args = process.argv.slice(2);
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
