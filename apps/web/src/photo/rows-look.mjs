// What the photo looks like and how it was made: colours and tone, then camera, exposure, capture modes, video,
// format and origin; the Look and the Camera and file sections in one line. Pure: the rows are strings.
import { clock, esc, fmt } from "../ui/format.mjs";
import { qualityWords } from "./rows-about.mjs";
import { cameraText, joinDot, note, pixelsText, plural, row, sizeText } from "./words.mjs";

const VIVID = ["Not colorful", "Slightly colorful", "Moderately colorful", "Averagely colorful", "Quite colorful", "Highly colorful", "Extremely colorful"];
const VIVID_BELOW = [15, 33, 45, 59, 82, 109];
const HEX = /^#[0-9a-f]{6}$/i;

/** "Quite colorful" from the stored colourfulness. */
export function vividness(colorfulness) {
	const at = VIVID_BELOW.findIndex((limit) => colorfulness < limit);
	return VIVID[at === -1 ? VIVID.length - 1 : at];
}

/** The palette shown as swatches: up to 5 clusters that are not background, largest first. */
export const swatches = (color) => (color?.palette ?? []).filter((cluster) => !cluster.background && HEX.test(cluster.hex)).slice(0, 5);

/** The Colors and Tone rows: swatches that start a colour match, the scene bar, the shade note, the measures. */
export function colorRows(color) {
	if (color?.state !== "analyzed") return "";
	const palette = swatches(color).map((cluster) => `<button type="button" class="vsw" data-act="colour" data-arg="${esc(cluster.hex)}" data-tip="Photos with this color · ${Math.round(cluster.share)}%" aria-label="${esc(cluster.hex)}"><i style="background:${cluster.hex}"></i></button>`).join("");
	const scene = [...(color.palette ?? [])].filter((cluster) => HEX.test(cluster.hex)).sort((a, b) => b.share - a.share)
		.map((cluster) => `<i style="background:${cluster.hex};flex:${cluster.share}" data-tip="${esc(`${cluster.hex} ${Math.round(cluster.share)}%${cluster.background ? ", background" : ""}${cluster.skin ? ", skin" : ""}`)}"></i>`).join("");
	const shade = joinDot([esc(shadeName(color)), esc(color.temperature ?? ""), color.kelvin ? `${fmt(color.kelvin)} K` : ""]);
	const tone = joinDot([
		color.colorfulness != null ? vividness(color.colorfulness) : "",
		color.brightness != null ? `brightness ${color.brightness}%` : "",
		color.saturation != null ? `saturation ${color.saturation}%` : "",
		color.contrast != null ? `contrast ${color.contrast}` : "",
		color.dynamicRange != null ? `${color.dynamicRange} EV` : "",
		color.key ? `${color.key}-key` : "",
		color.blackAndWhite ? "black and white" : "",
	]);
	return row("Colors", `<div class="vpal">${palette}</div><div class="vscene" aria-hidden="true">${scene}</div>${note(shade)}`) + row("Tone", esc(tone));
}

/** The name of the photo's shade: "Onyx". */
const shadeName = (color) => color.shadeLabel ?? String(color.shade ?? "").replace(/_other$/, "");

/** The Look section in one line: how sharp and appealing it is, whether it has look-alikes, and its shade. */
export function lookLine(detail) {
	const read = detail?.ai?.state === "read";
	return joinDot([
		...qualityWords(detail),
		read && detail.similar?.nearDuplicateGroup ? "has look-alikes" : "",
		detail?.color?.state === "analyzed" ? shadeName(detail.color) : "",
	]);
}

/** The chosen palette colour as a Lab triple and its hex, for a colour match. */
export function labOf(color, hex) {
	const cluster = (color?.palette ?? []).find((item) => item.hex === hex);
	return cluster?.lab ?? null;
}

// ---------- capture ----------
const LENS = { ultra_wide: "ultra wide", main: "main camera", telephoto: "telephoto", front: "front camera" };
const MODE = {
	live: "Live Photo", motion: "Motion photo", portrait: "Portrait", night: "Night", hdr: "HDR", panorama: "Panorama", macro: "Macro",
	long_exposure: "Long exposure", flash: "Flash", proraw: "ProRAW", raw: "RAW", spatial: "Spatial", slomo: "Slo-mo", timelapse: "Time-lapse",
	cinematic: "Cinematic", screen_recording: "Screen recording", hfr: "60 fps", uhd: "4K",
};
const MODE_ORDER = ["live", "motion"];

/** An exposure time as exiftool prints it: "1/120" up to a quarter of a second, else one decimal without a trailing zero ("0.5", "2"). */
export function shutter(seconds) {
	if (seconds > 0 && seconds < 0.25001) return `1/${Math.floor(0.5 + 1 / seconds)}`;
	return seconds.toFixed(1).replace(/\.0$/, "");
}

/** The camera that took the photo: "iPhone 14 Pro", "Canon EOS 5D". */
const cameraOf = (detail) => cameraText(detail?.capture?.make ?? detail?.values?.cameraMake, detail?.capture?.model ?? detail?.values?.cameraModel);

/** The Camera row: the camera, then " — " and the lens named by its role, with the zoom step for back cameras. */
export function cameraRow(detail) {
	const capture = detail?.capture;
	const values = detail?.values;
	const camera = cameraOf(detail);
	const role = LENS[capture?.lensClass] ?? capture?.lensName ?? values?.lensModel ?? "";
	const zoom = capture?.zoomStep && capture?.lensClass !== "front" ? `${capture.zoomStep}×` : "";
	const lens = [role, zoom].filter(Boolean).join(", ");
	return row("Camera", esc([camera, lens].filter(Boolean).join(" — ")));
}

/** The Exposure row: "77 mm · ƒ/2.8 · 1/120 s · ISO 64". */
export function exposureRow(detail) {
	const exposure = detail?.capture?.exposure;
	const focal = detail?.capture?.focal35mm;
	const parts = [focal ? `${focal} mm` : "", exposure?.fNumber ? `ƒ/${exposure.fNumber}` : "", exposure?.exposureSeconds ? `${shutter(exposure.exposureSeconds)} s` : "", exposure?.iso ? `ISO ${exposure.iso}` : ""];
	return row("Exposure", esc(joinDot(parts)));
}

/** The capture modes in words, Live Photo and Motion photo first. */
const modesOf = (detail) => [...(detail?.capture?.modes ?? [])].filter((mode) => MODE[mode]).sort((a, b) => MODE_ORDER.includes(b) - MODE_ORDER.includes(a)).map((mode) => MODE[mode]);

/** The Capture row: the modes, Live Photo and Motion photo first. */
export function captureRow(detail) {
	return row("Capture", esc(modesOf(detail).join(" · ")));
}

/** The Video row: "0:14 · 60 fps · HEVC". */
export function videoRow(detail) {
	const video = detail?.capture?.video;
	if (!video) return "";
	const codec = { hevc: "HEVC", h264: "H.264" }[String(video.codec ?? "").toLowerCase()] ?? "";
	return row("Video", esc(joinDot([video.durationSeconds != null ? clock(video.durationSeconds) : "", video.framesPerSecond ? `${video.framesPerSecond} fps` : "", codec])));
}

/** The file shown: the one marked shown, else the first. */
const shownCopy = (detail) => (detail?.fileCopies ?? []).find((item) => item.isShown) ?? (detail?.fileCopies ?? [])[0];
/** "HEIC": the format of the file shown. */
const formatOf = (detail) => String(detail?.capture?.format ?? shownCopy(detail)?.format ?? detail?.listing?.fileFormat ?? "").toUpperCase();

/** The Format row, always: "HEIC · 4032 × 3024 · 12 MP · 2.4 MB", the pixels after orientation. */
export function formatRow(detail) {
	const capture = detail?.capture;
	const copy = shownCopy(detail);
	const [width, height] = capture?.pixels ?? [copy?.width, copy?.height];
	const megapixels = capture?.megapixels ?? copy?.megapixels;
	const size = sizeText(capture?.fileSize ?? copy?.fileSize ?? detail?.listing?.fileSize);
	return row("Format", esc(joinDot([formatOf(detail), pixelsText(width, height), megapixels ? `${megapixels} MP` : "", size])));
}

/** Where the file was saved from or scanned with, in words; "" for a file straight from the camera. */
function originText(capture) {
	const app = capture?.originApp;
	const video = capture?.formatKind === "video";
	return {
		social: `Saved from ${app ?? "an app"}`,
		screenshot: `${video ? "Screen recording" : "Screenshot"}${app ? `, ${app}` : ""}`,
		scan: `Scanned${app ? ` with ${app}` : ""}`,
		none: "No camera data",
	}[capture?.originKind] ?? "";
}

/** The Origin row: where the file was saved from or scanned with; none for a file straight from the camera. */
export function originRow(detail) {
	return detail?.capture ? row("Origin", esc(originText(detail.capture))) : "";
}

/**
 * The Camera and file section in one line: the camera, the format, the first way it was captured, where it came from
 * and how many files it is in: "iPhone 14 Pro · HEIC · Live Photo · saved from Instagram · 2 files".
 */
export function cameraLine(detail) {
	const device = detail?.values?.deviceLabel;
	const origin = detail?.capture?.originKind === "none" ? "" : originText(detail?.capture);
	const files = Math.max(detail?.fileCopies?.length ?? 0, detail?.values?.counts?.files ?? 0);
	return joinDot([
		cameraOf(detail) || (device && device !== "none" ? device : "No camera data"),
		formatOf(detail),
		modesOf(detail)[0],
		origin.charAt(0).toLowerCase() + origin.slice(1),
		files > 1 ? plural(files, "file") : "",
	]);
}
