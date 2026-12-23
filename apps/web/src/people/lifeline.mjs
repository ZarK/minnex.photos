// A lifeline of places: one bar per stay, in lanes so stays that overlap do not cover each other, with the
// years along the bottom. Pure layout; the page draws it.

/**
 * @param {Array<{ from?: string | null, to?: string | null, kind: string, label: string }>} stays  periods as YYYY-MM, either open
 * @param {{ born?: string | null, died?: string | null, now?: Date }} [options]
 * @returns {{ bars: Array<{ left: number, width: number, lane: number, kind: string, label: string }>, lanes: number, ticks: Array<{ left: number, year: number }>, diedLeft: number | null } | null}
 */
export function layoutLifeline(stays, { born = null, died = null, now = new Date() } = {}) {
	if (stays.length === 0) return null;
	const thisYear = now.getFullYear();
	const diedYear = died ? Number(died.slice(0, 4)) : null;
	const years = stays.flatMap((stay) => [stay.from ? Number(stay.from.slice(0, 4)) : null, stay.to ? Number(stay.to.slice(0, 4)) : null]).filter((year) => year !== null);
	if (born) years.push(Number(born.slice(0, 4)));
	if (diedYear != null) years.push(diedYear);
	const first = Math.min(...years, (diedYear ?? thisYear) - 5);
	const last = diedYear != null ? Math.max(diedYear + 2, ...years.map((y) => y + 1)) : thisYear + 1;
	const span = Math.max(1, last - first);
	const at = (month, end) => {
		const [year, number] = month ? month.split("-").map(Number) : [end ? last : first, 1];
		return ((year + ((number || 1) - 1) / 12 - first) / span) * 100;
	};
	const lanes = [];
	const bars = stays.map((stay) => {
		const left = at(stay.from, false);
		// A period includes its last month.
		const right = stay.to ? at(stay.to, true) + 100 / 12 / span : 100;
		let lane = lanes.findIndex((end) => end <= left + 0.01);
		if (lane < 0) lane = lanes.push(0) - 1;
		lanes[lane] = right;
		return { left, width: Math.max(0.8, right - left), lane, kind: stay.kind, label: stay.label };
	});
	const step = span > 25 ? 10 : span > 10 ? 5 : 2;
	const ticks = [];
	for (let year = Math.ceil(first / step) * step; year < last; year += step) ticks.push({ left: at(`${year}-01`, false), year });
	const diedMonth = died ? (died.length >= 7 ? died.slice(0, 7) : `${died.slice(0, 4)}-12`) : null;
	const diedLeft = diedMonth ? Math.min(100, at(diedMonth, true) + 100 / 12 / span) : null;
	return { bars, lanes: lanes.length, ticks, diedLeft };
}
