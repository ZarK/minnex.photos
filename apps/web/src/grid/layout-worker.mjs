// The grid's layout in a worker (AM20 Part 3): a million tiles lay out without holding the page.
// Caches the active result's immutable column TypedArrays and sections by datasetId so zoom,
// resize, and layout switches only send ~200 bytes of layout parameters instead of re-cloning MBs.
import { layoutGrid } from "./layout.mjs";

const TRANSFER_KEYS = ["rowTop", "rowHeight", "rowFirst", "rowEnd", "tileX", "tileW", "tileH", "tileRow"];

/** Creates a stateful worker message handler that caches the latest dataset columns by datasetId. */
export function createLayoutWorkerHandler() {
	let cachedId = null;
	let cachedDataset = null;

	return function handleMessage(data, post) {
		const { id, input } = data;
		const datasetId = data.datasetId ?? input?.datasetId ?? null;
		try {
			let fullInput;
			if (input?.aspect != null) {
				fullInput = input;
				if (datasetId != null) {
					cachedId = datasetId;
					cachedDataset = {
						aspect: input.aspect,
						flags: input.flags,
						roughLabel: input.roughLabel,
						sizes: input.sizes,
						pick: input.pick ?? null,
						sections: input.sections,
						sectionLevel: input.sectionLevel,
					};
				}
			} else if (datasetId != null && datasetId === cachedId && cachedDataset) {
				fullInput = {
					layout: input.layout,
					width: input.width,
					target: input.target,
					metrics: input.metrics,
					chapters: input.chapters,
					openChapters: input.openChapters,
					legsBefore: input.legsBefore,
					legAfter: input.legAfter,
					aspect: cachedDataset.aspect,
					flags: cachedDataset.flags,
					roughLabel: cachedDataset.roughLabel,
					sizes: cachedDataset.sizes,
					pick: cachedDataset.pick,
					sections: cachedDataset.sections,
					sectionLevel: cachedDataset.sectionLevel,
				};
			} else {
				throw new Error(`Layout worker missing cached dataset for datasetId=${String(datasetId)}`);
			}
			const layout = layoutGrid(fullInput);
			const message = datasetId != null && datasetId === cachedId
				? { id, layout, cachedDatasetId: cachedId }
				: { id, layout };
			post(message, TRANSFER_KEYS.map((key) => layout[key].buffer));
		} catch (error) {
			post({ id, error: String(error?.stack ?? error) });
		}
	};
}

if (typeof self !== "undefined") {
	const handleMessage = createLayoutWorkerHandler();
	self.onmessage = (event) => {
		handleMessage(event.data, (message, transfer) => self.postMessage(message, transfer));
	};
}
