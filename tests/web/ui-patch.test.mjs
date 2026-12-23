import assert from "node:assert/strict";
import test from "node:test";

import { installDocument } from "./mini-dom.mjs";
import { patchHtml } from "../../apps/web/src/ui/patch.mjs";

test("patching keeps the nodes that stay, so a field being typed in keeps its focus and its text", () => {
	const body = installDocument();
	const host = document.createElement("div");
	body.append(host);
	patchHtml(host, '<p class="a">One</p><label>Year <input data-field="year" value=""></label><p data-key="foot">3 photos</p>');
	const input = host.querySelector("[data-field]");
	input.focus();
	input.value = "19";
	patchHtml(host, '<p class="a">Two</p><label>Year <input data-field="year" value="2004"></label><p data-key="foot">4 photos</p>');
	assert.equal(host.querySelector("[data-field]"), input, "the field is the same node");
	assert.equal(document.activeElement, input, "the field keeps the focus");
	assert.equal(input.value, "19", "what is typed is kept, whatever the markup says");
	assert.equal(host.querySelector(".a").textContent, "Two");
	assert.equal(host.querySelector('[data-key="foot"]').textContent, "4 photos");
});

test("a field that is not being typed in shows what the markup says", () => {
	const body = installDocument();
	const host = document.createElement("div");
	body.append(host);
	patchHtml(host, '<textarea data-description>Old</textarea>');
	patchHtml(host, '<textarea data-description>New words</textarea>');
	assert.equal(host.querySelector("textarea").value, "New words");
});

test("keyed elements are moved, not drawn again, and what is gone goes", () => {
	const body = installDocument();
	const host = document.createElement("div");
	body.append(host);
	patchHtml(host, '<section data-section="a">A</section><section data-section="b">B</section><section data-section="c">C</section>');
	const [a, b, c] = host.querySelectorAll("section");
	patchHtml(host, '<section data-section="c">C</section><section data-section="a">A, renamed</section>');
	const after = host.querySelectorAll("section");
	assert.deepEqual(after, [c, a]);
	assert.equal(a.textContent, "A, renamed");
	assert.equal(b.isConnected, false);
});

test("an element marked to keep is matched and left as it is, with what a part drew inside it", () => {
	const body = installDocument();
	const host = document.createElement("div");
	body.append(host);
	patchHtml(host, '<div data-edit-host="s1" data-keep></div>');
	const keep = host.querySelector("[data-edit-host]");
	keep.innerHTML = "<textarea>typed</textarea>";
	patchHtml(host, '<div data-edit-host="s1" data-keep class="open"></div>');
	assert.equal(host.querySelector("[data-edit-host]"), keep);
	assert.equal(keep.className, "open", "its attributes follow the markup");
	assert.equal(keep.querySelector("textarea").textContent, "typed", "what is inside it stays");
});

test("patching preserves veil-released <img> attributes when data-veil-src matches live src", () => {
	const body = installDocument();
	const host = document.createElement("div");
	body.append(host);
	host.innerHTML = '<div data-person="p1"><img src="/api/app/minnex-items/m1/thumbnail?size=medium" data-clear="1" style="background-color:#334455" alt="old"></div>';
	const img = host.querySelector("img");

	patchHtml(host, '<div data-person="p1"><img data-veil-src="/api/app/minnex-items/m1/thumbnail?size=medium" alt="new" class="hi"></div>');

	assert.equal(host.querySelector("img"), img, "image node stays mounted in place");
	assert.equal(img.getAttribute("src"), "/api/app/minnex-items/m1/thumbnail?size=medium", "live src is preserved");
	assert.equal(img.getAttribute("data-clear"), "1", "veil clearance marker is preserved");
	assert.equal(img.getAttribute("style"), "background-color:#334455", "veil background color is preserved");
	assert.equal(img.hasAttribute("data-veil-src"), false, "data-veil-src is not re-added onto an already-released image");
	assert.equal(img.getAttribute("alt"), "new", "non-veil attributes still update");
	assert.equal(img.getAttribute("class"), "hi", "class updates cleanly");
});

test("extended UI keys preserve node identity across reorders and select[data-keep] still patches options", () => {
	const body = installDocument();
	const host = document.createElement("div");
	body.append(host);
	patchHtml(host, '<button data-facet="person|a">Anna <span>1</span></button><button data-facet="person|b">Bror <span>2</span></button>');
	const [anna, bror] = host.querySelectorAll("button");

	patchHtml(host, '<button data-facet="person|b">Bror <span>5</span></button><button data-facet="person|a">Anna <span>3</span></button>');
	assert.deepEqual(host.querySelectorAll("button"), [bror, anna], "facet buttons keep node identity across reorders");
	assert.equal(anna.querySelector("span").textContent, "3");

	patchHtml(host, '<select data-keep="pair-1"><option value="Anna" selected>Anna</option><option value="Anne">Anne</option></select>');
	const select = host.querySelector("select");
	select.selectedIndex = 0;
	patchHtml(host, '<select data-keep="pair-1"><option value="Anna">Anna</option><option value="Anne" selected>Anne</option></select>');
	assert.equal(select.selectedIndex, 1, "select[data-keep] is not treated as an opaque data-keep host");
	assert.equal(select.querySelectorAll("option")[1].hasAttribute("selected"), true);
});
