// Making and moving places in the sorter: photos dropped on a spot of the map or at a found place go to the place
// of the plan that is already there or to a new one named from where it is, and a pin dragged to a new spot
// gives its place the name, record, country and street address of that spot.
import { addPlace, relocate } from "./plan-model.mjs";
import { joinedPlace, lineOf, metres, recordOf } from "./sorter-spots.mjs";

const spotKey = ([lat, lon]) => `spot:${lat.toFixed(5)}:${lon.toFixed(5)}`;
/** How close an address of the register must be to a place's spot to be its address. */
const ADDRESS_WITHIN = 60;

/**
 * @param {object} input
 * @param {object} input.engine
 * @param {object} input.tidy
 * @param {object} input.model
 * @param {string[]} input.order  the keys of the rows, in the order drawn; new places are added to it
 * @param {() => boolean} input.isClosed
 * @param {(key: string) => object | undefined} input.placeOf
 * @param {(key: string) => void} input.addRow
 * @param {(ids: string[], key: string | null) => void} input.moveTo
 * @param {() => void} input.refresh
 * @param {(item: object) => void} input.showLine
 */
export function createSpots({ engine, tidy, model, order, isClosed, placeOf, addRow, moveTo, refresh, showLine }) {
	/** The country the places around a spot say: its own, else the nearest place's. */
	function countryNear(named, position) {
		if (named?.country && !named.unnamed) return named.country;
		const near = model.places.filter((place) => place.named?.country && !place.named.unnamed).sort((a, b) => metres(a.position, position) - metres(b.position, position))[0];
		return near?.named.country;
	}

	/** The street address at a place's spot, from the address register: shown under its name and kept with the photos placed there. */
	async function findAddress(place) {
		const position = place.position;
		let answer;
		try {
			answer = await engine.geodata.reverse(position[0], position[1], ADDRESS_WITHIN);
		} catch {
			return;
		}
		const found = answer.results?.[0];
		if (!found || place.address || isClosed() || place.position !== position || !placeOf(place.key)) return;
		place.address = `${found.text}, ${found.postcode} ${found.postTown}`;
		showLine(place);
	}

	return {
		/**
		 * Puts photos at a spot: the place of the plan that is already there, or a new place named from where it is.
		 * A hit of the search names the new place itself. Without photos the new place waits with none.
		 */
		async dropAt(ids, position, hit = null) {
			const named = await tidy.placeName(position[0], position[1]);
			if (isClosed()) return;
			const line = hit ? { name: hit.text } : lineOf({ named, position });
			const record = hit?.userPlace?.id ?? (named && !named.unnamed ? named.placeId : null);
			let key = joinedPlace(model.places.map((place) => ({ key: place.key, position: place.position, record: recordOf(place), name: lineOf(place).name })), { position, record, name: line.name });
			if (key === null) {
				key = spotKey(position);
				const place = addPlace(model, {
					key, position, how: hit ? "search" : "map", named,
					userPlace: hit?.userPlace ? { id: hit.userPlace.id } : null,
					spot: hit ? { name: hit.text, town: hit.town || undefined, country: hit.userPlace?.country ?? countryNear(named, position) } : null,
					address: hit?.address ?? null,
				});
				place.country = countryNear(named, position);
				order.push(key);
				addRow(key);
				if (!hit?.address) findAddress(place);
			}
			if (ids.length > 0) moveTo(ids, key);
			else refresh();
		},

		/** A pin was dragged: its place takes the name, record and country of where it is now, and looks up its address again. */
		async moved(key, lngLat) {
			const place = placeOf(key);
			if (!place) return;
			const position = [lngLat.lat, lngLat.lng];
			const named = await tidy.placeName(position[0], position[1]);
			if (isClosed()) return;
			relocate(model, key, position, named);
			place.country = countryNear(named, position);
			showLine(place);
			refresh();
			findAddress(place);
		},

		/** A place or candidate is named from where it lies when nothing has named it yet. */
		async nameIt(item) {
			const named = await tidy.placeName(item.position[0], item.position[1]);
			if (isClosed() || !named) return;
			item.named = named;
			item.country = countryNear(named, item.position);
			showLine(item);
		},

		/** Gives the places of a plan that nothing names the country of the places around them. */
		settleCountries() {
			for (const item of [...model.places, ...model.around]) if (item.named?.unnamed && item.country === undefined) item.country = countryNear(item.named, item.position);
		},
	};
}
