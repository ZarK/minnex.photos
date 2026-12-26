// "Who you're with": circles found in who is in photos together, drawn as a living network of faces (Circles),
// or with you in the middle and the people you share the most photos with nearest (Around you). Everything moves; nothing is placed by hand. A face opens the person, or
// Review faces for someone not named yet. On the People page it is one quiet row that leads to the page
// "Who you're with", where the network is drawn inside the page (`mount`); it stops moving when the page leaves it.
import { withBasePath } from "../engine/base-path.mjs";
import { esc, fmt, textScale } from "../ui/format.mjs";
import { aroundInput, circleLabel, circlesInput, colorOf, distinctLabels, initialCircleName } from "./circles-model.mjs";
import { createLegend, saveCircleName } from "./circle-legend.mjs";
import { destroyHorizontalScrolls, syncHorizontalScroll } from "./hscroll.mjs";
import { mountNetwork } from "./network.mjs";
import { openReviewFacesModal } from "./review-faces-modal.mjs";

/**
 * @param {import("./people-page.mjs").Env} env
 */
export function createCircles(env) {
	const { people, index, pictures } = env;
	const el = document.createElement("div");
	el.className = "pp-slot";
	el.innerHTML = '<section class="pp-sec pp-together"><div class="pp-withrow"><span class="pp-witht"><h2 class="pg-h">Social circles</h2><span class="pp-note">the people who are often in photos together</span></span>'
		+ `<a class="btn" href="${withBasePath("/people/with")}" data-go="/people/with">See them</a></div></section>`;
	let root = null;
	let data = null;
	let labels = [];
	let mode = "circles";
	let net = null;
	let signature = "";
	let focusedGroup = null;
	let focusEditing = false;
	let focusSaving = false;
	/** Only photos from a camera count, when the page asks for that. */
	let cameraOnly = false;
	const positions = new Map();
	const workplaces = new Map();
	const legend = createLegend(env, () => ({ data, labels, workplace: (id) => workplaces.get(id) ?? null }), () => refreshAfterEdit());

	const nodeOf = (key) => data.nodes.find((node) => node.key === key);
	const firstName = (id) => index.get(id)?.shortName || index.get(id)?.name || "Someone";
	const circlesOf = (id) => index.get(id)?.circles ?? [];
	const computeLabels = () => distinctLabels(data.circles.map((circle) => circleLabel(circle, {
		name: firstName,
		workplace: (id) => workplaces.get(id) ?? null,
		circlesOf,
		me: data.me,
	})));

	function enhanceLegendScrolls() {
		if (!root) return;
		for (const strip of root.querySelectorAll(".sc-faces")) {
			syncHorizontalScroll(strip, { surface: "var(--bg)", compact: true, labelLeft: "Previous people", labelRight: "More people" });
		}
		for (const strip of root.querySelectorAll(".sc-edit-chips")) {
			syncHorizontalScroll(strip, { surface: "var(--card)", compact: true, labelLeft: "Previous circles", labelRight: "More circles" });
		}
		for (const strip of root.querySelectorAll(".sc-tagf")) {
			syncHorizontalScroll(strip, { surface: "var(--accent-soft)", compact: true, labelLeft: "Previous people", labelRight: "More people" });
		}
	}

	function syncLabelsInPlace() {
		if (!root || !data) return;
		labels = computeLabels();
		labels.forEach((entry, at) => net?.setGroupLabel?.(at, entry.label));
		root.querySelector("[data-legend]")?.replaceChildren(...legendNodes());
		enhanceLegendScrolls();
		renderFocusBar();
	}

	function refreshAfterEdit() {
		syncLabelsInPlace();
		load();
	}

	/** The names of the workplaces the circles are about, all read at once. */
	async function nameWorkplaces(circles) {
		if (!circles.some((entry) => entry.rule === "workplace" && !workplaces.has(entry.value))) return;
		try {
			for (const workplace of (await people.workplaces()).workplaces ?? []) workplaces.set(workplace.id, workplace.name);
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
		}
	}

	async function load() {
		if (!root) return;
		let answer;
		try {
			await index.ready();
			answer = await people.circles(mode, { cameraOnly });
			await nameWorkplaces(answer.circles);
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			return;
		}
		if (!root) return;
		const next = `${answer.nodes.length}.${answer.edges.length}.${answer.edges.reduce((total, edge) => total + edge.weight, 0)}.${answer.circles.length}.${answer.me}`;
		const same = next === signature && data !== null;
		data = answer;
		labels = computeLabels();
		// A picture that came out the same is left alone, so a network that is running keeps running.
		if (same) {
			labels.forEach((entry, at) => net?.setGroupLabel?.(at, entry.label));
			root.querySelector("[data-legend]")?.replaceChildren(...legendNodes());
			enhanceLegendScrolls();
			renderFocusBar();
			return;
		}
		signature = next;
		render();
	}

	function close() {
		stopNet();
		destroyHorizontalScrolls(root);
		focusedGroup = null;
		focusEditing = false;
		legend.clearEdit();
		root?.removeEventListener("click", onClick);
		root?.removeEventListener("keydown", onKeyDown);
		root = null;
	}
	function legendNodes() {
		const holder = document.createElement("div");
		holder.innerHTML = legend.html();
		return [...holder.childNodes];
	}

	function stopNet() {
		net?.stop();
		net = null;
	}

	function faceHtml(node, size) {
		return node.personId
			? pictures.avatar(index.get(node.personId) ?? { name: "?" }, size)
			: `<span class="pp-av" style="--pp-size:${size}rem">${pictures.faceImage(node.coverFaceId ?? node.groupId)}</span>`;
	}
	const labelOf = (node) => (node.personId
		? `${index.get(node.personId)?.name ?? "Someone"}, ${fmt(node.moments)} ${node.moments === 1 ? "photo" : "photos"}`
		: `Someone you have not named, ${fmt(node.moments)} ${node.moments === 1 ? "photo" : "photos"}. Name them`);
	const open = (node) => {
		const real = nodeOf(node.key);
		if (real?.personId) {
			close();
			env.go(`/people/${encodeURIComponent(real.personId)}`);
		}
		else if (real?.groupId) openReviewFacesModal({ groupId: real.groupId, env, onClosed: (changed) => changed && env.refresh() });
	};
	const decorate = (node) => {
		const real = nodeOf(node.key);
		const photos = `${fmt(real.moments)} ${real.moments === 1 ? "photo" : "photos"}`;
		const card = { html: faceHtml(real, 9), title: real.personId ? index.get(real.personId)?.name ?? "Someone" : "Someone you have not named", sub: photos };
		return { ...node, html: `<span class="ph">${faceHtml(real, 2)}</span>`, label: labelOf(real), card, cls: real.personId ? "" : "unk", open: node.key };
	};

	function renderFocusBar(focusInput = false) {
		const host = root?.querySelector("[data-net]");
		if (!host) return;
		const existing = host.querySelector("[data-focusbar]");
		if (mode !== "circles" || focusedGroup === null || !data?.circles?.[focusedGroup] || !labels[focusedGroup]) {
			existing?.remove();
			return;
		}
		const bar = existing ?? (() => {
			const created = document.createElement("div");
			created.className = "sn-focusbar";
			created.dataset.focusbar = "";
			host.append(created);
			return created;
		})();
		const circle = data.circles[focusedGroup];
		const label = labels[focusedGroup];
		const mine = new Set(index.all().flatMap((person) => person.circles ?? []));
		const ownName = label.ownCircle ?? (mine.has(label.label) ? label.label : null);
		const me = data.me ? data.me.replace(/^person:/, "") : null;
		const namedCount = circle.keys.filter((key) => {
			const node = nodeOf(key);
			return node?.personId && node.personId !== me;
		}).length;
		if (focusEditing) {
			const editMode = ownName ? "rename" : "make";
			const initial = initialCircleName(circle, label, { mode: editMode, ownName });
			bar.innerHTML = `<span class="sc-dot" style="background:${colorOf(focusedGroup)}"></span>`
				+ `<input type="text" class="sc-edit-in" data-net-input="${focusedGroup}" value="${esc(initial)}" placeholder="Name this circle…" aria-label="${ownName ? "Rename circle" : "Name circle"}" maxlength="200" autocomplete="off">`
				+ `<button type="button" class="btn primary sm" data-net-save="${focusedGroup}"${focusSaving ? " disabled" : ""}>Save</button>`
				+ `<button type="button" class="btn sm" data-net-cancel>Cancel</button>`;
			if (focusInput) {
				const input = bar.querySelector("[data-net-input]");
				input?.focus?.();
				input?.select?.();
			}
			return;
		}
		bar.innerHTML = `<span class="sc-dot" style="background:${colorOf(focusedGroup)}"></span>`
			+ `<b>${esc(label.label)}</b>`
			+ (namedCount >= 2 || ownName
				? `<button type="button" class="btn sm" data-net-edit="${focusedGroup}">✎ ${ownName ? "Rename" : "Name circle"}</button>`
				: "");
	}

	async function saveFocusedCircle(circleIndex, value) {
		if (focusSaving || !data?.circles?.[circleIndex]) return false;
		const circle = data.circles[circleIndex];
		const label = labels[circleIndex];
		const mine = new Set(index.all().flatMap((person) => person.circles ?? []));
		const ownName = label.ownCircle ?? (mine.has(label.label) ? label.label : null);
		focusSaving = true;
		try {
			return await saveCircleName(env, {
				data,
				circle,
				mode: ownName ? "rename" : "make",
				oldName: ownName,
				nextName: value,
				onChanged: () => {
					focusEditing = false;
					syncLabelsInPlace();
				},
			});
		} finally {
			focusSaving = false;
		}
	}

	function render() {
		stopNet();
		focusedGroup = null;
		focusEditing = false;
		if (!root) return;
		if (!data || data.nodes.length < 3 || data.edges.length === 0 || data.circles.length === 0) {
			root.innerHTML = '<p class="pp-wait">Nobody is in enough photos together yet.</p>';
			return;
		}
		const view = mode === "around" && !data.me ? '<p class="pp-note">Choose which one is you first, on the page Everyone.</p>'
			: `<div class="sn-net live" data-net></div><p class="sn-hint">Drag a face or circle to rearrange. Click a name to view details.</p>`;
		root.innerHTML = `${view}<div class="scs" data-legend>${legend.html()}</div>`;
		enhanceLegendScrolls();
		startNet();
	}

	function startNet() {
		const host = root?.querySelector("[data-net]");
		if (!host) return;
		const scale = textScale();
		const width = Math.max(320, host.clientWidth || root.clientWidth || 720);
		const height = Math.round(Math.min(780, Math.max(520, Math.max(640, width) * 0.64)));
		host.style.height = `${height}px`;
		if (mode === "around") {
			const input = aroundInput(data, { width, height, scale });
			if (!input) return;
			net = mountNetwork(host, { nodes: input.nodes.map(decorate), links: [], rings: input.rings, positions: aroundPositions, onOpen: open });
		} else {
			const input = circlesInput(data, labels, scale);
			net = mountNetwork(host, {
				nodes: input.nodes.map(decorate),
				links: input.links,
				groups: input.groups,
				positions,
				onOpen: open,
				onFocusChange: (idx) => {
					focusedGroup = idx;
					focusEditing = false;
					renderFocusBar();
				},
			});
		}
	}
	const aroundPositions = new Map();

	function onClick(event) {
		const button = event.target.closest?.("button");
		if (button) {
			if (button.dataset.netEdit !== undefined) {
				focusedGroup = Number(button.dataset.netEdit);
				focusEditing = true;
				renderFocusBar(true);
				return;
			}
			if (button.dataset.netCancel !== undefined) {
				focusEditing = false;
				renderFocusBar();
				return;
			}
			if (button.dataset.netSave !== undefined) {
				const idx = Number(button.dataset.netSave);
				const input = root?.querySelector(`[data-net-input="${idx}"]`);
				saveFocusedCircle(idx, input?.value ?? "");
				return;
			}
		}
		const result = legend.onClick(event);
		if (result === "redraw" || result === "redraw-focus") {
			root?.querySelector("[data-legend]")?.replaceChildren(...legendNodes());
			enhanceLegendScrolls();
			if (result === "redraw-focus") legend.focusEditor(root);
		}
		// A face or an offer opens another page or sheet: the circles step aside.
		else if (result === "left") close();
	}

	function onKeyDown(event) {
		const netInput = event.target?.matches?.("[data-net-input]") ? event.target : null;
		if (netInput) {
			if (event.key === "Enter") {
				event.preventDefault();
				saveFocusedCircle(Number(netInput.dataset.netInput), netInput.value);
			} else if (event.key === "Escape") {
				event.preventDefault();
				focusEditing = false;
				renderFocusBar();
			}
			return;
		}
		const result = legend.onKeyDown(event);
		if (result === "redraw") {
			root?.querySelector("[data-legend]")?.replaceChildren(...legendNodes());
			enhanceLegendScrolls();
		}
	}

	return {
		el,
		/** Nothing is read until the circles are drawn somewhere; drawn circles are read again. */
		load: () => (root ? load() : undefined),
		/**
		 * Draws the circles inside a page, in mode "circles" or "around", counting only photos from a camera when asked.
		 * @param {HTMLElement} host
		 */
		mount(host, { mode: shownMode = "circles", cameraOnly: onlyCamera = false } = {}) {
			close();
			mode = shownMode;
			cameraOnly = onlyCamera;
			host.innerHTML = '<div class="area-people pp-circlesview pp-circlesin"></div>';
			root = host.firstElementChild;
			root.innerHTML = '<p class="pp-wait">Finding who is in photos together…</p>';
			root.addEventListener("click", onClick);
			root.addEventListener("keydown", onKeyDown);
			signature = "";
			load();
		},
		unmount: () => close(),
		destroy() {
			close();
			stopNet();
		},
	};
}
