#!/usr/bin/env node
// The copies of the shared .NET libraries in sidecar/, from ZarK/minnex.node: Tjalve.Minnex.Storage (src/Minnex.Storage, MIT)
// Tjalve.Minnex.Node.Client (src/Minnex.Node.Client, MIT), Tjalve.Minnex.User.Client (src/Minnex.User.Client, MIT) and Minnex.Node.Runtime (src/Minnex.Node.Runtime, AGPL-3.0-or-later).
//
//   node scripts/sidecar/storage-library.mjs check
//       Every copied file matches PIN.json, and nothing else is in each folder but the project file.
//   node scripts/sidecar/storage-library.mjs sync --node ../minnex.node --commit <commit> [--library <name>]
//       Copies a library at <commit> of a minnex.node checkout and writes its PIN.json.
//
// A copy is replaced by a PackageReference once the package is on NuGet.
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from "node:fs";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";

const repo = resolve(dirname(fileURLToPath(import.meta.url)), "..", "..");
const libraries = {
	"Tjalve.Minnex.Storage": "src/Minnex.Storage/",
	"Tjalve.Minnex.Node.Client": "src/Minnex.Node.Client/",
	"Tjalve.Minnex.User.Client": "src/Minnex.User.Client/",
	"Minnex.Node.Runtime": "src/Minnex.Node.Runtime/",
};
const library = (name) => {
	const folder = join(repo, "sidecar", name);
	return { name, folder, pinFile: join(folder, "PIN.json"), ownFiles: new Set(["PIN.json", `${name}.csproj`, "packages.lock.json"]), sourcePrefix: libraries[name] };
};

// Line ends do not count, so a checkout with CRLF line ends matches too.
const crlf = String.fromCharCode(13, 10);
const lf = String.fromCharCode(10);
const sha256 = (bytes) =>
	createHash("sha256").update(Buffer.from(bytes).toString("latin1").replaceAll(crlf, lf), "latin1").digest("hex");

function listFolder(folder, dir = folder) {
	const files = [];
	for (const name of readdirSync(dir)) {
		const path = join(dir, name);
		if (statSync(path).isDirectory()) {
			if (name === "bin" || name === "obj") continue;
			files.push(...listFolder(folder, path));
		} else {
			files.push(relative(folder, path).split(sep).join("/"));
		}
	}
	return files.sort();
}

function check({ name: libraryName, folder, pinFile, ownFiles }) {
	const pin = JSON.parse(readFileSync(pinFile, "utf8"));
	const problems = [];
	for (const [name, expected] of Object.entries(pin.files)) {
		let actual;
		try {
			actual = sha256(readFileSync(join(folder, name)));
		} catch {
			problems.push(`${name} is missing`);
			continue;
		}
		if (actual !== expected) problems.push(`${name} differs from minnex.node ${pin.commit}`);
	}
	for (const name of listFolder(folder)) {
		if (!ownFiles.has(name) && !(name in pin.files)) problems.push(`${name} is not from minnex.node`);
	}
	if (problems.length > 0) {
		for (const problem of problems) console.error(problem);
		process.exit(1);
	}
	console.log(`${libraryName}: ${Object.keys(pin.files).length} files match minnex.node ${pin.commit}.`);
}

function sync(args) {
	const chosen = args.includes("--library") ? args[args.indexOf("--library") + 1] : "Tjalve.Minnex.Storage";
	if (!(chosen in libraries)) {
		console.error(`--library is one of ${Object.keys(libraries).join(", ")}.`);
		process.exit(2);
	}
	const { folder, pinFile, ownFiles, sourcePrefix } = library(chosen);
	const node = args[args.indexOf("--node") + 1];
	const commit = args[args.indexOf("--commit") + 1];
	if (!args.includes("--node") || !args.includes("--commit") || !node || !commit) {
		console.error("sync needs --node <minnex.node checkout> --commit <commit>.");
		process.exit(2);
	}
	const git = (...gitArgs) => execFileSync("git", ["-C", node, ...gitArgs], { maxBuffer: 64 * 1024 * 1024 });
	const full = git("rev-parse", "--verify", `${commit}^{commit}`).toString().trim();
	const names = git("ls-tree", "-r", "--name-only", full, sourcePrefix).toString().split("\n").filter(Boolean);
	const files = {};
	for (const source of names) {
		const name = source.slice(sourcePrefix.length);
		if (name.endsWith(".csproj") || name === "packages.lock.json") continue;
		const bytes = git("show", `${full}:${source}`);
		mkdirSync(dirname(join(folder, name)), { recursive: true });
		writeFileSync(join(folder, name), bytes);
		files[name] = sha256(bytes);
	}
	// A file minnex.node dropped goes from the copy too.
	for (const name of listFolder(folder)) {
		if (!(name in files) && !ownFiles.has(name)) rmSync(join(folder, name));
	}
	const pin = {
		package: chosen,
		source: "https://github.com/ZarK/minnex.node",
		path: sourcePrefix.slice(0, -1),
		commit: full,
		license: chosen === "Minnex.Node.Runtime" ? "AGPL-3.0-or-later" : "MIT",
		files,
	};
	writeFileSync(pinFile, `${JSON.stringify(pin, null, "\t")}\n`);
	console.log(`Copied ${Object.keys(files).length} files of minnex.node ${full}.`);
}

const [command, ...rest] = process.argv.slice(2);
if (command === "check") for (const name of Object.keys(libraries)) check(library(name));
else if (command === "sync") sync(rest);
else {
	console.error("Use: storage-library.mjs check | sync --node <minnex.node checkout> --commit <commit> [--library <name>]");
	process.exit(2);
}
