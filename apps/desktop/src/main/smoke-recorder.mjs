import { appendFileSync, mkdirSync, writeFileSync } from "node:fs";
import path from "node:path";

/**
 * MINNEX_DESKTOP_SMOKE=<abs-dir> runs the packaged desktop shell in smoke-test mode:
 * records lifecycle events in events.jsonl, captures window.txt and window.png once the
 * first app page renders (HTTP 2xx and optional expected text), writes result.json,
 * shuts down the sidecar cleanly, and exits.
 */
export const SMOKE_ENV = "MINNEX_DESKTOP_SMOKE";
export const SMOKE_EXPECT_ENV = "MINNEX_DESKTOP_SMOKE_EXPECT";

export function smokeFolder(env = process.env) {
	const value = env?.[SMOKE_ENV];
	if (value === undefined || value === "") {
		return null;
	}
	if (!path.isAbsolute(value)) {
		throw new Error(`${SMOKE_ENV} must be an absolute path.`);
	}
	return value;
}

export function pageOutcome(status) {
	if (status === null || status === undefined) {
		return {
			ok: false,
			reason: "The first page loaded without an HTTP answer.",
		};
	}
	if (status >= 200 && status < 300) {
		return { ok: true, status };
	}
	return {
		ok: false,
		reason: `The first page answered HTTP ${status}.`,
		status,
	};
}

export function smokeEventLine(event, at = new Date()) {
	const plain = { at: at.toISOString() };
	for (const [key, value] of Object.entries(event ?? {})) {
		if (
			value === null ||
			["string", "number", "boolean"].includes(typeof value)
		) {
			plain[key] = value;
		} else if (key === "announcement" && typeof value === "object") {
			plain[key] = { app: value.app, url: value.url };
		}
	}
	return `${JSON.stringify(plain)}\n`;
}

export function createSmokeRecorder(folder, info, settings = {}) {
	mkdirSync(folder, { recursive: true });
	const started = Date.now();
	let finished = null;

	return {
		folder,
		event(event) {
			try {
				appendFileSync(
					path.join(folder, "events.jsonl"),
					smokeEventLine(event),
				);
			} catch {
				// Best-effort event trace; result.json is authoritative.
			}
		},
		finish(win, outcome) {
			if (finished !== null) {
				return finished;
			}
			finished = (async () => {
				const result = {
					...info,
					ok: Boolean(outcome?.ok),
					elapsedMs: Date.now() - started,
				};
				if (outcome?.status !== undefined && outcome?.status !== null) {
					result.status = outcome.status;
				}
				const fail = (reason) => {
					result.ok = false;
					result.reason = `${result.reason ? `${result.reason}; ` : ""}${reason}`;
				};
				if (!outcome?.ok) {
					fail(outcome?.reason || "Unknown startup failure.");
				}

				const destroyed =
					typeof win?.isDestroyed === "function" ? win.isDestroyed() : false;
				if (win && !destroyed) {
					try {
						const readText = async () =>
							String(
								await win.webContents.executeJavaScript(
									"document.body ? document.body.innerText : ''",
								),
							);
						let text = await readText();
						const expected = outcome?.ok ? settings.expect : undefined;
						if (expected) {
							const deadline = Date.now() + (settings.waitMs ?? 20_000);
							while (
								!text.includes(expected) &&
								Date.now() < deadline &&
								!(typeof win.isDestroyed === "function" && win.isDestroyed())
							) {
								await new Promise((resolveWait) =>
									setTimeout(resolveWait, 200),
								);
								text = await readText();
							}
							if (!text.includes(expected)) {
								fail(`The first page does not show "${expected}".`);
							}
						}
						writeFileSync(path.join(folder, "window.txt"), text, "utf8");
						result.title =
							typeof win.getTitle === "function" ? win.getTitle() : "";
						result.textLength = text.length;
						if (outcome?.ok && text.trim() === "") {
							fail("The first page shows no text.");
						}

						let picture = null;
						const maxAttempts = settings.captureAttempts ?? 5;
						for (let attempt = 1; picture === null; attempt += 1) {
							try {
								const image = await win.webContents.capturePage();
								picture = image.toPNG();
							} catch (error) {
								if (
									attempt >= maxAttempts ||
									(typeof win.isDestroyed === "function" && win.isDestroyed())
								) {
									throw error;
								}
								await new Promise((resolveWait) =>
									setTimeout(resolveWait, 500),
								);
							}
						}
						writeFileSync(path.join(folder, "window.png"), picture);
					} catch (error) {
						fail(
							`the window could not be captured: ${error instanceof Error ? error.message : String(error)}`,
						);
					}
				} else if (outcome?.ok) {
					fail("The window was gone before it could be captured.");
				}

				writeFileSync(
					path.join(folder, "result.json"),
					`${JSON.stringify(result, null, 2)}\n`,
					"utf8",
				);
				return result;
			})();
			return finished;
		},
	};
}
