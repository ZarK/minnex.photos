// "Your family" on the People page: the family tree around you (dashed lines are only suggested; choose the ? on
// one to answer it), birthdays and memorials coming up, who has no birthday yet, and what the links you added
// suggest, a card per person. Nothing needs to be known: without you, or with nobody linked, the part is quiet.
import { esc, fmt } from "../ui/format.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { withBasePath } from "../engine/base-path.mjs";
import { EngineError } from "../engine/client.mjs";
import { CALENDAR_SETTINGS } from "../engine/events-calendar.mjs";
import { groupBySubject, homeReason, layoutTree, PORTRAIT, NODE_WIDTH, reasonLine, sentence, upcomingDays, yearsSpan, yesNotice } from "./family-model.mjs";
import { createHouseholds, stayFromSuggestion } from "./households.mjs";
import { destroyHorizontalScrolls, syncHorizontalScroll } from "./hscroll.mjs";
import { lifeText, relName } from "./model.mjs";

const MISSING_SHOWN = 16;

/**
 * @param {import("./people-page.mjs").Env} env
 * @param {{ onCount?: (count: number) => void }} [options]
 */
export function createFamily(env, { onCount } = {}) {
	const { people, index, pictures } = env;
	const households = createHouseholds(people);
	const el = document.createElement("div");
	el.className = "pp-slot";
	let tree = null;
	let kin = [];
	let homes = [];
	let loaded = false;
	let popover = null;
	let rememberOnBirthday = true;
	let rememberOnDeathDay = false;
	/** The subjects of the cards as first drawn: an answer changes a card, it never moves it. */
	let held = [];
	/** The suggestion cards as last drawn, a card per person. */
	let cards = [];

	const me = () => index.all().find((person) => person.isMe)?.id ?? null;
	const who = () => ({
		me: me(),
		name: (id) => index.get(id)?.shortName || index.get(id)?.name || "Someone",
		sex: (id) => index.get(id)?.sex ?? null,
	});
	const words = (entry) => sentence(entry.a, entry.b, entry.kind, who());
	/** Someone the family page may show: known, and not hidden by the user. */
	const showable = (id) => Boolean(index.get(id)) && !index.get(id).hidden;

	async function load() {
		try {
			await index.ready();
			const settingsRead = typeof env.context?.engine?.intent?.settings === "function"
				? env.context.engine.intent.settings().catch(() => null)
				: Promise.resolve(null);
			const [treeAnswer, kinAnswer, homeAnswer, settingsAnswer] = await Promise.all([
				people.familyTree().catch((error) => {
					// Without you there is no tree; the rest still works.
					if (error instanceof EngineError && error.status === 404) return null;
					throw error;
				}),
				people.familySuggestions(),
				people.householdSuggestions(),
				settingsRead,
			]);
			if (settingsAnswer?.library) {
				rememberOnBirthday = settingsAnswer.library[CALENDAR_SETTINGS.rememberOnBirthday]?.value !== false;
				rememberOnDeathDay = settingsAnswer.library[CALENDAR_SETTINGS.rememberOnDeathDay]?.value === true;
			}
			tree = treeAnswer?.nodes?.length >= 2 ? treeAnswer : null;
			kin = kinAnswer.suggestions;
			homes = await households.withHomes(homeAnswer.suggestions);
			loaded = true;
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			return;
		}
		render();
	}

	// ---------- The tree ----------
	/** Relations that do not fit together: said above the tree, with the person page where they are fixed. */
	function conflictsHtml() {
		const conflicts = tree?.conflicts ?? [];
		if (!conflicts.length) return "";
		return `<div class="ft-conflicts"><p><b>Some relations do not fit together.</b> The tree leaves out the one most likely set by mistake.</p><ul>${conflicts.map((conflict) => {
			const first = conflict.links[0];
			const go = `/people/${encodeURIComponent(first.a)}?tab=about`;
			return `<li>${esc(words(first))}. <a href="${esc(withBasePath(go))}" data-go="${esc(go)}">Fix it on ${esc(who().name(first.a))}’s page</a></li>`;
		}).join("")}</ul></div>`;
	}

	function treeHtml() {
		if (!tree) return "";
		const layout = layoutTree(tree);
		const meId = me();
		const parts = { line: "", partner: "pt", sibling: "sb", suggested: "sug" };
		const paths = layout.paths.map((path) => `<path class="${parts[path.kind]}" d="${path.d}" vector-effect="non-scaling-stroke"/>`).join("");
		const nodes = layout.nodes.map((node) => {
			const person = index.get(node.id);
			if (!person || person.hidden) return "";
			const meta = [node.id === meId ? "you" : index.relationText(person).replace(/^Your /, "").toLowerCase(), ageShort(person)].filter(Boolean).join(" · ");
			const target = `/people/${encodeURIComponent(node.id)}?tab=about`;
			return `<a class="ft-node ${node.id === meId ? "me" : ""}" href="${esc(withBasePath(target))}" data-go="${esc(target)}" style="left:${node.x - NODE_WIDTH / 2}rem;top:${node.y}rem;width:${NODE_WIDTH}rem">${pictures.avatar(person, PORTRAIT)}<b>${esc(person.shortName || person.name)}</b><small>${esc(meta) || "&nbsp;"}</small></a>`;
		}).join("");
		const marks = layout.marks.map((mark) => {
			const entry = kin.find((item) => item.key === mark.key);
			if (!entry) return "";
			const text = `${words(entry)}?`;
			return `<span class="ft-q ${popover === mark.key ? "open" : ""}" style="left:${mark.x}rem;top:${mark.y}rem">${popover === mark.key
				? `<span class="ft-pop" role="dialog" aria-label="${esc(text)}"><b>${esc(text)}</b><span><button type="button" class="btn primary" data-kin-yes="${esc(entry.key)}">Yes</button><button type="button" class="btn" data-kin-no="${esc(entry.key)}">No</button></span></span>`
				: `<button type="button" data-pop="${esc(mark.key)}" aria-label="${esc(text)}" title="${esc(text)}">?</button>`}</span>`;
		}).join("");
		return `<div class="hscroll-wrap" data-key="ft-scroll"><div class="ft-wrap"><div class="ft" style="width:${layout.width}rem;height:${layout.height}rem"><svg viewBox="0 0 ${layout.width} ${layout.height}" width="${layout.width}rem" height="${layout.height}rem" aria-hidden="true">${paths}</svg>${nodes}${marks}</div></div></div>`;
	}

	/** Age as a short word under a name in the tree: 34, or 1948–2014. */
	function ageShort(person) {
		if (!person.born) return "";
		if (person.died) return `${person.born.slice(0, 4)}–${person.died.slice(0, 4)}`;
		const text = lifeText(person);
		return /^(?:about )?(\d+)/i.exec(text)?.[1] ?? "";
	}

	// ---------- Days to remember ----------
	function daysHtml() {
		if (!tree) return "";
		const inTree = new Set(tree.nodes.map((node) => node.personId));
		// A person the user hid has no day to remember here.
		const persons = index.all().filter((person) => !person.hidden && (inTree.has(person.id) || person.favourite || person.isMe));
		const soon = upcomingDays(persons, { rememberOnBirthday, rememberOnDeathDay });
		const missing = tree.nodes.map((node) => index.get(node.personId)).filter((person) => person && !person.hidden && !person.born);
		if (!soon.length && !missing.length) return "";
		return `<div class="fd">${soon.length ? `<div class="hscroll-wrap" data-key="fd-scroll"><div class="fd-list">${soon.map((item) => {
			const person = index.get(item.id);
			const target = `/people/${encodeURIComponent(item.id)}?tab=about`;
			return `<a class="fd-i" href="${esc(withBasePath(target))}" data-go="${esc(target)}">${pictures.avatar(person, 2.125)}<span><b>${esc(item.text)}</b><small>${esc(item.when)}</small></span></a>`;
		}).join("")}</div></div>` : '<p class="pp-note">No birthdays or anniversaries in the next two months.</p>'}`
			+ (missing.length ? `<div class="fd-miss"><span class="pp-note">No birthday yet:</span>${missing.slice(0, MISSING_SHOWN).map((person) => {
				const target = `/people/${encodeURIComponent(person.id)}?tab=about&focus=born`;
				return `<a class="fd-m" href="${esc(withBasePath(target))}" data-go="${esc(target)}" title="Add ${esc(person.shortName || person.name)}’s birthday">${pictures.avatar(person, 1.625)}${esc(person.shortName || person.name)}</a>`;
			}).join("")}</div>` : "")
			+ "</div>";
	}

	// ---------- What the links suggest ----------
	function cardsHtml() {
		const groups = groupBySubject(kin.filter((entry) => showable(entry.a) && showable(entry.b)), homes.filter((entry) => showable(entry.personId)), { held, nameOf: (id) => index.get(id)?.name ?? "" });
		held = groups.map((group) => group.id);
		cards = groups.filter((group) => index.get(group.id));
		if (!cards.length) return "";
		const total = cards.reduce((sum, group) => sum + group.items.length, 0);
		const card = (group) => {
			const subject = index.get(group.id);
			return `<div class="kg"><div class="kg-h">${pictures.avatar(subject, 2.75)}<b>${esc(subject.isMe ? "You" : subject.name)}</b>${group.items.length > 1 ? `<button type="button" class="linkbtn" data-yes-subject="${esc(group.id)}">Yes to all ${group.items.length}</button>` : ""}</div><div class="kg-list">`
				+ group.items.map((item) => (item.type === "kin" ? kinRow(item.entry) : homeRow(item.entry))).join("") + "</div></div>";
		};
		return `<div class="pp-h kg-head"><h3>Fill in the family</h3><span class="pp-count">${fmt(total)} ${total === 1 ? "suggestion" : "suggestions"} from what you have added; tap or hover to see why</span>${total > 1 ? `<button type="button" class="btn" data-yes-all>Yes to all ${fmt(total)}</button>` : ""}</div>`
			+ `<div class="kgs">${cards.map(card).join("")}</div>`;
	}

	/** The links and homes the cards suggest, all of them or one person's: what a "Yes to all" answers. */
	function suggestedOn(groups) {
		const items = groups.flatMap((group) => group.items);
		return { kinOf: items.filter((item) => item.type === "kin").map((item) => item.entry), homesOf: items.filter((item) => item.type !== "kin").map((item) => item.entry) };
	}

	function kinRow(entry) {
		const first = index.get(entry.a);
		return `<div class="kg-i" title="${esc(reasonLine(entry.because ?? [], who()))}">${pictures.avatar(first, 1.75)}<span class="kg-t"><b>${esc(entry.a === me() ? "You" : first.shortName || first.name)}</b>${esc(relName(entry.kind, first.sex).toLowerCase())}</span>`
			+ `<button type="button" class="kg-y" data-kin-yes="${esc(entry.key)}" aria-label="Yes: ${esc(words(entry))}">✓</button><button type="button" class="kg-n" data-kin-no="${esc(entry.key)}" aria-label="No: ${esc(words(entry))}">✕</button></div>`;
	}

	function homeRow(entry) {
		const years = yearsSpan(entry.from, entry.to);
		const why = homeReason(entry, who());
		const place = entry.label || "the home";
		const spanLabel = years ? `${place} (${years})` : place;
		return `<div class="kg-i" title="${esc(why)}"><span class="kg-home" aria-hidden="true">⌂</span><span class="kg-t"><b>Lived at ${esc(entry.label || "a home")}</b>${esc(years)}</span>`
			+ `<button type="button" class="kg-y" data-home-yes="${esc(entry.key)}" aria-label="Yes: lived at ${esc(spanLabel)}">✓</button><button type="button" class="kg-n" data-home-no="${esc(entry.key)}" aria-label="No: did not live at ${esc(spanLabel)}">✕</button></div>`;
	}

	let drawnHtml = "";

	function render() {
		if (!loaded) return;
		const html = conflictsHtml() + treeHtml() + daysHtml() + cardsHtml();
		const totalSuggestions = cards.reduce((sum, group) => sum + group.items.length, 0);
		onCount?.(totalSuggestions);
		const next = html ? `<section class="pp-sec fam"><div class="pp-h"><h2 class="pg-h">Your family</h2>${tree && kin.length ? '<span class="pp-count">dashed lines are suggestions; choose the ? on one to answer it</span>' : ""}</div>${html}</section>` : "";
		if (next === drawnHtml) return;
		drawnHtml = next;
		patchHtml(el, next);
		syncHorizontalScroll(el.querySelector(".ft-wrap"), { surface: "var(--bg)", labelLeft: "Scroll family tree left", labelRight: "Scroll family tree right" });
		syncHorizontalScroll(el.querySelector(".fd-list"), { surface: "var(--bg)", compact: true, labelLeft: "Earlier dates", labelRight: "More dates" });
	}

	// ---------- Answers ----------
	const homeEntry = (key) => homes.find((entry) => entry.key === key);
	const kinEntry = (key) => kin.find((entry) => entry.key === key);

	/** Answers suggestions in one go, so one Undo takes them all back. */
	async function answerAll(work, message) {
		const group = people.newGroup();
		let done = false;
		try {
			for (const step of work(group)) await step();
			done = true;
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
		}
		households.forget();
		await load();
		// The notice says how many suggestions are still to look at, which is known once they have been read again.
		if (done) {
			env.say(message(kin.length + homes.length), async () => {
				await people.undoGroup(group);
				households.forget();
				await load();
			});
		}
	}

	const yesKin = (entry, group) => () => people.addLink(entry.a, entry.b, entry.kind, "family_suggestion", "people_page", group, entry.because);
	const noKin = (entry, group) => () => people.rejectLink(entry.a, entry.b, entry.kind, "people_page", group);
	const yesHome = (entry, group) => () => people.updateHome(entry.homeId, { addStays: [stayFromSuggestion(entry)] }, "people_page", group);

	el.addEventListener("click", (event) => {
		const target = event.target.closest("button");
		if (!target) return;
		const d = target.dataset;
		if (d.pop !== undefined) {
			popover = d.pop;
			render();
			el.querySelector(".ft-pop button")?.focus();
		} else if (d.kinYes) {
			const entry = kinEntry(d.kinYes);
			popover = null;
			if (entry) answerAll((group) => [yesKin(entry, group)], (remaining) => yesNotice({ links: 1, linkText: words(entry), remaining }));
		} else if (d.kinNo) {
			const entry = kinEntry(d.kinNo);
			popover = null;
			if (entry) answerAll((group) => [noKin(entry, group)], () => "Won’t be suggested again");
		} else if (d.homeYes) {
			const entry = homeEntry(d.homeYes);
			if (entry) answerAll((group) => [yesHome(entry, group)], (remaining) => yesNotice({ homes: 1, homeText: `${index.get(entry.personId)?.name ?? "They"} lived at ${entry.label || "the home"} too`, remaining }));
		} else if (d.homeNo) {
			const entry = homeEntry(d.homeNo);
			if (entry) answerAll((group) => [() => people.rejectHomeMember(entry.homeId, entry.personId, "people_page", group)], () => "Won’t be suggested again");
		} else if (d.yesSubject || "yesAll" in d) {
			// Only what the cards show is answered: a suggestion about someone hidden is never answered unseen.
			const { kinOf, homesOf } = suggestedOn(d.yesSubject ? cards.filter((group) => group.id === d.yesSubject) : cards);
			answerAll((group) => [...kinOf.map((entry) => yesKin(entry, group)), ...homesOf.map((entry) => yesHome(entry, group))], (remaining) => yesNotice({ links: kinOf.length, homes: homesOf.length, linkText: kinOf[0] ? words(kinOf[0]) : "", homeText: homesOf[0] ? `${index.get(homesOf[0].personId)?.name ?? "They"} lived at ${homesOf[0].label || "the home"} too` : "", remaining }));
		}
	});
	// A choice made in the tree closes with Escape, and by choosing anywhere else.
	el.addEventListener("keydown", (event) => {
		if (event.key === "Escape" && popover) {
			popover = null;
			render();
		}
	});
	const closeElsewhere = (event) => {
		if (popover && !event.target.closest(".ft-q")) {
			popover = null;
			render();
		}
	};
	document.addEventListener("click", closeElsewhere);

	return {
		el,
		load,
		destroy: () => {
			document.removeEventListener("click", closeElsewhere);
			destroyHorizontalScrolls(el);
		},
	};
}
