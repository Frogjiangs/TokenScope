export const ACCOUNT_LABELS = Object.freeze({ school: "学校", personal: "个人" });

const svgNS = "http://www.w3.org/2000/svg";
const viewSlots = ["r1a", "r1b", "r2a", "r2b"];
const openaiSlots = ["forecast-models", "usage-summary-strip", "quota-trend", "realtime"];
const reasonText = {
  loading: "本次启动尚无快照 · 正在读取",
  schema: "接口版本或同序内容不一致，已保留上一包",
  same_seq_mismatch: "接口版本或同序内容不一致，已保留上一包",
  request_failed: "本机读取失败 · 等待重试",
  disconnected: "当前余量已撤：本机服务连续 3 次未响应或鉴权失败（读数只作历史）",
  no_valid_until: "余量缺少有效期，按违约不作当前值",
  pool_unavailable: "必要池缺失、适用性不明或有适用池失效，该族余量不计，不从剩余池择优",
};

export function createGlanceShell(doc) {
  function ring({ remainingPercent, state = "gap", size = "compact" }) {
    // The last reading is drawn like a current one, in grey and by its own name.
    const aged = state === "aged", live = (aged || state === "live") && Number.isFinite(remainingPercent);
    const percent = live ? Math.min(100, Math.max(0, remainingPercent)) : null;
    const label = live ? (aged ? "上次剩余 " : "剩余 ") + percent + "%" : state === "withdrawn" ? "当前余量已撤" : "无当前余量";
    return '<svg class="glance-ring" data-size="' + (size === "regular" ? "regular" : "compact")
      + '" data-state="' + (live ? state : state === "withdrawn" ? "withdrawn" : "gap")
      + '" viewBox="0 0 44 44" role="img" aria-label="' + label + '">'
      + '<circle class="glance-ring-track" cx="22" cy="22" r="18" fill="none" stroke-width="3"/>'
      + (live ? '<circle class="glance-ring-value" cx="22" cy="22" r="18" fill="none" stroke-width="3"'
        + (aged ? ' style="stroke:var(--muted)"' : "")
        + ' pathLength="100" stroke-dasharray="' + percent + ' 100" transform="rotate(-90 22 22)"/>' : "")
      + '</svg>';
  }

  function readout(slotEl, { captionEl, bandEl, triggers, render }) {
    let pinned = null, focused = null, hovered = null, suppressed = null;
    const match = target => {
      if (!target?.closest) return null;
      if (typeof triggers === "string") {
        const hit = target.closest(triggers);
        return hit && slotEl.contains(hit) ? hit : null;
      }
      return [...(triggers ?? [])].find(el => el.contains(target)) ?? null;
    };
    // The caption and the reading share one physical space. Keep the
    // caption node so its owner can update it even during a pinned reading.
    const original = captionEl === bandEl ? [...bandEl.childNodes] : captionEl ? [captionEl] : [...bandEl.childNodes];
    bandEl.hidden = false;
    bandEl.replaceChildren(...original);
    function paint(trigger, event) {
      if (!trigger) {
        bandEl.replaceChildren(...original);
        return;
      }
      const content = render(trigger, event);
      if (content != null) bandEl.replaceChildren(content);
    }
    function clearPin() {
      if (!pinned) return;
      pinned.setAttribute("aria-expanded", "false");
      pinned.removeAttribute("data-open");
      pinned = null;
    }
    function show(trigger, event) {
      if (!pinned) paint(trigger, event);
    }
    function restore() {
      clearPin();
      hovered = null;
      focused = null;
      paint(null);
    }
    function pin(trigger, event) {
      if (pinned === trigger) {
        restore();
        return;
      }
      clearPin();
      pinned = trigger;
      pinned.setAttribute("aria-expanded", "true");
      pinned.setAttribute("data-open", "");
      paint(trigger, event);
    }
    const over = event => {
      const hit = match(event.target);
      if (!hit || hit === match(event.relatedTarget) || event.pointerType === "touch") return;
      suppressed = null;
      hovered = hit;
      show(hit, event);
    };
    const out = event => {
      if (!hovered || match(event.relatedTarget) === hovered) return;
      hovered = null;
      show(focused === suppressed ? null : focused, event);
    };
    const focus = event => {
      focused = match(event.target);
      suppressed = null;
      if (focused) show(focused, event);
    };
    const blur = event => {
      if (match(event.relatedTarget) === focused) return;
      focused = null;
      show(hovered === suppressed ? null : hovered, event);
    };
    const click = event => {
      const hit = match(event.target);
      if (hit) pin(hit, event);
    };
    const key = event => {
      if (event.key !== "Escape" || !(pinned || hovered || focused)) return;
      suppressed = match(event.target);
      restore();
      event.preventDefault();
    };
    slotEl.addEventListener("pointerover", over);
    slotEl.addEventListener("pointerout", out);
    slotEl.addEventListener("focusin", focus);
    slotEl.addEventListener("focusout", blur);
    slotEl.addEventListener("click", click);
    slotEl.addEventListener("keydown", key);
    return { show, restore, pin, destroy() {
      restore();
      slotEl.removeEventListener("pointerover", over);
      slotEl.removeEventListener("pointerout", out);
      slotEl.removeEventListener("focusin", focus);
      slotEl.removeEventListener("focusout", blur);
      slotEl.removeEventListener("click", click);
      slotEl.removeEventListener("keydown", key);
    } };
  }

  function lineChart(svgEl, { series, x, y, geometry }) {
    const { width, height } = geometry;
    svgEl.setAttribute("viewBox", "0 0 " + width + " " + height);
    const positions = new Map();
    const paths = series.map(line => {
      const path = doc.createElementNS(svgNS, "path");
      const commands = [];
      let previous;
      for (const point of line.points) {
        const px = x(point), py = y(point);
        if (Number.isFinite(px) && !positions.has(px)) positions.set(px, point);
        if (!Number.isFinite(px) || !Number.isFinite(py) || (point.gap && point.gap !== "reset")) {
          previous = undefined;
          continue;
        }
        const join = previous && !point.gap && previous.resetAt === point.resetAt;
        commands.push((join ? "L" : "M") + px + " " + py);
        previous = point;
      }
      path.setAttribute("d", commands.join(" "));
      path.setAttribute("fill", "none");
      path.setAttribute("stroke", line.color ?? "currentColor");
      path.setAttribute("stroke-width", "1.5");
      path.setAttribute("vector-effect", "non-scaling-stroke");
      if (line.dash) path.setAttribute("stroke-dasharray", line.dash);
      return path;
    });
    svgEl.replaceChildren(...paths);
    const points = [...positions].sort(([a], [b]) => a - b);
    return {
      pointAt(clientX) {
        const box = svgEl.getBoundingClientRect();
        if (!box.width || !points.length) return null;
        const px = (clientX - box.left) * width / box.width;
        return points.reduce((a, b) => Math.abs(a[0] - px) <= Math.abs(b[0] - px) ? a : b)[1];
      },
      nearest(index) { return points[Math.min(points.length - 1, Math.max(0, Math.trunc(index)))]?.[1] ?? null; },
    };
  }

  function skeleton(slotEl, reason = "loading") {
    slotEl.setAttribute("aria-busy", String(reason === "loading"));
    const body = slotEl.querySelector(".glance-body") ?? doc.createElement("div");
    body.classList.add("glance-body", "glance-placeholder");
    body.setAttribute("data-live", "");
    body.textContent = reasonText[reason] ?? (reason.startsWith("endpoint_missing:")
      ? "本机服务未提供 " + reason.slice("endpoint_missing:".length) + "（需 Wave 1 新接口）"
      : "服务返回了未约定的原因（" + reason + "），请检查接口版本");
    if (!body.parentNode) slotEl.append(body);
  }

  function slotBox(slot) {
    const index = viewSlots.indexOf(slot);
    const active = doc.body.dataset.providerView;
    const el = active === "openai" ? doc.getElementById(openaiSlots[index])
      : doc.querySelector('.glance-shell:not([hidden]) > [data-slot="' + viewSlots[index] + '"]');
    const bounds = el?.getBoundingClientRect();
    return { width: bounds?.width ?? 0, height: bounds?.height ?? 0 };
  }

  return { ACCOUNT_LABELS, ring, readout, lineChart, skeleton, slotBox,
    markSwitching: root => root?.setAttribute("data-switching", ""),
    clearSwitching: root => root?.removeAttribute("data-switching") };
}
