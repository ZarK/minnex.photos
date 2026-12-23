import assert from "node:assert/strict";
import test from "node:test";
import { blurredBy, exportRow, keywordRow, keywordsOf, kindRow, ownText, qualityRow, sensitiveRow, sourceRow, textRow, titleRows } from "../../apps/web/src/photo/rows-about.mjs";
import { cameraRow, captureRow, colorRows, exposureRow, formatRow, originRow, shutter, swatches, videoRow, vividness } from "../../apps/web/src/photo/rows-look.mjs";
import { beaufort, compass, lightOf, noReading, partOfDay, seasonOf, weatherRows } from "../../apps/web/src/photo/rows-weather.mjs";

const plain = (html) => html.replace(/<[^>]+>/g, "");

// ---------- title, caption, text, keywords ----------
test("a title is the user's, else the words in a file name, else an invitation; clearing it reads No title", () => {
	const none = { fileCopies: [{ nameWords: "" }], intent: { values: {} } };
	assert.match(titleRows(none, { editing: "", forms: {} }), /Add a title/);
	const fromName = { fileCopies: [{ nameWords: "" }, { nameWords: "Wedding the altar" }], intent: { values: {} } };
	assert.equal(plain(titleRows(fromName, { editing: "", forms: {} })).slice(0, 44), "TitleWedding the altar ChangeFrom the file n");
	const mine = { intent: { values: { title: { value: { text: "The harbour" }, putBackLogId: "log_1" } } } };
	assert.match(plain(titleRows(mine, { editing: "", forms: {} })), /The harbour ChangeWritten by you · Revert/);
	const cleared = { fileCopies: [{ nameWords: "Wedding" }], intent: { values: { title: { value: { text: "" }, putBackLogId: "log_2" } } } };
	assert.match(plain(titleRows(cleared, { editing: "", forms: {} })), /No title ChangeSet by you · Revert/);
	assert.equal(ownText(none, "title"), null);
});

test("text found in the photo has its white space collapsed and folds over 220 characters", () => {
	const short = { ai: { textInPhoto: { state: "text", text: "  Bakeriet \n\n åpent  " } } };
	assert.equal(plain(textRow(short)), "TextBakeriet åpent");
	const long = "word ".repeat(60).trim();
	const html = textRow({ ai: { textInPhoto: { state: "text", text: long } } });
	assert.match(html, /<details/);
	assert.match(html, /<summary>(word ){39}word …<\/summary>/);
	assert.match(html, /<\/summary>(word ){59}word<\/details>/);
	assert.equal(textRow({ ai: { textInPhoto: { state: "noText" } } }), "");
	const exact = "x".repeat(220);
	assert.doesNotMatch(textRow({ ai: { textInPhoto: { state: "text", text: exact } } }), /<details/);
});

test("the source row names the device, shows scan and Rough sort state, and offers Rough sort actions", () => {
	assert.equal(plain(sourceRow({ values: { deviceLabel: "iPhone 12 mini" } })), "SourceiPhone 12 mini Send to Rough sort");
	assert.equal(plain(sourceRow({ values: {}, capture: { originKind: "social", originApp: "Snapchat", sourceKey: "Snapchat" } })), "SourceSnapchat Send to Rough sort");
	assert.equal(plain(sourceRow({ values: {}, capture: {} })), "SourceNo camera data Send to Rough sort");

	const autoScan = sourceRow({ values: { deviceLabel: "Nikon LS-5000", isScan: true } });
	assert.match(autoScan, /Detected as a scan/);
	assert.match(autoScan, /data-act="tidyscans">Date in Tidy → Rough sort<\/button>/);
	assert.match(autoScan, /data-act="notscan">Not a scan<\/button>/);

	const manualScan = sourceRow({
		values: { deviceLabel: "Snapchat", isScan: true },
		intent: { values: { scan: { value: {}, putBackLogId: "log_scan_1" } } },
	});
	assert.match(manualScan, /In Rough sort/);
	assert.match(manualScan, /data-act="tidyscans">Date in Tidy → Rough sort<\/button>/);
	assert.match(manualScan, /data-act="unmarkscan">Remove from Rough sort<\/button>/);

	const manualScanFallback = sourceRow({
		values: { deviceLabel: "No camera data", isScan: true },
		intent: { values: { scan: { value: {} } } },
	}, { canTidyScans: false });
	assert.match(manualScanFallback, /data-act="unmarkscan">Remove from Rough sort<\/button>/);
	assert.doesNotMatch(manualScanFallback, /data-act="tidyscans"/);

	const rejected = sourceRow({
		values: { deviceLabel: "Canon MG8200 series", isScan: false },
		capture: { originKind: "scan", sourceKind: "scan" },
		intent: { values: { scan_rejection: { value: {}, putBackLogId: "log_rej_1" } } },
	});
	assert.match(rejected, /Marked not a scan by you/);
	assert.match(rejected, /data-act="putback" data-arg="log_rej_1"/);
	assert.match(rejected, /data-act="markscan">Send to Rough sort<\/button>/);
});

test("the kind is in the singular, unsure under 0.6", () => {
	const ai = (over) => ({ ai: { state: "read", contentType: { id: "drawing", singular: "Drawing or painting", share: 0.9, unsure: false, ...over } } });
	assert.equal(plain(kindRow(ai({}))), "KindDrawing or painting");
	assert.equal(plain(kindRow(ai({ unsure: true, id: "photo", singular: "Photo" }))), "KindPhoto (unsure)");
	assert.equal(kindRow({ ai: { state: "notRun" } }), "");
});

test("keywords: the user's own first, 10 curated and 14 tags, one chip per label, taken-away ones left out", () => {
	const curated = Array.from({ length: 12 }, (_, i) => ({ group: "subject", conceptId: `c${i}`, label: `Thing ${i}`, takenAway: i === 1 }));
	const tags = [{ label: "thing 3", takenAway: false }, ...Array.from({ length: 20 }, (_, i) => ({ label: `tag ${i}`, takenAway: i === 0 }))];
	const detail = { ai: { state: "read", ownKeywords: ["harbour"], takenAway: ["Boat"], keywords: curated, tags } };
	const chips = keywordsOf(detail);
	assert.deepEqual(chips.own, ["harbour"]);
	assert.equal(chips.takenAway, 1);
	// Ten curated (one taken away), and the tag with a curated label is that curated keyword: fourteen tags of the rest.
	assert.equal(chips.ai.filter((c) => c.curated).length, 9);
	assert.equal(chips.ai.filter((c) => !c.curated).length, 13, "14 tags, one of them taken away");
	assert.equal(chips.ai.some((c) => c.label === "thing 3"), false);
	assert.equal(chips.ai[0].nodeId, "ai:subject:c0");
	assert.equal(chips.ai.find((c) => c.label === "tag 1").nodeId, "ai:tag:tag 1");
	const html = keywordRow(detail, { adding: false, canFilter: true, form: "" });
	assert.match(html, /aria-label="Remove harbour"/);
	assert.match(html, /aria-label="Not Thing 0"/);
	assert.match(html, /1 keyword removed · /);
	assert.match(html, /\+ Keyword/);
});

test("the Keywords row shows for a photo with no analysis, with only a way to add", () => {
	const html = keywordRow({ ai: { state: "notRun", ownKeywords: [], takenAway: [] } }, { adding: false, canFilter: true, form: "" });
	assert.equal(plain(html), "Keywords+ Keyword");
});

test("quality reads sharpness, appeal and look-alikes", () => {
	const detail = { ai: { state: "read", sharpness: { band: "soft" }, appeal: { band: "good" } }, similar: { nearDuplicateGroup: { id: 3, size: 4 } } };
	assert.equal(plain(qualityRow(detail, { canFilter: true })), "Qualitya little soft · good · has look-alikes");
	assert.equal(plain(qualityRow({ ...detail, similar: {} }, { canFilter: true })), "Qualitya little soft · good");
});

// ---------- sensitive ----------
const sensitive = (over) => ({ ai: { sensitive: { assessed: true, state: "notSensitive", decidedBy: "classifier", flagged: false, categories: [], confidence: "low", p: 0.0064, highestReading: { label: "Private documents or screens", p: 0.0064 }, flaggedDisplay: "blur", ...over } } });

test("the sensitive row says the state, the reading and offers only 3-way override actions", () => {
	const html = sensitiveRow(sensitive({}));
	assert.match(plain(html), /^SensitiveNot sensitiveHighest reading: private documents or screens · 0\.6%/);
	const actions = [...html.matchAll(/data-arg="(\w+)"/g)].map((m) => m[1]);
	assert.deepEqual(actions, ["sensitive"]);
	const flagged = sensitiveRow(sensitive({ state: "blurred", flagged: true, categories: [{ label: "Partial or explicit adult/intimate exposure" }, { label: "Private documents or screens" }], confidence: "high", p: 0.64 }));
	assert.match(plain(flagged), /BlurredPartial or explicit adult\/intimate exposure, Private documents or screens · high confidence \(64%\)/);
	assert.deepEqual([...flagged.matchAll(/data-arg="(\w+)"/g)].map((m) => m[1]), ["sensitive", "not"]);
	assert.doesNotMatch(flagged.toLowerCase(), /nudity/);
	const shown = sensitiveRow(sensitive({ state: "blurred", flagged: true, flaggedDisplay: "show", categories: [{ label: "Partial or explicit adult/intimate exposure" }], confidence: "high", p: 0.64 }));
	assert.match(plain(shown), /^SensitiveSensitivePartial or explicit adult\/intimate exposure/);
});

test("a choice of the user's is named, and offers Reset plus the other classification", () => {
	const asSensitive = sensitiveRow(sensitive({ state: "blurred", decidedBy: "you", flaggedDisplay: "show" }));
	assert.match(plain(asSensitive), /Sensitive · your choice/);
	assert.deepEqual([...asSensitive.matchAll(/data-arg="(\w+)"/g)].map((m) => m[1]), ["not", "restore"]);
	assert.match(asSensitive, />Reset<\/button>/);
	const asNotSensitive = sensitiveRow(sensitive({ state: "notSensitive", decidedBy: "you", flaggedDisplay: "blur" }));
	assert.match(plain(asNotSensitive), /Not sensitive · your choice/);
	assert.deepEqual([...asNotSensitive.matchAll(/data-arg="(\w+)"/g)].map((m) => m[1]), ["sensitive", "restore"]);
	assert.match(sensitiveRow(sensitive({ state: "needsReview", flaggedDisplay: "blur" })), /Blurred until you review it/);
	assert.match(sensitiveRow(sensitive({ state: "blurred", flaggedDisplay: "hide" })), /Hidden from the library/);
	assert.equal(sensitiveRow({ ai: { sensitive: { assessed: false } } }), "");
});

test("a photo is blurred in the photo view when the state blurs and flagged photos are not shown", () => {
	assert.equal(blurredBy(sensitive({ state: "blurred", flaggedDisplay: "blur" })), true);
	assert.equal(blurredBy(sensitive({ state: "needsReview", flaggedDisplay: "blur" })), true);
	assert.equal(blurredBy(sensitive({ state: "blurred", flaggedDisplay: "hide" })), true);
	assert.equal(blurredBy(sensitive({ state: "blurred", flaggedDisplay: "show" })), false);
	assert.equal(blurredBy(sensitive({ state: "needsReview", flaggedDisplay: "show" })), false);
	assert.equal(blurredBy(sensitive({ state: "notSensitive", decidedBy: "you" })), false);
	assert.equal(blurredBy({ ai: { sensitive: { assessed: false } } }), null);
	assert.equal(blurredBy(null), null);
});

// ---------- weather ----------
const known = { known: true, rough: false, dateOnly: false, local: "2014-07-12T14:32:00" };
const hour = {
	state: "hour",
	location: { source: "gps", lat: 60, lon: 10 },
	reading: {
		detail: "Light rain", temperature: 14.2, feelsLike: 11.6, humidity: 82, dewPoint: 11.1, precipitation: 0.8, snowfall: 1.2, snowDepth: 0.15, cloudCover: 75, cloudLow: 40, cloudMid: 20, cloudHigh: 60,
		wind: 18.4, windDirection: 225, gusts: 33.7, pressureSeaLevel: 1008.2, visibility: 24000, uvIndex: 4, isDay: true, sunshineMinutes: 38, hour: "14:00", sunElevation: 23.4,
		minutesFromSunrise: 620, minutesToSunset: 479, api: "historicalForecast", model: "best_match",
		day: { high: 16.4, low: 9.1, precipitation: 4.2, precipitationHours: 5, sunrise: "04:12", sunset: "22:31" },
	},
};

test("an hourly reading has the rows Weather, Wind, Air, Clouds, Wet and Sun and a footnote", () => {
	const text = plain(weatherRows(hour, known, { hasLocation: true, latitude: 60, canSettings: false }));
	assert.match(text, /WeatherLight rain · 14 °C · feels like 12 °CThat day 9° to 16°, 4\.2 mm over 5 h/);
	assert.match(text, /Wind18 km\/h SW \(225°\), gusts 34 · gentle breeze/);
	assert.match(text, /Airhumidity 82% · dew point 11 °C · 1,008 hPa/);
	assert.match(text, /Clouds75% \(low 40, mid 20, high 60\) · visibility 24 km/);
	assert.match(text, /Precipitation0\.8 mm this hour · 1\.2 cm snowfall · 15 cm snow on the ground/);
	assert.match(text, /SunAfternoon · daylight · sun 23° · up 04:12, down 22:31 · 38 min sunshine · UV 4 · summer/);
	assert.match(text, /Open-Meteo\.com \(CC BY 4\.0\) historical forecast · 14:00 local · at the photo’s location/);
});

test("rows leave out what the reading does not hold, and dry means a sum of zero, not a missing sum", () => {
	const thin = { state: "hour", location: { source: "place" }, reading: { detail: "Clear", temperature: 20, sunElevation: -8, hour: "23:00", api: "archive", model: "era5", day: { high: 25, low: 12, precipitation: 0 }, isDay: false } };
	const text = plain(weatherRows(thin, { ...known, local: "2014-07-12T23:10:00" }, { hasLocation: true, latitude: null, canSettings: false }));
	assert.match(text, /WeatherClear · 20 °CThat day 12° to 25°, dry/);
	assert.doesNotMatch(text, /Wind|Air|Clouds|Wet|UV|sunshine/);
	assert.match(text, /Open-Meteo\.com \(CC BY 4\.0\) ERA5 archive \(era5\) · 23:00 local · at its place/);
	const unknownSum = { ...thin, reading: { ...thin.reading, day: { high: 25, low: 12 } } };
	assert.doesNotMatch(plain(weatherRows(unknownSum, known, { hasLocation: true, latitude: 60 })), /dry/);
});

test("a photo known only to the day has the day reading in one row", () => {
	const day = { state: "day", location: { source: "place" }, reading: { api: "archive", model: "era5", day: { detail: "Partly cloudy", high: 16, low: 9, precipitation: 4.2, sunrise: "04:12", sunset: "22:31" } } };
	const text = plain(weatherRows(day, { known: true, rough: false, dateOnly: true, local: "2014-07-12" }, { hasLocation: true, latitude: 60 }));
	assert.equal(text, "WeatherPartly cloudy · 9° to 16° · 4.2 mmThe whole day: only the date is known · sun up 04:12, down 22:31 · Open-Meteo.com (CC BY 4.0) ERA5 archive · at its place");
});

test("each missing weather has its own reason, in the order of the spec", () => {
	const facts = { hasLocation: true, canSettings: true };
	assert.equal(noReading({ state: "not_run" }, { known: false }, facts), "No date to look up");
	assert.equal(noReading({ state: "off" }, { known: true, rough: true }, facts), "Only roughly dated: no weather for a month, season or year");
	assert.equal(noReading({ state: "off" }, known, { ...facts, hasLocation: false }), "No location to look up");
	assert.match(noReading({ state: "off" }, known, facts), /^Weather lookups are off · <button/);
	assert.equal(noReading({ state: "off" }, known, { ...facts, canSettings: false }), "Weather lookups are off");
	assert.equal(noReading({ state: "unreachable" }, known, facts), "Weather unavailable — will retry automatically.");
	assert.equal(noReading({ state: "no_data" }, known, facts), "No data for that hour");
	assert.equal(noReading({ state: "no_data" }, { ...known, dateOnly: true }, facts), "No data for that day");
	assert.equal(noReading({ state: "pending" }, known, facts), "Not looked up yet");
	assert.equal(noReading({ state: "not_run" }, known, facts), "Not looked up yet");
	// Never "No data" for a service that could not be reached.
	assert.doesNotMatch(noReading({ state: "unreachable" }, known, facts), /No data/);
	assert.match(plain(weatherRows({ state: "off" }, known, { hasLocation: true, canSettings: false })), /^WeatherWeather lookups are off$/);
});

test("compass points, Beaufort names, light, part of day and season", () => {
	assert.equal(compass(225), "SW");
	assert.equal(compass(0), "N");
	assert.equal(compass(359), "N");
	assert.equal(compass(null), "");
	assert.equal(beaufort(0.5), "calm");
	assert.equal(beaufort(18.4), "gentle breeze");
	assert.equal(beaufort(200), "hurricane force");
	assert.equal(lightOf(10), "daylight");
	assert.equal(lightOf(0), "golden");
	assert.equal(lightOf(-5), "blue");
	assert.equal(lightOf(-10), "twilight");
	assert.equal(lightOf(-20), "night");
	// Sunrise 04:12 (252), sunset 22:31 (1351).
	assert.equal(partOfDay(60, 252, 1351, -20), "night");
	assert.equal(partOfDay(270, 252, 1351, 2), "dawn");
	assert.equal(partOfDay(600, 252, 1351, 40), "morning");
	assert.equal(partOfDay(900, 252, 1351, 40), "afternoon");
	assert.equal(partOfDay(1300, 252, 1351, 3), "evening");
	assert.equal(partOfDay(1360, 252, 1351, -1), "dusk");
	assert.equal(partOfDay(600, null, null, 30), "morning");
	assert.equal(partOfDay(800, null, null, 30), "afternoon");
	assert.equal(partOfDay(800, null, null, -30), "night");
	assert.equal(seasonOf(7, 60), "summer");
	assert.equal(seasonOf(7, -30), "winter");
	assert.equal(seasonOf(12, null), "winter");
});

// ---------- colours and capture ----------
const palette = [
	{ hex: "#d2d1c3", share: 33.4, background: false, skin: false, lab: [83.6, -2.3, 7.2] },
	{ hex: "#0f100e", share: 20.8, background: true, skin: false, lab: [4.6, -0.5, 0.7] },
	{ hex: "#bf8c78", share: 1.3, background: false, skin: true, lab: [62.7, 16.7, 18.3] },
	...Array.from({ length: 5 }, (_, i) => ({ hex: `#11223${i}`, share: 5 - i, background: false, skin: false, lab: [1, 1, 1] })),
];

test("the palette is up to five colours that are not background, each a button with its hex as its name", () => {
	assert.equal(swatches({ palette }).length, 5);
	assert.equal(swatches({ palette }).some((c) => c.background), false);
	const html = colorRows({ state: "analyzed", palette, shadeLabel: "Silver", temperature: "neutral", kelvin: 6250, colorfulness: 38, brightness: 58, saturation: 20, contrast: 31, dynamicRange: 9.5, key: "high", blackAndWhite: false });
	assert.match(html, /aria-label="#d2d1c3"/);
	assert.match(html, /data-tip="Photos with this color · 33%"/);
	assert.match(html, /data-tip="#0f100e 21%, background"/);
	assert.match(html, /data-tip="#bf8c78 1%, skin"/);
	assert.match(plain(html), /Silver · neutral · 6,250 K/);
	assert.match(plain(html), /ToneModerately colorful · brightness 58% · saturation 20% · contrast 31 · 9\.5 EV · high-key/);
	assert.equal(colorRows({ state: "notAnalyzed" }), "");
});

test("a colour without a temperature reading has no kelvin part", () => {
	const html = colorRows({ state: "analyzed", palette: palette.slice(0, 1), shadeLabel: "Onyx", temperature: "neutral", colorfulness: 5 });
	assert.doesNotMatch(plain(html), /K$|K</);
	assert.match(plain(html), /Onyx · neutral/);
	assert.equal(vividness(5), "Not colorful");
	assert.equal(vividness(14.9), "Not colorful");
	assert.equal(vividness(15), "Slightly colorful");
	assert.equal(vividness(120), "Extremely colorful");
});

test("camera, exposure and capture rows read as the spec words them", () => {
	const detail = {
		values: { cameraMake: "Apple", cameraModel: "iPhone 14 Pro" },
		capture: { lensClass: "telephoto", zoomStep: 3, focal35mm: 77, exposure: { fNumber: 2.8, exposureSeconds: 1 / 120, iso: 64 }, modes: ["portrait", "live", "night"] },
	};
	assert.equal(plain(cameraRow(detail)), "CameraiPhone 14 Pro — telephoto, 3×");
	assert.equal(plain(exposureRow(detail)), "Exposure77 mm · ƒ/2.8 · 1/120 s · ISO 64");
	assert.equal(plain(captureRow(detail)), "CaptureLive Photo · Portrait · Night");
	assert.equal(plain(cameraRow({ values: { cameraMake: "Canon", cameraModel: "EOS 5D" }, capture: { lensName: "EF 24-70mm f/2.8L" } })), "CameraCanon EOS 5D — EF 24-70mm f/2.8L");
	assert.equal(plain(cameraRow({ values: { cameraMake: "Sony" }, capture: {} })), "CameraSony");
	assert.equal(plain(cameraRow({ capture: { lensClass: "front", zoomStep: 1, model: "iPhone 12" } })), "CameraiPhone 12 — front camera");
	assert.equal(shutter(0.5), "0.5");
	assert.equal(shutter(2), "2");
	assert.equal(shutter(1 / 120), "1/120");
	assert.equal(shutter(0.25), "1/4");
	assert.equal(shutter(1 / 3), "0.3");
	assert.equal(shutter(2.5), "2.5");
});

test("video, format and origin rows", () => {
	assert.equal(plain(videoRow({ capture: { video: { durationSeconds: 3725, framesPerSecond: 60, codec: "hevc" } } })), "Video1:02:05 · 60 fps · HEVC");
	assert.equal(plain(videoRow({ capture: { video: { durationSeconds: 14, framesPerSecond: 30, codec: "vp9" } } })), "Video0:14 · 30 fps");
	assert.equal(videoRow({ capture: {} }), "");
	assert.equal(plain(formatRow({ capture: { format: "heic", pixels: [4032, 3024], megapixels: 12.2, fileSize: 2_400_000 } })), "FormatHEIC · 4,032 × 3,024 · 12.2 MP · 2.4 MB");
	assert.equal(plain(formatRow({ capture: { format: "mov", pixels: [1080, 1920] } })), "FormatMOV · 1,080 × 1,920");
	assert.equal(plain(originRow({ capture: { originKind: "social", originApp: "Instagram" } })), "OriginSaved from Instagram");
	assert.doesNotMatch(plain(originRow({ capture: { originKind: "edited", originApp: "Lightroom" } })), /Edited/);
	assert.equal(plain(originRow({ capture: { originKind: "scan", originApp: "VueScan" } })), "OriginScanned with VueScan");
	assert.equal(plain(originRow({ capture: { originKind: "screenshot", formatKind: "video" } })), "OriginScreen recording");
	assert.equal(plain(originRow({ capture: { originKind: "none" } })), "OriginNo camera data");
	assert.equal(originRow({ capture: { originKind: "camera" } }), "");
});

test("the Excluded row offers Exclude from library when included, and Excluded, Include and Revert when excluded", () => {
	const inside = exportRow({ intent: { values: {} } });
	assert.equal(plain(inside), "ExcludedExclude from library");
	assert.equal([...inside.matchAll(/data-act="leaveout"/g)].length, 1);
	assert.doesNotMatch(inside, /data-arg=|Junk|Screenshot|Worse copy|Put back/);
	const out = { intent: { values: { export: { value: {}, putBackLogId: "log_4" } } } };
	assert.equal(plain(exportRow(out)), "ExcludedExcluded IncludeSet by you · Revert");
	assert.match(exportRow(out), /data-act="keepin"/);
	assert.match(exportRow(out), /data-act="putback" data-arg="log_4">Revert</);
	assert.doesNotMatch(exportRow(out), /data-act="leaveout"|Put back/);
	const withoutLog = { intent: { values: { export: { value: {} } } } };
	assert.equal(plain(exportRow(withoutLog)), "ExcludedExcluded IncludeSet by you");
});

test("a photo shows its five strongest keywords, the rest behind more, and all of the user's own", () => {
	const keywords = Array.from({ length: 4 }, (_, i) => ({ label: `K${i}`, group: "subject", conceptId: `k${i}`, p: 0.9 - i / 10, z: 5 }));
	const tags = Array.from({ length: 6 }, (_, i) => ({ label: `T${i}` }));
	const detail = { ai: { keywords, tags, ownKeywords: ["Mine 1", "Mine 2"], takenAway: [] } };
	const short = keywordRow(detail, { adding: false, canFilter: true, form: "" });
	assert.deepEqual([...short.matchAll(/data-act="filterai"[^>]*>([^<]+)</g)].map((m) => m[1]), ["K0", "K1", "K2", "K3", "T0"], "the curated keywords come before the open tags");
	assert.match(short, /data-act="morekw">\+ 5 more</);
	assert.equal((short.match(/kwchip mine/g) ?? []).length, 2);
	const all = keywordRow(detail, { adding: false, canFilter: true, form: "", all: true });
	assert.equal((all.match(/data-act="filterai"/g) ?? []).length, 10);
	assert.match(all, /data-act="lesskw">Fewer</);
	const few = keywordRow({ ai: { keywords: keywords.slice(0, 2), tags: [], ownKeywords: [], takenAway: [] } }, { adding: false, canFilter: true, form: "" });
	assert.doesNotMatch(few, /morekw|lesskw/);
});
