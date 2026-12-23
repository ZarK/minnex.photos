import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import test from "node:test";

import { corpusTestEnvironment, type CorpusHandle } from "./corpus-helper.ts";
import {
  ImportJobSetupError,
  RestImportJobClient,
  buildImportJobCreateRequest,
  setupImportJob,
  standardImportProfile,
  standardResolutionImportProfile,
  type FetchRequestInit,
  type FetchResponseLike,
  type ImportJobClient,
  type ImportJobClientContext,
  type ImportJobCreateRequest,
} from "./import-helper.ts";

test("standard resolution import profile enables Discovery, Extract Metadata, and Resolve Metadata", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const request = buildImportJobCreateRequest(corpus, standardResolutionImportProfile);

    assert.equal(request.type, "import");
    assert.deepEqual(request.stages, [
      "discovery",
      "metadata_extraction",
      "resolve_metadata",
    ]);
    assert.equal(request.profile, "standard");
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("buildImportJobCreateRequest creates the file discovery import-job payload from a corpus handle", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile);

    assert.equal(request.type, "import");
    assert.equal(request.name, "Import — standard corpus");
    assert.deepEqual(request.stages, ["discovery"]);
    assert.deepEqual(request.gates, []);
    assert.equal(request.profile, "standard");
    assert.deepEqual(request.overrides, {});
    assert.deepEqual(request.job_params, {
      sourceFolders: [corpus.root],
      fileFilters: {
        minSize: 0,
        maxSize: null,
        excludePatterns: ["Thumbs.db", ".DS_Store", "*.tmp", "*.bak"],
      },
      scanOptions: {
        followSymlinks: true,
        includeHidden: false,
      },
    });
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("buildImportJobCreateRequest accepts normalized absolute source folders", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile, { sourceFolders: [`${corpus.root}/.`] });

    assert.deepEqual(request.job_params.sourceFolders, [corpus.root]);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("buildImportJobCreateRequest preserves duplicate normalized source folders", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile, { sourceFolders: [corpus.root, `${corpus.root}/.`] });

    assert.deepEqual(request.job_params.sourceFolders, [corpus.root, corpus.root]);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("buildImportJobCreateRequest rejects invalid source folders", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);

    assert.throws(
      () => buildImportJobCreateRequest(corpus, standardImportProfile, { sourceFolders: [] }),
      /Import source folders must include at least one folder/,
    );
    assert.throws(
      () => buildImportJobCreateRequest(corpus, standardImportProfile, { sourceFolders: ["relative/photos"] }),
      /Import source folder must be absolute: relative\/photos/,
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("buildImportJobCreateRequest rejects invalid file filters", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);

    assert.throws(
      () => buildImportJobCreateRequest(corpus, standardImportProfile, { fileFilters: { minSize: -1 } }),
      /Import file filter minSize must be a non-negative integer/,
    );
    assert.throws(
      () => buildImportJobCreateRequest(corpus, standardImportProfile, { fileFilters: { minSize: 100, maxSize: 50 } }),
      /Import file filter maxSize must be null or an integer greater than or equal to minSize/,
    );
    assert.throws(
      () => buildImportJobCreateRequest(corpus, standardImportProfile, { fileFilters: { excludePatterns: [""] } }),
      /Import file filter excludePatterns must be a non-empty string/,
    );
    assert.throws(
      () => buildImportJobCreateRequest(corpus, standardImportProfile, { fileFilters: { excludePatterns: ["   "] } }),
      /Import file filter excludePatterns must be a non-empty string/,
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("buildImportJobCreateRequest rejects blank pipeline profile values", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);

    assert.throws(
      () => buildImportJobCreateRequest(corpus, { ...standardImportProfile, id: "   " }),
      /Pipeline profile id must be a non-empty string/,
    );
    assert.throws(
      () => buildImportJobCreateRequest(corpus, { ...standardImportProfile, stages: ["discovery", "   "] }),
      /Pipeline profile stages must be a non-empty string/,
    );
    assert.throws(
      () => buildImportJobCreateRequest(corpus, { ...standardImportProfile, gates: ["   "] }),
      /Pipeline profile gates must be a non-empty string/,
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("buildImportJobCreateRequest rejects empty import job names", () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);

    assert.throws(
      () => buildImportJobCreateRequest(corpus, standardImportProfile, { jobName: "  " }),
      /Import job name must be a non-empty string/,
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("setupImportJob delegates creation through an injected client and returns a typed handle", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RecordingImportJobClient();
    const handle = await setupImportJob(corpus, standardImportProfile, { client, traceId: "trace-import-2", spanId: "span-import-2" });

    assert.equal(handle.jobId, "job-standard-1");
    assert.equal(handle.corpus, corpus);
    assert.equal(handle.env, corpus.env);
    assert.equal(client.requests.length, 1);
    assert.deepEqual(client.contexts[0].env, corpus.env);
    assert.equal(client.contexts[0].traceId, "trace-import-2");
    assert.equal(client.contexts[0].spanId, "span-import-2");
    assert.deepEqual(handle.correlation, { traceId: "trace-import-2", spanId: "span-import-2" });
    assert.deepEqual(client.requests[0].job_params.sourceFolders, [corpus.root]);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("setupImportJob validates import profiles before creating jobs", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RecordingImportJobClient();
    await assert.rejects(
      setupImportJob(corpus, { id: "metadata-only", stages: ["metadata_extraction"] }, { client }),
      /must include the discovery stage/,
    );
    assert.equal(client.requests.length, 0);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("setupImportJob requires a client or API base URL until the sidecar harness exists", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    await assert.rejects(setupImportJob(corpus, standardImportProfile), /requires either an ImportJobClient or apiBaseUrl/);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("setupImportJob rejects corpus handles that violate the offline environment contract", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const rootMismatchCorpus = makeCorpusHandle(join(tmpRoot, "root-mismatch"));
    const processingProfileCorpus = makeCorpusHandle(join(tmpRoot, "tool-mode"));
    const networkCorpus = makeCorpusHandle(join(tmpRoot, "network"));
    const client = new RecordingImportJobClient();

    Object.defineProperty(rootMismatchCorpus.env, "MINNEX_LIBRARY_SOURCE_ROOT", { value: join(rootMismatchCorpus.root, "other") });
    Object.defineProperty(processingProfileCorpus.env, "MINNEX_PROCESSING_PROFILE", { value: "real" });
    Object.defineProperty(networkCorpus.env, "MINNEX_DISABLE_NETWORK", { value: "0" });

    await assert.rejects(setupImportJob(rootMismatchCorpus, standardImportProfile, { client }), /Corpus environment root must match/);
    await assert.rejects(setupImportJob(processingProfileCorpus, standardImportProfile, { client }), /Corpus environment must use fixture mode/);
    await assert.rejects(setupImportJob(networkCorpus, standardImportProfile, { client }), /Corpus environment must disable network access/);
    assert.equal(client.requests.length, 0);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("RestImportJobClient posts to the jobs endpoint with offline harness headers", async () => {
  const requests: { readonly input: string; readonly init: FetchRequestInit }[] = [];
  const fetch = async (input: string, init: FetchRequestInit): Promise<FetchResponseLike> => {
    requests.push({ input, init });
    return {
      ok: true,
      status: 201,
      statusText: "Created",
      async text() {
        return JSON.stringify({
          jobId: "job-rest-1",
          state: "creating",
          dag: { nodes: [], edges: [] },
          subtasks: [{ subtaskId: "st-1", stageId: "discovery", state: "pending" }],
        });
      },
    };
  };
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RestImportJobClient("http://127.0.0.1:4378/", fetch);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile);
    const response = await client.createImportJob(request, { corpus, env: corpus.env, traceId: "trace-rest-1", spanId: "span-rest-1" });

    assert.equal(response.jobId, "job-rest-1");
    assert.equal(requests.length, 1);
    assert.equal(requests[0].input, "http://127.0.0.1:4378/api/app/jobs");
    assert.equal(requests[0].init.method, "POST");
    assert.equal(requests[0].init.headers["x-minnex-disable-network"], "1");
    assert.equal(requests[0].init.headers["x-minnex-tool-mode"], "offline-validation");
    assert.equal(requests[0].init.headers["x-minnex-testdata-root"], corpus.root);
    assert.equal(requests[0].init.headers["x-trace-id"], "trace-rest-1");
    assert.equal(requests[0].init.headers["x-span-id"], "span-rest-1");
    const body = requests[0].init.body;
    if (typeof body !== "string") {
      throw new Error("REST import job request body must be serialized JSON");
    }
    assert.deepEqual(JSON.parse(body), request);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("RestImportJobClient validates the API base URL during construction", () => {
  assert.throws(() => new RestImportJobClient(""), /must be a non-empty absolute HTTP\(S\) URL/);
  assert.throws(() => new RestImportJobClient("api/v1"), /must be a valid absolute HTTP\(S\) URL/);
  assert.throws(() => new RestImportJobClient("file:///tmp/minnex.sock"), /must use HTTP\(S\), got file:/);
});

test("RestImportJobClient reports API failures with response details", async () => {
  const fetch = async (): Promise<FetchResponseLike> => ({
    ok: false,
    status: 409,
    statusText: "Conflict",
    async text() {
      return JSON.stringify({ error: { code: "INVALID_STAGE", message: "missing stage" } });
    },
  });
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RestImportJobClient("http://127.0.0.1:4378", fetch);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile);

    await assert.rejects(
      client.createImportJob(request, { corpus, env: corpus.env, traceId: "trace-rest-error", spanId: "span-rest-error" }),
      (error: unknown) =>
        error instanceof ImportJobSetupError &&
        error.responseStatus === 409 &&
        error.responseBody === JSON.stringify({ error: { code: "INVALID_STAGE", message: "missing stage" } }),
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("RestImportJobClient wraps invalid successful JSON responses", async () => {
  const fetch = async (): Promise<FetchResponseLike> => ({
    ok: true,
    status: 200,
    statusText: "OK",
    async text() {
      return "<html>not json</html>";
    },
  });
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RestImportJobClient("http://127.0.0.1:4378", fetch);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile);

    await assert.rejects(
      client.createImportJob(request, { corpus, env: corpus.env, traceId: "trace-invalid-json", spanId: "span-invalid-json" }),
      (error: unknown) =>
        error instanceof ImportJobSetupError &&
        /POST \/api\/app\/jobs response must be valid JSON/.test(error.message) &&
        error.request === request &&
        error.responseStatus === 200 &&
        error.responseBody === "<html>not json</html>",
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("RestImportJobClient wraps successful response schema mismatches with request details", async () => {
  const responseBody = JSON.stringify({ jobId: "job-missing-state" });
  const fetch = async (): Promise<FetchResponseLike> => ({
    ok: true,
    status: 202,
    statusText: "Accepted",
    async text() {
      return responseBody;
    },
  });
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RestImportJobClient("http://127.0.0.1:4378", fetch);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile);

    await assert.rejects(
      client.createImportJob(request, { corpus, env: corpus.env, traceId: "trace-schema-mismatch", spanId: "span-schema-mismatch" }),
      (error: unknown) =>
        error instanceof ImportJobSetupError &&
        /POST \/api\/app\/jobs response.state must be a non-empty string/.test(error.message) &&
        error.request === request &&
        error.responseStatus === 202 &&
        error.responseBody === responseBody,
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("RestImportJobClient rejects blank response identifiers", async () => {
  const responseBody = JSON.stringify({ jobId: "   ", state: "creating" });
  const fetch = async (): Promise<FetchResponseLike> => ({
    ok: true,
    status: 202,
    statusText: "Accepted",
    async text() {
      return responseBody;
    },
  });
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RestImportJobClient("http://127.0.0.1:4378", fetch);
    const request = buildImportJobCreateRequest(corpus, standardImportProfile);

    await assert.rejects(
      client.createImportJob(request, { corpus, env: corpus.env, traceId: "trace-blank-response", spanId: "span-blank-response" }),
      (error: unknown) =>
        error instanceof ImportJobSetupError &&
        /POST \/api\/app\/jobs response.jobId must be a non-empty string/.test(error.message) &&
        error.request === request &&
        error.responseStatus === 202 &&
        error.responseBody === responseBody,
    );
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("setupImportJob generates deterministic correlation IDs when callers omit them", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RecordingImportJobClient();
    const handle = await setupImportJob(corpus, standardImportProfile, { client });

    assert.deepEqual(handle.correlation, {
      traceId: "e2e-standard-standard-import-job",
      spanId: "setup-import-job",
    });
    assert.equal(client.contexts[0].traceId, "e2e-standard-standard-import-job");
    assert.equal(client.contexts[0].spanId, "setup-import-job");
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test("setupImportJob rejects blank correlation IDs", async () => {
  const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-import-helper-"));
  try {
    const corpus = makeCorpusHandle(tmpRoot);
    const client = new RecordingImportJobClient();

    await assert.rejects(
      setupImportJob(corpus, standardImportProfile, { client, traceId: "   " }),
      /traceId must be a non-empty string/,
    );
    await assert.rejects(
      setupImportJob(corpus, standardImportProfile, { client, spanId: "   " }),
      /spanId must be a non-empty string/,
    );
    assert.equal(client.requests.length, 0);
  } finally {
    rmSync(tmpRoot, { recursive: true, force: true });
  }
});

class RecordingImportJobClient implements ImportJobClient {
  readonly requests: ImportJobCreateRequest[] = [];
  readonly contexts: ImportJobClientContext[] = [];

  async createImportJob(request: ImportJobCreateRequest, context: ImportJobClientContext) {
    this.requests.push(request);
    this.contexts.push(context);
    return {
      jobId: "job-standard-1",
      state: "creating" as const,
      dag: { nodes: [], edges: [] },
      subtasks: [{ subtaskId: "st-1", stageId: "discovery", state: "pending" }],
    };
  }
}

function makeCorpusHandle(root: string): CorpusHandle {
  const corpusRoot = join(root, "corpora");
  const corpusDir = join(corpusRoot, "standard");
  const cacheRoot = join(root, "cache");
  const manifestRoot = resolve("testdata/manifests");
  mkdirSync(corpusDir, { recursive: true });
  mkdirSync(cacheRoot, { recursive: true });
  const resolvedCorpusDir = realpathSync(corpusDir);

  return {
    profile: "standard",
    root: resolvedCorpusDir,
    corpusRoot: realpathSync(corpusRoot),
    cacheRoot,
    manifestRoot,
    manifestPath: resolve(manifestRoot, "standard.manifest.json"),
    groupManifestPath: resolve(manifestRoot, "standard.groups.json"),
    statePath: join(resolvedCorpusDir, ".setup-state.json"),
    env: corpusTestEnvironment(resolvedCorpusDir),
    items: [],
    itemById: new Map(),
    setupCommand: ["python3", "scripts/testdata/setup-testdata.py", "--profile", "standard"],
    setupStdout: "",
    setupStderr: "",
  };
}
