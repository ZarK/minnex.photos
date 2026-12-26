// One workout's page: its numbers, the route on the map with the photos taken along it, elevation, heart rate and
// speed along the distance, the strip of its photos, the weather and what recorded it. A photo with no GPS of its
// own sits where the route was at its time (dashed); the person moves it along the route on the map or the
// profile, keeps it where the route puts it, or leaves it out of the workout. Each change is saved at once and only
// the parts it touches are drawn again, so the map keeps its place.
import { detailMap } from "../map/detail-map.mjs";
import { clearMapMissing, mapMissing } from "../map/map-missing.mjs";
import { quickView } from "../map/quick-view.mjs";
import { esc, textScale } from "../ui/format.mjs";
import { namedAlong } from "./along.mjs";
import { PLACES_CHANGES } from "./changes.mjs";
import { spotsLine, spread, whenOf } from "./photo-preview.mjs";
import { dayLabel, localClock, MAP_MESSAGES, sportLabel, workoutFacts, workoutWeather } from "./places-logic.mjs";
import { bindProfile } from "./workout-drag.mjs";
import { focusAfterKeep, keepFailedText, movesBy, pointAtSeconds, routeIndex, secondsAtKm, snapTo, spotsOf } from "./workout-edit.mjs";
import { sideHtml, stripHtml } from "./workout-parts.mjs";
import { profileOf, profileSvg } from "./workout-profile.mjs";

const workoutPath = (id) => `/places/workouts/${encodeURIComponent(id)}`;
const ALONG = 10;

/**
 * Where the Back link goes: the trip a workout was opened from when the address says so, else the workouts.
 * @param {URLSearchParams | undefined} params
 */
export function backOf(params) {
	const path = params?.get("back") ?? "";
	return path.startsWith("/places") ? { path, label: params.get("label") || "Back" } : { path: "/places?tab=workouts", label: "Workouts" };
}

/**
 * @param {{ places: object, context: object, follow: Function }} shared
 */
export function createWorkoutView({ places, context, follow }) {
	const el = document.createElement("div");
	el.className = "pl-detail pl-workout-page";
	const hasShellHeader = typeof context.setHeader === "function";
	const thumb = (id) => context.engine.items.thumbnailUrl(id);
	let token = 0;
	let currentId = "";
	let back = backOf(undefined);
	let map = null;
	let activity = null;
	let index = null;
	let spots = [];
	let shown = new Set();
	let asked = new Set();
	let along = [];
	let profile = null;
	let drawing = null;
	let marks = [];
	let driver = null;
	let queue = Promise.resolve();
	let pending = 0;
	let frame = 0;
	let focusAfter = null;
	let resizer = null;
	/**
	 * The changes drawn before their writes landed, each with what its photos' spots became and the last read of the
	 * workout asked before its write landed. A read asked until then draws the change over what the engine says; the
	 * first read asked after lets it go. Ticks made in a row so stay ticked while the ones before them are saved.
	 */
	const unsaved = new Set();
	let readsAsked = 0;
	// Photos the library draws blurred or has not checked: the map marks them with a count, not a picture.
	const veiled = new Set();
	const previews = new Map();
	const small = (id) => context.engine.items.thumbnailUrl(id, "medium");
	const marker = (id) => context.engine.items.thumbnailUrl(id, "small");

	const photos = () => spots.filter((spot) => !spot.leftOut && shown.has(spot.id));
	const spotOf = (id) => spots.find((spot) => spot.id === id);
	/** Opens a photo of the workout; the photo view steps through the workout's photos, in the order they were taken. */
	const openPhoto = (id) => context.openPhoto(id, { sequence: [...photos()].sort((x, y) => String(x.capturedUtc ?? "").localeCompare(String(y.capturedUtc ?? ""))).map((spot) => spot.id) });
	const destroyMap = () => {
		map?.destroy();
		map = null;
	};
	const slot = (name) => el.querySelector(`[data-${name}]`);

	const drawnSlots = new Map();
	function setSlotHtml(name, html) {
		const target = slot(name);
		if (!target || drawnSlots.get(name) === html) return;
		drawnSlots.set(name, html);
		target.innerHTML = html;
	}

	function syncHeader() {
		if (!hasShellHeader) return;
		context.setHeader({
			title: activity ? sportLabel(activity.sport) : "Workout",
			back: { label: back.label, path: back.path },
			actionsHtml: activity && photos().length > 0 ? '<button type="button" class="btn" data-act="photos">Show these photos</button>' : "",
			onAction(event) {
				if (event.target.closest('[data-act="photos"]') && activity) {
					const from = { label: sportLabel(activity.sport), path: workoutPath(activity.id) };
					context.showPhotos({ scope: { activityId: activity.id }, title: `${sportLabel(activity.sport)}, ${dayLabel(activity.localDate)}`, from });
				}
			},
		});
	}

	function paintFacts() {
		const words = workoutWeather(activity.weather);
		const facts = workoutFacts(activity, words?.start.temperature ?? null, { photos: photos().length, sky: words?.start.sky });
		setSlotHtml("facts", facts.map(([value, label]) => `<span><b>${esc(value)}</b>${esc(label)}</span>`).join(""));
		setSlotHtml("photos-button", photos().length > 0 ? '<button type="button" class="btn" data-act="photos">Show these photos</button>' : "");
		syncHeader();
	}

	function paintStrip() {
		setSlotHtml("strip", stripHtml(photos(), activity.utcOffsetMinutes, thumb));
	}

	function paintSide() {
		const visible = photos();
		setSlotHtml("side", sideHtml({
			activity,
			along,
			dashed: visible.filter((spot) => spot.dashed),
			moved: visible.filter((spot) => spot.hand).length,
			leftOut: spots.filter((spot) => spot.leftOut && shown.has(spot.id)).length,
			thumb,
		}));
	}

	function paintProfile() {
		const host = slot("profile");
		if (!host || !index) return;
		// Drawn at the width it is shown at, so its writing is as large as the page's.
		profile = profileOf(activity.route, activity.sport, { width: Math.round(host.clientWidth) || undefined, scale: textScale() });
		if (!profile) {
			host.innerHTML = "";
			drawing = null;
			marks = [];
			return;
		}
		marks = photos().filter((spot) => spot.plotKm != null).map((spot) => ({ id: spot.id, km: spot.plotKm, dashed: spot.dashed }));
		drawing = profileSvg(profile, marks);
		host.innerHTML = `<div class="pl-charts">${drawing.svg}<div class="pl-read" data-read hidden></div></div>`;
		// A photo moved with the keys stays under the keys.
		if (focusAfter) host.querySelector(`.pl-pm[data-photo="${marks.findIndex((mark) => mark.id === focusAfter)}"]`)?.focus();
	}

	const mapPoints = () => photos().filter((spot) => spot.ll).map((spot) => ({ id: spot.id, ll: previews.get(spot.id) ?? spot.ll, ghost: spot.dashed, label: "A photo", thumb: veiled.has(spot.id) ? null : marker(spot.id) }));

	function paintMap() {
		map?.update({ points: mapPoints() });
	}

	/**
	 * What has the focus in the strip or the side column, a button by what it does and its photo or an element by its
	 * focus key, so it can take it back once they are drawn anew.
	 */
	function focused() {
		const active = document.activeElement;
		const part = active?.closest?.("[data-strip], [data-side]");
		if (!part || !el.contains(part)) return null;
		const { act, id, focus } = active.dataset;
		return act || focus ? { part: part.hasAttribute("data-strip") ? "strip" : "side", act, id, focus } : null;
	}

	/**
	 * Focuses a button or a heading of the strip or the side column. Only the keys going on to another photo scroll it
	 * into view: focus taken back after a redraw leaves the page where it is.
	 */
	function focusOn({ part, act, id, focus }, { scroll = false } = {}) {
		const selector = focus ? `[data-focus="${CSS.escape(focus)}"]` : `[data-act="${act}"]${id ? `[data-id="${CSS.escape(id)}"]` : ""}`;
		slot(part)?.querySelector(selector)?.focus({ preventScroll: !scroll });
	}

	function paintAll() {
		const before = focused();
		paintFacts();
		paintStrip();
		paintSide();
		paintProfile();
		paintMap();
		if (before) focusOn(before);
	}

	/** A photo is at a distance along the route on the profile while it moves: the map shows it there too. */
	function preview(id, km) {
		const at = pointAtSeconds(index, secondsAtKm(index, km));
		previews.set(id, [at.lat, at.lon]);
		cancelAnimationFrame(frame);
		frame = requestAnimationFrame(paintMap);
	}

	async function read(id, { quiet = false } = {}) {
		const mine = ++readsAsked;
		const next = await places.activity(id);
		if (id !== currentId) return;
		activity = next;
		const route = activity.route ?? [];
		index = activity.hasRoute && route.length > 1 ? routeIndex(route) : null;
		spots = spotsOf(activity, index);
		for (const change of unsaved) {
			if (mine > change.landed) unsaved.delete(change);
			else if (change.workout === activity.id) {
				for (const [photo, drawn] of change.drawn) {
					const spot = spotOf(photo);
					if (spot) Object.assign(spot, drawn);
				}
			}
		}
		// The engine lists only the photos the library shows; of those, the blurred and unchecked ones are marked.
		const unknown = spots.map((spot) => spot.id).filter((photo) => !asked.has(photo));
		if (unknown.length > 0) {
			for (const photo of unknown) asked.add(photo);
			for (const photo of unknown) shown.add(photo);
			for (const photo of await places.veiledIds(unknown)) veiled.add(photo);
		}
		if (quiet) previews.clear();
	}

	/** Reads the workout again and draws what changed in place. */
	async function reload() {
		if (!activity) return;
		try {
			await read(currentId, { quiet: true });
			if (activity) paintAll();
			focusAfter = null;
		} catch {
			focusAfter = null;
			// What is drawn stays; the next change reads again.
		}
	}

	/** Keeps a change just drawn (what each photo's spot became) over the reads of the workout until its write lands. */
	function hold(drawn) {
		const change = { workout: activity.id, drawn, landed: Infinity };
		unsaved.add(change);
		return change;
	}

	/** Waits for the write of a held change. A write that fails lets the change go at once, so a read shows the photos as they are. */
	async function landed(change, write) {
		try {
			const answer = await write;
			change.landed = readsAsked;
			return answer;
		} catch (error) {
			unsaved.delete(change);
			throw error;
		}
	}

	/** One change at a time, in the order the person made them. */
	function enqueue(work) {
		pending += 1;
		queue = queue.then(work).catch((error) => context.status(`That did not work. ${error.message}`)).finally(() => {
			pending -= 1;
		});
	}

	function commit(moves, focus = null) {
		if (!activity || !index || moves.length === 0) return;
		focusAfter = focus;
		const drawn = new Map();
		for (const move of moves) {
			const at = pointAtSeconds(index, move.seconds);
			drawn.set(move.id, { kind: "hand", hand: true, dashed: false, seconds: move.seconds, km: at.km, plotKm: at.km, ll: [at.lat, at.lon] });
			Object.assign(spotOf(move.id), drawn.get(move.id));
			previews.delete(move.id);
		}
		const change = hold(drawn);
		paintAll();
		const workout = activity.id;
		enqueue(async () => {
			const sets = [];
			try {
				await landed(change, (async () => {
					for (const move of moves) sets.push((await places.moveAlongRoute(move.id, workout, move.seconds)).changeSetId);
				})());
			} catch (error) {
				context.status(`The photo could not be moved. ${error.message}`);
				await reload();
				return;
			}
			context.status(moves.length === 1 ? "Moved the photo along the route." : `Moved ${moves.length} photos along the route.`, async () => {
				for (const set of sets.reverse()) await places.undo(set);
				await reload();
			});
			await reload();
		});
	}

	/**
	 * Keeps a photo where the route puts it: it is drawn as placed by the person where it is, and saved. After a key
	 * press the keys go on to the tick of the next photo still placed from the route, in the same part of the page.
	 * @param {"strip" | "side" | null} part  where the tick was pressed with the keys, or null for a pointer
	 */
	function keep(id, part = null) {
		const spot = spotOf(id);
		if (!activity || !spot?.dashed || spot.leftOut) return;
		const after = part ? focusAfterKeep(photos().filter((photo) => photo.dashed).map((photo) => photo.id), id, part) : null;
		const drawn = { kind: "hand", hand: true, dashed: false };
		Object.assign(spot, drawn);
		const change = hold(new Map([[id, drawn]]));
		paintAll();
		if (after) focusOn({ part, ...after }, { scroll: true });
		const workout = activity.id;
		enqueue(async () => {
			let answer;
			try {
				answer = await landed(change, places.keepOnRoute([id], workout));
			} catch (error) {
				context.status(keepFailedText(error));
				await reload();
				return;
			}
			context.status("Route position confirmed.", async () => {
				await places.undo(answer.changeSetId);
				await reload();
			});
			await reload();
		});
	}

	function leave(id) {
		const spot = spotOf(id);
		if (!spot) return;
		spot.leftOut = true;
		const change = hold(new Map([[id, { leftOut: true }]]));
		paintAll();
		const workout = activity.id;
		enqueue(async () => {
			const answer = await landed(change, places.leaveOutOfWorkout([id], workout));
			context.status("Removed from workout.", async () => {
				await places.undo(answer.changeSetId);
				await reload();
			});
			await reload();
		});
	}

	function putBack() {
		const ids = spots.filter((spot) => spot.hand).map((spot) => spot.id);
		if (ids.length === 0) return;
		enqueue(async () => {
			const answer = await places.putBackMoves(ids);
			context.status(ids.length === 1 ? "Photo placement reverted." : `${ids.length} photo placements reverted.`, async () => {
				await places.undo(answer.changeSetId);
				await reload();
			});
			await reload();
		});
	}

	function bringBack() {
		const workout = activity.id;
		enqueue(async () => {
			const answer = await places.bringBack(workout);
			context.status("Restored photos to workout.", async () => {
				await places.undo(answer.changeSetId);
				await reload();
			});
			await reload();
		});
	}

	/** What the quick view of some of the workout's photos says: when they were taken and how far along the route. */
	function quickOf(ids) {
		const chosen = ids.map((id) => spotOf(id)).filter((spot) => spot && !spot.leftOut && shown.has(spot.id) && !veiled.has(spot.id));
		if (chosen.length === 0 || !activity) return null;
		const line = { ...spotsLine(chosen, activity.utcOffsetMinutes), title: whenOf(chosen, activity.utcOffsetMinutes) };
		if (chosen.length === 1) return { one: thumb(chosen[0].id), ...line };
		return { ...line, count: chosen.length, thumbs: spread(chosen, 4).map((spot) => small(spot.id)) };
	}

	// The photos of the strip and the groups of the map show the same quick view; the small buttons say what they do.
	quickView(el, (node) => {
		if (node.dataset.qv === "photo") return quickOf([node.dataset.id]);
		if (node.dataset.qv === "tip") return { text: node.dataset.tip };
		return null;
	});

	/** A click on a group of the map: one photo opens; several zoom in until they cannot come apart, then show in the Library. */
	function chooseGroup(group, event) {
		const chosen = group.items.map((item) => spotOf(item.id)).filter(Boolean).sort((a, b) => a.capturedUtc.localeCompare(b.capturedUtc));
		if (chosen.length === 0) return;
		if (chosen.length === 1) {
			openPhoto(chosen[0].id);
			return;
		}
		const ids = chosen.map((spot) => spot.id);
		if (!event?.shiftKey && map.map.getZoom() < 16.75) {
			map.zoomInto(group);
			return;
		}
		context.showPhotos({ scope: { minnexItemIds: ids }, title: `${sportLabel(activity.sport)}, ${dayLabel(activity.localDate)}`, from: { label: sportLabel(activity.sport), path: workoutPath(activity.id) } });
	}

	function showSkeleton() {
		syncHeader();
		const a = activity;
		const named = a.name && !/^\d|^[0-9a-f-]{20,}$/i.test(a.name) && a.name.toLowerCase() !== a.sport;
		const route = a.hasRoute ? (index ? '<div class="pl-wmap" data-map></div><div class="pl-profile" data-profile></div>' : `<p class="pl-note">${MAP_MESSAGES.route}</p>`) : '<p class="pl-note">This workout was recorded without a route.</p>';
		el.innerHTML = (hasShellHeader
			? ""
			: `<button type="button" class="linkbtn pl-back" data-act="back" data-back>‹ ${esc(back.label)}</button>`
				+ `<div class="pl-titlerow"><h1>${esc(sportLabel(a.sport))}</h1><span data-photos-button></span></div>`)
			+ `<p class="pl-meta">${esc(dayLabel(a.localDate))} · ${esc(localClock(a.startUtc, a.utcOffsetMinutes))}–${esc(localClock(a.endUtc, a.utcOffsetMinutes))}${named ? ` · ${esc(a.name)}` : ""}</p>`
			+ '<div class="pl-facts" data-facts></div>'
			+ `<div class="pl-story"><div class="pl-main">${route}<div data-strip></div></div><aside class="pl-side" data-side></aside></div>`;
	}

	function startMap() {
		const host = slot("map");
		if (!host) return;
		clearMapMissing(host);
		const mine = token;
		const lines = [{ pts: activity.route.map((p) => [p[0], p[1]]), width: 3.5 }];
		detailMap(host, {
			points: mapPoints(),
			lines,
			radius: 22,
			thumbnails: true,
			hover: (group) => quickOf(group.items.map((item) => item.id)),
			onGroup: (group, event) => chooseGroup(group, event),
			drag: {
				snap: (position) => snapTo(index, position.lat, position.lon),
				onMove: (items, spot) => {
					const delta = spot.seconds - (spotOf(items[0]?.id)?.seconds ?? spot.seconds);
					for (const item of items) driver?.follow(item.id, pointAtSeconds(index, spotOf(item.id).seconds + delta).km);
				},
				onDrop: (items, spot) => {
					const chosen = items.map((item) => spotOf(item.id)).filter(Boolean);
					if (chosen.length > 0) commit(movesBy(chosen, spot.seconds - chosen[0].seconds, index.endSeconds));
				},
			},
		}).then((made) => {
			if (mine !== token || !el.isConnected) {
				made?.destroy();
				return;
			}
			map = made;
			if (!made) mapMissing(host, startMap, { compact: true, dismissible: true, after: "Profile and photos still work below." });
		}).catch((error) => {
			if (mine === token) mapMissing(host, startMap, { compact: true, dismissible: true, after: "Profile and photos still work below.", error });
		});
	}

	async function open(id) {
		const mine = ++token;
		currentId = id;
		destroyMap();
		activity = null;
		asked = new Set();
		shown = new Set();
		veiled.clear();
		along = [];
		previews.clear();
		syncHeader();
		el.innerHTML = '<p class="pl-note">Loading workout…</p>';
		try {
			await read(id);
		} catch (error) {
			if (mine !== token || error?.name === "AbortError") return;
			el.innerHTML = `${hasShellHeader ? "" : `<button type="button" class="linkbtn pl-back" data-act="back">‹ ${esc(back.label)}</button>`}<p class="pl-note">${error.status === 404 ? "This workout no longer exists." : `Could not load workout. ${esc(error.message)}`} ${error.status === 404 ? "" : '<button type="button" class="linkbtn" data-act="retry">Retry</button>'}</p>`;
			activity = null;
			syncHeader();
			return;
		}
		if (mine !== token || !activity) return;
		showSkeleton();
		paintFacts();
		paintStrip();
		paintSide();
		paintProfile();
		const box = slot("profile");
		if (box) {
			driver = bindProfile(box, {
				profile: () => profile,
				marks: () => marks,
				place: () => drawing?.place ?? null,
				index: () => index,
				thumb: (photo) => (veiled.has(photo) ? "" : thumb(photo)),
				preview,
				cancel: (photo) => {
					previews.delete(photo);
					paintMap();
				},
				commit: (photo, km, keyboard) => commit([{ id: photo, seconds: secondsAtKm(index, km) }], keyboard ? photo : null),
				open: (photo) => openPhoto(photo),
			});
		}
		if (box) {
			// A window or a column that changes width draws the profile again at the new width, unless a mark is being moved.
			resizer?.disconnect();
			resizer = new ResizeObserver(() => {
				if (profile && !box.classList.contains("dragging") && box.clientWidth > 0 && Math.abs(box.clientWidth - profile.width) > 4) paintProfile();
			});
			resizer.observe(box);
		}
		startMap();
		places.peopleIn({ scope: { activityId: id } }).then((counted) => namedAlong(context.engine.personCards, counted, ALONG)).then((people) => {
			if (mine !== token || people.length === 0) return;
			along = people;
			paintSide();
		}).catch(() => {});
	}

	el.addEventListener("click", (event) => {
		const target = event.target.closest("[data-act]");
		if (!target) return;
		const { act, id } = target.dataset;
		if (act === "back") context.go(back.path);
		else if (act === "retry") open(currentId);
		if (!activity) return;
		const from = { label: sportLabel(activity.sport), path: workoutPath(activity.id) };
		if (act === "photos") context.showPhotos({ scope: { activityId: activity.id }, title: `${sportLabel(activity.sport)}, ${dayLabel(activity.localDate)}`, from });
		else if (act === "photo") openPhoto(id);
		// A click that comes from Enter or Space has no pointer presses: the keys then go on to the next tick.
		else if (act === "keep") keep(id, event.detail === 0 ? (target.closest("[data-strip]") ? "strip" : "side") : null);
		else if (act === "leave") leave(id);
		else if (act === "put-back") putBack();
		else if (act === "bring-back") bringBack();
		else if (act === "person") context.go(`/people/${encodeURIComponent(id)}`);
		else if (act === "spot") {
			const spot = spotOf(id);
			if (!spot?.ll || !map) return;
			slot("map")?.scrollIntoView({ block: "nearest", behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth" });
			map.show(spot.ll, 16);
		}
	});

	// A change from elsewhere to the workout or its photos: it is read again, quietly, unless a change of ours is being saved.
	const live = follow(() => {
		if (activity && pending === 0) return reload();
	}, PLACES_CHANGES.workouts);

	return {
		el,
		show({ id, params }) {
			back = backOf(params);
			live.show();
			if (currentId === id && activity && el.querySelector(".pl-story")) {
				const link = el.querySelector("[data-back]");
				if (link) link.textContent = `‹ ${back.label}`;
				syncHeader();
				return;
			}
			open(id);
		},
		hide() {
			token += 1;
			live.hide();
			cancelAnimationFrame(frame);
			resizer?.disconnect();
			destroyMap();
			activity = null;
			currentId = "";
		},
	};
}
