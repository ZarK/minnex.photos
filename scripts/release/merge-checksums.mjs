#!/usr/bin/env node
/**
 * Builds and verifies one deterministic merged SHA256SUMS.txt covering every desktop installer,
 * headless server package, PKGBUILD, and LGPL source archive in a release directory.
 */
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

import { expectedReleaseArtifacts } from "./runner-profiles.mjs";

export function computeSha256(filePath) {
	return crypto.createHash("sha256").update(fs.readFileSync(filePath)).digest("hex");
}

/** Returns the complete list of required release artifacts for a given version. */
export function requiredArtifactsForVersion(version, { includePkgbuilds = true } = {}) {
	const catalog = expectedReleaseArtifacts(version);
	return [
		...catalog.desktop,
		...catalog.server,
		...(includePkgbuilds ? catalog.pkgbuilds : []),
		...catalog.lgplSources,
	];
}

/** Generates deterministic sorted SHA256SUMS.txt for all release files in `releaseDir` (excluding SHA256SUMS.txt itself). */
export function buildMergedChecksums(releaseDir, { requiredFiles = [] } = {}) {
	if (!fs.existsSync(releaseDir)) {
		throw new Error(`Release directory '${releaseDir}' does not exist.`);
	}

	const entries = fs
		.readdirSync(releaseDir, { withFileTypes: true })
		.filter((e) => e.isFile() && e.name !== "SHA256SUMS.txt")
		.map((e) => e.name)
		.sort((a, b) => a.localeCompare(b, "en"));

	const missing = requiredFiles.filter((req) => !entries.includes(req));
	if (missing.length > 0) {
		throw new Error(`Release directory is missing required artifact(s): ${missing.join(", ")}.`);
	}

	const lines = [];
	const checksums = {};
	for (const name of entries) {
		const digest = computeSha256(path.join(releaseDir, name));
		checksums[name] = digest;
		lines.push(`${digest}  ${name}`);
	}

	const outFile = path.join(releaseDir, "SHA256SUMS.txt");
	fs.writeFileSync(outFile, `${lines.join("\n")}\n`, "utf8");
	return { file: outFile, checksums, count: entries.length };
}

/** Verifies every digest in SHA256SUMS.txt matches the exact file bytes on disk and all required artifacts are covered. */
export function verifyMergedChecksums(releaseDir, { requiredFiles = [] } = {}) {
	const sumsPath = path.join(releaseDir, "SHA256SUMS.txt");
	if (!fs.existsSync(sumsPath)) {
		throw new Error(`Missing SHA256SUMS.txt in '${releaseDir}'.`);
	}

	const lines = fs
		.readFileSync(sumsPath, "utf8")
		.split(/\r?\n/)
		.map((l) => l.trim())
		.filter(Boolean);
	if (lines.length === 0) {
		throw new Error("SHA256SUMS.txt is empty.");
	}

	const verified = [];
	for (const line of lines) {
		const m = /^([0-9a-f]{64})\s+\*?(.+)$/i.exec(line);
		if (!m) {
			throw new Error(`Malformed SHA256SUMS.txt line: '${line}'.`);
		}
		const expected = m[1].toLowerCase();
		const name = m[2].trim();
		const full = path.join(releaseDir, name);
		if (!fs.existsSync(full)) {
			throw new Error(`File listed in SHA256SUMS.txt is missing: '${name}'.`);
		}
		const actual = computeSha256(full);
		if (actual !== expected) {
			throw new Error(`SHA-256 mismatch for '${name}': expected ${expected}, got ${actual}.`);
		}
		verified.push(name);
	}

	const missing = requiredFiles.filter((req) => !verified.includes(req));
	if (missing.length > 0) {
		throw new Error(`SHA256SUMS.txt is missing required artifact(s): ${missing.join(", ")}.`);
	}

	return { ok: true, verified };
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
	const args = process.argv.slice(2);
	const mode = args[0];
	const dir = args[1];
	let version = null;
	let strictManifest = false;
	let includePkgbuilds = true;
	const extraRequired = [];
	for (let i = 2; i < args.length; i++) {
		if (args[i] === "--version" && i + 1 < args.length) version = args[++i];
		else if (args[i] === "--strict-manifest") strictManifest = true;
		else if (args[i] === "--without-pkgbuilds") includePkgbuilds = false;
		else if (args[i] === "--require" && i + 1 < args.length) extraRequired.push(args[++i]);
	}
	if (!dir || (mode !== "build" && mode !== "verify")) {
		console.error(
			"Usage: node scripts/release/merge-checksums.mjs <build|verify> <releaseDir> [--version <ver> --strict-manifest] [--without-pkgbuilds] [--require <file>]",
		);
		process.exit(2);
	}
	if (strictManifest && !version) {
		console.error("--strict-manifest requires --version <ver>.");
		process.exit(2);
	}
	const requiredFiles = [
		...(strictManifest ? requiredArtifactsForVersion(version, { includePkgbuilds }) : []),
		...extraRequired,
	];
	if (mode === "build") {
		const res = buildMergedChecksums(dir, { requiredFiles });
		console.log(`Wrote ${res.file} (${res.count} artifacts).`);
	} else {
		const res = verifyMergedChecksums(dir, { requiredFiles });
		console.log(`Verified ${res.verified.length} artifacts in SHA256SUMS.txt.`);
	}
}
