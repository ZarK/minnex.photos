// About, dates: when they were born and died (a year is enough), and other days that matter, such as an
// anniversary or a memorial, each with the next time it comes round. Nothing here needs to be known. The two
// fields take a typed date or a choice from the calendar, and both arrive as the field's "change". A pet has Born and
// Died only.
import { esc, fmt } from "../ui/format.mjs";
import { dayFieldHtml, installDayPicker, parseDay } from "../ui/day-picker.mjs";
import { dateText, inDays, lifeText, livesInOrder, nextOccurrence } from "./model.mjs";
import { keepFocus } from "./focus.mjs";
import { mountPicker } from "./picker.mjs";

const DATE_PROBLEM = "A year, or a date such as 12.05.1978";
const FULL_DATE_PROBLEM = "A full date is needed here, because the day comes round every year";
const KINDS = [["anniversary", "Anniversary"], ["memorial", "Memorial"], ["met", "First met"], ["other", "Other"]];
const DISMISS_PREFIX = "minnex.bornSuggestion.dismissed:";
const dismissedInMemory = new Set();

function dismissKey(personId, year) {
	return `${DISMISS_PREFIX}${personId}:${year}`;
}

function isBirthSuggestionDismissed(personId, year) {
	const key = dismissKey(personId, year);
	if (dismissedInMemory.has(key)) return true;
	try {
		return globalThis.sessionStorage?.getItem(key) === "1";
	} catch {
		return false;
	}
}

function dismissBirthSuggestion(personId, year) {
	const key = dismissKey(personId, year);
	dismissedInMemory.add(key);
	try {
		globalThis.sessionStorage?.setItem(key, "1");
	} catch {
		// Storage unavailable (private browsing or test runner).
	}
}

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createDates(shared) {
	const { env } = shared;
	const { people, index, pictures } = env;
	const el = document.createElement("section");
	el.className = "pp-es pp-dates";
	const animal = shared.kind === "animal";
	let form = null;
	/** What was typed into Born or Died and cannot be saved: the field keeps it, in red, until it is fixed. */
	let problem = { born: null, died: null, note: "" };
	installDayPicker();

	/** The dates as lines: birthday, death, and the days added. */
	function lines(person) {
		const out = [];
		if (person.born?.length === 4) out.push({ label: "Born", when: `in ${person.born}`, next: "" });
		else if (person.born) {
			const next = nextOccurrence(person.born);
			const turns = next.date.getFullYear() - Number(person.born.slice(0, 4));
			out.push({ label: "Birthday", when: dateText(person.born), next: person.died ? "" : `${inDays(next.days)}, turns ${turns}` });
		}
		if (person.died) {
			// What comes round is the day of remembering, so it is said as that, with the years it has been.
			const next = person.died.length === 4 ? null : nextOccurrence(person.died);
			const years = next ? next.date.getFullYear() - Number(person.died.slice(0, 4)) : 0;
			out.push({ label: "Died", when: person.died.length === 4 ? `in ${person.died}` : dateText(person.died), next: next ? `remembered ${inDays(next.days)}${years > 0 ? `, ${years} ${years === 1 ? "year" : "years"}` : ""}` : "" });
		}
		for (const date of animal ? [] : person.dates ?? []) {
			const other = date.personId === person.id ? date.withPersonId : date.personId;
			const who = other ? index.get(other)?.name : null;
			const next = nextOccurrence(date.date);
			const years = next.date.getFullYear() - Number(date.date.slice(0, 4));
			out.push({
				label: `${KINDS.find(([kind]) => kind === date.kind)?.[1] ?? "Date"}${date.label ? `: ${date.label}` : ""}${who ? ` with ${who}` : ""}`,
				when: dateText(date.date),
				next: `${inDays(next.days)}${years > 0 ? `, ${years} years` : ""}`,
				id: date.id,
			});
		}
		return out;
	}

	/** A Born or Died field: the stored value, or what was typed when it could not be saved. */
	const field = (name, stored) => {
		const bad = problem[name] !== null;
		const html = dayFieldHtml({
			value: stored ?? "",
			label: name === "born" ? "Born" : "Died",
			className: `pp-day${bad ? " bad" : ""}`,
			attributes: `data-field="${name}" data-focus="${name}"${bad ? ' aria-invalid="true"' : ""}`,
		});
		return bad ? html.replace(/value="[^"]*"/, `value="${esc(problem[name])}"`) : html;
	};

	function birthSuggestionHtml(person) {
		if (animal || person.born) return "";
		const est = person.estimatedBorn;
		if (!est || !Number.isFinite(est.year) || !Number.isFinite(est.sampleCount)) return "";
		if (isBirthSuggestionDismissed(person.id, est.year)) return "";
		const sd = Math.max(1, Math.round(Number(est.sd ?? 1)));
		const unit = sd === 1 ? "yr" : "yrs";
		const photosLabel = est.sampleCount === 1 ? "1 photo" : `${fmt(est.sampleCount)} photos`;
		return `<div class="pp-born-sugg" data-testid="born-suggestion">`
			+ `<span class="pp-born-sugg-text">Looks born around ${esc(String(est.year))} (±${esc(String(sd))} ${unit}, ${esc(photosLabel)})</span>`
			+ `<button type="button" class="btn pp-born-sugg-use" data-act="use-est-born" data-year="${esc(String(est.year))}" data-testid="born-suggestion-use">Use ${esc(String(est.year))}</button>`
			+ `<button type="button" class="pp-del pp-born-sugg-x" data-act="dismiss-est-born" data-year="${esc(String(est.year))}" data-testid="born-suggestion-dismiss" aria-label="Dismiss birth year suggestion">×</button>`
			+ `</div>`;
	}

	function render() {
		const person = shared.person;
		if (!person) return;
		keepFocus(el, () => {
			const list = lines(person);
			el.innerHTML = `<h3>Dates</h3><div class="pp-dgrid">`
				+ `<label>Born${field("born", person.born)}</label><label>Died${field("died", person.died)}</label>`
				+ `<span class="pp-age">${esc(lifeText(person))}</span></div>`
				+ birthSuggestionHtml(person)
				+ `<p class="pp-note pp-dayhelp${problem.note ? " pp-problem" : ""}" role="status">${esc(problem.note || "Type it, or choose from the calendar. The year alone is fine when that is all you know.")}</p>`
				+ (list.length ? `<ul class="pp-days">${list.map((line) => `<li><span class="pp-dk">${esc(line.label)}</span><span>${esc(line.when)}</span><span class="pp-dn">${esc(line.next)}</span>${line.id ? `<button type="button" class="pp-del" data-undate="${esc(line.id)}" aria-label="Remove">×</button>` : ""}</li>`).join("")}</ul>` : "")
				+ (animal ? "" : form ? formHtml() : '<button type="button" class="linkbtn" data-act="add">+ Add a date</button>');
			if (form) mountWith();
		});
	}

	function formHtml() {
		const who = form.withId ? index.get(form.withId) : null;
		const shown = dayFieldHtml({ value: form.date, label: "Day", placeholder: "Day, month and year", className: `pp-day${form.bad ? " bad" : ""}`, attributes: 'data-form="date" data-focus="fdate"' });
		const date = form.bad ? shown.replace(/value="[^"]*"/, `value="${esc(form.typed)}"`) : shown;
		return `<div class="pp-form"><div class="seg" role="group" aria-label="What kind of day">${KINDS.map(([kind, label]) => `<button type="button" data-kind="${kind}" class="${form.kind === kind ? "on" : ""}" aria-pressed="${form.kind === kind}">${label}</button>`).join("")}</div>`
			+ `<div class="pp-frow"><span class="pp-fl">Day</span>${date}<input type="text" data-form="label" data-focus="flabel" placeholder="What (optional)" aria-label="What" value="${esc(form.label)}" autocomplete="off" maxlength="200"></div>`
			+ `${form.bad ? `<p class="pp-problem" role="status">${esc(form.bad)}</p>` : ""}`
			+ `<div class="pp-frow"><span class="pp-fl">With</span>${who ? `<span class="chip"><span class="lbl">${esc(who.name)}</span><button type="button" class="x" data-act="nowith" aria-label="Choose someone else">×</button></span>` : '<div data-with></div>'}</div>`
			+ `<div class="pp-frow"><button type="button" class="btn primary" data-act="save" ${form.date ? "" : "disabled"}>Add</button><button type="button" class="btn" data-act="cancel">Cancel</button></div></div>`;
	}

	function mountWith() {
		const host = el.querySelector("[data-with]");
		if (!host) return;
		mountPicker(host, { index, pictures, allowNew: false, exclude: new Set([shared.id]), label: "Who it was with", placeholder: "Someone (optional)", onChoose: ({ personId }) => { form.withId = personId; render(); } });
	}

	el.addEventListener("change", (event) => {
		const name = event.target.dataset?.field;
		const person = shared.person;
		if (event.target.dataset?.form === "date" && form) {
			const value = parseDay(event.target.value);
			form.date = value && value.length > 4 ? value : "";
			form.bad = value === null ? DATE_PROBLEM : value && value.length === 4 ? FULL_DATE_PROBLEM : "";
			form.typed = event.target.value;
			render();
			return;
		}
		if ((name !== "born" && name !== "died") || !person) return;
		const value = parseDay(event.target.value);
		const other = name === "born" ? person.died : person.born;
		if (value === null) {
			problem = { born: null, died: null, note: DATE_PROBLEM, [name]: event.target.value };
			render();
			return;
		}
		if (!livesInOrder(name === "born" ? value : other, name === "born" ? other : value)) {
			problem = { born: null, died: null, note: "A person cannot die before they are born", [name]: event.target.value };
			render();
			return;
		}
		problem = { born: null, died: null, note: "" };
		if ((person[name] ?? "") !== value) {
			shared.write(() => people.update(shared.id, { [name]: value || null }), "", { quiet: true });
		} else {
			render();
		}
	});

	el.addEventListener("input", (event) => {
		if (event.target.dataset?.form === "label" && form) form.label = event.target.value;
	});

	el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		if (button.dataset.act === "add") {
			form = { kind: "anniversary", date: "", label: "", withId: null, bad: "" };
			render();
			el.querySelector('[data-form="date"]')?.focus();
		} else if (button.dataset.act === "cancel") {
			form = null;
			render();
		} else if (button.dataset.kind) {
			form.kind = button.dataset.kind;
			render();
		} else if (button.dataset.act === "nowith") {
			form.withId = null;
			render();
		} else if (button.dataset.act === "save" && form?.date) {
			const payload = { date: form.date, kind: form.kind, ...(form.label.trim() ? { label: form.label.trim() } : {}), ...(form.withId ? { withPersonId: form.withId } : {}) };
			form = null;
			shared.write(() => people.addDate(shared.id, payload), "", { quiet: true });
		} else if (button.dataset.act === "use-est-born" && button.dataset.year) {
			const year = String(button.dataset.year);
			problem = { born: null, died: null, note: "" };
			if (shared.person) shared.person.born = year;
			render();
			shared.write(() => people.update(shared.id, { born: year }), `Born set to ${year}.`);
		} else if (button.dataset.act === "dismiss-est-born" && button.dataset.year) {
			dismissBirthSuggestion(shared.id, Number(button.dataset.year));
			render();
		} else if (button.dataset.undate) {
			shared.write(() => people.removeDate(shared.id, button.dataset.undate), "Date removed.");
		}
	});

	return { el, render };
}
