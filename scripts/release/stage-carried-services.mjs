#!/usr/bin/env node
/**
 * Collects SHA-256-verified carried service archives (Minnex.Node and Minnex.User) produced by
 * their packaging scripts (`minnex-<service>-<version>-<target>.tar.gz` + `.json`) for a target
 * RID and stages build-local `services.json` (`minnex.services/1`) + `services-archives/` without
 * dirtying the tracked placeholder `apps/desktop/services.json`.
 *
 * Usage:
 *   node scripts/release/stage-carried-services.mjs --target osx-arm64 --node-dir <dir> --user-dir <dir>
 *   node scripts/release/stage-carried-services.mjs --target win-x64 --archives-dir <dir> --out-pins <file> --out-archives <dir> [--json]
 */
import { createHash, randomBytes } from "node:crypto";
import {
	copyFileSync,
	existsSync,
	lstatSync,
	mkdirSync,
	readdirSync,
	readFileSync,
	renameSync,
	rmSync,
	writeFileSync,
} from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
	isSemanticVersion,
	PLACEHOLDER_SHA256,
	REQUIRED_CARRIED_SERVICES,
	readServicesPins,
	SERVICES_PINS_FORMAT,
	SHA256_PATTERN,
} from "../../apps/desktop/src/main/services-install.mjs";
import { DESKTOP_TARGETS } from "../../apps/desktop/src/main/shell-config.mjs";

const REPO_ROOT = path.resolve(
	path.dirname(fileURLToPath(import.meta.url)),
	"..",
	"..",
);
const DEFAULT_OUT_ARCHIVES = path.join(
	REPO_ROOT,
	"apps",
	"desktop",
	"build",
	"services-archives",
);
const DEFAULT_OUT_PINS = path.join(
	REPO_ROOT,
	"apps",
	"desktop",
	"build",
	"services.json",
);

export { REQUIRED_CARRIED_SERVICES };
const SERVICE_NAME_PATTERN = /^[a-z][a-z0-9]*$/;

export function sha256File(filePath) {
	const hash = createHash("sha256");
	hash.update(readFileSync(filePath));
	return hash.digest("hex");
}

function assertRegularFile(filePath, label) {
	let stat;
	try {
		stat = lstatSync(filePath);
	} catch {
		throw new Error(`${label} does not exist: ${filePath}`);
	}
	if (stat.isSymbolicLink()) {
		throw new Error(`Refusing symbolic link for ${label}: ${filePath}`);
	}
	if (!stat.isFile()) {
		throw new Error(`${label} is not a regular file: ${filePath}`);
	}
}

function assertRealDirectory(dirPath, label) {
	let stat;
	try {
		stat = lstatSync(dirPath);
	} catch {
		throw new Error(`${label} does not exist: ${dirPath}`);
	}
	if (stat.isSymbolicLink() || !stat.isDirectory()) {
		throw new Error(`${label} must be a real directory: ${dirPath}`);
	}
}

function discoverServiceCandidates(searchDirs, serviceName, target) {
	const expectedPrefix = `minnex-${serviceName}-`;
	const expectedSuffix = `-${target}.json`;
	const found = [];
	const seenMetaPaths = new Set();

	for (const rawDir of searchDirs) {
		if (!rawDir) {
			continue;
		}
		const dir = path.resolve(rawDir);
		assertRealDirectory(dir, `${serviceName} input directory`);
		for (const fileName of readdirSync(dir).sort()) {
			if (
				!fileName.startsWith(expectedPrefix) ||
				!fileName.endsWith(expectedSuffix)
			) {
				continue;
			}
			const metaPath = path.join(dir, fileName);
			if (seenMetaPaths.has(metaPath)) {
				continue;
			}
			seenMetaPaths.add(metaPath);
			assertRegularFile(metaPath, `${serviceName} metadata file`);

			let record;
			try {
				record = JSON.parse(readFileSync(metaPath, "utf8"));
			} catch (error) {
				throw new Error(
					`${metaPath} is not valid JSON: ${error?.message ?? String(error)}`,
				);
			}
			if (record?.app !== serviceName) {
				throw new Error(
					`${metaPath}: expected app "${serviceName}", got "${String(record?.app)}".`,
				);
			}
			if (record?.target !== target) {
				throw new Error(
					`${metaPath}: expected target "${target}", got "${String(record?.target)}".`,
				);
			}
			if (!isSemanticVersion(record?.version)) {
				throw new Error(
					`${metaPath}: version "${String(record?.version)}" must be a semantic version.`,
				);
			}
			if (
				typeof record?.archive !== "string" ||
				record.archive !== path.basename(record.archive) ||
				!record.archive.endsWith(".tar.gz") ||
				record.archive.includes("..")
			) {
				throw new Error(
					`${metaPath}: archive "${String(record?.archive)}" must be a plain .tar.gz filename.`,
				);
			}
			if (
				typeof record?.sha256 !== "string" ||
				!SHA256_PATTERN.test(record.sha256) ||
				record.sha256 === PLACEHOLDER_SHA256
			) {
				throw new Error(
					`${metaPath}: sha256 must be a real 64-char lowercase hex digest (placeholder digests are rejected).`,
				);
			}
			const archivePath = path.join(dir, record.archive);
			assertRegularFile(archivePath, `${serviceName} archive`);
			const actualSha256 = sha256File(archivePath);
			if (actualSha256 !== record.sha256) {
				throw new Error(
					`${archivePath}: SHA-256 mismatch (actual ${actualSha256}, expected ${record.sha256} from ${fileName}).`,
				);
			}
			found.push({
				service: serviceName,
				version: record.version,
				target,
				archive: record.archive,
				sha256: actualSha256,
				archivePath,
				metaPath,
			});
		}
	}
	return found;
}

/**
 * Stages verified carried service archives for `target` and writes a build-local
 * `minnex.services/1` pins file.
 */
export function stageCarriedServices({
	target,
	nodeDir = null,
	userDir = null,
	archivesDir = null,
	outArchivesDir = DEFAULT_OUT_ARCHIVES,
	outPinsFile = DEFAULT_OUT_PINS,
	services = REQUIRED_CARRIED_SERVICES,
} = {}) {
	if (!target || !DESKTOP_TARGETS.includes(target)) {
		throw new Error(
			`Invalid or missing --target "${String(target ?? "")}". Expected one of: ${DESKTOP_TARGETS.join(", ")}.`,
		);
	}
	if (!Array.isArray(services) || services.length === 0) {
		throw new Error("At least one carried service must be specified.");
	}
	for (const serviceName of services) {
		if (!SERVICE_NAME_PATTERN.test(serviceName)) {
			throw new Error(`Invalid carried service name "${String(serviceName)}".`);
		}
	}
	if (!nodeDir && !userDir && !archivesDir) {
		throw new Error(
			"Specify at least one input source: --archives-dir, --node-dir, and/or --user-dir.",
		);
	}

	const resolvedOutArchives = path.resolve(outArchivesDir);
	const resolvedOutPins = path.resolve(outPinsFile);
	const selected = {};

	for (const serviceName of services) {
		const searchDirs = [];
		if (serviceName === "node" && nodeDir) {
			searchDirs.push(nodeDir);
		} else if (serviceName === "user" && userDir) {
			searchDirs.push(userDir);
		}
		if (archivesDir) {
			searchDirs.push(archivesDir);
		}
		if (searchDirs.length === 0) {
			throw new Error(
				`No input directory provided for required carried service "${serviceName}" (pass --${serviceName}-dir or --archives-dir).`,
			);
		}

		const candidates = discoverServiceCandidates(searchDirs, serviceName, target);
		if (candidates.length === 0) {
			throw new Error(
				`Missing carried service "${serviceName}" for target "${target}" (no minnex-${serviceName}-*-${target}.json found in ${searchDirs.map((d) => path.resolve(d)).join(", ")}).`,
			);
		}
		const uniqueByContent = new Map();
		for (const candidate of candidates) {
			const key = `${candidate.version}:${candidate.archive}:${candidate.sha256}`;
			if (!uniqueByContent.has(key)) {
				uniqueByContent.set(key, candidate);
			}
		}
		if (uniqueByContent.size > 1) {
			const summary = [...uniqueByContent.values()]
				.map((c) => `${c.archive} (${c.metaPath})`)
				.join(", ");
			throw new Error(
				`Ambiguous carried service "${serviceName}" candidates for target "${target}": ${summary}.`,
			);
		}
		selected[serviceName] = [...uniqueByContent.values()][0];
	}

	if (existsSync(resolvedOutArchives)) {
		assertRealDirectory(resolvedOutArchives, "output archives directory");
	} else {
		mkdirSync(resolvedOutArchives, { recursive: true });
	}
	const outPinsDir = path.dirname(resolvedOutPins);
	if (existsSync(outPinsDir)) {
		assertRealDirectory(outPinsDir, "output pins directory");
	} else {
		mkdirSync(outPinsDir, { recursive: true });
	}
	if (existsSync(resolvedOutPins) && lstatSync(resolvedOutPins).isSymbolicLink()) {
		throw new Error(`Refusing symbolic link for output pins file: ${resolvedOutPins}`);
	}

	const pins = {
		format: SERVICES_PINS_FORMAT,
		services: {},
	};

	for (const serviceName of services) {
		const item = selected[serviceName];
		const destArchive = path.join(resolvedOutArchives, item.archive);
		if (path.resolve(item.archivePath) !== path.resolve(destArchive)) {
			const tempArchive = `${destArchive}.tmp-${process.pid}-${randomBytes(4).toString("hex")}`;
			try {
				copyFileSync(item.archivePath, tempArchive);
				const copiedSha = sha256File(tempArchive);
				if (copiedSha !== item.sha256) {
					throw new Error(
						`Staged copy checksum mismatch for ${item.archive} (got ${copiedSha}, expected ${item.sha256}).`,
					);
				}
				renameSync(tempArchive, destArchive);
			} catch (error) {
				rmSync(tempArchive, { force: true });
				throw error;
			}
		}
		pins.services[serviceName] = {
			version: item.version,
			targets: {
				[target]: {
					archive: item.archive,
					sha256: item.sha256,
				},
			},
		};
	}

	const tempPins = `${resolvedOutPins}.tmp-${process.pid}-${randomBytes(4).toString("hex")}`;
	try {
		writeFileSync(tempPins, `${JSON.stringify(pins, null, 2)}\n`, "utf8");
		readServicesPins(tempPins);
		renameSync(tempPins, resolvedOutPins);
	} catch (error) {
		rmSync(tempPins, { force: true });
		throw error;
	}

	return {
		target,
		pinsFile: resolvedOutPins,
		archivesDir: resolvedOutArchives,
		services: Object.fromEntries(
			Object.entries(selected).map(([name, item]) => [
				name,
				{
					version: item.version,
					archive: item.archive,
					sha256: item.sha256,
				},
			]),
		),
		env: {
			MINNEX_SERVICES_PINS: resolvedOutPins,
			MINNEX_SERVICES_ARCHIVES_DIR: resolvedOutArchives,
			MINNEX_SERVICES_TARGET: target,
			MINNEX_REQUIRE_CARRIED_SERVICES: "1",
		},
	};
}

export function parseStageArgs(argv) {
	const parsed = {
		target: null,
		nodeDir: null,
		userDir: null,
		archivesDir: null,
		outArchivesDir: DEFAULT_OUT_ARCHIVES,
		outPinsFile: DEFAULT_OUT_PINS,
		services: [...REQUIRED_CARRIED_SERVICES],
		json: false,
	};
	for (let i = 0; i < argv.length; i += 1) {
		const arg = argv[i];
		const takeValue = () => {
			if (i + 1 >= argv.length || argv[i + 1].startsWith("--")) {
				throw new Error(`Missing value for option ${arg}.`);
			}
			i += 1;
			return argv[i];
		};
		switch (arg) {
			case "--target":
				parsed.target = takeValue();
				break;
			case "--node-dir":
				parsed.nodeDir = takeValue();
				break;
			case "--user-dir":
				parsed.userDir = takeValue();
				break;
			case "--archives-dir":
				parsed.archivesDir = takeValue();
				break;
			case "--out-archives":
				parsed.outArchivesDir = takeValue();
				break;
			case "--out-pins":
				parsed.outPinsFile = takeValue();
				break;
			case "--services":
				parsed.services = takeValue()
					.split(",")
					.map((entry) => entry.trim())
					.filter(Boolean);
				break;
			case "--json":
				parsed.json = true;
				break;
			default:
				throw new Error(`Unknown option: ${arg}`);
		}
	}
	return parsed;
}

const isEntrypoint =
	process.argv[1] &&
	path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);

if (isEntrypoint) {
	try {
		const options = parseStageArgs(process.argv.slice(2));
		const result = stageCarriedServices(options);
		if (options.json) {
			process.stdout.write(`${JSON.stringify(result, null, 2)}\n`);
		} else {
			console.log(
				`Staged carried services for ${result.target} -> ${result.pinsFile} (${result.archivesDir})`,
			);
			for (const [name, info] of Object.entries(result.services)) {
				console.log(
					`  ${name} ${info.version}: ${info.archive} (SHA-256 ${info.sha256})`,
				);
			}
		}
	} catch (error) {
		console.error(error instanceof Error ? error.message : String(error));
		process.exit(1);
	}
}
