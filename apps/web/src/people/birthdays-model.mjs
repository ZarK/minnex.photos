// Birthdays from contacts: what the review sheet says about each offer and the birth value it saves. A contact
// birthday is "YYYY-MM-DD", or "--MM-DD" when the contact has no year; then the user types the year, or the offer
// waits. Nothing is saved without the user's say.
import { MONTHS, fmt } from "../ui/format.mjs";

/** The first year a birth value can have (the engine's limit). */
const FIRST_YEAR = 1800;

/** "12 March 1980", or "12 March" for a birthday without a year. */
export function birthdayText(value) {
	const match = /^(\d{4}|-)-(\d{2})-(\d{2})$/.exec(value ?? "");
	if (!match) return "";
	return `${Number(match[3])} ${MONTHS[Number(match[2]) - 1]}${match[1] === "-" ? "" : ` ${match[1]}`}`;
}

/**
 * The birth value an offer saves: the engine's own, or the contact's day in the year the user typed. Null while a
 * year is needed and what was typed is not a year that has the day.
 * @param {{ birthday: string, born: string | null }} suggestion
 * @param {string} [typed]  the year typed for a birthday without one
 * @param {Date} [now]
 */
export function bornOf(suggestion, typed = "", now = new Date()) {
	if (suggestion.born) return suggestion.born;
	const year = typed.trim();
	if (!/^\d{4}$/.test(year) || Number(year) < FIRST_YEAR) return null;
	const value = `${year}-${suggestion.birthday.slice(2)}`;
	const day = new Date(`${value}T00:00:00`);
	if (Number.isNaN(day.getTime()) || day.getDate() !== Number(value.slice(8)) || day > now) return null;
	return value;
}

/** The small line under a name: where the birthday comes from, and what is still needed. */
export function sourceText(suggestion) {
	const yearless = suggestion.birthday.startsWith("--");
	if (yearless && suggestion.born) return `Contacts: ${suggestion.contactName}, without a year`;
	if (yearless) return `Contacts: ${suggestion.contactName}, no year`;
	return `Contacts: ${suggestion.contactName}`;
}

/** "12 people have no birthday here, and Contacts know it". */
export const birthdaysLine = (count) => count === 0 ? "" : `${fmt(count)} ${count === 1 ? "person has" : "people have"} no birthday here, and Contacts know ${count === 1 ? "it" : "them"}`;

/** Why a birthday Contacts has is not offered: two people here have the contact's name. */
export function sharedNamesLine(names) {
	if (!names?.length) return "";
	if (names.length === 1) return `Two people here are called ${names[0]}, so the birthday in Contacts is not suggested for either.`;
	return `Two people here have each of these names, so their birthdays in Contacts are not suggested: ${names.join(", ")}.`;
}

/** "12 birthdays added". */
export const addedText = (count) => `${fmt(count)} ${count === 1 ? "birthday" : "birthdays"} added`;
