"""Build the calendar pack that the sidecar ships (calendar-pack.zip).

The pack holds:
- pack.json: the source name, version and licence; the years; per country its row count, its subdivisions with
  their names and its default subdivision (the capital region); the table from Natural Earth admin-1 regions to
  holiday subdivisions; and our own flag-day and tradition rules.
- countries/<CC>.json: the public holidays and observances of one country for every year of the pack, national
  rows first and then, per subdivision, the rows that differ from the nation.
- religious.json: the Hindu and Buddhist days, which no .NET calendar computes.

Public holidays and observances come from python-holidays, run here once at build time; the application reads only
the pack. The sidecar computes the Christian, Orthodox, Jewish, Islamic and Chinese days itself.

Usage (in the virtual environment of scripts/calendar/requirements.txt):
  python scripts/calendar/build-calendar-pack.py --admin1 <ne_10m_admin_1_states_provinces.geojson>
      [--out sidecar/Minnex.Photos.Sidecar/Calendar/calendar-pack.zip]
      [--reference sidecar/Minnex.Photos.Sidecar.Tests/Calendar/religious-reference.json]
The output is the same bytes for the same inputs.
"""
import argparse
import hashlib
import inspect
import json
import re
import sys
import time
import warnings
import zipfile
from datetime import date
from pathlib import Path

import holidays
from dateutil.easter import EASTER_ORTHODOX, easter
from holidays.calendars.buddhist import _BuddhistLunisolar
from holidays.calendars.chinese import _ChineseLunisolar
from holidays.calendars.hebrew import _HebrewLunisolar
from holidays.calendars.hindu import _HinduLunisolar
from holidays.calendars.islamic import _IslamicLunar

FORMAT = 1
FIRST_YEAR, LAST_YEAR = 1900, 2035
RELIGIOUS_YEARS = (1900, 2100)
SOURCE = {
    'name': 'python-holidays',
    'version': holidays.__version__,
    'licence': 'MIT',
    'url': 'https://github.com/vacanza/holidays',
}
REPO = Path(__file__).resolve().parents[2]

# Holiday categories and the kind each becomes. Every other category (workday, government, armed_forces and the
# categories of one faith or community) is left out. School holidays come from the school-holiday calendar.
KIND = {
    'public': 'public',
    'optional': 'observance',
    'de_facto': 'observance',
    'unofficial': 'observance',
    'half_day': 'observance',
    'bank': 'observance',
}
# Entries that say nothing about the day itself: every Sunday, days off in lieu of another, observed and
# substitute days (also named alternative and replacement holidays), and days moved from another date.
DROP = re.compile(r'observed|substitute|in lieu|alternative holiday|replacement holiday|^Sunday$|\(from ', re.I)
ENGLISH = {'Labor Day': 'Labour Day'}
# A subdivision row with this kind says that the national entry of that date and name does not apply there.
NOT_HERE = '-'

# The default subdivision of each country that has subdivisions: the region of the capital, or '' when the capital
# is in no subdivision of the holiday data (its national days apply).
CAPITAL_REGION = {
    'AD': '07', 'AM': 'ER', 'AR': 'C', 'AT': '9', 'AU': 'ACT', 'BA': 'BIH', 'BO': 'L', 'BQ': 'BON', 'BR': 'DF',
    'BT': '15', 'CA': 'ON', 'CH': 'BE', 'CL': 'RM', 'CV': 'PR', 'DE': 'BE', 'ES': 'MD', 'FI': '18', 'FM': 'PNI',
    'FR': '', 'GB': 'ENG', 'GQ': 'BN', 'IN': 'DL', 'IT': 'RM', 'MO': 'M', 'MY': '14', 'NI': 'MN', 'NO': '03',
    'NZ': 'WGN', 'PT': '11', 'SB': 'CT', 'SH': 'HL', 'ST': '01', 'SV': 'SS', 'TV': 'FUN', 'US': 'DC',
}

# Natural Earth admin-1 regions whose ISO 3166-2 code names a region that was merged into another one, or that the
# data files under the wrong code: the holiday subdivision they belong to.
ADMIN1_SUCCESSOR = {
    ('NO', 'NO-04'): '34', ('NO', 'NO-05'): '34', ('NO', 'NO-09'): '42', ('NO', 'NO-10'): '42',
    ('NO', 'NO-12'): '46', ('NO', 'NO-14'): '46', ('NO', 'NO-16'): '50', ('NO', 'NO-17'): '50',
    ('ES', 'ES-TF'): 'CN', ('ES', 'ES-GC'): 'CN',
    ('IT', 'IT-CI'): 'SU', ('IT', 'IT-VS'): 'SU', ('IT', 'IT-OG'): 'NU', ('IT', 'IT-OT'): 'SS',
    ('BA', 'BA-X01~'): 'SRP', ('BA', 'BA-X02~'): 'SRP', ('BA', 'BA-X03~'): 'SRP', ('BA', 'BA-X04~'): 'SRP',
    ('BA', 'BA-X05~'): 'SRP', ('BA', 'BA-X06~'): 'SRP', ('BA', 'BA-X07~'): 'SRP',
}
ADMIN1_BY_CODE = {
    'BIH-3153': ('BA', 'BIH'),  # Posavina Canton is in the Federation; Natural Earth files it as BA-SRP.
}

MON, TUE, WED, THU, FRI, SAT, SUN = range(7)


def fixed(month, day):
    return {'month': month, 'day': day}


def nth(month, weekday, n):
    """The n-th weekday (0 = Monday) of a month; n = -1 is the last."""
    return {'month': month, 'weekday': weekday, 'nth': n}


def from_easter(days):
    return {'easter': days}


def rule(name, kind, when, first, last=None, every=None):
    """A day of a country's own table from its first year to its last (inclusive); every = (n, r) keeps the years
    whose remainder by n is r."""
    entry = {'name': name, 'kind': kind, **when, 'from': first}
    if last is not None:
        entry['to'] = last
    if every is not None:
        entry['every'] = list(every)
    return entry


# Flag days and traditions per country, written from the flag-day regulations and customs. Flag days that are also
# public holidays in the holiday data are not repeated here.
RULES = {
    'NO': {
        'source': 'Forskrift angående bruk av statsflagget og handelsflagget (FOR-1927-10-21-9733) § 4; traditions',
        'days': [
            rule("Mother's Day", 'tradition', nth(2, SUN, 2), 1919),
            rule("Father's Day", 'tradition', nth(11, SUN, 2), 1949),
            rule("Valentine's Day", 'tradition', fixed(2, 14), 1990),
            rule('Shrovetide Sunday', 'tradition', from_easter(-49), 1900),
            rule('Midsummer Eve', 'tradition', fixed(6, 23), 1900),
            rule('Halloween', 'tradition', fixed(10, 31), 2000),
            rule('Lucia', 'tradition', fixed(12, 13), 1900),
            rule('Christmas Eve', 'tradition', fixed(12, 24), 1900),
            rule("New Year's Eve", 'tradition', fixed(12, 31), 1900),
            rule('Princess Ingrid Alexandra', 'flag', fixed(1, 21), 2022),
            rule('Sámi National Day', 'flag', fixed(2, 6), 2004),
            rule('King Harald', 'flag', fixed(2, 21), 1957),
            rule('Liberation Day', 'flag', fixed(5, 8), 1946),
            rule('Union Dissolution Day', 'flag', fixed(6, 7), 1906),
            rule('Queen Sonja', 'flag', fixed(7, 4), 1968),
            rule('Crown Prince Haakon', 'flag', fixed(7, 20), 1973),
            rule('Olsok', 'flag', fixed(7, 29), 1900),
            rule('Crown Princess Mette-Marit', 'flag', fixed(8, 19), 2001),
            # Election day of the Storting: the second Monday of September every fourth year.
            rule('Storting Election Day', 'flag', nth(9, MON, 2), 2001, every=(4, 1)),
        ],
    },
    'SE': {
        'source': 'Förordning (1982:270) om allmänna flaggdagar; traditions',
        'days': [
            rule("Mother's Day", 'tradition', nth(5, SUN, -1), 1919),
            rule("Father's Day", 'tradition', nth(11, SUN, 2), 1931),
            rule('Lucia', 'tradition', fixed(12, 13), 1900),
            rule('Walpurgis Night', 'tradition', fixed(4, 30), 1900),
            rule("King Carl XVI Gustaf's name day", 'flag', fixed(1, 28), 1974),
            rule("Crown Princess Victoria's name day", 'flag', fixed(3, 12), 1980),
            rule("King Carl XVI Gustaf's birthday", 'flag', fixed(4, 30), 1974),
            rule("Veterans' Day", 'flag', fixed(5, 29), 2018),
            # The National Day became a public holiday in 2005; before then it was the flag day of the Swedish flag.
            rule("National Day and Swedish Flag Day", 'flag', fixed(6, 6), 1916, last=2004),
            rule("Crown Princess Victoria's birthday", 'flag', fixed(7, 14), 1980),
            rule("Queen Silvia's name day", 'flag', fixed(8, 8), 1976),
            rule('United Nations Day', 'flag', fixed(10, 24), 1982),
            rule('Gustavus Adolphus Day', 'flag', fixed(11, 6), 1982),
            rule('Nobel Day', 'flag', fixed(12, 10), 1982),
            rule("Queen Silvia's birthday", 'flag', fixed(12, 23), 1976),
            # Election day of the Riksdag: the third Sunday of September, from 2014 the second.
            rule('Riksdag Election Day', 'flag', nth(9, SUN, 3), 1994, last=2010, every=(4, 2)),
            rule('Riksdag Election Day', 'flag', nth(9, SUN, 2), 2014, every=(4, 2)),
        ],
    },
    'DK': {
        'source': "Justitsministeriet, officielle flagdage; traditions",
        'days': [
            rule("Mother's Day", 'tradition', nth(5, SUN, 2), 1929),
            rule("Father's Day", 'tradition', fixed(6, 5), 1900),
            rule("Queen Mary's birthday", 'flag', fixed(2, 5), 2004),
            rule("Princess Marie's birthday", 'flag', fixed(2, 6), 2008),
            rule('Occupation of Denmark', 'flag', fixed(4, 9), 1946),
            rule("Queen Margrethe's birthday", 'flag', fixed(4, 16), 1953),
            rule("Princess Isabella's birthday", 'flag', fixed(4, 21), 2025),
            rule('Liberation Day', 'flag', fixed(5, 5), 1946),
            rule("King Frederik's birthday", 'flag', fixed(5, 26), 1968),
            # The holiday data has Constitution Day as an observance only; it is a flag day.
            rule('Constitution Day', 'flag', fixed(6, 5), 1900),
            rule("Prince Joachim's birthday", 'flag', fixed(6, 7), 1969),
            rule('Valdemar Day and Reunification Day', 'flag', fixed(6, 15), 1921),
            rule('Flag Day for Danes Deployed Abroad', 'flag', fixed(9, 5), 2009),
            rule("Crown Prince Christian's birthday", 'flag', fixed(10, 15), 2005),
        ],
    },
    'US': {
        'source': '4 U.S.C. § 6(d) (Flag Code); traditions',
        'days': [
            rule("Mother's Day", 'tradition', nth(5, SUN, 2), 1914),
            rule("Father's Day", 'tradition', nth(6, SUN, 3), 1972),
            rule("Valentine's Day", 'tradition', fixed(2, 14), 1900),
            rule('Halloween', 'tradition', fixed(10, 31), 1900),
            rule('Christmas Eve', 'tradition', fixed(12, 24), 1900),
            rule("New Year's Eve", 'tradition', fixed(12, 31), 1900),
            rule('Inauguration Day', 'flag', fixed(1, 20), 1945, every=(4, 1)),
            rule("Lincoln's Birthday", 'flag', fixed(2, 12), 1942),
            rule('Easter Sunday', 'flag', from_easter(0), 1942),
            rule('Armed Forces Day', 'flag', nth(5, SAT, 3), 1950),
            rule('Flag Day', 'flag', fixed(6, 14), 1942),
            rule('National Korean War Veterans Armistice Day', 'flag', fixed(7, 27), 2009),
            rule('Constitution Day', 'flag', fixed(9, 17), 2004),
            rule('Navy Day', 'flag', fixed(10, 27), 1942),
        ],
    },
    'GB': {
        'source': 'UK Government designated days for flying the Union Flag; traditions',
        'days': [
            rule('Mothering Sunday', 'tradition', from_easter(-21), 1900),
            rule("Father's Day", 'tradition', nth(6, SUN, 3), 1950),
            rule('Bonfire Night', 'tradition', fixed(11, 5), 1900),
            rule('Halloween', 'tradition', fixed(10, 31), 1900),
            rule("Accession Day", 'flag', fixed(2, 6), 1953, last=2022),
            rule('Commonwealth Day', 'flag', nth(3, MON, 2), 1977),
            rule("The Queen's birthday", 'flag', fixed(4, 21), 1952, last=2022),
            rule('Coronation Day', 'flag', fixed(6, 2), 1954, last=2022),
            rule('Coronation Day', 'flag', fixed(5, 6), 2024),
            rule("The King's birthday", 'flag', fixed(11, 14), 2022),
            rule('Remembrance Sunday', 'flag', nth(11, SUN, 2), 1946),
        ],
    },
    'GR': {
        'source': 'traditions',
        'days': [
            rule("Mother's Day", 'tradition', nth(5, SUN, 2), 1900),
            rule("Father's Day", 'tradition', nth(6, SUN, 3), 1900),
        ],
    },
    'IT': {
        'source': "Legge 671/1996, D.P.R. 121/2000 art. 2, Legge 222/2012 (esposizione della bandiera); traditions",
        'days': [
            rule("Mother's Day", 'tradition', nth(5, SUN, 2), 2000),
            rule("Father's Day", 'tradition', fixed(3, 19), 1900),
            rule('Tricolour Day', 'flag', fixed(1, 7), 1997),
            rule('Lateran Pacts', 'flag', fixed(2, 11), 2000),
            rule('National Unity Day', 'flag', fixed(3, 17), 2013),
            rule('Europe Day', 'flag', fixed(5, 9), 2000),
            rule('Saints Francis and Catherine', 'flag', fixed(10, 4), 2005),
            rule('United Nations Day', 'flag', fixed(10, 24), 2000),
            rule('National Unity and Armed Forces Day', 'flag', fixed(11, 4), 2000),
        ],
    },
    'LV': {
        'source': 'Latvijas valsts karoga likums (2009) § 7; traditions',
        'days': [
            rule("Mother's Day", 'tradition', nth(5, SUN, 2), 1922),
            rule("Father's Day", 'tradition', nth(9, SUN, 2), 2008),
            rule('Remembrance Day of the Victims of Communist Genocide', 'flag', fixed(3, 25), 2010),
            rule('Remembrance Day of the Victims of Communist Terror', 'flag', fixed(6, 14), 2010),
            rule('Day of the Occupation of Latvia', 'flag', fixed(6, 17), 2010),
            rule('Remembrance Day of the Victims of the Holocaust', 'flag', fixed(7, 4), 2010),
            rule('Restoration of De Facto Independence', 'flag', fixed(8, 21), 2010),
            rule("Lāčplēsis Day", 'flag', fixed(11, 11), 2010),
            rule('Remembrance Day of the Victims of Communist Genocide (December)', 'flag', nth(12, SUN, 1), 2010),
        ],
    },
    'FR': {
        'source': 'traditions',
        'days': [rule("Father's Day", 'tradition', nth(6, SUN, 3), 1952)],
    },
    'CZ': {
        'source': 'traditions',
        'days': [rule("Mother's Day", 'tradition', nth(5, SUN, 2), 1923)],
    },
}


def normalized_sha256(path):
    """The SHA-256 of a text file with CRLF line ends read as LF, so every checkout of the file gives one value."""
    return hashlib.sha256(Path(path).read_bytes().replace(b'\r\n', b'\n')).hexdigest()


def english_language(entity):
    languages = tuple(getattr(entity, 'supported_languages', ()) or ())
    return 'en_US' if 'en_US' in languages else ('en_GB' if 'en_GB' in languages else None)


def estimated_pattern(entity):
    """A pattern that finds the estimated-date label in this entity's language ('%s (estimated)')."""
    label = getattr(entity, 'estimated_label', None)
    if not label:
        return None
    text = entity.tr(label) if hasattr(entity, 'tr') else label
    if '%s' not in text:
        return None
    before, after = text.split('%s', 1)
    return re.compile('^' + re.escape(before) + '(.*)' + re.escape(after) + '$')


def names_of(entity, value):
    names = value.split('; ')
    pattern = estimated_pattern(entity)
    if pattern is not None:
        names = [pattern.sub(r'\1', name) for name in names]
    return names


def local_names(english, names, native_names):
    """The native name of each English name of one date, or ''. The names of a date are sorted in each language, so
    they are paired through the English translation of each native name (the source's own names are the native ones),
    not by position; a last name left on each side belongs together."""
    if not native_names:
        return [''] * len(names)
    translated = {}
    for native_name in native_names:
        translated.setdefault(english.tr(native_name), native_name)
    paired = [translated.get(name, '') for name in names]
    unpaired = [index for index, local in enumerate(paired) if not local]
    left = [native_name for native_name in native_names if native_name not in paired]
    if len(unpaired) == 1 and len(left) == 1:
        paired[unpaired[0]] = left[0]
    return paired


def entity_rows(code, subdivision, category, language):
    """The holidays of one country or subdivision, category and language for every year of the pack."""
    kwargs = {'subdiv': subdivision, 'years': range(FIRST_YEAR, LAST_YEAR + 1), 'categories': (category,)}
    if language is not None:
        kwargs['language'] = language
    return holidays.country_holidays(code, **kwargs)


def country_rows(code, subdivisions):
    base = holidays.country_holidays(code)
    english = english_language(base)
    native = getattr(base, 'default_language', None)
    if native == english:
        native = None
    categories = sorted((category for category in base.supported_categories if category in KIND), key=lambda category: category != 'public')

    def collect(subdivision):
        found = {}
        for category in categories:
            en = entity_rows(code, subdivision, category, english)
            nat = entity_rows(code, subdivision, category, native) if native else None
            for day, value in sorted(en.items()):
                names = names_of(en, value)
                native_names = names_of(nat, nat[day]) if nat is not None and day in nat else None
                for name, local in zip(names, local_names(en, names, native_names)):
                    if DROP.search(name):
                        continue
                    name = ENGLISH.get(name, name)
                    key = (day.isoformat(), KIND[category], name)
                    # One entry per date and name; a public holiday wins over an observance of the same name.
                    if (day.isoformat(), 'public', name) in found:
                        continue
                    if KIND[category] == 'public':
                        found.pop((day.isoformat(), 'observance', name), None)
                    found.setdefault(key, '' if local == name else local)
        return found

    national = collect(None)
    rows = [[day, '', kind, name, local] for (day, kind, name), local in national.items()]
    for subdivision in subdivisions:
        own = collect(subdivision)
        for (day, kind, name), local in own.items():
            if (day, kind, name) not in national:
                rows.append([day, subdivision, kind, name, local])
        for (day, kind, name) in national:
            if (day, kind, name) not in own:
                rows.append([day, subdivision, NOT_HERE, name, ''])
    rows.sort(key=lambda row: (row[0], row[1], row[2] != 'public', row[3]))
    return rows, english, native


def subdivision_names(entity, subdivisions):
    """Each subdivision's name: the comment beside its code in the country's source, else its first name alias."""
    names = {}
    owner = next((cls for cls in type(entity).__mro__ if 'subdivisions' in cls.__dict__), type(entity))
    try:
        source = inspect.getsource(owner)
    except (OSError, TypeError):
        source = ''
    for code, comment in re.findall(r'^\s*"([^"]+)",\s*#\s*(.+?)\s*$', source, re.M):
        if code in subdivisions and code not in names:
            names[code] = re.sub(r'\s*\([^)]*\)\.?$', '', comment).rstrip('.').strip()
    for alias, code in entity.subdivisions_aliases.items():
        if code not in names and not re.fullmatch(r'[A-Z0-9]{1,4}', alias):
            names[code] = alias
    return [[code, names.get(code, code)] for code in subdivisions]


def admin1_table(path, supported):
    """Natural Earth adm1_code -> [country, holiday subdivision] for every admin-1 region in a country with
    subdivisions; a region with no subdivision of its own is left out (the nation's days apply)."""
    data = json.loads(Path(path).read_text(encoding='utf-8'))
    table, unmatched = {}, {}
    entities = {}
    for feature in data['features']:
        p = feature['properties']
        adm1 = p.get('adm1_code')
        iso = p.get('iso_3166_2') or ''
        country = p.get('iso_a2') if p.get('iso_a2') in supported else iso[:2]
        if not adm1 or country not in supported or not supported[country]:
            continue
        if adm1 in ADMIN1_BY_CODE:
            table[adm1] = list(ADMIN1_BY_CODE[adm1])
            continue
        entity = entities.setdefault(country, holidays.country_holidays(country))
        subdivisions = set(supported[country])
        aliases = entity.subdivisions_aliases
        code = iso.split('-', 1)[1] if '-' in iso else ''
        found = ADMIN1_SUCCESSOR.get((country, iso))
        if found is None and code in subdivisions:
            found = code
        if found is None and code in aliases:
            found = aliases[code]
        if found is None:
            for field in ('name', 'name_en', 'name_local', 'woe_name', 'gn_name', 'gns_name', 'name_alt', 'region', 'geonunit'):
                for name in (p.get(field) or '').split('|'):
                    if name.strip() in aliases:
                        found = aliases[name.strip()]
                        break
                if found is not None:
                    break
        if found is None:
            unmatched.setdefault(country, []).append(f'{iso} {p.get("name")}')
            continue
        table[adm1] = [country, found]
    return dict(sorted(table.items())), unmatched


def as_dates(value, year):
    """Calendar helpers answer with a date, (date, estimated), a set or a generator of those."""
    items = [value] if isinstance(value, (date, tuple)) else list(value or [])
    out = []
    for item in items:
        day = item[0] if isinstance(item, tuple) else item
        if isinstance(day, date) and day.year == year:
            out.append(day.isoformat())
    return sorted(out)


def religious_tables():
    hindu, buddhist = _HinduLunisolar(), _BuddhistLunisolar()
    tables = {'hindu': [], 'buddhist': []}
    for year in range(RELIGIOUS_YEARS[0], RELIGIOUS_YEARS[1] + 1):
        for name, fn in [('Holi', hindu.holi_date), ('Diwali', hindu.diwali_date), ('Navratri', hindu.sharad_navratri_date),
                         ('Dussehra', hindu.dussehra_date), ('Janmashtami', hindu.janmashtami_date),
                         ('Raksha Bandhan', hindu.raksha_bandhan_date), ('Ganesh Chaturthi', hindu.ganesh_chaturthi_date)]:
            tables['hindu'] += [[day, name] for day in as_dates(fn(year), year)]
        tables['buddhist'] += [[day, 'Vesak'] for day in as_dates(buddhist.vesak_date(year), year)]
    for rows in tables.values():
        rows.sort()
    return tables


def religious_reference():
    """The dates python-holidays gives for the days the sidecar computes itself, per year."""
    hebrew, islamic, chinese = _HebrewLunisolar(), _IslamicLunar(), _ChineseLunisolar()
    reference = {}
    for year in range(RELIGIOUS_YEARS[0], RELIGIOUS_YEARS[1] + 1):
        row = {'easter': [easter(year).isoformat()], 'orthodoxEaster': [easter(year, EASTER_ORTHODOX).isoformat()]}
        for name, fn in [('purim', hebrew.purim_date), ('passover', hebrew.passover_date), ('shavuot', hebrew.shavuot_date),
                         ('roshHashanah', hebrew.rosh_hashanah_date), ('yomKippur', hebrew.yom_kippur_date),
                         ('sukkot', hebrew.sukkot_date), ('hanukkah', hebrew.hanukkah_date)]:
            row[name] = as_dates(fn(year), year)
        for name, fn in [('ramadanBegins', islamic.ramadan_beginning_dates), ('eidAlFitr', islamic.eid_al_fitr_dates),
                         ('eidAlAdha', islamic.eid_al_adha_dates), ('islamicNewYear', islamic.hijri_new_year_dates),
                         ('mawlid', islamic.mawlid_dates), ('laylatAlQadr', islamic.laylat_al_qadr_dates)]:
            row[name] = as_dates(fn(year), year)
        for name, fn in [('lunarNewYear', chinese.lunar_new_year_date), ('qingming', chinese.qingming_date),
                         ('dragonBoat', chinese.dragon_boat_date), ('midAutumn', chinese.mid_autumn_date)]:
            row[name] = as_dates(fn(year), year)
        reference[str(year)] = row
    return {'source': SOURCE, 'years': list(RELIGIOUS_YEARS), 'days': reference}


def dumps(value):
    return json.dumps(value, ensure_ascii=False, separators=(',', ':'), sort_keys=True).encode('utf-8')


def write_zip(path, entries):
    path.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(path, 'w') as archive:
        for name, data in sorted(entries.items()):
            info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            archive.writestr(info, data, compresslevel=9)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument('--admin1', required=True, help='Natural Earth ne_10m_admin_1_states_provinces.geojson')
    parser.add_argument('--out', default=str(REPO / 'sidecar/Minnex.Photos.Sidecar/Calendar/calendar-pack.zip'))
    parser.add_argument('--reference', help='also write the religious reference dates for the sidecar tests here')
    args = parser.parse_args()
    warnings.simplefilter('ignore')
    started = time.time()

    supported = holidays.list_supported_countries(include_aliases=False)
    missing = sorted(code for code, subs in supported.items() if subs and code not in CAPITAL_REGION)
    wrong = sorted(code for code, region in CAPITAL_REGION.items() if region and region not in supported.get(code, ()))
    if missing or wrong:
        sys.exit(f'Capital regions to add: {missing}; capital regions that are not subdivisions: {wrong}')

    entries, countries, total = {}, {}, 0
    for code, subdivisions in sorted(supported.items()):
        rows, english, native = country_rows(code, subdivisions)
        entity = holidays.country_holidays(code)
        entries[f'countries/{code}.json'] = dumps({'country': code, 'rows': rows})
        countries[code] = {
            'rows': len(rows),
            'english': english,
            'native': native,
            'subdivisions': subdivision_names(entity, subdivisions),
            'default': CAPITAL_REGION.get(code, ''),
        }
        total += len(rows)

    admin1, unmatched = admin1_table(args.admin1, supported)
    header = {
        'format': FORMAT,
        'source': SOURCE,
        'years': [FIRST_YEAR, LAST_YEAR],
        'generator': {
            'script': normalized_sha256(__file__),
            'requirements': normalized_sha256(Path(__file__).with_name('requirements.txt')),
        },
        'countries': countries,
        'admin1': {'source': Path(args.admin1).name, 'regions': admin1},
        'rules': RULES,
    }
    entries['pack.json'] = dumps(header)
    entries['religious.json'] = dumps({'source': SOURCE, 'years': list(RELIGIOUS_YEARS), **religious_tables()})
    out = Path(args.out)
    write_zip(out, entries)
    if args.reference:
        reference = Path(args.reference)
        reference.parent.mkdir(parents=True, exist_ok=True)
        reference.write_bytes(json.dumps(religious_reference(), indent=0, sort_keys=True).encode('utf-8'))

    raw = sum(len(data) for data in entries.values())
    print(f'holidays {holidays.__version__}: {len(supported)} countries, {sum(len(v) for v in supported.values())} subdivisions, '
          f'{FIRST_YEAR}-{LAST_YEAR}: {total} rows; json {raw / 1e6:.1f} MB; zip {out.stat().st_size / 1e6:.2f} MB; '
          f'{time.time() - started:.0f} s')
    print(f'admin-1 regions mapped: {len(admin1)}; countries with unmatched regions: '
          + ', '.join(f'{code} {len(names)}' for code, names in sorted(unmatched.items())))


if __name__ == '__main__':
    main()
