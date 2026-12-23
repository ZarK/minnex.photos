// The picture of a photo as the faces are drawn on it: upright as the file says, and turned as the user turned the
// photo. The engine keeps the picture as the file holds it and says how many quarter turns the user gave, so the
// picture is turned here, once, into an image of its own.

const LONGEST = 4096;

/** Loads a picture and says how big it is. */
function load(src) {
	return new Promise((resolve, reject) => {
		const image = new Image();
		image.decoding = "async";
		image.onload = () => resolve(image);
		image.onerror = () => reject(new Error("The picture could not be loaded."));
		image.src = src;
	});
}

/**
 * The picture at `src` turned clockwise by `quarterTurns`. Without a turn it is the address itself.
 * @param {string} src
 * @param {number} quarterTurns
 * @returns {Promise<{ src: string, width: number, height: number, revoke: () => void }>}
 */
export async function turnedPicture(src, quarterTurns = 0) {
	const image = await load(src);
	const turns = ((quarterTurns % 4) + 4) % 4;
	if (turns === 0) return { src, width: image.naturalWidth, height: image.naturalHeight, revoke: () => {} };
	const scale = Math.min(1, LONGEST / Math.max(image.naturalWidth, image.naturalHeight));
	const w = Math.round(image.naturalWidth * scale);
	const h = Math.round(image.naturalHeight * scale);
	const sideways = turns % 2 === 1;
	const canvas = document.createElement("canvas");
	canvas.width = sideways ? h : w;
	canvas.height = sideways ? w : h;
	const context = canvas.getContext("2d");
	context.translate(canvas.width / 2, canvas.height / 2);
	context.rotate((turns * Math.PI) / 2);
	context.drawImage(image, -w / 2, -h / 2, w, h);
	const blob = await new Promise((resolve) => canvas.toBlob(resolve, "image/jpeg", 0.92));
	if (!blob) throw new Error("The picture could not be turned.");
	const url = URL.createObjectURL(blob);
	return { src: url, width: canvas.width, height: canvas.height, revoke: () => URL.revokeObjectURL(url) };
}
