import { type FetchLike, type FetchRedirectMode, type FetchRequestInit, type FetchResponseLike } from "./import-helper.ts";

export interface NetworkOffGuardEnvironment {
  readonly MINNEX_DISABLE_NETWORK?: string;
}

export interface NetworkOffGuardOptions {
  readonly env?: NetworkOffGuardEnvironment;
  readonly allowLoopback?: boolean;
}

export interface CreateNetworkOffFetchOptions extends NetworkOffGuardOptions {
  readonly fetch: FetchLike;
}

export class NetworkOffGuardError extends Error {
  readonly url?: string;

  constructor(message: string, options: { readonly url?: string } = {}) {
    super(message);
    this.name = "NetworkOffGuardError";
    this.url = options.url;
  }
}

export interface InstalledNetworkOffGuard {
  readonly fetch: typeof globalThis.fetch;
  restore(): void;
}

const LOOPBACK_HOSTS: ReadonlySet<string> = new Set(["127.0.0.1", "::1", "localhost"]);
const NETWORK_GUARD_REDIRECT_MODE: FetchRedirectMode = "manual";

export async function assertNoNetworkDuringTest(options: NetworkOffGuardOptions = {}): Promise<void> {
  assertNetworkDisabled(options.env ?? process.env);
  const guardedFetch = createNetworkOffFetch({
    ...options,
    fetch: async () => {
      throw new Error("Guarded network probe unexpectedly reached the underlying fetch implementation");
    },
  });

  try {
    await guardedFetch("https://example.com/minnex-network-guard-probe", { method: "GET", headers: {} });
  } catch (error) {
    if (error instanceof NetworkOffGuardError) {
      return;
    }
    throw error;
  }

  throw new NetworkOffGuardError("Network-off guard did not block an external HTTP request");
}

export function createNetworkOffFetch(options: CreateNetworkOffFetchOptions): FetchLike {
  const env = options.env ?? process.env;
  const allowLoopback = options.allowLoopback ?? true;
  return async (input: string, init: FetchRequestInit): Promise<FetchResponseLike> => {
    assertNetworkDisabled(env);
    assertRequestAllowed(input, allowLoopback);
    return options.fetch(input, withManualRedirect(init));
  };
}

export function installNetworkOffGuard(options: NetworkOffGuardOptions = {}): InstalledNetworkOffGuard {
  const originalFetch = globalThis.fetch;
  const env = options.env ?? process.env;
  const allowLoopback = options.allowLoopback ?? true;
  const guardedFetch: typeof globalThis.fetch = async (input, init) => {
    assertNetworkDisabled(env);
    assertRequestAllowed(fetchInputUrl(input), allowLoopback);
    return originalFetch(input, { ...init, redirect: NETWORK_GUARD_REDIRECT_MODE });
  };
  globalThis.fetch = guardedFetch;
  return {
    fetch: guardedFetch,
    restore() {
      globalThis.fetch = originalFetch;
    },
  };
}

export function assertNetworkDisabled(env: NetworkOffGuardEnvironment = process.env): void {
  if (env.MINNEX_DISABLE_NETWORK !== "1") {
    throw new NetworkOffGuardError(`Network-off guard requires MINNEX_DISABLE_NETWORK=1, got ${env.MINNEX_DISABLE_NETWORK ?? "<unset>"}`);
  }
}

function assertRequestAllowed(input: string, allowLoopback: boolean): void {
  const url = parseUrl(input);
  if (url.protocol !== "http:" && url.protocol !== "https:") {
    return;
  }
  if (allowLoopback && isLoopbackHost(url.hostname)) {
    return;
  }

  throw new NetworkOffGuardError(`Network request blocked during fixture-mode test execution: ${url.href}`, { url: url.href });
}

function parseUrl(input: string): URL {
  try {
    return new URL(input);
  } catch (error) {
    const detail = error instanceof Error ? error.message : String(error);
    throw new NetworkOffGuardError(`Network-off guard requires absolute request URLs: ${detail}`, { url: input });
  }
}

function fetchInputUrl(input: string | URL | Request): string {
  if (typeof input === "string") {
    return input;
  }
  if (input instanceof URL) {
    return input.href;
  }
  return input.url;
}

function withManualRedirect(init: FetchRequestInit): FetchRequestInit {
  return { ...init, redirect: NETWORK_GUARD_REDIRECT_MODE };
}

function isLoopbackHost(hostname: string): boolean {
  const normalizedHost = hostname.toLowerCase().replace(/^\[(.*)]$/, "$1");
  return LOOPBACK_HOSTS.has(normalizedHost) || isIpv4Loopback(normalizedHost);
}

function isIpv4Loopback(hostname: string): boolean {
  const octets = hostname.split(".");
  if (octets.length !== 4 || octets[0] !== "127") {
    return false;
  }
  return octets.every((octet) => /^\d+$/.test(octet) && Number(octet) >= 0 && Number(octet) <= 255);
}
