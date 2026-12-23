// Preview photos for the cards of the Places pages: the covers of events/covers.mjs, without asking again for an empty
// preview (a card here is drawn only for photos the library has), and with every answer kept for the hover card of
// the same card (cluster-layer.mjs `previewOf`), so resting the pointer on a card whose preview is shown asks nothing.
import { createCovers as createPageCovers, coverOf } from "../events/covers.mjs";
import { rememberPreview } from "./cluster-layer.mjs";

export { coverOf };

/** @param {{ picks: Function }} library */
export const createCovers = (library) => createPageCovers(library, { retriesMs: [], remember: rememberPreview });
