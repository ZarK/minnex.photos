// The grid's layout in a worker (AM20 Part 3): a million tiles lay out without holding the page.
import { layoutGrid } from "./layout.mjs";

self.onmessage = (event) => {
	const { id, input } = event.data;
	try {
		const layout = layoutGrid(input);
		self.postMessage({ id, layout }, [
			layout.rowTop.buffer,
			layout.rowHeight.buffer,
			layout.rowFirst.buffer,
			layout.rowEnd.buffer,
			layout.tileX.buffer,
			layout.tileW.buffer,
			layout.tileH.buffer,
			layout.tileRow.buffer,
		]);
	} catch (error) {
		self.postMessage({ id, error: String(error?.stack ?? error) });
	}
};
