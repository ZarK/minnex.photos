/** Flat file and item attribute sorts: engine sort id and menu label. */
export const FILE_SORTS = [
	["fileSize", "File size"],
	["pixelSize", "Pixel size"],
	["fileType", "File type"],
	["videoLength", "Video length"],
	["camera", "Camera"],
	["fileDate", "File date"],
	["fileCopies", "Number of file copies"],
	["folderPath", "Folder path"],
	["fileName", "File name"],
	["dateAdded", "Date added"],
	["aspectRatio", "Aspect ratio"],
];

/** Capture-time sorts used by the Date grouping and beside flat sorts when ungrouped. */
export const CAPTURE_SORTS = [
	["new", "Newest first"],
	["old", "Oldest first"],
];

const ASC_DEFAULT_SORTS = new Set(["fileType", "camera", "folderPath", "fileName", "old", "name"]);

/** Whether a sort id is a flat file/item attribute sort (requires groupBy: "none"). */
export const isFileSort = (sort) => FILE_SORTS.some(([id]) => id === sort);

/** The default sort a grouping starts on when leaving an incompatible sort. */
export const firstSortOf = (groupBy, sort) => (groupBy === "date" ? (sort === "old" ? "old" : "new") : "count");

/** Natural direction of a sort when no explicit direction override is sent. */
export const defaultDirectionOf = (sort) => (ASC_DEFAULT_SORTS.has(sort) ? "asc" : "desc");

/** Effective sort direction for the active sort and optional explicit override. */
export const effectiveDirectionOf = (sort, direction) =>
	direction === "asc" || direction === "desc" ? direction : defaultDirectionOf(sort);

/** Opposite sort direction. */
export const flipDirection = (direction) => (direction === "asc" ? "desc" : "asc");
