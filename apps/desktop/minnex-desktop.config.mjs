import { createHash } from "node:crypto";
import { existsSync, lstatSync, readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
	isSemanticVersion,
	PLACEHOLDER_SHA256,
	REQUIRED_CARRIED_SERVICES,
	SERVICES_PINS_FORMAT,
	SHA256_PATTERN,
} from "./src/main/services-install.mjs";
import {
	DESKTOP_TARGETS,
	createPhotosBuilderConfig,
} from "./src/main/shell-config.mjs";

const DESKTOP_DIR = path.dirname(fileURLToPath(import.meta.url));

function parseRequireCarriedServicesFlag(env) {
	const raw = env?.MINNEX_REQUIRE_CARRIED_SERVICES;
	if (raw === undefined || raw === null) {
		return false;
	}
	const normalized = String(raw).trim().toLowerCase();
	if (normalized === "" || normalized === "0" || normalized === "false") {
		return false;
	}
	if (normalized === "1" || normalized === "true") {
		return true;
	}
	throw new Error(
		`Invalid MINNEX_REQUIRE_CARRIED_SERVICES value "${String(raw)}". Expected "1" or "0".`,
	);
}

function readPinnedElectronVersion() {
	try {
		const rootPkg = JSON.parse(
			readFileSync(
				path.resolve(DESKTOP_DIR, "..", "..", "package.json"),
				"utf8",
			),
		);
		const version = rootPkg?.devDependencies?.electron;
		return typeof version === "string" && /^\d+\.\d+\.\d+/.test(version)
			? version
			: undefined;
	} catch {
		return undefined;
	}
}

/**
 * Resolves Stage 0 vs. Stage 1 auto-update configuration for @tjalve/minnex-desktop.
 * Stage 0 evaluation builds set `updates: null` (zero background update requests).
 * Stage 1 public releases enable user-selectable `latest` / `beta` channels and an off switch.
 */
export function resolveDesktopUpdatesConfig(env = process.env) {
	const stage = String(env.MINNEX_RELEASE_STAGE ?? "0").trim();
	const feedUrl = String(env.MINNEX_UPDATE_FEED_URL ?? "").trim();
	if (stage !== "1" && !feedUrl) {
		return null;
	}
	const owner =
		String(env.MINNEX_UPDATE_REPO_OWNER ?? "ZarK").trim() || "ZarK";
	const repo =
		String(env.MINNEX_UPDATE_REPO_NAME ?? "minnex.photos").trim() ||
		"minnex.photos";
	return {
		stage: 1,
		owner,
		repo,
		channels: ["latest", "beta"],
		defaultChannel: "latest",
		allowDisable: true,
		feedUrl: feedUrl || "https://minnex.app/updates/photos",
	};
}

/**
 * Resolves carried services pack configuration (`{ pins, from }`) when a non-placeholder
 * `services.json` and a matching service archives folder are present.
 * When `MINNEX_REQUIRE_CARRIED_SERVICES=1` is set, missing, placeholder, or invalid pins
 * or archive files fail loudly instead of silently producing a serviceless release build.
 */
export function resolveDesktopServicesConfig(
	env = process.env,
	{ projectDir = DESKTOP_DIR, target = null } = {},
) {
	const requireServices = parseRequireCarriedServicesFlag(env);
	const failOrSkip = (reason) => {
		if (requireServices) {
			throw new Error(
				`MINNEX_REQUIRE_CARRIED_SERVICES=1: ${reason} Run scripts/release/stage-carried-services.mjs and set MINNEX_SERVICES_PINS / MINNEX_SERVICES_ARCHIVES_DIR.`,
			);
		}
		return null;
	};

	const pinsSetting =
		String(env?.MINNEX_SERVICES_PINS ?? "services.json").trim() ||
		"services.json";
	const fromSetting =
		String(env?.MINNEX_SERVICES_ARCHIVES_DIR ?? "services-archives").trim() ||
		"services-archives";
	const rawTarget =
		target ??
		String(env?.MINNEX_SERVICES_TARGET ?? env?.TARGET_RID ?? "").trim();
	const expectedTarget = rawTarget || null;
	if (expectedTarget && !DESKTOP_TARGETS.includes(expectedTarget)) {
		return failOrSkip(
			`unknown carried services target "${expectedTarget}" (expected one of ${DESKTOP_TARGETS.join(", ")}).`,
		);
	}

	const pinsPath = path.resolve(projectDir, pinsSetting);
	const fromPath = path.resolve(projectDir, fromSetting);
	if (!existsSync(pinsPath)) {
		return failOrSkip(`services pins file is missing (${pinsPath}).`);
	}
	if (!existsSync(fromPath)) {
		return failOrSkip(`services archives directory is missing (${fromPath}).`);
	}
	try {
		if (!lstatSync(fromPath).isDirectory()) {
			return failOrSkip(
				`services archives path is not a directory (${fromPath}).`,
			);
		}
	} catch (error) {
		return failOrSkip(
			`cannot inspect services archives directory (${fromPath}): ${error?.message ?? String(error)}.`,
		);
	}

	let doc;
	try {
		doc = JSON.parse(readFileSync(pinsPath, "utf8"));
	} catch (error) {
		return failOrSkip(
			`services pins file is not valid JSON (${pinsPath}): ${error?.message ?? String(error)}.`,
		);
	}
	if (doc?.format !== SERVICES_PINS_FORMAT) {
		return failOrSkip(
			`services pins file ${pinsPath} must use format "${SERVICES_PINS_FORMAT}".`,
		);
	}
	const services = doc?.services;
	if (!services || typeof services !== "object" || Array.isArray(services)) {
		return failOrSkip(`services pins file ${pinsPath} has no services map.`);
	}
	const serviceEntries = Object.entries(services);
	if (serviceEntries.length === 0) {
		return failOrSkip(`services pins file ${pinsPath} declares zero services.`);
	}
	if (requireServices) {
		for (const requiredService of REQUIRED_CARRIED_SERVICES) {
			if (!Object.hasOwn(services, requiredService)) {
				return failOrSkip(
					`services pins file ${pinsPath} is missing required carried service "${requiredService}".`,
				);
			}
		}
	}

	const validatePin = (serviceName, targetName, pin) => {
		if (
			typeof pin?.sha256 !== "string" ||
			!SHA256_PATTERN.test(pin.sha256) ||
			pin.sha256 === PLACEHOLDER_SHA256
		) {
			return `service "${serviceName}" target "${targetName}" has a placeholder or invalid SHA-256`;
		}
		if (
			typeof pin?.archive !== "string" ||
			pin.archive !== path.basename(pin.archive) ||
			!pin.archive.endsWith(".tar.gz")
		) {
			return `service "${serviceName}" target "${targetName}" has an invalid archive filename`;
		}
		const archivePath = path.join(fromPath, pin.archive);
		let stat;
		try {
			stat = lstatSync(archivePath);
		} catch {
			return `service "${serviceName}" target "${targetName}" is missing archive ${pin.archive} in ${fromPath}`;
		}
		if (stat.isSymbolicLink() || !stat.isFile()) {
			return `service "${serviceName}" target "${targetName}" archive ${pin.archive} is not a regular file`;
		}
		if (requireServices) {
			const actualSha256 = createHash("sha256")
				.update(readFileSync(archivePath))
				.digest("hex");
			if (actualSha256 !== pin.sha256) {
				return `service "${serviceName}" target "${targetName}" archive ${pin.archive} SHA-256 mismatch (actual ${actualSha256}, pinned ${pin.sha256})`;
			}
		}
		return null;
	};

	for (const [serviceName, service] of serviceEntries) {
		if (!isSemanticVersion(service?.version)) {
			return failOrSkip(
				`service "${serviceName}" in ${pinsPath} has an invalid version.`,
			);
		}
		const targetsMap =
			service?.targets && typeof service.targets === "object"
				? service.targets
				: null;
		if (!targetsMap) {
			return failOrSkip(
				`service "${serviceName}" in ${pinsPath} has no targets map.`,
			);
		}
		if (expectedTarget) {
			const pin = targetsMap[expectedTarget];
			if (!pin) {
				return failOrSkip(
					`service "${serviceName}" in ${pinsPath} is missing target "${expectedTarget}".`,
				);
			}
			const problem = validatePin(serviceName, expectedTarget, pin);
			if (problem) {
				return failOrSkip(`${problem}.`);
			}
		} else {
			const targetEntries = Object.entries(targetsMap);
			const problems = targetEntries.map(([targetName, pin]) =>
				validatePin(serviceName, targetName, pin),
			);
			if (!problems.some((problem) => problem === null)) {
				return failOrSkip(
					problems[0]
						? `${problems[0]}.`
						: `service "${serviceName}" in ${pinsPath} has no real non-placeholder pinned archive present in ${fromPath}.`,
				);
			}
		}
	}

	return {
		pins: path.isAbsolute(pinsSetting)
			? pinsSetting
			: path.relative(projectDir, pinsPath).replaceAll("\\", "/"),
		from: path.isAbsolute(fromSetting)
			? fromSetting
			: path.relative(projectDir, fromPath).replaceAll("\\", "/"),
	};
}

export function createDesktopReleaseConfig(
	env = process.env,
	{ projectDir = DESKTOP_DIR, target = null } = {},
) {
	const base = createPhotosBuilderConfig({ iconsDir: "icons" });
	const updates = resolveDesktopUpdatesConfig(env);
	const services = resolveDesktopServicesConfig(env, { projectDir, target });
	const electronVersion = readPinnedElectronVersion();
	return {
		...base,
		updates,
		...(services ? { services } : {}),
		builder: {
			app: "photos",
			productName: "Minnex Photos",
			license: "AGPL-3.0-or-later",
			linuxCategory: "Graphics",
			output: "release",
			copyright: "Copyright (c) 2026 Tjalve Aarflot",
			homepage: "https://minnex.app/photos",
			maintainer: "Tjalve Aarflot",
			files: [
				"src/main/**",
				"src/start/**",
				"package.json",
				"icons/icon.ico",
				"icons/icon.png",
			],
			extraResources: [
				{ from: "build/sidecar", to: "sidecar" },
				{ from: "../../storage-contract.json", to: "storage-contract.json" },
			],
			notices: "build/notices",
			linuxDepends: {
				deb: ["libgomp1", "perl"],
				rpm: [
					"libgomp",
					"perl-interpreter",
					"perl-Digest-MD5",
					"perl-Encode",
					"perl-Time-Local",
					"perl-File-Find",
				],
				pacman: ["perl"],
			},
			electronDist: "../../node_modules/electron/dist",
			...(electronVersion ? { electronVersion } : {}),
			...(updates ? { updates: { url: updates.feedUrl } } : {}),
		},
		asar: {
			required: [
				"src/main/electron-entry.cjs",
				"src/main/shell-preload.cjs",
				"src/start/start.html",
			],
			forbiddenPrefixes: ["build/", "release/"],
		},
		versionFiles: ["package.json", "../../package.json"],
	};
}

export default createDesktopReleaseConfig();
