// The steps of one job as the engine planned them (GET /jobs/{id}: its resolved DAG and its subtasks): the columns
// the steps run in, left to right, each column top to bottom in the order its steps go first; the links between them
// (a step needs a field another makes, or uses it when it is there); the chain of a step (every step before it that it
// waits on, every step after it that waits on it); and how far each step is, in the words of the map. The columns are
// the engine's own tiers, never worked out here, so the map and the engine cannot disagree.
import { fmt } from "../ui/format.mjs";

/** What kind of work a step is, by the engine's execution class: its colour on the map and its words. */
export const KINDS = {
	"streaming-item-worker": { key: "photo", word: "Per item" },
	"model-bound-batch": { key: "model", word: "AI model" },
	"provider-bound": { key: "lookup", word: "Lookup" },
	"convergence-sweep": { key: "sweep", word: "Library pass" },
};

/** Why a step waits, by the engine's reason (turn, permit, threshold, upstream): its words on the map and in the panel. */
export const WAIT_WORDS = {
	turn: { word: "Queued", why: "Ready to run; waiting for an available worker slot." },
	permit: { word: "Waiting for compute", why: "Ready to run once compute capacity is free." },
	threshold: { word: "Batching", why: "Waiting for enough items to accumulate before running the next pass." },
	upstream: { word: "Waiting on upstream", why: "Waiting for earlier steps to produce input items." },
	picture_index: { word: "Waiting on visual index", why: "Waiting until existing library photos are indexed for visual matching." },
};

/** The states of a subtask that has ended. */
const ENDED = new Set(["completed", "completed_with_errors", "failed", "cancelled", "skipped"]);

const sweeps = (kind) => kind === "convergence-sweep";

/**
 * The steps of a job, from its resolved DAG and its subtasks.
 * @param {{ resolvedDag?: object, subtasks?: object[] }} job
 * @returns {{ steps: Map<string, { id: string, name: string, kind: string, column: number, row: number, subtask: object | null }>,
 *   columns: string[][], edges: { from: string, to: string, field: string, needs: boolean }[], key: string }}
 *   `key` names the shape (the steps and links), which changes only when the job's plan does.
 */
export function pipelineOf(job) {
	const dag = job?.resolvedDag ?? {};
	const nodes = new Map((dag.nodes ?? []).map((node) => [node.stageId, node]));
	const subtasks = new Map((job?.subtasks ?? []).map((subtask) => [subtask.stageId, subtask]));
	// The engine lists each tier's steps in the order they go first (by priority, then id).
	const columns = [...(dag.tiers ?? [])].sort((a, b) => a.index - b.index)
		.map((tier) => tier.stageIds.filter((id) => nodes.has(id)))
		.filter((column) => column.length > 0);
	const steps = new Map();
	columns.forEach((column, at) => column.forEach((id, row) => {
		const node = nodes.get(id);
		steps.set(id, { id, name: node.displayName || id, kind: node.executionClass, column: at, row, subtask: subtasks.get(id) ?? null });
	}));
	const edges = (dag.edges ?? [])
		.filter((edge) => steps.has(edge.fromStageId) && steps.has(edge.toStageId))
		.map((edge) => ({ from: edge.fromStageId, to: edge.toStageId, field: edge.fieldName, needs: edge.dependencyType !== "optional-gate" }));
	const key = columns.map((column) => column.join(",")).join("|") + "#" + edges.map((edge) => `${edge.from}>${edge.to}:${edge.field}`).join(",");
	return { steps, columns, edges, key };
}

/**
 * The chain of a step: every step before it that it waits on, and every step after it that waits on it, over both
 * kinds of link (what it needs, and what it uses when it is there).
 * @returns {{ before: Set<string>, after: Set<string> }}
 */
export function chainOf(pipeline, id) {
	const walk = (start, next) => {
		const seen = new Set();
		const stack = [start];
		while (stack.length > 0) {
			const at = stack.pop();
			for (const other of next(at)) {
				if (seen.has(other)) continue;
				seen.add(other);
				stack.push(other);
			}
		}
		return seen;
	};
	return {
		before: walk(id, (at) => pipeline.edges.filter((edge) => edge.to === at).map((edge) => edge.from)),
		after: walk(id, (at) => pipeline.edges.filter((edge) => edge.from === at).map((edge) => edge.to)),
	};
}

/**
 * How far a step is, in the words of the map.
 * - A step over each photo is measured against everything the job has to do (its files, or its photos), not against
 *   what has reached the step so far, which would say it is nearly done while most of the import has not reached it.
 * - A step over the whole library works in passes: it says whether it works or why it waits, with no share.
 * - A step that waits says why, as the engine tells it.
 * @param {{ kind: string, subtask: object | null }} step
 * @param {{ total: number }} job  `total`: the files or photos of the job
 * @returns {{ tone: "done" | "working" | "waiting" | "stalled" | "paused" | "stopped" | "failed" | "none", word: string, share: number | null }}
 */
export function stepStatus(step, { total }) {
	const subtask = step.subtask;
	if (!subtask) return { tone: "none", word: "Not part of this run", share: null };
	const counts = subtask.counts ?? {};
	const completed = counts.completed ?? 0;
	const failed = counts.failed ?? 0;
	const blocked = counts.blocked ?? 0;
	const perPhoto = !sweeps(step.kind);
	const of = Math.max(total, counts.total ?? 0);
	const share = perPhoto && of > 0 ? Math.min(1, completed / of) : null;
	switch (subtask.state) {
		case "completed":
		case "completed_with_errors":
			return { tone: "done", word: failed > 0 ? `Done · ${fmt(failed)} failed` : blocked > 0 ? `Done · ${fmt(blocked)} left out` : "Done", share: 1 };
		case "failed":
			return { tone: "failed", word: "Failed", share };
		case "cancelled":
		case "skipped":
			return { tone: "stopped", word: "Stopped", share };
		case "paused":
			return { tone: "paused", word: "Paused", share };
		default:
			break;
	}
	const ready = counts.ready ?? 0;
	const reason = WAIT_WORDS[subtask.waiting];
	if (subtask.waiting === "turn") return { tone: "stalled", word: ready > 0 ? `${reason.word} · ${fmt(ready)} ready` : reason.word, share };
	if (subtask.waiting === "threshold") return { tone: "waiting", word: ready > 0 ? `${reason.word} · ${fmt(ready)} ready` : reason.word, share };
	if (reason) return { tone: "waiting", word: reason.word, share };
	if (subtask.state !== "running") return { tone: "waiting", word: "Not started", share };
	if (perPhoto) return { tone: "working", word: `Working · ${Math.floor((share ?? 0) * 100)}%`, share };
	const inProgress = (counts.active ?? 0) + (counts.queued ?? 0);
	return { tone: "working", word: inProgress > 0 ? `Working · ${fmt(inProgress)} in progress` : "Working", share: null };
}

/** A time in words: "14:05" today, "2 October, 14:05" on another day. */
function timeText(iso, now) {
	const date = new Date(iso);
	const time = date.toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" });
	return date.toDateString() === new Date(now).toDateString() ? time : `${date.toLocaleDateString("en-GB", { day: "numeric", month: "long" })}, ${time}`;
}

/**
 * What the panel of a step tells about how far it is: its counts (against the job for a step over each photo), what
 * it has ready and in progress, what failed or was left out and why, why it waits, and when it started and ended.
 * @param {{ kind: string, subtask: object | null }} step
 * @param {{ total: number, unit: string }} job  `unit`: what the job's items are ("files", "photos")
 * @returns {string[]}  plain text lines, the first the step's state
 */
export function stepLines(step, { total, unit }, now = Date.now()) {
	const status = stepStatus(step, { total });
	const subtask = step.subtask;
	if (!subtask) return [status.word, "This run of the job does not have this step."];
	const counts = subtask.counts ?? {};
	const lines = [status.word];
	const done = counts.completed ?? 0;
	const arrived = counts.total ?? 0;
	const amounts = [sweeps(step.kind) ? `${fmt(done)} ${unit} done` : `${fmt(done)} of ${fmt(Math.max(total, arrived))} ${unit} done`];
	if (!sweeps(step.kind) && arrived < total && !ENDED.has(subtask.state)) amounts.push(`${fmt(arrived)} reached it`);
	if (counts.ready) amounts.push(`${fmt(counts.ready)} ready`);
	const inProgress = (counts.active ?? 0) + (counts.queued ?? 0);
	if (inProgress) amounts.push(`${fmt(inProgress)} in progress`);
	if (counts.failed) amounts.push(`${fmt(counts.failed)} failed`);
	if (counts.blocked) amounts.push(`${fmt(counts.blocked)} left out`);
	lines.push(amounts.join(" · "));
	const reasons = Object.entries(subtask.blockedReasons ?? {}).filter(([, n]) => n > 0);
	if (reasons.length > 0) lines.push(`Left out: ${reasons.map(([why, n]) => `${why} (${fmt(n)})`).join(", ")}`);
	if (!ENDED.has(subtask.state) && WAIT_WORDS[subtask.waiting]) lines.push(WAIT_WORDS[subtask.waiting].why);
	if (subtask.startedAt) lines.push(`Started ${timeText(subtask.startedAt, now)}${subtask.completedAt ? `, ended ${timeText(subtask.completedAt, now)}` : ""}`);
	else if (!ENDED.has(subtask.state)) lines.push("Not started yet");
	return lines;
}

/**
 * What the map says about the job as a whole: how many steps, columns and links it has (a link joins two steps,
 * however many fields go between them, as the map draws it), how many work over the whole library, and the step order
 * it started with.
 * @param {object} job  with `type` and `peerPriorityOverrides`
 */
export function pipelineFacts(pipeline, job) {
	const steps = [...pipeline.steps.values()];
	const whole = steps.filter((step) => sweeps(step.kind)).length;
	const links = new Set(pipeline.edges.map((edge) => `${edge.from}>${edge.to}`)).size;
	const what = job.type === "import" ? "This import" : "This job";
	return {
		counts: [`${fmt(steps.length)} ${steps.length === 1 ? "step" : "steps"}`, `${fmt(pipeline.columns.length)} ${pipeline.columns.length === 1 ? "column" : "columns"}`, `${fmt(links)} ${links === 1 ? "link" : "links"}`, ...(whole > 0 ? [`${fmt(whole)} over the whole library`] : [])].join(" · "),
		order: Object.keys(job.peerPriorityOverrides ?? {}).length > 0 ? `${what} started with your step order.` : `${what} started with the standard step order.`,
	};
}

/** The heading of a column: the first column starts, each later one runs after the one before it. */
export const columnName = (at) => (at === 0 ? "Starts" : `After ${at}`);
