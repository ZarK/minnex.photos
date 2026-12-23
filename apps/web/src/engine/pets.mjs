// Pets (engine contract 3.3 and 4.3.10): the pets of the library and the commands that change them. A pet is kept like
// a person, so most of its changes are the person commands, and its faces are named with the face commands of people.
// A pet's page is the person page.
const PEOPLE = "people_page";
const PET = "person_page";

export function createPets(client) {
	const write = (command, { targets, payload = {}, surface = PET, group }) => client.post(`/intent/${command}`, { targets, payload, surface, ...(group ? { group } : {}) });
	const petPath = (petId) => `/pets/${encodeURIComponent(petId)}`;
	return Object.freeze({
		/** { pets, species }: every pet with its photo count, and the species the picker offers. */
		list: (surface = "pets-list") => client.get("/pets", { surface }),
		pet: (petId, surface) => client.get(petPath(petId), surface ? { surface } : undefined),
		/**
		 * Adds a pet. Answers { created: { personId } }. `group` puts the command with others, so one Undo takes the new
		 * pet away together with the names given to it.
		 */
		create: ({ name, species }, group, surface = PEOPLE) => write("pets.create", { payload: { name, ...(species ? { species } : {}) }, surface, group }),
		/** Changes a pet: the person fields and `species`, `coverMinnexItemId`. */
		update: (petId, changes, surface = PET) => write("people.update", { targets: [petId], payload: changes, surface }),
		/** The person is a pet; their photos stay with it. */
		makePet: (personId, species, surface = "person_page") => write("people.makePet", { targets: [personId], payload: species ? { species } : {}, surface }),
		makePerson: (petId, surface = PET) => write("pets.makePerson", { targets: [petId], surface }),
		addPhotos: (petId, minnexItemIds, surface = PET) => write("pets.addPhotos", { targets: minnexItemIds, payload: { petId }, surface }),
		removePhotos: (petId, minnexItemIds, surface = PET) => write("pets.removePhotos", { targets: minnexItemIds, payload: { petId }, surface }),
		addOwner: (personId, petId, surface = PET) => write("links.add", { targets: [personId, petId], payload: { kind: "owner" }, surface }),
		removeOwner: (personId, petId, surface = PET) => write("links.remove", { targets: [personId, petId], surface }),
		remove: (petId, surface = PET) => write("people.remove", { targets: [petId], surface }),
		setHidden: (petId, hidden, surface = PET) => write("setPersonHidden", { targets: [petId], payload: { hidden }, surface }),
		undo: (changeSetId, surface = PET) => client.post("/intent/undo", { payload: { changeSetId }, surface }),
	});
}
