// The pins of the sorter's map: one per place of the plan, a pill with its count and its name to the right of the
// spot. A pin can be dragged to move its place, and pins that would cover each other stand one below the other,
// each with a line to its spot.
import { esc, fmt } from "../ui/format.mjs";
import { declutter } from "./sorter-spots.mjs";

/**
 * @param {object} input
 * @param {object} input.map  the MapLibre map
 * @param {object} input.maplibre  the MapLibre library
 * @param {() => object[]} input.places  the places of the plan
 * @param {(place: object) => number} input.count  how many photos a place holds now
 * @param {(place: object) => string} input.name
 * @param {(key: string, lngLat: { lat: number, lng: number }) => void} input.onMoved  a pin was dragged
 * @param {(key: string) => void} input.onPick  a pin was clicked
 */
export function createPins({ map, maplibre, places, count, name, onMoved, onPick }) {
	const pins = new Map();
	let pending = false;

	/** Puts overlapping pins one below the other. */
	function spread() {
		const list = [...pins.values()].map((entry) => entry.pin);
		for (const pin of list) {
			pin.style.removeProperty("--dy");
			pin.classList.remove("moved");
		}
		const down = declutter(list.map((pin) => pin.getBoundingClientRect()));
		list.forEach((pin, index) => {
			if (down[index] === 0) return;
			pin.style.setProperty("--dy", `${down[index]}px`);
			pin.classList.add("moved");
		});
	}

	function make(place) {
		const wrap = document.createElement("div");
		wrap.className = "td-pinwrap";
		const pin = document.createElement("div");
		pin.className = "td-pin";
		pin.dataset.pin = place.key;
		wrap.append(pin);
		let dragged = false;
		const marker = new maplibre.Marker({ element: wrap, anchor: "left", draggable: true }).setLngLat([place.position[1], place.position[0]]).addTo(map);
		marker.on("dragstart", () => {
			dragged = true;
		});
		marker.on("dragend", () => {
			onMoved(place.key, marker.getLngLat());
			setTimeout(() => {
				dragged = false;
			}, 0);
		});
		wrap.addEventListener("click", (e) => {
			e.stopPropagation();
			if (!dragged) onPick(place.key);
		});
		return { marker, wrap, pin, at: place.position };
	}

	return {
		/** Draws the pins of the places now in the plan: new ones are made, the others keep their place and read their count again. */
		sync() {
			for (const place of places()) {
				let entry = pins.get(place.key);
				if (!entry) {
					entry = make(place);
					pins.set(place.key, entry);
				}
				const n = count(place);
				// A pin dragged to a spot stays there until its place has moved there; only a changed position moves it.
				if (entry.at !== place.position) {
					entry.marker.setLngLat([place.position[1], place.position[0]]);
					entry.at = place.position;
				}
				entry.pin.style.setProperty("--dc", place.colour);
				entry.pin.innerHTML = `<b>${fmt(n)}</b><span>${esc(name(place))}</span>`;
				entry.pin.classList.toggle("empty", n === 0);
			}
			if (pending) return;
			pending = true;
			requestAnimationFrame(() => {
				pending = false;
				spread();
			});
		},
		spread,
		destroy() {
			for (const { marker } of pins.values()) marker.remove();
			pins.clear();
		},
	};
}
