// The rows of the Circles and List styles, and the small parts every style shares. Each takes a cell:
// { i, n (the value), ref ("dimension|id"), st (its state), count, pct, drill }.
import { esc, fmt } from "../ui/format.mjs";

/** The tooltip of a selection circle names what the next click does. A partly chosen value becomes fully chosen. */
export const hint = (st) => (st === "none" || st === "partial" ? "Include" : st === "inherited" ? "Exclude" : st === "excluded" ? "Include again" : "Remove");
export const isOn = (st) => st === "selected" || st === "inherited";
export const swatchOf = (n) => (n.swatch ? `<i class="sw" style="background:${esc(n.swatch)}"></i>` : "");
const markOf = (st) => (st === "selected" || st === "inherited" ? "✓" : st === "partial" ? "–" : st === "excluded" ? "×" : "");

/** The small text after a label: the value's own note. */
export const noteOf = (n) => n.note ?? "";
export const noteHtml = (n) => (noteOf(n) ? `<span class="fnote">${esc(noteOf(n))}</span>` : "");

/**
 * "Not these": the photos with a value are kept out of the view. In the List style the row's edge is the control:
 * the bar that shows a value is chosen is also where it is turned into "not these" and back. Everywhere a value can
 * be chosen, Shift-click, Alt-click, right-click or a long press does the same. (Leaving a photo out of an export is
 * another thing, with its own words.)
 */
export const edgeBtn = (ref, st, label) => `<button type="button" class="ix-edge" data-exclude="${esc(ref)}" data-tip="${st === "excluded" ? "Show these again" : "Exclude (or Shift-click)"}" aria-label="${st === "excluded" ? "Show again" : "Exclude"} ${esc(label)}" aria-pressed="${st === "excluded"}"></button>`;

/** The wide cell at a row's right: the count, and › to open the next level when there is one. */
export function goCell(c, cls) {
	const { ref, n, count, drill } = c;
	return drill
		? `<button type="button" class="${cls} go" data-drill="${esc(ref)}" data-tip="Open ${esc(n.label)}" aria-label="Open ${esc(n.label)}"><span class="n">${fmt(count)}</span><span class="ch">›</span></button>`
		: `<button type="button" class="${cls}" data-toggle="${esc(ref)}" tabindex="-1" aria-hidden="true"><span class="n">${fmt(count)}</span><span class="ch"></span></button>`;
}

/** Circles: a selection circle, and the proportion bar behind the label. */
export function rowsItem(c) {
	const { ref, n, st, count, pct, drill } = c;
	return `<div class="zrow ${st} ${count ? "" : "zero"}" data-key="${esc(ref)}" style="--d:${Math.min(c.i, 10) * 14}ms">`
		+ `<button type="button" class="zsel" data-toggle="${esc(ref)}" data-tip="${hint(st)}" aria-label="${hint(st)} ${esc(n.label)}"><span class="box">${markOf(st)}</span></button>`
		+ `<button type="button" class="ztile" data-${drill ? "drill" : "toggle"}="${esc(ref)}" data-prev="${esc(ref)}"><span class="zbar" style="width:${pct}%"></span>`
		+ `<span class="zlabel">${swatchOf(n)}${esc(n.label)}${noteHtml(n)}</span><span class="zcount">${fmt(count)}</span>`
		+ `<span class="zchev">${drill ? "›" : ""}</span></button></div>`;
}

/** List: click the name to include it; the count and › open the next level. */
export function indexItem(c) {
	const { ref, n, st, pct } = c;
	return `<div class="ix ${st} ${c.count ? "" : "zero"}" data-key="${esc(ref)}">${edgeBtn(ref, st, n.label)}`
		+ `<button type="button" class="ix-name" data-toggle="${esc(ref)}" data-prev="${esc(ref)}" aria-pressed="${isOn(st)}">`
		+ `<span class="ix-t">${swatchOf(n)}${esc(n.label)}${noteHtml(n)}</span><span class="ix-bar"><i style="width:${pct}%"></i></span></button>`
		+ goCell(c, "ix-go") + "</div>";
}
