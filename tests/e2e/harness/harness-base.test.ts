import assert from "node:assert/strict";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

import { corpusTestEnvironment, type CorpusHandle } from "./corpus-helper.ts";
import {
  ApiHarness,
  E2EHarnessBase,
  RestLibraryQueryClient,
  assertStableItemId,
  type HarnessSidecarController,
  type LibraryQuery,
  type LibraryQueryClientContext,
} from "./harness-base.ts";
import { ImportJobSetupError, standardImportProfile, type FetchRequestInit, type FetchResponseLike } from "./import-helper.ts";

test("E2EHarnessBase starts with the corpus offline environment and stops sidecars", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-harness-base-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const calls: string[] = [];
    const sidecar: HarnessSidecarController = {
      start(context) {
        calls.push(`start:${context.env.MINNEX_LIBRARY_SOURCE_ROOT}`);
        return {
          apiBaseUrl: "http://127.0.0.1:4378",
          stop() {
            calls.push("stop");
          },
        };
      },
    };
    const harness = new E2EHarnessBase({ corpus, sidecar, installNetworkGuard: false });

    await harness.start();
    assert.equal(harness.apiBaseUrl, "http://127.0.0.1:4378");
    assert.deepEqual(harness.requestContext("trace-base", "span-base"), { env: corpus.env, traceId: "trace-base", spanId: "span-base" });
    await harness.stop();
    assert.deepEqual(calls, [`start:${corpus.root}`, "stop"]);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("E2EHarnessBase restores the network guard when sidecar startup fails", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-harness-start-fails-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const originalFetch = globalThis.fetch;
    const sidecar: HarnessSidecarController = {
      async start() {
        throw new Error("sidecar failed to start");
      },
    };
    const harness = new E2EHarnessBase({ corpus, sidecar });

    await assert.rejects(harness.start(), /sidecar failed to start/);
    assert.equal(globalThis.fetch, originalFetch);
    assert.equal(harness.apiBaseUrl, undefined);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("E2EHarnessBase keeps overlapping harness network guards installed until the last stop", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-harness-overlap-"));
  let firstHarness: E2EHarnessBase | undefined;
  let secondHarness: E2EHarnessBase | undefined;
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const originalFetch = globalThis.fetch;
    firstHarness = new E2EHarnessBase({ corpus });
    secondHarness = new E2EHarnessBase({ corpus });

    await firstHarness.start();
    const guardedFetch = globalThis.fetch;
    await secondHarness.start();
    assert.equal(globalThis.fetch, guardedFetch);

    await firstHarness.stop();
    assert.equal(globalThis.fetch, guardedFetch);
    await secondHarness.stop();
    assert.equal(globalThis.fetch, originalFetch);
  } finally {
    await secondHarness?.stop();
    await firstHarness?.stop();
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("E2EHarnessBase rejects overlapping network guards with incompatible options", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-harness-overlap-options-"));
  let firstHarness: E2EHarnessBase | undefined;
  let secondHarness: E2EHarnessBase | undefined;
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    firstHarness = new E2EHarnessBase({ corpus, networkGuard: { allowLoopback: true } });
    secondHarness = new E2EHarnessBase({ corpus, networkGuard: { allowLoopback: false } });

    await firstHarness.start();
    const guardedFetch = globalThis.fetch;
    await assert.rejects(secondHarness.start(), /same guard options/);
    assert.equal(globalThis.fetch, guardedFetch);
  } finally {
    await secondHarness?.stop();
    await firstHarness?.stop();
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("ApiHarness composes REST import, wait, and library query clients", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-api-harness-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const requests: { readonly input: string; readonly init: FetchRequestInit }[] = [];
    const fetch = async (input: string, init: FetchRequestInit): Promise<FetchResponseLike> => {
      requests.push({ input, init });
      if (input.endsWith("/api/app/jobs") && init.method === "POST") {
        return okJsonResponse({ jobId: "job-api-1", state: "creating", subtasks: [{ subtaskId: "st-1", stageId: "discovery", state: "pending" }] });
      }
      if (input.endsWith("/api/app/jobs/job-api-1") && init.method === "GET") {
        return okJsonResponse({ jobId: "job-api-1", state: "completed", total_items: corpus.items.length, completed_items: corpus.items.length });
      }
      if (input.endsWith("/api/app/library/query") && init.method === "POST") {
        return okJsonResponse({
          total_estimate: 1,
          items: [{ virtual_media_id: corpus.items[0].id, source: "manifest" }],
          next_cursor: null,
          cache_stale_hint: false,
        });
      }
      return { ok: false, status: 404, statusText: "Not Found", async text() { return JSON.stringify({ error: "unexpected request" }); } };
    };
    const harness = new ApiHarness({ corpus, apiBaseUrl: "http://127.0.0.1:4378/", fetch, installNetworkGuard: false });
    const libraryQuery: LibraryQuery = { filters: [{ field: "virtual_media_id", op: "in", values: [corpus.items[0].id] }], limit: 1 };

    const handle = await harness.setupImportJob(standardImportProfile, { traceId: "trace-api-import", spanId: "span-api-import" });
    const summary = await harness.waitForJob(handle.jobId, "completed", { traceId: "trace-api-wait", spanId: "span-api-wait", timeoutMs: 1_000, pollIntervalMs: 1 });
    const result = await harness.queryLibrary(libraryQuery, { traceId: "trace-api-query", spanId: "span-api-query" });

    assert.equal(handle.jobId, "job-api-1");
    assert.equal(summary.completed_items, corpus.items.length);
    assert.deepEqual(result.items.map((item) => item.virtualMediaId), [corpus.items[0].id]);
    assert.deepEqual(parseRequestBody(requests[2].init), { query: libraryQuery });
    assert.equal(requests[0].init.headers["x-minnex-disable-network"], "1");
    assert.equal(requests[0].init.headers["x-trace-id"], "trace-api-import");
    assert.equal(requests[1].init.headers["x-trace-id"], "trace-api-wait");
    assert.equal(requests[2].init.headers["x-trace-id"], "trace-api-query");
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("ApiHarness uses the sidecar API base URL when no URL is configured", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-api-harness-sidecar-"));
  let harness: ApiHarness | undefined;
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const requests: { readonly input: string; readonly init: FetchRequestInit }[] = [];
    const sidecar: HarnessSidecarController = {
      start() {
        return {
          apiBaseUrl: "http://127.0.0.1:4999",
          stop() {},
        };
      },
    };
    const fetch = async (input: string, init: FetchRequestInit): Promise<FetchResponseLike> => {
      requests.push({ input, init });
      return okJsonResponse({ total_estimate: 0, items: [], next_cursor: null, cache_stale_hint: false });
    };
    harness = new ApiHarness({ corpus, sidecar, fetch, installNetworkGuard: false });

    await harness.start();
    await harness.queryLibrary({ limit: 1 }, { traceId: "trace-sidecar-query", spanId: "span-sidecar-query" });

    assert.equal(requests[0].input, "http://127.0.0.1:4999/api/app/library/query");
    assert.deepEqual(parseRequestBody(requests[0].init), { query: { limit: 1 } });
  } finally {
    await harness?.stop();
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("ApiHarness reports missing API configuration before import setup falls through", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-api-harness-missing-url-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const harness = new ApiHarness({ corpus, installNetworkGuard: false });

    await assert.rejects(harness.setupImportJob(standardImportProfile), /ApiHarness requires an API base URL, started sidecar, or injected client/);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("library query item ids must be stable lowercase suffixes", () => {
  assert.doesNotThrow(() => assertStableItemId("std_img_0001"));
  assert.doesNotThrow(() => assertStableItemId("sim-holidays_012"));
  assert.throws(() => assertStableItemId("Std Img 1"), /Stable item ids/);
  assert.throws(() => assertStableItemId("row.1"), /Stable item ids/);
});

test("RestLibraryQueryClient validates responses and offline headers", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-library-client-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const requests: { readonly input: string; readonly init: FetchRequestInit }[] = [];
    const fetch = async (input: string, init: FetchRequestInit): Promise<FetchResponseLike> => {
      requests.push({ input, init });
      return okJsonResponse({ total_estimate: 1, items: [{ virtual_media_id: "vm-1", display_name: "Loading" }], next_cursor: "cursor-2", cache_stale_hint: false });
    };
    const client = new RestLibraryQueryClient("http://127.0.0.1:4378/", fetch);
    const context: LibraryQueryClientContext = { corpus, env: corpus.env, traceId: "trace-library", spanId: "span-library" };
    const query: LibraryQuery = { filters: [{ field: "media_type", op: "eq", values: ["image"] }], limit: 5, cursor: null };

    const result = await client.queryLibrary(query, context);

    assert.equal(result.items[0].virtualMediaId, "vm-1");
    assert.deepEqual(result.items[0].fields, { display_name: "Loading" });
    assert.equal(result.nextCursor, "cursor-2");
    assert.equal(requests[0].input, "http://127.0.0.1:4378/api/app/library/query");
    assert.deepEqual(parseRequestBody(requests[0].init), { query });
    assert.equal(requests[0].init.headers["x-minnex-testdata-root"], corpus.root);
    assert.equal(requests[0].init.headers["x-trace-id"], "trace-library");
    await assert.rejects(client.queryLibrary({ filters: [{ field: "media_type", op: "eq", values: ["image"] }], limit: 0 }, context), /Library query limit/);
    await assert.rejects(client.queryLibrary(JSON.parse("null"), context), /Library query must be a JSON object/);
    await assert.rejects(client.queryLibrary(JSON.parse('{"filters":[null]}'), context), /Library query filters\[0\] must be a JSON object/);
    await assert.rejects(client.queryLibrary(JSON.parse('{"filters":[{"field":"media_type","op":"contains","values":["image"]}]}'), context), /filters\[0\]\.op/);
    await assert.rejects(client.queryLibrary(JSON.parse('{"sort":{"field":"captured_at","direction":"sideways","nulls":"last"}}'), context), /sort\.direction/);
    await assert.rejects(client.queryLibrary(JSON.parse('{"scope":{"duplicateScope":"everything"}}'), context), /scope\.duplicateScope/);
    const invalidPayload = { total: 1, items: [] };
    const invalidClient = new RestLibraryQueryClient("http://127.0.0.1:4378/", async () => okJsonResponse(invalidPayload));
    await assert.rejects(
      invalidClient.queryLibrary(query, context),
      (error: unknown) => {
        if (!(error instanceof ImportJobSetupError)) {
          return false;
        }
        assert.equal(error.responseBody, JSON.stringify(invalidPayload));
        return true;
      },
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("harness constructors fail closed when the corpus environment is not offline", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-invalid-harness-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    Object.defineProperty(corpus.env, "MINNEX_DISABLE_NETWORK", { value: "0" });

    assert.throws(() => new ApiHarness({ corpus, apiBaseUrl: "http://127.0.0.1:4378" }), /MINNEX_DISABLE_NETWORK=1/);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

function makeCorpusHandle(root: string): CorpusHandle {
  const corpusRoot = join(root, "standard");
  const env = corpusTestEnvironment(corpusRoot);
  const item = {
    id: "commons_loading_16px_gif",
    relativePath: "photos/commons_loading_16px.gif",
    sha256: "43a526a07a078d736e5c9d67d8479dd54072b7e5c6ddd2cd466f86a086e49ef5",
    byteSize: 1234,
  };
  return {
    profile: "standard",
    root: corpusRoot,
    corpusRoot: root,
    cacheRoot: join(root, "cache"),
    manifestRoot: join(root, "manifests"),
    manifestPath: join(root, "manifests", "standard.manifest.json"),
    groupManifestPath: join(root, "manifests", "standard.groups.json"),
    statePath: join(corpusRoot, ".setup-state.json"),
    env,
    items: [item],
    itemById: new Map([[item.id, item]]),
    setupCommand: [],
    setupStdout: "",
    setupStderr: "",
  };
}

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

function parseRequestBody(init: FetchRequestInit): unknown {
  if (init.method !== "POST") {
    throw new Error(`Expected POST request, got ${init.method}`);
  }
  return JSON.parse(init.body);
}
