#!/usr/bin/env node
// Builds the sidecar's OpenHolidays school holiday dataset
// (sidecar/Minnex.Photos.Sidecar/SchoolCalendars/school-holidays-openholidays.json) from the
// OpenHolidays API data repository (openpotato/openholidaysapi.data, ODbL 1.0) at one pinned commit.
//
// Every input file is checked against the git blob SHA-1 that the repository's tree at the pinned
// commit lists for it; a missing file or a different hash stops the build. The files are read from a
// local copy of the repository at that commit (--source <dir>, for example the unpacked
// https://codeload.github.com/openpotato/openholidaysapi.data/tar.gz/<commit>) or downloaded from
// raw.githubusercontent.com at the pinned commit. The tree listing comes from the GitHub API, or
// from a saved copy (--tree <file>).
//
// Only Node's own modules are used. The product reads the generated file; it runs none of this.
//
//   node scripts/calendar/build-school-holidays-openholidays.mjs [--source <dir>] [--tree <file>] [--retrieved <yyyy-mm-dd>]
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const REPOSITORY = 'openpotato/openholidaysapi.data';
const COMMIT = 'a42b397470b265d3f588fe4d8ec59db04e1e9678';
const COMMIT_DATE = '2026-04-13';
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const output = path.join(root, 'sidecar', 'Minnex.Photos.Sidecar', 'SchoolCalendars', 'school-holidays-openholidays.json');

const args = process.argv.slice(2);
const option = name => { const index = args.indexOf(name); return index >= 0 ? args[index + 1] : undefined; };
const source = option('--source');
const treeFile = option('--tree');
const retrieved = option('--retrieved') ?? new Date().toISOString().slice(0, 10);

// The school types whose holidays count: the compulsory, general and primary schools. Vocational
// and upper secondary school types that some cantons and states list apart are left out.
const GENERAL_SCHOOL_TYPES = new Set(['VS', 'EO', 'ABS']);

// The longest break the sidecar keeps: a summer holiday is at most about eighteen weeks (Bulgaria,
// from mid-May for the last grade).
const LONGEST_BREAK_DAYS = 130;

async function fetchText(url) {
  for (let attempt = 1; ; attempt++) {
    try {
      const response = await fetch(url, { headers: { 'User-Agent': 'minnex-photos-calendar-build' } });
      if (!response.ok) {
        throw new Error(`${response.status} ${response.statusText}`);
      }

      return Buffer.from(await response.arrayBuffer());
    } catch (error) {
      if (attempt >= 5) {
        throw new Error(`Could not download ${url}: ${error.message}`);
      }

      await new Promise(resolve => setTimeout(resolve, 3000 * attempt));
    }
  }
}

async function loadTree() {
  const text = treeFile
    ? fs.readFileSync(treeFile)
    : await fetchText(`https://api.github.com/repos/${REPOSITORY}/git/trees/${COMMIT}?recursive=1`);
  const tree = JSON.parse(text.toString('utf8'));
  if (tree.sha !== COMMIT || tree.truncated) {
    throw new Error(`The tree listing is not the complete tree of commit ${COMMIT}.`);
  }

  return new Map(tree.tree.filter(entry => entry.type === 'blob').map(entry => [entry.path, entry.sha]));
}

const blobSha = bytes => createHash('sha1').update(`blob ${bytes.length}\0`).update(bytes).digest('hex');

async function readVerified(tree, file) {
  const expected = tree.get(file);
  if (!expected) {
    throw new Error(`${file} is not in the tree of commit ${COMMIT}.`);
  }

  const bytes = source
    ? fs.readFileSync(path.join(source, file))
    : await fetchText(`https://raw.githubusercontent.com/${REPOSITORY}/${COMMIT}/${file}`);
  const actual = blobSha(bytes);
  if (actual !== expected) {
    throw new Error(`${file} has blob SHA-1 ${actual}; the tree of commit ${COMMIT} lists ${expected}.`);
  }

  return { text: bytes.toString('utf8').replace(/^﻿/, ''), sha: actual };
}

// The repository's CSV: semicolon-separated, double quotes around a value that holds a semicolon.
function parseCsv(text) {
  const rows = [];
  for (const line of text.split(/\r?\n/)) {
    if (!line.trim()) {
      continue;
    }

    const cells = [];
    let cell = '';
    let quoted = false;
    for (let index = 0; index < line.length; index++) {
      const ch = line[index];
      if (quoted) {
        if (ch === '"' && line[index + 1] === '"') {
          cell += '"';
          index++;
        } else if (ch === '"') {
          quoted = false;
        } else {
          cell += ch;
        }
      } else if (ch === '"') {
        quoted = true;
      } else if (ch === ';') {
        cells.push(cell);
        cell = '';
      } else {
        cell += ch;
      }
    }

    cells.push(cell);
    rows.push(cells);
  }

  const [head, ...body] = rows;
  const columns = head.map(name => name.trim());
  return body.map(cells => Object.fromEntries(columns.map((name, index) => [name, (cells[index] ?? '').trim()]).filter(([name]) => name)));
}

// "DE Weihnachtsferien,EN Christmas Holidays": the text per language.
function names(text) {
  const result = {};
  for (const part of (text ?? '').split(/,(?=[A-Z]{2} )/)) {
    const match = /^([A-Z]{2}) (.*)$/.exec(part.trim());
    if (match) {
      result[match[1]] = match[2].trim();
    }
  }

  return result;
}

const english = text => { const all = names(text); return all.EN ?? Object.values(all)[0] ?? ''; };
const list = text => (text ?? '').split(',').map(value => value.trim()).filter(Boolean);
// A date as the files write it, also without leading zeros (2029-04-4).
const day = text => {
  const match = /^(\d{4})-(\d{1,2})-(\d{1,2})$/.exec(text ?? '');
  const date = match ? new Date(Date.UTC(+match[1], +match[2] - 1, +match[3])) : new Date(NaN);
  return match && date.getUTCMonth() === +match[2] - 1 ? date : new Date(NaN);
};
const iso = date => date.toISOString().slice(0, 10);

function easterSunday(year) {
  const a = year % 19, b = Math.floor(year / 100), c = year % 100, d = Math.floor(b / 4), e = b % 4;
  const f = Math.floor((b + 8) / 25), g = Math.floor((b - f + 1) / 3), h = (19 * a + b - d - g + 15) % 30;
  const i = Math.floor(c / 4), k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7, m = Math.floor((a + 11 * h + 22 * l) / 451);
  const month = Math.floor((h + l - 7 * m + 114) / 31), dayOfMonth = ((h + l - 7 * m + 114) % 31) + 1;
  return new Date(Date.UTC(year, month - 1, dayOfMonth));
}

// The kind of a break from its dates and English name. A break over 25 December is the Christmas
// holidays whatever it is called (Belgium's "Winter Holidays"); one over Easter Sunday or named
// after Easter is the Easter break. A name the kinds do not cover keeps its own name as "other".
function kindOf(name, first, last) {
  const text = name.toLowerCase();
  const christmas = [first.getUTCFullYear(), last.getUTCFullYear()].some(year => day(`${year}-12-25`) >= first && day(`${year}-12-25`) <= last);
  if (christmas || text.includes('christmas')) {
    return 'christmas';
  }

  if (text.includes('summer')) {
    return 'summer';
  }

  if (text.includes('autumn') || text.includes('fall ') || text.includes('all saints')) {
    return 'autumn';
  }

  const easter = easterSunday(first.getUTCFullYear());
  if (text.includes('easter') || (easter >= first && easter <= last)) {
    return 'easter';
  }

  return text.includes('winter') ? 'winter' : 'other';
}

function schoolYearOf(first, kind) {
  let start = first.getUTCMonth() >= 7 ? first.getUTCFullYear() : first.getUTCFullYear() - 1;
  if (kind === 'summer' && first.getUTCMonth() >= 5 && first.getUTCMonth() <= 7) {
    start = first.getUTCFullYear() - 1;
  }

  return `${start}-${String((start + 1) % 100).padStart(2, '0')}`;
}

const tree = await loadTree();
const files = [];
const read = async file => { const result = await readVerified(tree, file); files.push([file, result.sha]); return result.text; };
const countries = parseCsv(await read('src/countries.csv')).map(row => row.IsoCode).filter(Boolean).sort();

const regions = new Map();
const breaks = [];
const skippedTypes = new Map();
const invalid = [];
let exceptions = 0;
for (const country of countries) {
  const folder = `src/${country.toLowerCase()}`;
  const schoolFiles = [...tree.keys()].filter(file => file.startsWith(`${folder}/holidays/holidays.school`) && file.endsWith('.csv')).sort();
  if (schoolFiles.length === 0) {
    continue;
  }

  const subdivisions = tree.has(`${folder}/subdivisions.csv`) ? parseCsv(await read(`${folder}/subdivisions.csv`)) : [];
  const groups = tree.has(`${folder}/groups.csv`) ? parseCsv(await read(`${folder}/groups.csv`)) : [];
  const full = short => `${country}-${short}`;
  const schoolTypes = new Set(groups.filter(group => /school type|schulart/i.test(group.Category)).map(group => group.ShortName));
  const regionGroups = new Set(groups.filter(group => !schoolTypes.has(group.ShortName)).map(group => group.ShortName));
  for (const group of groups.filter(entry => regionGroups.has(entry.ShortName))) {
    regions.set(full(group.ShortName), { code: full(group.ShortName), name: english(group.Name), parent: null, iso: null, groups: [], used: false });
  }

  for (const subdivision of subdivisions) {
    regions.set(full(subdivision.ShortName), {
      code: full(subdivision.ShortName),
      name: english(subdivision.Name),
      parent: subdivision.Parent ? full(subdivision.Parent) : null,
      iso: subdivision.IsoCode || null,
      groups: list(subdivision.Groups).filter(group => regionGroups.has(group)).map(full),
      used: false,
    });
  }

  for (const file of schoolFiles) {
    for (const row of parseCsv(await read(file))) {
      if (row.Type !== 'School') {
        continue;
      }

      const rowGroups = list(row.Groups);
      const types = rowGroups.filter(group => schoolTypes.has(group));
      if (types.length > 0 && !types.some(group => GENERAL_SCHOOL_TYPES.has(group.split('-').at(-1)))) {
        skippedTypes.set(country, (skippedTypes.get(country) ?? 0) + 1);
        continue;
      }

      // A row for part of a region (a few islands, one town) is left out: it cannot be placed.
      if (list(row.Tags).includes('Exception')) {
        exceptions++;
        continue;
      }

      // The regions: the row's subdivisions and region groups; a row listing only school types of
      // one state (MV-ABS) is for that state.
      let codes = [...list(row.Subdivisions).map(full), ...rowGroups.filter(group => regionGroups.has(group)).map(full)];
      if (codes.length === 0 && types.length > 0) {
        codes = [...new Set(types.map(group => full(group.split('-').slice(0, -1).join('-'))))];
      }

      if (codes.length === 0 && row.RegionalScope !== 'National') {
        invalid.push(`${file}: ${row.Id} is regional without a region`);
        continue;
      }

      for (const code of codes) {
        if (!regions.has(code)) {
          throw new Error(`${file}: ${row.Id} names the unknown region ${code}.`);
        }

        regions.get(code).used = true;
      }

      // A single day off has no end date.
      const first = day(row.StartDate);
      const last = day(row.EndDate || row.StartDate);
      // A break is at most LONGEST_BREAK_DAYS long; a longer row is an error in the file (a year typed wrong).
      if (Number.isNaN(first.getTime()) || Number.isNaN(last.getTime()) || last < first || (last - first) / 864e5 >= LONGEST_BREAK_DAYS) {
        invalid.push(`${file}: ${row.Id} ${row.StartDate}..${row.EndDate}`);
        continue;
      }

      const name = english(row.Name);
      const kind = kindOf(name, first, last);
      breaks.push([codes.length > 0 ? codes.join(' ') : country, schoolYearOf(first, kind), kind, iso(first), iso(last), kind === 'other' ? name : null, 'openholidays', null]);
    }
  }
}

// Keep the regions breaks name, the regions a home can be found in by ISO code, and what they lie in.
const keep = new Set();
const add = code => {
  const region = regions.get(code);
  if (!region || keep.has(code)) {
    return;
  }

  keep.add(code);
  if (region.parent) {
    add(region.parent);
  }

  region.groups.forEach(add);
};
for (const region of regions.values()) {
  if (region.used || region.iso) {
    add(region.code);
  }
}

const regionRows = [...regions.values()].filter(region => keep.has(region.code)).sort((a, b) => a.code.localeCompare(b.code))
  .map(region => [region.code, region.name, region.parent && keep.has(region.parent) ? region.parent : null, region.iso, region.groups.filter(group => keep.has(group))]);
// One row per break: rows of a country with the same dates, kind and name (a zone's row and its
// regions' row) become one row for all their regions.
const merged = new Map();
for (const row of breaks) {
  const key = JSON.stringify([row[0].slice(0, 2), row[2], row[3], row[4], row[5]]);
  const existing = merged.get(key);
  if (existing) {
    existing[0] = [...new Set([...existing[0].split(' '), ...row[0].split(' ')])].sort().join(' ');
  } else {
    merged.set(key, [row[0].split(' ').sort().join(' '), ...row.slice(1)]);
  }
}

const kindOrder = ['autumn', 'christmas', 'winter', 'easter', 'summer', 'other'];
const unique = [...merged.values()].sort((a, b) => a[0].localeCompare(b[0]) || a[3].localeCompare(b[3]) || kindOrder.indexOf(a[2]) - kindOrder.indexOf(b[2]) || String(a[5]).localeCompare(String(b[5])));

const covered = [...new Set(unique.map(row => row[0].slice(0, 2)))].sort();
const head = {
  dataset: 'openholidays',
  title: 'School holidays of the OpenHolidays countries',
  version: `${COMMIT.slice(0, 12)} (${COMMIT_DATE})`,
  licence: 'ODbL-1.0: this dataset is a derived database of OpenHolidays API Data, made available under the Open Database License 1.0 (https://opendatacommons.org/licenses/odbl/1-0/).',
  attribution: 'School holidays: contains information from OpenHolidays API Data (https://github.com/openpotato/openholidaysapi.data), which is made available under the Open Database License (ODbL) 1.0.',
  notes: `Built by scripts/calendar/build-school-holidays-openholidays.mjs from commit ${COMMIT} of ${REPOSITORY}. Countries: ${covered.join(', ')}. Holidays of vocational and upper secondary school types listed apart are left out, and so are ${exceptions} rows for exceptions within a region (islands, single towns) and ${invalid.length} rows whose dates cannot be read or span ${LONGEST_BREAK_DAYS} days or more. Every input file matched the git blob SHA-1 of that commit's tree (files).`,
  commit: COMMIT,
  files: Object.fromEntries(files.sort((a, b) => a[0].localeCompare(b[0]))),
};
const line = row => `      ${JSON.stringify(row)}`;
const table = (name, columns, rows) => `  "${name}": {\n    "columns": ${JSON.stringify(columns)},\n    "rows": [\n${rows.map(line).join(',\n')}\n    ]\n  }`;
const json = '{\n'
  + Object.entries(head).map(([key, value]) => `  ${JSON.stringify(key)}: ${JSON.stringify(value)}`).join(',\n') + ',\n'
  + [
    table('regions', ['code', 'name', 'parent', 'iso', 'groups'], regionRows),
    table('sources', ['id', 'publisher', 'title', 'url', 'level', 'retrieved'], [['openholidays', 'OpenHolidays API Data', `School holidays at commit ${COMMIT}`, `https://github.com/${REPOSITORY}/tree/${COMMIT}`, 'school holidays', retrieved]]),
    table('breaks', ['regions', 'schoolYear', 'kind', 'first', 'last', 'name', 'source', 'note'], unique),
  ].join(',\n') + '\n}\n';
JSON.parse(json);
fs.writeFileSync(output, json);
console.log(`${covered.length} countries, ${regionRows.length} regions, ${unique.length} breaks, ${json.length} bytes -> ${path.relative(root, output)}`);
for (const entry of invalid) {
  console.log(`left out: ${entry}`);
}

for (const [country, count] of skippedTypes) {
  console.log(`${country}: ${count} rows of vocational or upper secondary school types left out`);
}
