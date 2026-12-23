import assert from "node:assert/strict";
import { existsSync, mkdtempSync, rmSync, statSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

import { setupCorpus } from "./corpus-helper.ts";
import { ApiHarness } from "./harness-base.ts";
import { RuntimeSidecarController } from "./desktop-harness.ts";
import { standardImportProfile } from "./import-helper.ts";
import { discoverableManifestItems, waitForDiscoveryImport } from "./import-workflow-helper.ts";

test("ApiHarness starts real sidecar and reads health, readiness, and library source", async () => {
  const scratchRoot = mkdtempSync(join(tmpdir(), "minnex-runtime-api-harness-"));
  let harness: ApiHarness | undefined;
  let databasePath: string | undefined;
  try {
    const corpus = await setupCorpus("standard");
    const controller = new RuntimeSidecarController({ databaseRoot: scratchRoot });
    harness = new ApiHarness({ corpus, sidecar: controller });

    await harness.start();
    const health = await harness.runtimeHealth({ traceId: "trace-api-runtime-health" });
    const ready = await harness.runtimeReady({ traceId: "trace-api-runtime-ready" });
    const testdata = await harness.librarySource({ traceId: "trace-api-runtime-testdata" });

    assert.equal(health.status, "healthy");
    assert.equal(ready.ready, true);
    assert.equal(testdata.librarySourceRoot, corpus.root);
    assert.equal(testdata.processingProfile, "offline-validation");
    assert.equal(testdata.networkDisabled, true);
    databasePath = controller.activeDatabasePath;
    assert.equal(readNestedString(testdata, ["database", "path"]), databasePath);
    assert.ok(databasePath !== undefined && !databasePath.startsWith(corpus.root), "database path must stay outside the corpus root");
  } finally {
    await harness?.stop();
    if (databasePath !== undefined) {
      assert.equal(existsSync(databasePath), false, "sidecar harness stop should remove its database file");
      assert.equal(existsSync(`${databasePath}-wal`), false, "sidecar harness stop should remove its database WAL file");
      assert.equal(existsSync(`${databasePath}-shm`), false, "sidecar harness stop should remove its database SHM file");
    }
    rmSync(scratchRoot, { recursive: true, force: true });
  }
});

test("runtime harness adapters fail closed outside fixture offline environment", async () => {
  const scratchRoot = mkdtempSync(join(tmpdir(), "minnex-runtime-invalid-env-"));
  try {
    const corpus = await setupCorpus("standard");
    Object.defineProperty(corpus.env, "MINNEX_PROCESSING_PROFILE", { value: "real" });
    assert.throws(() => new ApiHarness({ corpus, sidecar: new RuntimeSidecarController({ databaseRoot: scratchRoot }) }), /MINNEX_PROCESSING_PROFILE=offline-validation/);
  } finally {
    rmSync(scratchRoot, { recursive: true, force: true });
  }
});

function readNestedString(payload: Readonly<Record<string, unknown>>, path: readonly string[]): string | undefined {
  let value: unknown = payload;
  for (const key of path) {
    if (typeof value !== "object" || value === null || Array.isArray(value)) {
      return undefined;
    }
    value = (value as Readonly<Record<string, unknown>>)[key];
  }
  return typeof value === "string" ? value : undefined;
}

test("a stop that the engine completes after an import leaves an empty write-ahead file", async () => {
  const scratchRoot = mkdtempSync(join(tmpdir(), "minnex-runtime-stop-wal-"));
  const corpus = await setupCorpus("standard");
  const controller = new RuntimeSidecarController({ databaseRoot: scratchRoot, startupTimeoutMs: 20_000, shutdownTimeoutMs: 20_000 });
  const harness = new ApiHarness({ corpus, sidecar: controller });
  try {
    await harness.start();
    const apiBaseUrl = harness.apiBaseUrl;
    assert.ok(apiBaseUrl !== undefined, "runtime sidecar should expose an API URL");
    const job = await harness.setupImportJob(standardImportProfile, { traceId: "trace-stop-wal-create", spanId: "create-stop-wal-import" });
    await waitForDiscoveryImport(apiBaseUrl, job.jobId, {
      expectedState: ["completed", "completed_with_errors"],
      expectedItemCount: discoverableManifestItems(corpus).length,
      timeoutMs: 120_000,
    });
    const databasePath = controller.activeDatabasePath;
    assert.ok(databasePath !== undefined, "the sidecar names its library database");

    await controller.shutDown();

    const wal = `${databasePath}-wal`;
    const walBytes = existsSync(wal) ? statSync(wal).size : 0;
    assert.equal(walBytes, 0, `the write-ahead file is 0 bytes or gone after the stop; it is ${walBytes} bytes`);
  } finally {
    await harness.stop();
    rmSync(scratchRoot, { recursive: true, force: true });
  }
});
