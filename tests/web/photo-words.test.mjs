import assert from "node:assert/strict";
import test from "node:test";
import { parseDay, dayShown, yearPageStart } from "../../apps/web/src/photo/daypick.mjs";
import {
	cameraText, dayText, distanceText, headingDay, isStandInTime, metresBetween, percentText, pixelsText, plural, roughLabel, sizeText, splitLocal, whenText,
} from "../../apps/web/src/photo/words.mjs";

test("a local time is split into its parts, with or without a time of day", () => {
	assert.deepEqual(splitLocal("2014-07-12T14:32:05"), { year: 2014, month: 7, day: 12, time: "14:32", seconds: "05", fraction: null });
	assert.equal(splitLocal("2014-07-12T14:32:05.777").fraction, ".777");
	assert.equal(splitLocal("2014-07-12+02:00").time, null);
	assert.equal(splitLocal("2021-07-23T14:18:00+02:00").time, "14:18");
	assert.equal(splitLocal("not a time"), null);
});

test("a time of exactly 16:00:00 or 00:00:00 with no fraction is a stand-in time", () => {
	assert.equal(isStandInTime("2012-09-01T16:00:00"), true);
	assert.equal(isStandInTime("2012-09-01T16:00:00.777"), true);
	assert.equal(isStandInTime("2012-09-01T00:00:00"), true);
	assert.equal(isStandInTime("2012-09-01T00:00:00.250"), false);
	assert.equal(isStandInTime("2012-09-01T16:00:00.123"), false);
	assert.equal(isStandInTime("2012-09-01T16:00:01"), false);
	assert.equal(isStandInTime("2012-09-01"), false);
});

test("dates read as the spec words them", () => {
	assert.equal(dayText("2014-07-12T14:32:00"), "Sat 12 Jul 2014");
	assert.equal(headingDay("2014-07-12T14:32:00"), "Saturday 12 July 2014");
	assert.equal(whenText("2014-07-12T14:32:00"), "Sat 12 Jul 2014, 14:32");
	assert.equal(whenText("2014-07-12T14:32:00", false), "Sat 12 Jul 2014");
	assert.equal(whenText(null), "No date");
});

test("a rough date has its short label", () => {
	assert.equal(roughLabel({ precision: "season", season: "summer", year: 1987 }), "Summer 1987");
	assert.equal(roughLabel({ precision: "month", month: 5, year: 1987 }), "May 1987");
	assert.equal(roughLabel({ precision: "year", year: 1987 }), "1987");
	assert.equal(roughLabel({ precision: "range", fromYear: 1985, toYear: 1990 }), "1985–1990");
	assert.equal(roughLabel({ precision: "about", year: 1975 }), "Around 1975");
});

test("sizes use decimal units and at least one kilobyte", () => {
	assert.equal(sizeText(2_400_000), "2.4 MB");
	assert.equal(sizeText(880_400), "880 KB");
	assert.equal(sizeText(120), "1 KB");
	assert.equal(pixelsText(4032, 3024), "4,032 × 3,024");
	assert.equal(plural(1, "file"), "1 file");
	assert.equal(plural(4, "file"), "4 files");
});

test("percentages keep a decimal below 10% and say so below 0.1%", () => {
	assert.equal(percentText(0.62), "62%");
	assert.equal(percentText(0.1), "10%");
	assert.equal(percentText(0.004), "0.4%");
	assert.equal(percentText(0.0004), "under 0.1%");
});

test("a make goes in front of a model unless the model starts with it or is an iPhone", () => {
	assert.equal(cameraText("Canon", "EOS 5D"), "Canon EOS 5D");
	assert.equal(cameraText("NIKON CORPORATION", "NIKON D90"), "NIKON D90");
	assert.equal(cameraText("Apple", "iPhone 14 Pro"), "iPhone 14 Pro");
	assert.equal(cameraText("Panasonic", ""), "Panasonic");
	assert.equal(cameraText(null, null), "");
});

test("distances are great-circle metres, whole under a kilometre and one decimal above", () => {
	const a = { latitude: 60, longitude: 10 };
	assert.ok(metresBetween(a, a) < 0.001);
	const km = metresBetween(a, { latitude: 60.009, longitude: 10 });
	assert.ok(Math.abs(km - 1001) < 5);
	assert.equal(distanceText(120.4), "120 m");
	assert.equal(distanceText(3410), "3.4 km");
});

test("a typed day is read in the ways people write it", () => {
	assert.equal(parseDay("12.05.1978"), "1978-05-12");
	assert.equal(parseDay("12 May 1978"), "1978-05-12");
	assert.equal(parseDay("12. mai 1978"), "1978-05-12");
	assert.equal(parseDay("May 12, 1978"), "1978-05-12");
	assert.equal(parseDay("1978-05-12"), "1978-05-12");
	assert.equal(parseDay("12/5/1978"), "1978-05-12");
	assert.equal(parseDay(""), "");
	assert.equal(parseDay("31.02.1978"), null);
	assert.equal(parseDay("1978"), null, "a year alone is not a whole date");
	assert.equal(parseDay("12 May 1799"), null);
	assert.equal(parseDay("1 Jan 2031", 2030), null);
	assert.equal(dayShown("1978-05-12"), "12 May 1978");
	assert.equal(dayShown("1978"), "");
});

test("the calendar's page of years holds the year in its middle and never runs past the last year", () => {
	assert.equal(yearPageStart(1978, 2030), 1967);
	assert.equal(yearPageStart(2030, 2030), 2007);
});
