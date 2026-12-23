#!/usr/bin/env node
import { spawnSync } from "node:child_process";

const desktopArgs = [
  "--experimental-strip-types",
  "--import",
  "./tests/e2e/harness/network-setup.ts",
  "--test",
  "tests/e2e/desktop/command-contract.test.ts",
  "tests/e2e/desktop/desktop-shell.test.ts",
  "tests/e2e/desktop/desktop-remote-and-picker.test.ts",
  "tests/e2e/desktop/smoke.test.ts",
  "tests/e2e/desktop/desktop-app-url.test.ts",
  ...process.argv.slice(2),
];

const result = spawnSync(process.execPath, desktopArgs, { stdio: "inherit" });
process.exit(result.status ?? 1);
