// Every packet asks the overview to draw again, and most packets leave a slot as it is. Equal markup
// keeps its nodes, so nothing is parsed, laid out or painted for it. Returns whether the slot changed.
const painted = new WeakMap();
export function paintSlot(slotEl, html) {
  const last = painted.get(slotEl);
  if (last?.html === html && last.first === slotEl.firstElementChild) return false;
  slotEl.innerHTML = html;
  painted.set(slotEl, { html, first: slotEl.firstElementChild });
  return true;
}
