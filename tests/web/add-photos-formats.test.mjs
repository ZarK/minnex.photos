import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const { openAddPhotos } = await import(
	"../../apps/web/src/activity/add-photos.mjs"
);

async function settle() {
	for (let round = 0; round < 4; round++)
		await new Promise((resolve) => setImmediate(resolve));
}

function fakeContext({ formatsAnswer, formatsError = null } = {}) {
	const client = {
		async get(path) {
			if (path.startsWith("/host/folders"))
				return { path: null, folders: [], systemChooser: false };
			if (path === "/formats") {
				if (formatsError) throw new Error(formatsError);
				return formatsAnswer;
			}
			throw new Error(`Unexpected GET ${path}`);
		},
	};
	return {
		engine: {
			client,
			intent: { settings: async () => ({ library: {} }) },
		},
		go() {},
		status() {},
	};
}

test("What can come in shows every extension of every catalog entry, including entries past 14 extensions", async () => {
	const rasterExtensions = [
		"avif",
		"avs",
		"bmp",
		"cur",
		"dcx",
		"dds",
		"dib",
		"fits",
		"fpx",
		"hdr",
		"heic",
		"heif",
		"hif",
		"icn",
		"icns",
		"ico",
		"j2k",
		"jbig",
		"jfif",
		"jng",
		"jp2",
		"jpc",
		"jpe",
		"jpeg",
		"jpg",
		"jps",
		"jxl",
		"miff",
		"mpo",
	];
	const rawExtensions = [
		"dng",
		"raw",
		"3fr",
		"arw",
		"craw",
		"cr2",
		"cr3",
		"crw",
		"crm",
		"cs1",
		"dcr",
		"erf",
		"fff",
		"mef",
		"arq",
		"mos",
	];
	const editorExtensions = [
		"abr",
		"acdc",
		"afphoto",
		"cnv",
		"cpt",
		"cvx",
		"gsd",
		"jbr",
		"kra",
		"pbr",
		"psb",
		"psd",
		"psp",
		"pspimage",
		"xcf",
	];
	const videoExtensions = [
		"mov",
		"qt",
		"mp4",
		"mp4v",
		"m4v",
		"avi",
		"mpg",
		"mpeg",
		"wmv",
		"asf",
		"mkv",
		"mts",
		"m2ts",
		"ts",
		"m2t",
		"tod",
		"mod",
		"dat",
		"dv",
		"dif",
		"vob",
		"webm",
		"ogv",
		"3gp",
		"3g2",
		"rm",
		"rmvb",
		"flv",
		"f4v",
		"f4p",
		"mxf",
		"lrv",
		"lrf",
		"insv",
		"360",
	];
	const modal = openAddPhotos(
		fakeContext({
			formatsAnswer: {
				media: [
					{
						label: "Images, raster",
						kind: "photo",
						extensions: rasterExtensions,
					},
					{ label: "Images, RAW", kind: "photo", extensions: rawExtensions },
					{
						label: "Images, editor/authoring",
						kind: "photo",
						extensions: editorExtensions,
					},
					{ label: "Videos", kind: "video", extensions: videoExtensions },
				],
				workouts: [
					{ label: "GPX, FIT and TCX", detail: "Routes and workouts" },
				],
				locations: [
					{ label: "Location History", detail: "Saved timeline JSON" },
				],
			},
		}),
	);
	try {
		await settle();
		click(modal.body.querySelector("[data-kinds]"));
		await settle();
		const kinds = modal.body.querySelector(".ap-kinds");
		assert.equal(kinds.hidden, false);
		const text = kinds.innerHTML;
		assert.equal(
			text.includes(" …"),
			false,
			"no entry truncates its extension list",
		);
		for (const ext of [
			".jfif",
			".hif",
			".mpo",
			".jps",
			".crm",
			".mef",
			".arq",
			".pspimage",
			".mp4v",
			".mpeg",
			".m2t",
			".tod",
			".mod",
			".dat",
			".dv",
			".dif",
			".lrf",
			".insv",
			".360",
		]) {
			assert.ok(text.includes(ext), `What can come in includes ${ext}`);
		}
	} finally {
		modal.close();
	}
});

test("What can come in reports a failed format read instead of showing an empty list", async () => {
	const modal = openAddPhotos(
		fakeContext({ formatsError: "Formats could not be read." }),
	);
	try {
		await settle();
		click(modal.body.querySelector("[data-kinds]"));
		await settle();
		const kinds = modal.body.querySelector(".ap-kinds");
		assert.equal(kinds.hidden, false);
		assert.ok(kinds.innerHTML.includes("Formats could not be read."));
	} finally {
		modal.close();
	}
});
