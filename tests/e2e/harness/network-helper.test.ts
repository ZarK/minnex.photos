import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import test from "node:test";

import { corpusTestEnvironment } from "./corpus-helper.ts";
import { RestImportJobClient, buildImportJobCreateRequest, standardImportProfile, type FetchRequestInit, type FetchResponseLike } from "./import-helper.ts";
import { NetworkOffGuardError, assertNetworkDisabled, assertNoNetworkDuringTest, createNetworkOffFetch, installNetworkOffGuard } from "./network-helper.ts";

test("assertNoNetworkDuringTest requires the offline guard environment", async () => {
  await assert.rejects(assertNoNetworkDuringTest({ env: {} }), /requires MINNEX_DISABLE_NETWORK=1/);
  await assertNoNetworkDuringTest({ env: { MINNEX_DISABLE_NETWORK: "1" } });
});

test("createNetworkOffFetch blocks external HTTP requests before calling fetch", async () => {
  const calls: string[] = [];
  const guardedFetch = createNetworkOffFetch({
    env: { MINNEX_DISABLE_NETWORK: "1" },
    fetch: async (input: string): Promise<FetchResponseLike> => {
      calls.push(input);
      return okJsonResponse({ ok: true });
    },
  });

  await assert.rejects(
    guardedFetch("https://example.com/upstream.json", { method: "GET", headers: {} }),
    (error: unknown) => error instanceof NetworkOffGuardError && error.url === "https://example.com/upstream.json",
  );
  assert.deepEqual(calls, []);
});

test("createNetworkOffFetch allows loopback API harness requests", async () => {
  const calls: { readonly input: string; readonly init: FetchRequestInit }[] = [];
  const guardedFetch = createNetworkOffFetch({
    env: { MINNEX_DISABLE_NETWORK: "1" },
    fetch: async (input: string, init: FetchRequestInit): Promise<FetchResponseLike> => {
      calls.push({ input, init });
      return okJsonResponse({ jobId: "job-local-1", state: "creating", subtasks: [] });
    },
  });

  const response = await guardedFetch("http://127.0.0.1:4378/api/app/jobs/job-local-1", { method: "GET", headers: {} });
  assert.equal(response.status, 200);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].input, "http://127.0.0.1:4378/api/app/jobs/job-local-1");
  assert.equal(calls[0].init.redirect, "manual");
});

test("createNetworkOffFetch allows IPv4 range and IPv6 loopback API harness requests", async () => {
  const calls: string[] = [];
  const guardedFetch = createNetworkOffFetch({
    env: { MINNEX_DISABLE_NETWORK: "1" },
    fetch: async (input: string): Promise<FetchResponseLike> => {
      calls.push(input);
      return okJsonResponse({ ok: true });
    },
  });

  await guardedFetch("http://127.0.0.2:4378/api/app/jobs", { method: "GET", headers: {} });
  await guardedFetch("http://[::1]:4378/api/app/jobs", { method: "GET", headers: {} });
  assert.deepEqual(calls, ["http://127.0.0.2:4378/api/app/jobs", "http://[::1]:4378/api/app/jobs"]);
});

test("createNetworkOffFetch can block loopback when a test forbids every HTTP request", async () => {
  const guardedFetch = createNetworkOffFetch({
    env: { MINNEX_DISABLE_NETWORK: "1" },
    allowLoopback: false,
    fetch: async (): Promise<FetchResponseLike> => okJsonResponse({ ok: true }),
  });

  await assert.rejects(guardedFetch("http://localhost:4378/api/app/jobs", { method: "GET", headers: {} }), /Network request blocked/);
});

test("network guard keeps fixture-mode import setup on local sidecar runnable", async () => {
  const requests: { readonly input: string; readonly init: FetchRequestInit }[] = [];
  const corpusRoot = "/tmp/minnex-standard-corpus";
  const corpus = {
    profile: "standard" as const,
    root: corpusRoot,
    corpusRoot,
    cacheRoot: "/tmp/minnex-cache",
    manifestRoot: "/tmp/minnex-manifests",
    manifestPath: "/tmp/minnex-manifests/standard.manifest.json",
    statePath: "/tmp/minnex-standard-corpus/.setup-state.json",
    env: corpusTestEnvironment(corpusRoot),
    items: [],
    itemById: new Map(),
    setupCommand: [],
    setupStdout: "",
    setupStderr: "",
  };
  const guardedFetch = createNetworkOffFetch({
    env: corpus.env,
    fetch: async (input: string, init: FetchRequestInit): Promise<FetchResponseLike> => {
      requests.push({ input, init });
      return okJsonResponse({ jobId: "job-import-1", state: "creating", subtasks: [] });
    },
  });
  const client = new RestImportJobClient("http://127.0.0.1:4378", guardedFetch);
  const request = buildImportJobCreateRequest(corpus, standardImportProfile);

  const summary = await client.createImportJob(request, {
    corpus,
    env: corpus.env,
    traceId: "trace-network-guard",
    spanId: "span-network-guard",
  });

  assert.equal(summary.jobId, "job-import-1");
  assert.equal(requests.length, 1);
  assert.equal(requests[0].input, "http://127.0.0.1:4378/api/app/jobs");
  assert.equal(requests[0].init.headers["x-minnex-disable-network"], "1");
});

test("installNetworkOffGuard blocks global fetch and restores the original fetch", async () => {
  const originalFetch = globalThis.fetch;
  const installation = installNetworkOffGuard({ env: { MINNEX_DISABLE_NETWORK: "1" } });
  try {
    assert.equal(globalThis.fetch, installation.fetch);
    await assert.rejects(fetch("https://example.com/global-fetch", { method: "GET", headers: {} }), /Network request blocked/);
  } finally {
    installation.restore();
  }
  assert.equal(globalThis.fetch, originalFetch);
});

test("E2E preload blocks unwrapped global fetch when network is disabled", async () => {
  const result = spawnSync(
    process.execPath,
    [
      "--experimental-strip-types",
      "--import",
      "./tests/e2e/harness/network-setup.ts",
      "--input-type=module",
      "--eval",
      "const { default: assert } = await import('node:assert/strict'); await assert.rejects(fetch('https://example.com/e2e-preload-fetch', { method: 'GET', headers: {} }), /Network request blocked/);",
    ],
    {
      cwd: process.cwd(),
      env: { ...process.env, MINNEX_DISABLE_NETWORK: "1" },
      encoding: "utf-8",
    },
  );

  assert.equal(result.status, 0, result.stderr || result.stdout);
});

test("assertNetworkDisabled reports unset or disabled guard state", () => {
  assert.throws(() => assertNetworkDisabled({}), /got <unset>/);
  assert.throws(() => assertNetworkDisabled({ MINNEX_DISABLE_NETWORK: "0" }), /got 0/);
  assertNetworkDisabled({ MINNEX_DISABLE_NETWORK: "1" });
});

function okJsonResponse(payload: Readonly<Record<string, unknown>>): FetchResponseLike {
  return {
    ok: true,
    status: 200,
    statusText: "OK",
    async text() {
      return JSON.stringify(payload);
    },
  };
}
