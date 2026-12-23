// The weather at the hour a photo was taken, or the plain reason there is none; in rows, and in one line. Pure: the
// rows are strings, made from the weather part of the detail and from what the photo has now.
import { esc, fmt } from "../ui/format.mjs";
import { joinDot, link, note, row, splitLocal } from "./words.mjs";

const COMPASS = ["N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW"];
const BEAUFORT = [[1, "calm"], [6, "light air"], [12, "light breeze"], [20, "gentle breeze"], [29, "moderate breeze"], [39, "fresh breeze"], [50, "strong breeze"],
	[62, "near gale"], [75, "gale"], [89, "strong gale"], [103, "storm"], [118, "violent storm"], [Infinity, "hurricane force"]];
const SOURCE = { archive: "ERA5 archive", historicalForecast: "historical forecast", forecast: "forecast" };
const WHERE = {
	user: "at the place you gave it",
	gps: "at the photo’s location",
	route: "at the photo’s location",
	inferred: "at the place found for it",
	place: "at its place",
	nearby: "from a photo taken nearby",
};
const PART = { dawn: "Dawn", morning: "Morning", afternoon: "Afternoon", evening: "Evening", dusk: "Dusk", night: "Night" };
const LIGHT = { daylight: "daylight", golden: "golden hour", blue: "blue hour", twilight: "twilight", night: "dark" };

export const compass = (degrees) => (degrees == null ? "" : COMPASS[Math.round(degrees / 22.5) % 16]);
export const beaufort = (kmh) => BEAUFORT[BEAUFORT.findIndex(([max]) => kmh < max)][1];

/** The sun's height names the light: daylight, golden hour, blue hour, twilight or dark. */
export function lightOf(elevation) {
	if (elevation >= 6) return "daylight";
	if (elevation >= -4) return "golden";
	if (elevation >= -6) return "blue";
	if (elevation >= -12) return "twilight";
	return "night";
}

/** Dawn, morning, afternoon, evening, dusk or night, from the day's own sunrise and sunset. */
export function partOfDay(minute, sunrise, sunset, elevation) {
	if (sunrise == null || sunset == null || sunset <= sunrise) return elevation > 0 ? (minute < 720 ? "morning" : "afternoon") : "night";
	if (minute < sunrise - 60 || minute >= sunset + 60) return "night";
	if (minute < sunrise + 30) return "dawn";
	if (minute < 720 && minute < sunset - 60) return "morning";
	if (minute < sunset - 60) return "afternoon";
	if (minute < sunset - 30) return "evening";
	return "dusk";
}

/** The season by month, flipped south of the equator; northern when the latitude is not known. */
export function seasonOf(month, latitude) {
	const north = ["winter", "winter", "spring", "spring", "spring", "summer", "summer", "summer", "autumn", "autumn", "autumn", "winter"][month - 1];
	return (latitude ?? 60) < 0 ? { winter: "summer", summer: "winter", spring: "autumn", autumn: "spring" }[north] : north;
}

const round = (value) => Math.round(value);
const degrees = (value) => `${round(value)} °C`;
const clockMinutes = (text) => (/^\d{2}:\d{2}$/.test(text ?? "") ? Number(text.slice(0, 2)) * 60 + Number(text.slice(3)) : null);

/**
 * Why there is no reading, from what the photo has now and what the engine kept, in the order of the spec.
 * @param {{ known: boolean, rough: boolean, dateOnly: boolean }} taken
 * @param {{ hasLocation: boolean, canSettings: boolean }} facts
 */
export function noReading(weather, taken, { hasLocation, canSettings }) {
	if (!taken.known) return "No date to look up";
	if (taken.rough) return "Only roughly dated: no weather for a month, season or year";
	if (!hasLocation) return "No location to look up";
	const state = weather?.state;
	if (state === "off") return `Weather lookups are off${canSettings ? ` · ${link("weathersettings", "Change in settings")}` : ""}`;
	if (state === "unreachable") return "Weather unavailable — will retry automatically.";
	if (state === "no_data") return taken.dateOnly ? "No data for that day" : "No data for that hour";
	return "Not looked up yet";
}

function footnote(reading, weather, { day }) {
	const api = SOURCE[reading.api] ?? "";
	const model = !day && reading.model && reading.model !== "best_match" ? ` (${reading.model})` : "";
	const where = WHERE[weather.location?.source] ?? "";
	return day
		? `Open-Meteo.com (CC BY 4.0) ${api} · ${where}`
		: `Open-Meteo.com (CC BY 4.0) ${api}${model} · ${reading.hour ?? ""} local · ${where}`;
}

/** The note under an hourly reading: the day's range and the rain of the day. */
function dayNote(day) {
	if (!day || day.high == null) return "";
	const range = `That day ${round(day.low)}° to ${round(day.high)}°`;
	if (day.precipitation == null) return range;
	return day.precipitation === 0 ? `${range}, dry` : `${range}, ${day.precipitation} mm${day.precipitationHours != null ? ` over ${round(day.precipitationHours)} h` : ""}`;
}

/** Whether the reading belongs to the photo: an hour's or a day's, for a photo dated to the day. */
const usable = (weather, taken) => weather?.reading && (weather.state === "hour" || weather.state === "day") && taken.known && !taken.rough;

/** The Weather section in one line: "Clear sky · 18 °C", "Rain · 9° to 14°", or why there is no reading. */
export function weatherLine(weather, taken, { hasLocation }) {
	if (!usable(weather, taken)) return noReading(weather, taken, { hasLocation, canSettings: false });
	const reading = weather.reading;
	if (weather.state === "day") {
		const day = reading.day ?? {};
		return joinDot([day.detail, day.high != null ? `${round(day.low)}° to ${round(day.high)}°` : ""]);
	}
	return joinDot([reading.detail, reading.temperature != null ? degrees(reading.temperature) : ""]);
}

/**
 * The weather rows for one photo.
 * @param {object | null} weather  the weather part of the detail
 * @param {{ known: boolean, rough: boolean, dateOnly: boolean, local: string | null }} taken
 * @param {{ hasLocation: boolean, latitude: number | null, canSettings: boolean }} facts
 */
export function weatherRows(weather, taken, facts) {
	const reading = weather?.reading;
	if (!usable(weather, taken)) return row("Weather", `<span class="vnote">${noReading(weather, taken, facts)}</span>`);
	if (weather.state === "day") {
		const day = reading.day ?? {};
		const range = day.high != null ? ` · ${round(day.low)}° to ${round(day.high)}°` : "";
		const rain = day.precipitation == null ? "" : day.precipitation === 0 ? ", dry" : ` · ${day.precipitation} mm`;
		const sun = day.sunrise ? ` · sun up ${day.sunrise}, down ${day.sunset}` : "";
		return row("Weather", `${esc(`${day.detail ?? ""}${range}${rain}`)}${note(esc(`The whole day: only the date is known${sun} · ${footnote(reading, weather, { day: true })}`))}`);
	}
	const rows = [];
	const head = [reading.detail, reading.temperature != null ? degrees(reading.temperature) : "", reading.feelsLike != null ? `feels like ${degrees(reading.feelsLike)}` : ""].filter(Boolean).join(" · ");
	rows.push(["Weather", `${esc(head)}${note(esc(dayNote(reading.day)))}`]);
	if (reading.wind != null) {
		const direction = reading.windDirection != null ? ` ${compass(reading.windDirection)} (${round(reading.windDirection)}°)` : "";
		const gusts = reading.gusts != null ? `, gusts ${round(reading.gusts)}` : "";
		rows.push(["Wind", esc(`${round(reading.wind)} km/h${direction}${gusts} · ${beaufort(reading.wind)}`)]);
	}
	const air = [reading.humidity != null ? `humidity ${round(reading.humidity)}%` : "", reading.dewPoint != null ? `dew point ${degrees(reading.dewPoint)}` : "", reading.pressureSeaLevel != null ? `${fmt(round(reading.pressureSeaLevel))} hPa` : ""].filter(Boolean);
	if (air.length) rows.push(["Air", esc(air.join(" · "))]);
	if (reading.cloudCover != null) {
		const layers = reading.cloudLow != null ? ` (low ${round(reading.cloudLow)}, mid ${round(reading.cloudMid ?? 0)}, high ${round(reading.cloudHigh ?? 0)})` : "";
		const visibility = reading.visibility != null ? ` · visibility ${reading.visibility >= 1000 ? `${fmt(round(reading.visibility / 1000))} km` : `${round(reading.visibility)} m`}` : "";
		rows.push(["Clouds", esc(`${round(reading.cloudCover)}%${layers}${visibility}`)]);
	}
	const wet = [reading.precipitation > 0 ? `${reading.precipitation} mm this hour` : "", reading.snowfall > 0 ? `${reading.snowfall} cm snowfall` : "", reading.snowDepth >= 0.01 ? `${round(reading.snowDepth * 100)} cm snow on the ground` : ""].filter(Boolean);
	if (wet.length) rows.push(["Precipitation", esc(wet.join(" · "))]);
	const local = splitLocal(taken.local);
	const minute = local?.time ? Number(local.time.slice(0, 2)) * 60 + Number(local.time.slice(3)) : 720;
	const sunrise = reading.minutesFromSunrise != null ? minute - reading.minutesFromSunrise : clockMinutes(reading.day?.sunrise);
	const sunset = reading.minutesToSunset != null ? minute + reading.minutesToSunset : clockMinutes(reading.day?.sunset);
	const daylight = reading.isDay === true;
	const sun = [
		PART[partOfDay(minute, sunrise, sunset, reading.sunElevation)],
		LIGHT[lightOf(reading.sunElevation)],
		`sun ${round(reading.sunElevation)}°`,
		reading.day?.sunrise ? `up ${reading.day.sunrise}, down ${reading.day.sunset}` : "",
		daylight && reading.sunshineMinutes != null ? `${round(reading.sunshineMinutes)} min sunshine` : "",
		daylight && reading.uvIndex != null ? `UV ${reading.uvIndex}` : "",
		local ? seasonOf(local.month, facts.latitude) : "",
	].filter(Boolean);
	rows.push(["Sun", esc(sun.join(" · "))]);
	return rows.map(([label, html]) => row(label, html)).join("") + `<dt></dt><dd>${note(esc(footnote(reading, weather, { day: false })))}</dd>`;
}
