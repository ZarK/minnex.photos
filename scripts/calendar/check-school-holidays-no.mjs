#!/usr/bin/env node
// Checks the sidecar's Norwegian school calendar dataset
// (sidecar/Minnex.Photos.Sidecar/SchoolCalendars/school-holidays-no.json) after an edit: every row has
// a source, dates are real days inside their school year, breaks lie between the first and last
// school day and do not overlap, the Easter break holds Easter Sunday, and other days off are
// neither weekends nor public holidays. Prints the autumn and winter weeks per region and school year.
//
//   node scripts/calendar/check-school-holidays-no.mjs [<dataset.json>]
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const file = process.argv[2] ?? path.join(root, 'sidecar', 'Minnex.Photos.Sidecar', 'SchoolCalendars', 'school-holidays-no.json');
const data = JSON.parse(fs.readFileSync(file, 'utf8'));
const rows = table => data[table].rows.map(row => Object.fromEntries(data[table].columns.map((name, index) => [name, row[index]])));

let problems = 0;
const problem = message => { problems++; console.log(`PROBLEM ${message}`); };
const day = text => {
  const date = new Date(`${text}T00:00:00Z`);
  return !Number.isNaN(date.getTime()) && date.toISOString().slice(0, 10) === text ? date : null;
};
const iso = date => date.toISOString().slice(0, 10);
const add = (date, days) => new Date(date.getTime() + days * 864e5);

function easterSunday(year) {
  const a = year % 19, b = Math.floor(year / 100), c = year % 100, d = Math.floor(b / 4), e = b % 4;
  const f = Math.floor((b + 8) / 25), g = Math.floor((b - f + 1) / 3), h = (19 * a + b - d - g + 15) % 30;
  const i = Math.floor(c / 4), k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7, m = Math.floor((a + 11 * h + 22 * l) / 451);
  const month = Math.floor((h + l - 7 * m + 114) / 31), dayOfMonth = ((h + l - 7 * m + 114) % 31) + 1;
  return new Date(Date.UTC(year, month - 1, dayOfMonth));
}

// Norway's public holidays of a calendar year.
function holidays(year) {
  const easter = easterSunday(year);
  return new Set([`${year}-01-01`, `${year}-05-01`, `${year}-05-17`, `${year}-12-25`, `${year}-12-26`,
    ...[-3, -2, 0, 1, 39, 49, 50].map(offset => iso(add(easter, offset)))]);
}

function isoWeek(date) {
  const thursday = add(date, 3 - ((date.getUTCDay() + 6) % 7));
  const firstThursday = new Date(Date.UTC(thursday.getUTCFullYear(), 0, 4));
  return 1 + Math.round((thursday - add(firstThursday, -((firstThursday.getUTCDay() + 6) % 7) + 3)) / (7 * 864e5));
}

const regions = new Set(rows('regions').map(region => region.code));
const sources = new Set(rows('sources').map(source => source.id));
for (const source of rows('sources')) {
  // A page read from an archived copy keeps the address it had, which before about 2016 was often http.
  if (!/^https?:\/\//.test(source.url ?? '') || !day(source.retrieved)) {
    problem(`source ${source.id} needs a web address and a retrieval date`);
  }
}

const years = new Map();
const used = new Set();
for (const year of rows('years')) {
  const key = `${year.region} ${year.schoolYear}`;
  const start = Number(year.schoolYear.slice(0, 4));
  const first = day(year.firstDay);
  const last = year.lastDay === null ? null : day(year.lastDay);
  used.add(year.source);
  if (!regions.has(year.region) || !sources.has(year.source)) problem(`${key}: unknown region or source`);
  if (!first || first < day(`${start}-08-01`) || first > day(`${start}-08-31`)) problem(`${key}: first school day ${year.firstDay}`);
  if (year.lastDay !== null && (!last || last < day(`${start + 1}-06-01`) || last > day(`${start + 1}-07-31`))) problem(`${key}: last school day ${year.lastDay}`);
  if (years.has(key)) problem(`${key}: two year rows`);
  years.set(key, { first, last });
}

const byKey = new Map();
for (const entry of rows('breaks')) {
  const key = `${entry.regions} ${entry.schoolYear}`;
  const start = Number(entry.schoolYear.slice(0, 4));
  const first = day(entry.first);
  const last = day(entry.last);
  used.add(entry.source);
  if (!regions.has(entry.regions) || !sources.has(entry.source)) problem(`${key}: unknown region or source`);
  if (!first || !last || last < first) { problem(`${key}: dates ${entry.first}..${entry.last}`); continue; }
  if (first < day(`${start}-08-01`) || last > day(`${start + 1}-07-31`)) problem(`${key}: ${entry.kind} ${entry.first}..${entry.last} outside the school year`);
  if (entry.kind === 'easter') {
    const easter = easterSunday(start + 1);
    if (first > easter || last < easter) problem(`${key}: the Easter break ${entry.first}..${entry.last} does not hold Easter Sunday`);
  }

  if (entry.kind === 'other') {
    const closed = new Set([...holidays(start), ...holidays(start + 1)]);
    for (let date = first; date <= last; date = add(date, 1)) {
      if (closed.has(iso(date)) || [0, 6].includes(date.getUTCDay())) problem(`${key}: the day off ${iso(date)} is a weekend day or a public holiday`);
    }
  }

  if (!byKey.has(key)) byKey.set(key, []);
  byKey.get(key).push({ ...entry, first, last });
}

for (const [key, list] of byKey) {
  const year = years.get(key);
  if (!year) { problem(`${key}: breaks without a year row`); continue; }
  list.sort((a, b) => a.first - b.first);
  list.forEach((entry, index) => {
    if (entry.first <= year.first || (year.last && entry.last >= year.last)) problem(`${key}: ${entry.kind} ${iso(entry.first)}..${iso(entry.last)} is not between the first and last school day`);
    if (index > 0 && entry.first <= list[index - 1].last) problem(`${key}: ${entry.kind} overlaps the break before it`);
  });
  const autumn = list.find(entry => entry.kind === 'autumn');
  const winter = list.find(entry => entry.kind === 'winter');
  console.log(`${key}: autumn week ${autumn ? isoWeek(autumn.first) : '-'}, winter week ${winter ? isoWeek(winter.first) : '-'}, ${list.length} breaks`);
}

for (const source of sources) {
  if (!used.has(source)) problem(`source ${source} is not used`);
}

console.log(`${rows('years').length} school years, ${rows('breaks').length} breaks, ${sources.size} sources, ${problems} problems`);
process.exitCode = problems > 0 ? 1 : 0;
