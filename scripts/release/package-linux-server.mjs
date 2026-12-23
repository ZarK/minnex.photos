#!/usr/bin/env node
/**
 * Electron-free headless Minnex.Photos.Server Linux package descriptor generator and validator
 * for Debian (.deb), Red Hat / Fedora (.rpm with firewalld XML), and Arch / Omarchy (.pkg.tar.zst).
 * Enforces zero Electron, GTK, or X11 dependencies and zero-space installation paths.
 */
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
export const REPO_ROOT = path.resolve(SCRIPT_DIR, "..", "..");

export const SERVER_INSTALL_DIR = "/opt/minnex/photos-server";
export const SERVER_CLI_SYMLINK = "/usr/bin/minnex-photos";
export const SERVER_SYSTEMD_UNIT =
	"/usr/lib/systemd/system/minnex-photos-server.service";
export const SERVER_SYSUSERS_CONF =
	"/usr/lib/sysusers.d/minnex-photos-server.conf";
export const SERVER_FIREWALLD_SERVICE =
	"/usr/lib/firewalld/services/minnex-photos.xml";

export const FORBIDDEN_HEADLESS_DEP_PATTERNS = Object.freeze([
	/\belectron\b/i,
	/\blibgtk/i,
	/\bgtk[234]\b/i,
	/\blibx11\b/i,
	/\blibxcb\b/i,
	/\bxorg\b/i,
	/\bwayland\b/i,
	/\blibgbm\b/i,
	/\blibnss3\b/i,
	/\blibasound\b/i,
	/\blibcups\b/i,
]);

const ARCH_MAP = {
	"linux-x64": { arch: "x64", deb: "amd64", rpm: "x86_64", pacman: "x86_64" },
	"linux-arm64": {
		arch: "arm64",
		deb: "arm64",
		rpm: "aarch64",
		pacman: "aarch64",
	},
};

export function assertLinuxServerRid(rid) {
	const mapped = ARCH_MAP[rid];
	if (!mapped) {
		throw new Error(
			`Unsupported Linux server RID '${rid}'. Expected linux-x64 or linux-arm64.`,
		);
	}
	return mapped;
}

/** Validates that a headless server package declares zero Electron, GTK, or X11 dependencies and zero spaces in paths. */
export function validateHeadlessServerMetadata({
	packageName,
	dependencies = [],
	installPaths = [],
	systemdUnit = "",
	rpmSpec = null,
}) {
	const errors = [];
	if (!packageName || /\s/.test(packageName)) {
		errors.push(`Invalid server package name '${packageName}'.`);
	}

	for (const p of installPaths) {
		if (/\s/.test(String(p))) {
			errors.push(`Install path '${p}' must not contain spaces.`);
		}
	}

	for (const dep of dependencies) {
		for (const pattern of FORBIDDEN_HEADLESS_DEP_PATTERNS) {
			if (pattern.test(String(dep))) {
				errors.push(
					`Headless server package must not depend on GUI/Electron package '${dep}'.`,
				);
			}
		}
	}

	if (
		!systemdUnit.includes("ExecStart=") ||
		!systemdUnit.includes(`${SERVER_INSTALL_DIR}/minnex-photos`)
	) {
		errors.push(
			"Headless server systemd unit must invoke /opt/minnex/photos-server/minnex-photos.",
		);
	}
	if (/DISPLAY=|WAYLAND_DISPLAY=|electron/i.test(systemdUnit)) {
		errors.push(
			"Headless server systemd unit must not require DISPLAY, WAYLAND_DISPLAY, or Electron.",
		);
	}
	if (rpmSpec !== null) {
		if (!/^%global\s+__os_install_post\s+%\{nil\}\s*$/m.test(String(rpmSpec))) {
			errors.push(
				"Headless server RPM spec must disable brp-strip via '%global __os_install_post %{nil}' to preserve PublishSingleFile bundle payload.",
			);
		}
		if (!/^%global\s+debug_package\s+%\{nil\}\s*$/m.test(String(rpmSpec))) {
			errors.push(
				"Headless server RPM spec must disable debug_package via '%global debug_package %{nil}'.",
			);
		}
	}

	return { ok: errors.length === 0, errors };
}

export function buildServerSystemdUnit() {
	return [
		"[Unit]",
		"Description=Minnex Photos Headless Engine",
		"After=network-online.target",
		"Wants=network-online.target",
		"",
		"[Service]",
		"Type=simple",
		"User=minnex",
		"Group=minnex",
		"StateDirectory=minnex-photos",
		"CacheDirectory=minnex-photos",
		"Environment=MINNEX_HOME=/var/lib/minnex-photos",
		"Environment=MINNEX_LOCAL_ROOT=/var/cache/minnex-photos",
		`ExecStart=${SERVER_INSTALL_DIR}/minnex-photos --url http://127.0.0.1:0`,
		"Restart=on-failure",
		"RestartSec=3",
		"NoNewPrivileges=true",
		"PrivateTmp=true",
		"ProtectSystem=strict",
		"ProtectHome=read-only",
		"ReadWritePaths=/var/lib/minnex-photos /var/cache/minnex-photos",
		"",
		"[Install]",
		"WantedBy=multi-user.target",
		"",
	].join("\n");
}

export function buildServerSysusersConf() {
	return 'u minnex - "Minnex Photos Service" /var/lib/minnex-photos /usr/sbin/nologin\n';
}

export function buildDebianPostinst() {
	return [
		"#!/bin/sh",
		"set -eu",
		"if command -v systemd-sysusers >/dev/null 2>&1; then",
		"  systemd-sysusers minnex-photos-server.conf || true",
		"fi",
		"if ! getent group minnex >/dev/null 2>&1; then",
		"  groupadd --system minnex",
		"fi",
		"if ! getent passwd minnex >/dev/null 2>&1; then",
		"  useradd --system --gid minnex --home-dir /var/lib/minnex-photos --no-create-home --shell /usr/sbin/nologin minnex",
		"fi",
		"",
	].join("\n");
}

export function buildArchInstallScript() {
	return [
		"post_install() {",
		"  if command -v systemd-sysusers >/dev/null 2>&1; then",
		"    systemd-sysusers minnex-photos-server.conf || true",
		"  fi",
		"  if ! getent group minnex >/dev/null 2>&1; then",
		"    groupadd --system minnex",
		"  fi",
		"  if ! getent passwd minnex >/dev/null 2>&1; then",
		"    useradd --system --gid minnex --home-dir /var/lib/minnex-photos --no-create-home --shell /usr/sbin/nologin minnex",
		"  fi",
		"}",
		"",
		"post_upgrade() {",
		"  post_install",
		"}",
		"",
	].join("\n");
}

export function buildServerFirewalldXml() {
	return [
		'<?xml version="1.0" encoding="utf-8"?>',
		"<service>",
		"  <short>Minnex Photos</short>",
		"  <description>Minnex Photos paired HTTPS gateway (configured via Minnex Node when network access is enabled).</description>",
		'  <port protocol="tcp" port="31400-39999"/>',
		"</service>",
		"",
	].join("\n");
}

export function buildDebianServerControl({ version, rid }) {
	const arch = assertLinuxServerRid(rid);
	const deps = [
		"libc6",
		"libstdc++6",
		"libgcc-s1",
		"libgomp1",
		"libssl3t64 | libssl3",
		"libicu78 | libicu76 | libicu74 | libicu72 | libicu70",
		"zlib1g",
		"perl",
	];
	const text = [
		"Package: minnex-photos-server",
		`Version: ${version}`,
		`Architecture: ${arch.deb}`,
		"Maintainer: Tjalve Aarflot",
		"Section: utils",
		"Priority: optional",
		`Depends: ${deps.join(", ")}`,
		"Description: Minnex Photos headless engine and CLI (server-only)",
		" Runs the Minnex Photos headless engine, CLI (minnex-photos pair, minnex-photos doctor),",
		" and systemd service for Linux servers with no desktop runtime required.",
		"",
	].join("\n");
	return {
		text,
		dependencies: deps,
		filename: `Minnex.Photos.Server-${version}-linux-${arch.arch}.deb`,
	};
}

export function buildRpmServerSpec({ version, rid }) {
	const arch = assertLinuxServerRid(rid);
	const deps = [
		"glibc",
		"libstdc++",
		"libgcc",
		"libgomp",
		"(openssl3-libs or openssl-libs < 1:4)",
		"libicu",
		"zlib",
		"perl-interpreter",
		"perl-Digest-MD5",
		"perl-Encode",
		"perl-Time-Local",
		"perl-File-Find",
	];
	const text = [
		"%global __os_install_post %{nil}",
		"%global debug_package %{nil}",
		"",
		"Name:           minnex-photos-server",
		`Version:        ${version.replace(/-/g, "~")}`,
		"Release:        1%{?dist}",
		"Summary:        Minnex Photos headless engine and CLI (server-only)",
		"License:        LicenseRef-Stage0-Evaluation",
		`BuildArch:      ${arch.rpm}`,
		...deps.map((d) => `Requires:       ${d}`),
		"AutoReqProv:    no",
		"",
		"%description",
		"Runs the Minnex Photos headless engine, CLI (minnex-photos pair, minnex-photos doctor),",
		"systemd service, and firewalld service definition for Linux servers with no desktop runtime required.",
		"",
		"%pre",
		"getent group minnex >/dev/null || groupadd --system minnex",
		"getent passwd minnex >/dev/null || useradd --system --gid minnex --home-dir /var/lib/minnex-photos --no-create-home --shell /usr/sbin/nologin minnex",
		"",
		"%install",
		`mkdir -p %{buildroot}${SERVER_INSTALL_DIR}`,
		"mkdir -p %{buildroot}/usr/bin",
		"mkdir -p %{buildroot}/usr/lib/systemd/system",
		"mkdir -p %{buildroot}/usr/lib/sysusers.d",
		"mkdir -p %{buildroot}/usr/lib/firewalld/services",
		`cp -a %{_sourcedir}/payload/. %{buildroot}${SERVER_INSTALL_DIR}/`,
		`ln -sf ${SERVER_INSTALL_DIR}/minnex-photos %{buildroot}${SERVER_CLI_SYMLINK}`,
		`install -m 0644 %{_sourcedir}/minnex-photos-server.service %{buildroot}${SERVER_SYSTEMD_UNIT}`,
		`install -m 0644 %{_sourcedir}/minnex-photos-server.conf %{buildroot}${SERVER_SYSUSERS_CONF}`,
		`install -m 0644 %{_sourcedir}/minnex-photos.xml %{buildroot}${SERVER_FIREWALLD_SERVICE}`,
		"",
		"%files",
		SERVER_INSTALL_DIR,
		SERVER_CLI_SYMLINK,
		SERVER_SYSTEMD_UNIT,
		SERVER_SYSUSERS_CONF,
		SERVER_FIREWALLD_SERVICE,
		"",
	].join("\n");
	return {
		text,
		dependencies: deps,
		filename: `Minnex.Photos.Server-${version}-linux-${arch.arch}.rpm`,
	};
}

export function buildArchServerPkgInfo({ version, rid, sizeBytes = 0 }) {
	const arch = assertLinuxServerRid(rid);
	const deps = ["glibc", "gcc-libs", "libssl.so=3-64", "icu", "zlib", "perl"];
	const text = [
		"pkgname = minnex-photos-server",
		`pkgver = ${version.replace(/-/g, "_")}-1`,
		"pkgdesc = Minnex Photos headless engine and CLI (server-only)",
		"url = https://minnex.app/photos",
		"packager = Tjalve Aarflot",
		`size = ${Math.max(0, Math.floor(sizeBytes))}`,
		`arch = ${arch.pacman}`,
		"license = custom:Stage0-Evaluation",
		...deps.map((d) => `depend = ${d}`),
		"",
	].join("\n");
	return {
		text,
		dependencies: deps,
		filename: `Minnex.Photos.Server-${version}-linux-${arch.arch}.pkg.tar.zst`,
	};
}

/** Stages all headless server packaging files (control, postinst, spec, .PKGINFO, .INSTALL, systemd unit, sysusers.d, firewalld XML) into outDir and validates them. */
export function stageHeadlessServerDescriptors({ version, rid, outDir }) {
	assertLinuxServerRid(rid);
	const systemdUnit = buildServerSystemdUnit();
	const sysusersConf = buildServerSysusersConf();
	const debianPostinst = buildDebianPostinst();
	const archInstall = buildArchInstallScript();
	const firewalldXml = buildServerFirewalldXml();
	const deb = buildDebianServerControl({ version, rid });
	const rpm = buildRpmServerSpec({ version, rid });
	const arch = buildArchServerPkgInfo({ version, rid });

	const allDeps = [
		...deb.dependencies,
		...rpm.dependencies,
		...arch.dependencies,
	];
	const validation = validateHeadlessServerMetadata({
		packageName: "minnex-photos-server",
		dependencies: allDeps,
		installPaths: [
			SERVER_INSTALL_DIR,
			SERVER_CLI_SYMLINK,
			SERVER_SYSTEMD_UNIT,
			SERVER_SYSUSERS_CONF,
			SERVER_FIREWALLD_SERVICE,
		],
		systemdUnit,
		rpmSpec: rpm.text,
	});
	if (!validation.ok) {
		throw new Error(
			`Headless server validation failed: ${validation.errors.join("; ")}`,
		);
	}

	fs.mkdirSync(outDir, { recursive: true });
	fs.writeFileSync(
		path.join(outDir, "minnex-photos-server.service"),
		systemdUnit,
		"utf8",
	);
	fs.writeFileSync(
		path.join(outDir, "minnex-photos-server.conf"),
		sysusersConf,
		"utf8",
	);
	fs.writeFileSync(path.join(outDir, "minnex-photos.xml"), firewalldXml, "utf8");
	fs.writeFileSync(path.join(outDir, "DEBIAN.control"), deb.text, "utf8");
	fs.writeFileSync(
		path.join(outDir, "DEBIAN.postinst"),
		debianPostinst,
		"utf8",
	);
	fs.writeFileSync(
		path.join(outDir, "minnex-photos-server.spec"),
		rpm.text,
		"utf8",
	);
	fs.writeFileSync(path.join(outDir, "PKGINFO"), arch.text, "utf8");
	fs.writeFileSync(path.join(outDir, "INSTALL"), archInstall, "utf8");

	return {
		outDir,
		systemdUnit,
		sysusersConf,
		debianPostinst,
		archInstall,
		firewalldXml,
		deb,
		rpm,
		arch,
	};
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	const args = process.argv.slice(2);
	let version = null;
	let rid = "linux-x64";
	let outDir = null;
	for (let i = 0; i < args.length; i++) {
		if (args[i] === "--version" && i + 1 < args.length) version = args[++i];
		else if (args[i] === "--rid" && i + 1 < args.length) rid = args[++i];
		else if (args[i] === "--out" && i + 1 < args.length) outDir = args[++i];
	}
	if (!version || !outDir) {
		console.error(
			"Usage: node scripts/release/package-linux-server.mjs --version <ver> --rid <linux-x64|linux-arm64> --out <dir>",
		);
		process.exit(2);
	}
	const res = stageHeadlessServerDescriptors({ version, rid, outDir });
	console.log(`Staged headless server descriptors for ${rid} in ${res.outDir}`);
}
