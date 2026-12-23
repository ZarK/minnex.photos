declare const process: {
  env: Record<string, string | undefined>;
  execPath: string;
  platform: string;
  cwd(): string;
};

declare function fetch(
  input: string,
  init:
    | {
        method: "POST";
        headers: Readonly<Record<string, string>>;
        body: string;
        redirect?: "error" | "follow" | "manual";
      }
    | {
        method: "GET";
        headers: Readonly<Record<string, string>>;
        body?: never;
        redirect?: "error" | "follow" | "manual";
      },
): Promise<{
  readonly ok: boolean;
  readonly status: number;
  readonly statusText: string;
  text(): Promise<string>;
}>;

declare function setTimeout(callback: () => void, ms: number): unknown;
declare function clearTimeout(timer: unknown): void;

declare interface AbortSignal {
  readonly aborted: boolean;
  addEventListener(event: "abort", listener: () => void, options?: { readonly once?: boolean }): void;
  removeEventListener(event: "abort", listener: () => void): void;
}

declare module "node:assert/strict" {
  interface AssertStrict {
    deepEqual(actual: unknown, expected: unknown, message?: string): void;
    equal(actual: unknown, expected: unknown, message?: string): void;
    ok(value: unknown, message?: string): void;
    rejects(block: Promise<unknown>, expected: RegExp | ((error: unknown) => boolean), message?: string): Promise<void>;
    throws(block: () => unknown, expected: RegExp, message?: string): void;
  }

  const assert: AssertStrict;
  export default assert;
}

declare module "node:child_process" {
  interface StreamReader {
    setEncoding(encoding: string): void;
    on(event: "data", listener: (chunk: string) => void): void;
  }

  interface SpawnedProcess {
    stdout: StreamReader;
    stderr: StreamReader;
    readonly killed: boolean;
    readonly exitCode: number | null;
    kill(): boolean;
    on(event: "error", listener: (error: Error) => void): void;
    on(event: "close", listener: (code: number | null) => void): void;
  }

  export function spawn(
    command: string,
    args: readonly string[],
    options: {
      cwd: string;
      env: Record<string, string | undefined>;
      stdio: readonly string[];
    },
  ): SpawnedProcess;

  interface SpawnSyncResult {
    readonly status: number | null;
    readonly stdout: string;
    readonly stderr: string;
  }

  export function spawnSync(
    command: string,
    args: readonly string[],
    options: {
      cwd: string;
      env: Record<string, string | undefined>;
      encoding: "utf-8";
    },
  ): SpawnSyncResult;
}

declare module "node:crypto" {
  interface Hash {
    update(data: Uint8Array | string): Hash;
    digest(encoding: "hex"): string;
  }

  export function createHash(algorithm: "sha256"): Hash;
}

declare module "node:fs" {
  export function copyFileSync(source: string, destination: string): void;
  export function createReadStream(path: string): AsyncIterable<Uint8Array>;
  export function existsSync(path: string): boolean;
  export function mkdirSync(path: string, options: { recursive: boolean }): string | undefined;
  export function mkdtempSync(prefix: string): string;
  export function readdirSync(path: string, options: { withFileTypes: true }): Array<{ name: string; isDirectory(): boolean; isFile(): boolean }>;
  export function readFileSync(path: string, encoding: "utf-8"): string;
  export function readFileSync(path: string): Uint8Array;
  export function realpathSync(path: string): string;
  export function rmSync(path: string, options: { recursive: boolean; force: boolean }): void;
  export function statSync(path: string): { size: number; mtimeMs: number };
  export function writeFileSync(path: string, data: string, encoding: "utf-8"): void;
}

declare module "node:os" {
  export function tmpdir(): string;
}

declare module "node:path" {
  export function basename(path: string): string;
  export function dirname(path: string): string;
  export function isAbsolute(path: string): boolean;
  export function join(...paths: readonly string[]): string;
  export function resolve(...paths: readonly string[]): string;
}

declare module "node:test" {
  export default function test(name: string, fn: () => void | Promise<void>): void;
}

declare module "node:url" {
  export function fileURLToPath(url: string): string;
}
