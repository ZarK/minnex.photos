// "People you don’t know": every face set aside, the ones the user set aside and the ones set aside because they
// look like them. Nobody is asked about these faces. Choose the ones that are known after all and ask about them
// again, or say who they are. An answered face changes in place; the others keep their place. People's faces and
// animals' faces are named apart: selecting a face of another kind (or species) than those selected starts a new
// selection; each selection of animals' faces can be named as any pet, and a new name for them is a new pet of their species.
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { readAll } from "../engine/people.mjs";
import { createSetAside } from "../engine/people-set-aside.mjs";
import { createFaceGrid } from "./face-grid.mjs";
import { FACE_UNDO } from "./faces-model.mjs";
import { lookAt } from "./look.mjs";
import { reasonsText } from "./model.mjs";
import { chosenId, mountPicker } from "./picker.mjs";
import { ASIDE_KINDS, asideMeta, asideTile, faceSet, targetText } from "./set-aside-model.mjs";

const CANDIDATE_FACES = 300;
const plural = (n, one, many) => `${fmt(n)} ${n === 1 ? one : many}`;

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {(changed: boolean) => void} options.onClosed  the sheet closed; `changed` says whether anything was answered
 */
export async function openSetAsideSheet({ env, onClosed }) {
	const { people, index, pictures } = env;
	const reader = createSetAside(env.context.engine.client);
	let changed = false;
	let closed = false;
	let busy = false;
	let grid = null;
	let picker = null;
	const modal = openModal({ title: "Ignored faces", className: "pp-sheet pp-aside-sheet", onClose: () => { closed = true; picker?.destroy(); grid?.destroy(); onClosed(changed); } });
	modal.body.innerHTML = '<p class="pp-wait">Loading faces…</p>';
	/** Every face of each kind. */
	const feeds = {};
	let counts = { you: 0, lookAlikes: 0 };
	const readKind = (key) => readAll(async (offset, limit) => {
		const answer = await reader.read(key, { offset, limit });
		counts = answer.counts;
		return { tiles: answer.tiles.map(asideTile), total: answer.page.total };
	});

	try {
		const [kinds] = await Promise.all([Promise.all(ASIDE_KINDS.map((kind) => readKind(kind.key))), index.ready()]);
		kinds.forEach((kind, at) => { feeds[ASIDE_KINDS[at].key] = kind.tiles; });
	} catch (error) {
		if (!closed) modal.body.innerHTML = `<p class="pp-wait">${esc(error.message)}</p>`;
		return;
	}
	if (closed) return;

	const tileOf = new Map(ASIDE_KINDS.flatMap((kind) => feeds[kind.key]).map((tile) => [tile.faceId, tile]));
	/**
	 * The faces selected as they were after the last change. The selection holds faces of one set only: a face of
	 * another set than those selected starts a new selection, added faces of another set than the selection's are left
	 * out, and faces of several sets selected at once with none before (Select all, a drag) keep the set of the first
	 * one shown.
	 */
	let selected = new Set();
	let mending = false;
	const setOf = (id) => faceSet(tileOf.get(id));
	function keepOneSet() {
		if (mending) return;
		const now = [...grid.chosen];
		if (new Set(now.map(setOf)).size > 1) {
			const added = now.filter((id) => !selected.has(id));
			const before = now.find((id) => selected.has(id));
			const last = added.at(-1);
			const fresh = before !== undefined && last !== undefined && setOf(last) !== setOf(before);
			const set = fresh ? setOf(last) : before !== undefined ? setOf(before) : setOf(grid.ids().find((id) => grid.chosen.has(id)));
			mending = true;
			grid.clear();
			grid.set((fresh ? added : now).filter((id) => setOf(id) === set), true);
			mending = false;
		}
		selected = new Set(grid.chosen);
	}
	/** The kind and species of the faces an answer is for, which the picker finds names of. */
	const named = () => tileOf.get(grid.targets()[0]?.faceId) ?? null;
	grid = createFaceGrid({ pictures, onChange: () => { keepOneSet(); paint(); }, onLook: (faceId) => lookAt({ env, grid, faceId }) });
	modal.setTitle("Ignored faces", asideMeta(counts));
	modal.body.innerHTML = `<div class="pp-work"><aside class="pp-side"><p class="pp-guide">These faces are ignored and won't be suggested again. Select any to restore or name them.</p>`
		+ `<p class="pp-keys">Click a face to select it. Shift-click selects everything in between. Drag across faces to select many.</p>`
		+ `<h4 class="pp-sub" data-else-title hidden>Or they are</h4><div class="pp-cands" data-cands></div><div class="pp-namebar"><span class="pp-nl">Someone else</span><div data-picker></div></div></aside>`
		+ `<div class="pp-main" data-main>${ASIDE_KINDS.filter((kind) => feeds[kind.key].length > 0).map((kind) => `<section><h4 class="pp-sub">${esc(kind.title)}</h4><div class="pp-faces">${feeds[kind.key].map((tile) => grid.tileHtml(tile)).join("")}</div></section>`).join("")}`
		+ `${ASIDE_KINDS.some((kind) => feeds[kind.key].length > 0) ? "" : '<p class="pp-wait">No ignored faces.</p>'}</div></div>`;
	modal.foot.innerHTML = `<span class="pp-count" data-target></span><button type="button" class="btn primary" data-act="again">Restore to review</button>`
		+ `<span class="spacer"></span><button type="button" class="linkbtn" data-act="clear">Clear selection</button><button type="button" class="linkbtn" data-act="all">Select all</button><button type="button" class="btn" data-act="close">Done</button>`;
	const $ = (selector) => modal.el.querySelector(selector);
	grid.bind($("[data-main]"), modal.body);

	function paint() {
		if (mending) return;
		const opened = grid.open();
		const open = opened.length;
		const chosen = grid.count;
		// Select all selects the open faces of the first one's set, the faces a name is for while nothing is selected.
		const first = opened[0] ? setOf(opened[0].faceId) : null;
		const all = opened.filter((tile) => setOf(tile.faceId) === first).length;
		$("[data-target]").textContent = targetText({ chosen, open });
		$("[data-act=again]").disabled = open === 0 || busy;
		$("[data-act=clear]").hidden = chosen === 0;
		$("[data-act=all]").hidden = chosen > 0 || all < 2;
		$("[data-act=all]").textContent = `Select all ${fmt(all)}`;
		showCandidates();
	}

	/** The faces an answer is for: the chosen ones, else every face that has no answer yet. */
	const targetIds = () => grid.targets().map((tile) => tile.faceId);

	async function answer(work, label, message, undo, pick = targetIds) {
		const ids = pick();
		if (ids.length === 0 || busy) return;
		busy = true;
		paint();
		try {
			const result = await work(ids);
			grid.answer(ids, label);
			changed = true;
			env.say(message(ids.length), async () => {
				await undo(result);
				if (!closed) grid.unanswer(ids);
				changed = true;
			}, FACE_UNDO);
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
		} finally {
			busy = false;
			if (!closed) paint();
		}
	}

	const again = () => answer((ids) => people.markKnown(ids), "Asked again", (n) => `${plural(n, "face", "faces")} will be asked about again`, (result) => people.undo(result.changeSetId));

	function name(choice) {
		const bundle = people.newGroup();
		const chip = choice.personId ? $(`[data-cands] [data-person="${CSS.escape(choice.personId)}"] b`)?.textContent : "";
		const label = choice.name ?? index.get(choice.personId)?.name ?? (chip || "them");
		return answer(async (ids) => {
			const personId = await chosenId(env, choice, named(), bundle);
			await people.assignFaces(ids, personId, { group: bundle });
			index.load();
			return bundle;
		}, label, (n) => `${plural(n, "face", "faces")} named ${label}`, async (group) => { await people.undoGroup(group); index.load(); }, sameSet);
	}

	/** The faces a name is for: those of the answer's faces that are of the same set as the first, as one name fits one set. */
	function sameSet() {
		const set = faceSet(named());
		return grid.targets().filter((tile) => faceSet(tileOf.get(tile.faceId)) === set).map((tile) => tile.faceId);
	}

	// Who they could be, worked out once for each set (people, cats, dogs) from its first faces, so the list does not
	// change under the pointer; the list shown is the one of the set of the faces an answer is for.
	const candidatesOf = new Map();
	let shownSet;
	function showCandidates() {
		const face = named();
		const set = face ? faceSet(face) : null;
		if (set === shownSet) return;
		shownSet = set;
		$("[data-else-title]").hidden = true;
		$("[data-cands]").innerHTML = "";
		if (set === null) return;
		if (!candidatesOf.has(set)) {
			const ids = [...tileOf.values()].filter((tile) => faceSet(tile) === set).slice(0, CANDIDATE_FACES).map((tile) => tile.faceId);
			candidatesOf.set(set, people.candidates(ids));
		}
		candidatesOf.get(set).then((result) => {
			if (closed || shownSet !== set) return;
			const names = index.firstNames();
			$("[data-else-title]").hidden = result.candidates.length === 0;
			$("[data-cands]").innerHTML = result.candidates.map((candidate) => `<button type="button" class="pp-cand" data-person="${esc(candidate.personId)}">${pictures.avatar(index.get(candidate.personId) ?? { name: candidate.name }, 1.75)}<span><b>${esc(candidate.name ?? "")}</b><small>${esc(reasonsText(candidate, names))}</small></span></button>`).join("");
		}).catch(() => {});
	}
	picker = mountPicker($("[data-picker]"), { index, pictures, label: "Who these faces are", placeholder: "Someone else…", onChoose: name, kind: () => named()?.kind ?? "person", species: () => named()?.species ?? null });

	modal.el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		if (button.dataset.person) name({ personId: button.dataset.person });
		else if (button.dataset.act === "again") again();
		else if (button.dataset.act === "clear") grid.clear();
		else if (button.dataset.act === "all") grid.selectAll();
		else if (button.dataset.act === "close") modal.close();
	});
	paint();
}
