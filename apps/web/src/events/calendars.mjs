// The Calendars part of the Events page: which religious calendars and which school holidays the library
// follows. A choice is a library setting; the engine derives the special days again after it.
import { CALENDAR_SETTINGS } from "../engine/events-calendar.mjs";
import { esc } from "../ui/format.mjs";
import { RELIGIONS, countryName, rangeText, unknownSchoolYears, upcomingBreaks, withReligion } from "./events-logic.mjs";

/** The school-holiday summary: the region, the breaks to come, and where the dates come from. */
function schoolHtml(settings, school, today) {
	if (!settings.schoolHolidays) return { body: "", sources: "" };
	if (!school) return { body: `<p class="ev-note">Could not load school holidays.</p>`, sources: "" };
	const region = school.schoolYears?.find((year) => year.region)?.region;
	const breaks = upcomingBreaks(school.breaks, today);
	const unknown = unknownSchoolYears(school.schoolYears);
	const lines = [];
	if (breaks.length > 0) {
		const items = breaks.map((entry) => `<li><b>${esc(entry.name)}</b><span>${esc(rangeText(entry.first, entry.last))}</span>${entry.now ? "<em>On now</em>" : ""}</li>`);
		lines.push(`<ul class="ev-breaks">${items.join("")}</ul>`);
	}
	if (unknown.length > 0) {
		lines.push(`<p class="ev-note">No school calendar available for ${esc(region?.name ?? "your region")} in ${esc(unknown.join(" and "))}.</p>`);
	} else if (breaks.length === 0) {
		lines.push(`<p class="ev-note">No upcoming school breaks in configured calendars.</p>`);
	}
	const own = school.ownCalendar
		? `<p class="ev-note">Your own school calendar${school.ownCalendar.name ? `, ${esc(school.ownCalendar.name)},` : ""} is used where it has dates.</p>`
		: "";
	const head = region ? `<p class="ev-note">School holidays for ${esc(region.name)}.</p>` : "";
	const rawAttribution = Array.isArray(school.attribution) ? [...school.attribution] : [];
	if (!rawAttribution.some((line) => /OpenHolidays/i.test(String(line)))) {
		rawAttribution.push("School holidays: OpenHolidays (ODbL-1.0).");
	}
	const sources = rawAttribution.map((line) => `<p class="ev-source" data-testid="calendar-attribution">${esc(line)}</p>`).join("");
	return { body: `${head}${lines.join("")}${own}`, sources };
}

/** The calendars part as HTML. `school` is the engine's answer for the coming year, or null when it could not be read. */
export function calendarsHtml({ settings, school, regions, today }) {
	const home = countryName(settings.homeCountry);
	const intro = home
		? `Holidays, flag days and traditions of ${esc(home)}, and of the countries you took photos in.`
		: "Holidays, flag days and traditions of the countries you took photos in.";
	// The home country's holidays, flag days and traditions are a calendar of their own, as the religions are.
	const nationalChip = `<button type="button" class="ev-chip${settings.national ? " on" : ""}" data-act="national" aria-pressed="${settings.national}">${esc(home ?? "National")}</button>`;
	// The birthdays, memorials and dates of the people in the library are a calendar too.
	const familyChip = `<button type="button" class="ev-chip${settings.family ? " on" : ""}" data-act="family" aria-pressed="${settings.family}">Family</button>`;
	// The equinoxes and solstices: the seasons' turning days.
	const seasonsChip = `<button type="button" class="ev-chip${settings.seasons ? " on" : ""}" data-act="seasons" aria-pressed="${settings.seasons}" data-tip="Equinoxes and solstices">Seasons</button>`;
	const chips = familyChip + nationalChip + seasonsChip + RELIGIONS.map(([key, label]) => {
		const on = settings.religions.includes(key);
		return `<button type="button" class="ev-chip${on ? " on" : ""}" data-act="religion" data-key="${key}" aria-pressed="${on}">${esc(label)}</button>`;
	}).join("");
	const schoolChip = `<button type="button" class="ev-chip${settings.schoolHolidays ? " on" : ""}" data-act="school" aria-pressed="${settings.schoolHolidays}">School holidays</button>`;
	const schoolPart = schoolHtml(settings, school, today);
	const holidays = regions?.sources?.holidays ? `<p class="ev-source">Holidays: ${esc(regions.sources.holidays)}</p>` : "";
	const sources = `${holidays}<p class="ev-source">Built-in holiday and tradition calendars.</p>${schoolPart.sources}`;
	return `<p class="ev-note">${intro}</p><div class="ev-chips" role="group" aria-label="Calendars to follow">${chips}${schoolChip}</div>`
		+ `${schoolPart.body}${sources}`;
}

/**
 * The calendars part of Events: which calendars the days come from, in a line, the school breaks to come, and the
 * way to Settings, where the calendars are chosen. Nothing here asks about a religion.
 */
export function calendarsSummaryHtml({ settings, school, today }) {
	const home = countryName(settings.homeCountry);
	const followed = [
		settings.family ? "Family" : null,
		settings.national ? home ?? "National days" : null,
		settings.seasons ? "Seasons" : null,
		...RELIGIONS.filter(([key]) => settings.religions.includes(key)).map(([, label]) => label),
		settings.schoolHolidays ? "School holidays" : null,
	].filter(Boolean);
	const line = followed.length ? `Days from ${followed.join(", ")}.` : "No calendars selected.";
	const schoolPart = schoolHtml(settings, school, today);
	return `<p class="ev-note">${esc(line)} <button type="button" class="linkbtn" data-goto="/settings?part=calendars">Change in Settings</button></p>${schoolPart.body}${schoolPart.sources}`;
}

/**
 * Turns a calendar choice into the setting to write and the words for it.
 * @returns {{ key: string, value: unknown, message: string }}
 */
export function choiceOf(action, key, settings) {
	if (action === "seasons") {
		const on = !settings.seasons;
		return { key: CALENDAR_SETTINGS.seasons, value: on, message: on ? "Seasons are on." : "Seasons are off." };
	}
	if (action === "family") {
		const on = !settings.family;
		return { key: CALENDAR_SETTINGS.family, value: on, message: on ? "Family days are on." : "Family days are off." };
	}
	if (action === "national") {
		const on = !settings.national;
		return { key: CALENDAR_SETTINGS.national, value: on, message: on ? "National days are on." : "National days are off." };
	}
	if (action === "school") {
		const on = !settings.schoolHolidays;
		return { key: CALENDAR_SETTINGS.schoolHolidays, value: on, message: on ? "School holidays are on." : "School holidays are off." };
	}
	const on = !settings.religions.includes(key);
	const label = RELIGIONS.find(([name]) => name === key)?.[1] ?? key;
	return { key: CALENDAR_SETTINGS.religions, value: withReligion(settings.religions, key, on), message: `${label} calendar ${on ? "added" : "removed"}.` };
}
