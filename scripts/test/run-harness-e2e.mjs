#!/usr/bin/env node
import { spawnSync } from "node:child_process";

const harnessArgs = [
	"--experimental-strip-types",
	"--import",
	"./tests/e2e/harness/network-setup.ts",
	"--test",
	"tests/e2e/harness/corpus-helper.test.ts",
	"tests/e2e/harness/fingerprint-fixture.test.ts",
	"tests/e2e/harness/thumbnail-decode-paths.test.ts",
	"tests/e2e/harness/thumbnail-generation.test.ts",
	"tests/e2e/harness/import-helper.test.ts",
	"tests/e2e/harness/job-helper.test.ts",
	"tests/e2e/harness/network-helper.test.ts",
	"tests/e2e/harness/harness-base.test.ts",
	"tests/e2e/harness/desktop-harness.test.ts",
	"tests/e2e/harness/import-workflow.test.ts",
	"tests/e2e/harness/metadata-extraction-workflow.test.ts",
	"tests/e2e/harness/metadata-resolution-workflow.test.ts",
	"tests/e2e/harness/app-import-workflow.test.ts",
	...process.argv.slice(2),
];

const result = spawnSync(process.execPath, harnessArgs, { stdio: "inherit" });
process.exit(result.status ?? 1);
