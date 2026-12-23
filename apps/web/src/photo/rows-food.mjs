// The meal a photo belongs to: what was read in it, or that it waits. Pure: a row, as a string, from the food part of the detail.
import { esc } from "../ui/format.mjs";
import { row } from "./words.mjs";

const TEXT = { off: "Meal detected. Food analysis requires a vision model.", pending: "Meal detected — queued for analysis." };

/** One row for a photo in a meal; nothing for any other photo. */
export function foodRow(detail) {
	const food = detail.food;
	if (!food?.mealId) return "";
	if (food.reading !== "done") return row("Meal", esc(TEXT[food.reading] ?? ""));
	const kcal = food.nutrients?.kcal;
	const energy = kcal ? ` · ${Math.round(kcal.value)} kcal (${Math.round(kcal.low)}–${Math.round(kcal.high)})` : "";
	return row("Meal", `${esc(food.dish ?? "A meal")}${esc(energy)}`);
}
