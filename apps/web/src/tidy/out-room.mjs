// The Clutter room (/tidy/clutter): non-camera images, per-app social media saves, and redundant shots
// that can be hidden from the default library view and default exports while original files stay untouched.
import { esc, fmt } from "../ui/format.mjs";
import { photosText } from "./tidy-logic.mjs";
import { head, note, retryLine } from "./room-parts.mjs";
import { photoSrc } from "../ui/veil.mjs";

const SOCIAL_GROUP_NODE = "tidy:out:social";

const BEFORE_SOCIAL = [
	{ key: "screenshots", node: "tidy:out:screenshots", label: "Screenshots", sub: "Phone and desktop screen captures" },
	{ key: "documents", node: "tidy:out:documents", label: "Receipts, documents, and slides", sub: "Non-camera papers, receipts, and slides" },
];

const AFTER_SOCIAL = [
	{ key: "blurred", node: "tidy:out:blurred", label: "Blurry repeats", sub: "A sharp photo of the same scene was taken the same day" },
	{ key: "smallerCopies", node: "tidy:out:smaller", label: "Smaller duplicate files", sub: "Same photo as a larger file in your library" },
	{ key: "stayThroughACopy", node: "tidy:out:mixed", label: "Kept by another copy", sub: "One copy is in an excluded folder and another in a kept folder" },
	{ key: "cameBack", node: "tidy:out:returned", label: "Restored via kept folder", sub: "Excluded through a folder, then found in a kept folder", answers: true },
];

/** Builds the subtitle detail for the grouped social media and saved images row. */
function otherSocialSub(otherSocial) {
	const named = (otherSocial.apps ?? []).filter((entry) => entry.count > 0);
	if (named.length === 0) return "Saved from messaging apps or the web";
	const shown = named.slice(0, 4).map((entry) => `${entry.app} (${fmt(entry.count)})`);
	const namedTotal = named.reduce((sum, entry) => sum + entry.count, 0);
	const unattributed = Math.max(0, (otherSocial.count ?? 0) - namedTotal);
	const hasExtra = unattributed > 0 || named.length > 4;
	return hasExtra ? `${shown.join(", ")}, and other saved images` : shown.join(", ");
}

/**
 * Turns a `tidy.needs("out")` response into the ordered list of visible Clutter rows.
 * Social apps with >= 10 active items appear as dedicated rows (ordered by count desc),
 * followed by `Other social media and saved images` (or `Social media and saved images`
 * when no single app reaches 10).
 */
export function clutterRows(answer) {
	const piles = answer?.piles ?? {};
	const rows = [];

	const addFixed = (list) => {
		for (const def of list) {
			const data = piles[def.key];
			if (!data || !(data.count > 0)) continue;
			rows.push({
				key: def.key,
				label: def.label,
				badge: "",
				sub: def.sub,
				count: data.count,
				minnexItemIds: data.minnexItemIds ?? [],
				nodes: [def.node],
				answers: Boolean(def.answers),
			});
		}
	};

	addFixed(BEFORE_SOCIAL);

	const socialApps = (answer?.socialApps ?? []).filter((entry) => entry.count > 0);
	for (const entry of socialApps) {
		rows.push({
			key: `social:${entry.slug}`,
			label: entry.app,
			badge: "Social media",
			sub: `Saved from ${entry.app}`,
			count: entry.count,
			minnexItemIds: entry.minnexItemIds ?? [],
			nodes: [entry.node],
			answers: false,
		});
	}

	const otherSocial = answer?.otherSocial;
	if (otherSocial && otherSocial.count > 0) {
		const hasDedicated = socialApps.length > 0;
		const label = hasDedicated ? "Other social media and saved images" : "Social media and saved images";
		const nodes = hasDedicated && Array.isArray(otherSocial.nodes) && otherSocial.nodes.length > 0
			? otherSocial.nodes
			: [SOCIAL_GROUP_NODE];
		rows.push({
			key: "otherSocial",
			label,
			badge: "",
			sub: otherSocialSub(otherSocial),
			count: otherSocial.count,
			minnexItemIds: otherSocial.minnexItemIds ?? [],
			nodes,
			answers: false,
		});
	}

	addFixed(AFTER_SOCIAL);
	return rows;
}

/**
 * @param {HTMLElement} el
 * @param {object} app  the section's shared parts (tidy-page.mjs)
 */
export function mountOut(el, app) {
	const { tidy, engine } = app;
	let generation = 0;
	let currentRows = [];
	const drawnHtml = new WeakMap();

	el.innerHTML = `${head("Clutter", "Non-camera images, social media downloads, and redundant shots you can hide from your main library view. Original files stay untouched.")}<div class="td-list" data-body></div>`;
	const body = el.querySelector("[data-body]");

	function draw(answer) {
		currentRows = clutterRows(answer);
		const leftOut = Number(answer?.leftOut ?? 0);
		if (currentRows.length === 0 && leftOut === 0) {
			body.innerHTML = note("No clutter to review.");
			return;
		}
		if (!body.querySelector("[data-piles-box]")) {
			body.innerHTML = '<div data-piles-box></div><div data-hidden-box></div>';
		}
		const pilesBox = body.querySelector("[data-piles-box]");
		const hiddenBox = body.querySelector("[data-hidden-box]");

		if (currentRows.length === 0) {
			const emptyHtml = note("No clutter to review.");
			if (drawnHtml.get(pilesBox) !== emptyHtml) {
				drawnHtml.set(pilesBox, emptyHtml);
				pilesBox.innerHTML = emptyHtml;
			}
		} else {
			drawnHtml.delete(pilesBox);
			let pilesWrap = pilesBox.querySelector(".td-piles");
			if (!pilesWrap) {
				pilesBox.innerHTML = '<div class="td-piles"></div>';
				pilesWrap = pilesBox.querySelector(".td-piles");
			}
			const existing = new Map([...pilesWrap.children].map((el) => [el.dataset.clutterKey, el]));
			const wanted = new Set(currentRows.map((item) => item.key));
			for (const [key, rowEl] of existing) {
				if (!wanted.has(key)) {
					rowEl.remove();
					existing.delete(key);
				}
			}
			let previous = null;
			currentRows.forEach((item, index) => {
				let rowEl = existing.get(item.key);
				if (!rowEl) {
					const holder = document.createElement("div");
					holder.innerHTML = rowHtml(item, index);
					rowEl = holder.firstElementChild;
				} else {
					const second = [photosText(item.count), item.sub].filter(Boolean).join(" · ");
					const subEl = rowEl.querySelector(".td-pt > span");
					if (subEl && subEl.textContent !== second) subEl.textContent = second;
					const reviewBtn = rowEl.querySelector("[data-row-index]");
					if (reviewBtn) reviewBtn.dataset.rowIndex = String(index);
					reconcileClutterThumbs(rowEl.querySelector(".td-pth"), item.minnexItemIds);
				}
				if (!rowEl.isConnected || rowEl.previousElementSibling !== previous) {
					pilesWrap.insertBefore(rowEl, previous ? previous.nextSibling : pilesWrap.firstChild);
				}
				previous = rowEl;
			});
		}

		const hiddenHtml = leftOut > 0
			? `<div class="td-hidden-bar" data-testid="clutter-hidden-bar"><p><b>${fmt(leftOut)}</b> ${leftOut === 1 ? "photo is" : "photos are"} hidden from your default library view and default exports.</p><button type="button" class="btn" data-left>View hidden photos</button></div>`
			: "";
		if (drawnHtml.get(hiddenBox) !== hiddenHtml) {
			drawnHtml.set(hiddenBox, hiddenHtml);
			hiddenBox.innerHTML = hiddenHtml;
		}
	}

	/** Reconciles clutter thumbnail strip `<img>` nodes in place so loaded images never flash on background polls. */
	function reconcileClutterThumbs(box, itemIds) {
		if (!box) return;
		const existing = new Map();
		for (const child of [...box.children]) {
			const id = child.dataset?.itemId;
			if (id && !existing.has(id)) existing.set(id, child);
			else child.remove();
		}
		const wanted = new Set(itemIds);
		for (const [id, img] of existing) {
			if (!wanted.has(id)) {
				img.remove();
				existing.delete(id);
			}
		}
		let previous = null;
		for (const id of itemIds) {
			let img = existing.get(id);
			if (!img) {
				const holder = document.createElement("div");
				holder.innerHTML = `<img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} data-item-id="${esc(id)}" alt="" loading="lazy" decoding="async">`;
				img = holder.firstElementChild;
			}
			if (!img.isConnected || img.previousElementSibling !== previous) {
				box.insertBefore(img, previous ? previous.nextSibling : box.firstChild);
			}
			previous = img;
		}
	}

	function rowHtml(item, index) {
		const second = [photosText(item.count), item.sub].filter(Boolean).join(" · ");
		const badge = item.badge ? `<span class="td-badge">${esc(item.badge)}</span>` : "";
		const thumbs = item.minnexItemIds.map((id) => `<img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} data-item-id="${esc(id)}" alt="" loading="lazy" decoding="async">`).join("");
		const conflictButtons = item.answers
			? '<button type="button" class="btn" data-answer="keep">Keep them</button><button type="button" class="btn" data-answer="leave">Hide these</button>'
			: "";
		return `<section class="td-pile" data-clutter-key="${esc(item.key)}" aria-label="${esc(item.label)}"><div class="td-pt"><div class="td-pt-head"><b>${esc(item.label)}</b>${badge}</div><span>${esc(second)}</span></div><div class="td-pth">${thumbs}</div><div class="td-pact">${conflictButtons}<button type="button" class="btn" data-row-index="${index}">Review</button></div></section>`;
	}

	async function load() {
		const run = ++generation;
		try {
			const answer = await tidy.needs("out");
			// While the engine still builds its view of the library the piles are not counted yet: nothing is said.
			if (run === generation && !answer.stale) draw(answer);
		} catch (error) {
			if (error?.name === "AbortError" || run !== generation) return;
			body.innerHTML = retryLine("Could not load clutter groups.");
		}
	}

	async function answer(choice) {
		try {
			const { photos, minnexItemIds } = await engine.folders.answerReturned(choice);
			if (choice === "leave") {
				app.saidWith(`${photosText(photos)} hidden`, async () => {
					await engine.folders.keepPhotos(minnexItemIds);
					load();
				});
			} else app.said(`${photosText(photos)} kept`);
			load();
		} catch (error) {
			body.insertAdjacentHTML("beforeend", retryLine(error.message));
		}
	}

	el.addEventListener("click", (e) => {
		const review = e.target.closest("[data-row-index]");
		const choice = e.target.closest("[data-answer]");
		if (choice) {
			answer(choice.dataset.answer);
		} else if (review) {
			const item = currentRows[Number(review.dataset.rowIndex)];
			if (!item) return;
			app.showPile({ title: item.label, selections: { tidy: { selected: item.nodes, excluded: [] } } });
		} else if (e.target.closest("[data-left]")) {
			app.showPile({ title: "Hidden photos", selections: { export: { selected: ["export:out"], excluded: [] } } });
		} else if (e.target.closest("[data-retry]")) {
			load();
		}
	});

	return {
		show: (params, first) => {
			if (first || body.dataset.loaded !== "1") {
				body.dataset.loaded = "1";
				load();
			}
		},
		hide: () => {
			generation += 1;
			body.dataset.loaded = "";
		},
		refresh: load,
	};
}
