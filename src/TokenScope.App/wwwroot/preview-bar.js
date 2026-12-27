const labels = {
  v1: "V1 经典对称", v2: "V2 宽屏通栏", v3: "V3 三厂纵柱", v4: "V4 黄金联动",
};
const slotLabels = {
  hero: "主力模型", usage: "用量总览", quota: "额度历史", flow: "Token 流",
  anthropic: "Anthropic", google: "Google",
};

export function previewUrl(address, { variant, mix, defaultVariant } = {}) {
  const url = new URL(address);
  const params = url.searchParams;
  params.delete("variant");
  params.delete("mix");
  params.delete("preview");
  if (variant) params.set("variant", variant);
  if (mix) params.set("mix", Object.keys(slotLabels).map(slot => slot + ":" + mix[slot]).join(","));
  if (!variant && !mix && Object.hasOwn(labels, defaultVariant)) params.set("variant", "off");
  return url.href;
}

export function mountPreviewBar(document, config) {
  if (!config.enabled || config.preview === "0") return null;
  const existing = document.getElementById("a55-preview-bar");
  if (existing) return existing;
  const window = document.defaultView;
  const bar = document.createElement("aside");
  bar.id = "a55-preview-bar";
  bar.setAttribute("aria-label", "布局预览");
  bar.innerHTML = '<nav aria-label="预览版本"></nav>' +
    '<button type="button" data-dock aria-pressed="false">停靠</button>' +
    '<button type="button" data-mix-toggle aria-expanded="false">自由混搭 6 槽位</button>';
  const nav = bar.querySelector("nav");
  const addLink = (text, options) => {
    const anchor = document.createElement("a");
    anchor.textContent = text;
    const update = () => { anchor.href = previewUrl(window.location.href, options); };
    update();
    anchor.addEventListener("focus", update);
    anchor.addEventListener("pointerdown", update);
    anchor.addEventListener("click", update);
    nav.append(anchor);
    return anchor;
  };
  const mixed = new URLSearchParams(window.location.search).has("mix");
  for (const [variant, label] of Object.entries(labels)) {
    const anchor = addLink(label, { variant });
    if (!mixed && variant === config.baseVariant) anchor.setAttribute("aria-current", "page");
  }
  addLink("退出预览", { defaultVariant: window.__TOKENSCOPE_DEFAULT_VARIANT__ });

  const dock = bar.querySelector("[data-dock]");
  dock.addEventListener("click", () => {
    const docked = bar.toggleAttribute("data-docked");
    dock.setAttribute("aria-pressed", String(docked));
  });
  const mixToggle = bar.querySelector("[data-mix-toggle]");
  const form = document.createElement("form");
  form.innerHTML = Object.entries(slotLabels).map(([slot, label]) =>
    '<label><span>' + label + '</span><select name="' + slot + '">' +
    Object.keys(labels).map(id => '<option value="' + id + '">' + id.toUpperCase() + '</option>').join("") +
    '</select></label>').join("") + '<button type="submit">应用混搭</button>';
  for (const [slot, id] of Object.entries(config.slotVariants)) form.elements.namedItem(slot).value = id;
  let mixOpen = false;
  const setMixOpen = open => {
    mixOpen = open;
    mixToggle.setAttribute("aria-expanded", String(open));
    if (open) {
      if (!form.isConnected) bar.append(form);
    } else if (form.isConnected) {
      form.remove();
    }
  };
  mixToggle.addEventListener("click", () => setMixOpen(!mixOpen));
  form.addEventListener("submit", event => {
    event.preventDefault();
    const mix = Object.fromEntries(Object.keys(slotLabels).map(slot => [slot, form.elements.namedItem(slot).value]));
    window.location.assign(previewUrl(window.location.href, { variant: config.baseVariant, mix }));
  });
  bar.addEventListener("keydown", event => {
    if (event.key !== "Escape" || !mixOpen) return;
    setMixOpen(false);
    mixToggle.focus({ preventScroll: true });
  });
  document.body.prepend(bar);
  return bar;
}
