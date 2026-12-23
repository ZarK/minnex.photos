#!/usr/bin/env node
import { spawnSync } from "node:child_process";

const result = spawnSync("dotnet", ["build", "sidecar/Minnex.Photos.sln", "--nologo", "--no-restore"], {
  cwd: process.cwd(),
  env: {
    ...process.env,
    MINNEX_PROCESSING_PROFILE: "offline-validation",
    MINNEX_DISABLE_NETWORK: "1",
  },
  encoding: "utf-8",
});

if (result.status !== 0) {
  process.stderr.write(result.stdout ?? "");
  process.stderr.write(result.stderr ?? "");
  if (result.error) console.error(result.error.message);
  console.error("sidecar:build requires restored sidecar project assets; run `npm run deps:install` before building from a clean checkout.");
  process.exit(result.status ?? 1);
}

process.stdout.write(result.stdout ?? "");
process.stderr.write(result.stderr ?? "");
