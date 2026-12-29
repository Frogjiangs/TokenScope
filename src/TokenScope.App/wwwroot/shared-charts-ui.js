// Keep the original history geometry: only strokes stretch. Axes and point
// markers live in CSS pixels outside the SVG coordinate system.
const W = 900, H = 260, TOP = 14, BOTTOM = 220;
const HOUR = 3600000;
const integer = new Intl.NumberFormat("zh-CN");
const percent = new Intl.NumberFormat("zh-CN", { maximumFractionDigits: 2 });
const palette = {
  openai: "var(--series-openai, var(--accent))",
  anthropic: "var(--series-anthropic, var(--warning))",
  google: "var(--series-google, var(--accent-2))",
  deepseek: "var(--series-deepseek, #5186f8)",
};
let nextId = 0;

export function createSyncCrosshairBus() {
  const subscribers = new Set();
  function emit(sourceId, atMs) {
    for (const fn of subscribers) fn({ sourceId, atMs });
  }
  return {
    emit,
    subscribe(fn) {
      subscribers.add(fn);
      return () => subscribers.delete(fn);
    },
    clear(sourceId) { emit(sourceId, null); },
  };
}

export function renderMultiQuotaChart(containerEl, opts) {
  return render(containerEl, true, opts);
}

export function renderMultiTokenFlowChart(containerEl, opts) {
  return render(containerEl, false, opts);
}

function html(parent, tag, classes, text) {
  const el = parent.ownerDocument.createElement(tag);
  el.className = classes;
  if (text != null) el.textContent = text;
  parent.append(el);
  return el;
}

// Rewrites a readout cell only when its text changes.
function write(node, text) {
  if (node.textContent !== text) node.textContent = text;
}

function svg(parent, tag, attributes) {
  const el = parent.ownerDocument.createElementNS("http://www.w3.org/2000/svg", tag);
  for (const [name, value] of Object.entries(attributes)) el.setAttribute(name, value);
  parent.append(el);
  return el;
}

function quotaTicks(low, high, adaptive) {
  if (!adaptive) return [0, 25, 50, 75, 100];
  // Preserve the original 20-point minimum; expand in round steps rather
  // than switching straight from a 15-point spread to a full 0–100 axis.
  if (high - low <= 15) {
    const offset = Math.max(0, Math.min(80, 5 * Math.round((high + low - 20) / 10)));
    return [0, 5, 10, 15, 20].map(tick => offset + tick);
  }
  const step = high - low <= 40 ? 10 : high - low <= 70 ? 20 : 25;
  const min = Math.floor(low / step) * step;
  const max = Math.ceil(high / step) * step;
  const stride = max - min <= 20 ? 5 : step;
  return Array.from({ length: (max - min) / stride + 1 }, (_, i) => min + i * stride);
}

// Same four integer intervals and nice-step ladder as app.js chartNiceScale.
function tokenTicks(peak) {
  const raw = Math.max(peak / 4, 1);
  const power = 10 ** Math.floor(Math.log10(raw));
  const step = [1, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10]
    .map(factor => factor * power).find(n => Number.isInteger(n) && n >= raw);
  return [0, 1, 2, 3, 4].map(n => n * step);
}

function formatCompactM(value) {
  if (!Number.isFinite(value) || value <= 0) return "0";
  if (value >= 1e8) return (value / 1e6).toFixed(1).replace(/\.0$/, "") + "M";
  if (value >= 1e4) return Number((value / 1e6).toFixed(2)) + "M";
  if (value >= 1e3) return Number((value / 1e3).toFixed(1)) + "K";
  return String(Math.round(value));
}

// Match t3-dashboard.js formatTokens so provider token-flow readouts speak
// the same Chinese 万/亿 units as their provider Y-axis.
function formatCompactChinese(value) {
  if (!Number.isFinite(value) || value <= 0) return "0";
  if (value >= 1e8) return (value / 1e8).toFixed(2) + " 亿";
  if (value >= 1e4) {
    const [whole, frac] = (value / 1e4).toFixed(1).split(".");
    return integer.format(Number(whole)) + "." + frac + " 万";
  }
  return integer.format(Math.round(value));
}

function tokenLabel(value, step) {
  if (!value) return "0";
  if (step >= 1e4) return Number((value / 1e6).toFixed(2)) + "M";
  if (step >= 1e3) return Number((value / 1e3).toFixed(1)) + "K";
  return integer.format(value);
}

// Provider pages match the overview/OpenAI Token axis ladder: one unit per
// axis (亿, then 万, else plain integers), and a unit is used only when every
// tick stays exact within one decimal; otherwise fall back without rounding.
function chineseTokenLabels(ticks) {
  const max = Math.max(0, ...ticks);
  for (const [unit, suffix] of [[1e8, " 亿"], [1e4, " 万"]]) {
    if (max < unit) continue;
    const scaled = ticks.map(value => value / unit);
    const decimals = [0, 1].find(digits => {
      const factor = 10 ** digits;
      return scaled.every(value => Math.abs(value * factor - Math.round(value * factor)) < 1e-6);
    });
    if (decimals == null) continue;
    const format = new Intl.NumberFormat("zh-CN", {
      minimumFractionDigits: decimals, maximumFractionDigits: decimals,
    });
    return ticks.map(value => value === 0 ? "0" : format.format(value / unit) + suffix);
  }
  return ticks.map(value => integer.format(value));
}

function tokenLabels(ticks, chinese) {
  return chinese ? chineseTokenLabels(ticks)
    : ticks.map(value => tokenLabel(value, ticks[1]));
}

// Anthropic, Google and DeepSeek provider tabs only; Overview, legacy OpenAI
// and every quota chart keep their existing axis format.
function providerTokenAxis(chartId) {
  return chartId === "deepseek" || /^v3-(?:an|gg)-flow$/.test(String(chartId ?? ""));
}

function timeFormatters(timeZone) {
  const make = options => new Intl.DateTimeFormat("zh-CN", { timeZone, ...options }).format;
  const day = make({ month: "2-digit", day: "2-digit" });
  const clock = make({ hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  const clockSeconds = make({ hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23" });
  const stamp = (t, seconds = false) => day(t) + " " + (seconds ? clockSeconds(t) : clock(t));
  return { clock, day, stamp };
}

function timeAxis(axis, start, end, format, width) {
  const slots = Math.max(2, Math.min(8, Math.floor(width / 88)));
  const span = end - start;
  const days = span >= 48 * HOUR;
  const step = days ? Math.ceil(span / (slots * 24 * HOUR)) * 24 * HOUR
    : [1, 2, 5, 10, 15, 30, 60, 120, 180, 240, 360, 720, 1440]
      .find(n => n * 60000 >= span / slots) * 60000;
  const times = [];
  const [hours, minutes] = format.clock(start).split(":").map(Number);
  const midnight = Math.floor(start / 60000) * 60000 - (hours * 60 + minutes) * 60000;
  const first = midnight + Math.ceil((start - midnight) / step) * step;
  for (let t = first; t <= end; t += step) times.push(t);
  if (times.length < 2) times.splice(0, times.length, start, end);
  axis.replaceChildren();
  for (const t of times) {
    const fraction = (t - start) / span;
    const tick = html(axis, "span", "", days ? format.day(t) : format.clock(t));
    tick.style.left = fraction * 100 + "%";
    tick.style.transform = "translateX(-" + (fraction < .08 ? 0 : fraction > .92 ? 100 : 50) + "%)";
  }
}

function normalize(series, quota) {
  return series.map((item, index) => {
    const hour = !quota && (item.granularity === "hour" || (item.granularity !== "line" && item.bucketSeconds === 3600));
    const bucket = quota ? 0 : hour ? HOUR : (item.bucketSeconds || 0) * 1000;
    const points = (item.points ?? []).map(point => {
      const t = typeof point.at === "number" ? point.at : Date.parse(point.at);
      const value = quota ? point.remainingPercent : point.totalTokens;
      const gap = point.isGap || !Number.isFinite(value) || value < 0 || (quota && value > 100);
      return { t, nativeValue: value, gap, reset: quota && point.isReset,
        breakBefore: point.breakBefore === true, raw: point };
    }).filter(p => Number.isFinite(p.t)).sort((a, b) => a.t - b.t);
    const color = item.color || palette[item.provider]
      || ["var(--accent)", "var(--accent-2)", "var(--warning)", "var(--series-deepseek, #5186f8)"][index % 4];
    return { ...item, color, points, hour, bucket, label: item.label || item.provider };
  });
}

// Build real runs once. Drawing, hit testing and keyboard selection all use
// these observations; missing buckets never become zeros or synthetic samples.
// A skipped token bucket is a missing observation. Quota readings are not
// buckets: a quiet hour, night or idle day between two readings of one reset
// cycle is no usage, so only an explicit gap or a reset splits a quota run.
function inWindow(line, start, end, quota, explainQuotaGaps) {
  const points = line.points.filter(p => line.hour
    ? p.t < end && p.t + line.bucket > start : p.t >= start && p.t <= end);
  const runs = [], gaps = [];
  let run, barrier = false, invalidInterval = false;
  for (let i = 0; i < points.length; i++) {
    const p = points[i], prev = points[i - 1];
    // Recomputed for every window: a run start in an earlier window must not
    // turn a held reading into "未观测" after the window moves.
    p.first = false;
    if (!quota && prev && !prev.gap && p.t - prev.t > (line.bucket || Infinity)) {
      gaps.push([prev.t + line.bucket, p.t]);
      run = null;
    }
    if (p.gap) {
      barrier ||= p.reset || p.breakBefore || p.raw.conflict || p.raw.isInactive;
      invalidInterval ||= p.reset || p.raw.conflict || p.raw.isInactive;
      gaps.push([p.t, points[i + 1]?.t ?? (line.bucket ? p.t + line.bucket : end)]);
      run = null;
      continue;
    }
    if (p.reset || p.breakBefore || !run) {
      runs.push(run = []);
      p.first = true;
      p.invalidInterval = invalidInterval;
      p.barrier = barrier;
      barrier = invalidInterval = false;
    }
    run.push(p);
  }
  const quotaGaps = [];
  if (explainQuotaGaps && !line.localObservations) {
    for (let i = 1; i < runs.length; i++) {
      const before = runs[i - 1].at(-1), after = runs[i][0];
      const reset = before.raw.resetAt;
      // Two observations of this line in the same known cycle. They
      // establish endpoint change, not a reading or a reset inside the gap.
      if (after.breakBefore && !after.reset && !after.raw.absentBefore && !after.invalidInterval && before.t < after.t
        && Number.isFinite(reset) && Number.isFinite(after.raw.resetAt)
        && Math.abs(reset - after.raw.resetAt) <= (line.resetToleranceMs ?? 0)
        && after.t < Math.min(reset, after.raw.resetAt)) {
        quotaGaps.push({ t: before.t, before, after });
      }
    }
  }
  const last = points.at(-1);
  const resetAt = last?.raw.resetAt;
  const through = !quota || !last ? end : line.historyOnly || line.localObservations ? last.t
    : Number.isFinite(resetAt) ? Math.min(end, Math.max(last.t, resetAt)) : end;
  // The bucket that had not ended when it was read. What it has so far is no fall in use.
  const to = typeof last?.raw.to === "string" ? Date.parse(last.raw.to) : last?.raw.to;
  const running = !quota && !line.hour && line.bucket && last && !last.gap
    && (Number.isFinite(to) ? to : end) < last.t + line.bucket ? last : null;
  return { ...line, points, runs, gaps, quotaGaps, through, running };
}

function paths(line, x, y, quota, end) {
  const strokes = [], areas = [], dots = [], bridges = [];
  // Original softenedTokenFlowPath: horizontal endpoint tangents
  // keep the cubic within the two observed values, including zero.
  const curve = (a, b) => {
    const dt = (b.t - a.t) * .18;
    return " C" + x(a.t + dt) + "," + y(a.value) + " " + x(b.t - dt) + "," + y(b.value)
      + " " + x(b.t) + "," + y(b.value);
  };
  // An explicit gap still ends a run. A quota balance that reads the same on
  // both sides shows no change across it, so that span stays in the solid
  // step; only a changed balance gets the dashed bridge, and a reset never.
  const spans = [];
  for (const run of line.runs) {
    const first = run[0], prev = spans.at(-1)?.at(-1);
    if (prev && first !== line.running && !first.reset && !first.breakBefore && !first.barrier && !line.localObservations) {
      if (quota && prev.value === first.value) {
        spans.at(-1).push(...run);
        continue;
      }
      const fromX = x(prev.t + (line.hour ? line.bucket : 0));
      bridges.push("M" + fromX + "," + y(prev.value) + " L" + x(first.t) + "," + y(first.value));
    }
    spans.push([...run]);
  }
  // The solid curve ends with the last whole bucket. A dashed one leads on to the hollow point.
  let unfinished = null;
  if (line.running && spans.at(-1)?.at(-1) === line.running) {
    const whole = spans.at(-1);
    const point = whole.pop(), from = whole.at(-1);
    unfinished = { point, d: from ? "M" + x(from.t) + "," + y(from.value) + curve(from, point) : "" };
    if (!from) spans.pop();
  }
  for (let sIdx = 0; sIdx < spans.length; sIdx++) {
    const run = spans[sIdx];
    const first = run[0];
    if (run.length === 1 && !line.hour) {
      dots.push(first);
      continue;
    }
    const left = x(first.t);
    let d = "M" + left + "," + y(first.value);
    for (let i = 1; i < run.length; i++) {
      const a = run[i - 1], b = run[i];
      if (quota || line.hour) {
        if (b.value !== a.value) d += " H" + x(b.t) + " V" + y(b.value);
      } else {
        d += curve(a, b);
      }
    }
    const last = run.at(-1);
    const isFinalRun = sIdx === spans.length - 1;
    const noTrailingGap = !line.gaps.some(([a]) => a >= last.t);
    if (line.hour) {
      d += " H" + x(last.t + line.bucket);
    } else if (quota) {
      const right = isFinalRun && noTrailingGap ? x(line.through) : x(last.t);
      d += " H" + right;
    } else if (isFinalRun && !unfinished && noTrailingGap && line.bucket > 0 && Number.isFinite(end)
        && last.t + line.bucket >= end - line.bucket * 0.25 && last.t < end) {
      d += " H" + x(end);
    }
    strokes.push(d);
    areas.push(d + " V" + BOTTOM + " H" + left + " Z");
  }
  return { stroke: strokes.join(" "), area: areas.join(" "), bridge: bridges.join(" "), dots, unfinished };
}

function drawGaps(group, gaps, x) {
  // Overlapping providers share one shaded band instead of darkening it
  // three times or drawing a picket fence for consecutive missing buckets.
  const merged = [];
  for (const [a, b] of gaps.sort((a, b) => a[0] - b[0])) {
    const prev = merged.at(-1);
    if (prev && a <= prev[1]) prev[1] = Math.max(prev[1], b);
    else merged.push([a, b]);
  }
  for (const [a, b] of merged) {
    const band = svg(group, "g", { class: "gap-marker" });
    svg(band, "rect", { x: x(a), y: TOP, width: Math.max(1, x(b) - x(a)), height: BOTTOM - TOP });
    for (const edge of [x(a), x(b)]) svg(band, "line", { x1: edge, x2: edge, y1: TOP, y2: BOTTOM });
  }
}

function paint(frame, lines, ticks, x, quota, id, span, end, chineseTokens = false) {
  const y = value => (BOTTOM - (value - ticks[0]) / (ticks.at(-1) - ticks[0]) * (BOTTOM - TOP)).toFixed(2);
  const canvas = svg(frame, "svg", {
    viewBox: "0 0 " + W + " " + H, preserveAspectRatio: "none", "aria-hidden": true,
  });
  const defs = svg(canvas, "defs", {});
  const grid = svg(canvas, "g", { class: quota ? "chart-grid quota-history-grid" : "chart-grid" });
  const values = html(frame, "div", "value-axis");
  const labels = quota ? ticks.map(value => value + "%") : tokenLabels(ticks, chineseTokens);
  for (const [index, value] of ticks.entries()) {
    const pos = y(value);
    svg(grid, "line", { class: value === ticks[0] ? "baseline" : "", x1: 0, x2: W, y1: pos, y2: pos });
    const tick = html(values, "span", "", labels[index]);
    tick.style.top = pos / H * 100 + "%";
  }
  drawGaps(svg(canvas, "g", { class: "gap-markers" }), lines.flatMap(line => line.runs.length ? line.gaps : []), x);
  const areas = svg(canvas, "g", { class: "ts-chart-areas" });
  const strokes = svg(canvas, "g", { class: "ts-chart-lines" });
  const singles = svg(canvas, "g", { class: "history-singletons" });
  const resets = [];
  // Multi-series opacity is applied to the whole gradient by the theme.
  const topOpacity = frame.classList.contains("multi-series") ? 1 : .27;
  lines.forEach((line, i) => {
    for (const p of line.points) if (p.reset) resets.push({ time: p.t, line });
    if (!line.runs.length) return;
    const pathsForLine = paths(line, x, y, quota, end);
    if (!line.localObservations && !(line.hour && line.averaged)) {
      const fillId = id + "-" + i;
      const gradient = svg(defs, "linearGradient", {
        id: fillId, gradientUnits: "userSpaceOnUse", x1: 0, x2: 0, y1: TOP, y2: BOTTOM,
      });
      gradient.style.color = line.color;
      svg(gradient, "stop", { offset: "0%", "stop-color": "currentColor", "stop-opacity": topOpacity });
      svg(gradient, "stop", { offset: "100%", "stop-color": "currentColor", "stop-opacity": .012 });
      const area = svg(areas, "path", { class: "area-path", d: pathsForLine.area });
      area.style.fill = "url(#" + fillId + ")";
    }
    if (pathsForLine.bridge) {
      const bridge = svg(strokes, "path", {
        class: "ts-bridge-path",
        d: pathsForLine.bridge,
        "data-provider": line.provider,
      });
      bridge.style.color = line.color;
    }
    const path = svg(strokes, "path", {
      class: quota ? "line-path quota-history-line" : "line-path",
      d: pathsForLine.stroke, "data-granularity": line.hour ? "hour" : "line",
      "data-provider": line.provider,
      ...(line.localObservations ? { "data-source": "local" } : {}),
    });
    path.style.color = line.color;
    if (line.dash) path.style.strokeDasharray = String(line.dash);
    for (const p of pathsForLine.dots) {
      const dot = svg(singles, "circle", { cx: x(p.t), cy: y(p.value), r: .1 });
      dot.style.color = line.color;
    }
    if (pathsForLine.unfinished) {
      // As on the OpenAI page: the plot is stretched, so the ring is two round strokes.
      const { point, d } = pathsForLine.unfinished;
      const open = svg(canvas, "g", { class: "history-running", "data-provider": line.provider });
      // Set here: the rule for all curves of the overview would draw it solid.
      if (d) Object.assign(svg(open, "path", { d }).style, { stroke: line.color, strokeDasharray: "3 4" });
      svg(open, "circle", { cx: x(point.t), cy: y(point.value), r: .1 }).style.stroke = line.color;
      svg(open, "circle", { cx: x(point.t), cy: y(point.value), r: .1 });
    }
  });
  if (resets.length) {
    const layer = svg(canvas, "g", { class: "quota-reset-markers" });
    // Compare the 12-unit spacing before x() rounds to hundredths. Only
    // decorations coalesce; all original instants remain selectable.
    const minSpacingMs = 12 * span / W;
    const clusters = [];
    for (const { time, line } of resets.sort((a, b) => a.time - b.time)) {
      if (!clusters.length || time - clusters.at(-1).time >= minSpacingMs) {
        clusters.push({ time, owners: new Set() });
      }
      clusters.at(-1).owners.add(line);
    }
    for (const { time, owners } of clusters) {
      const edge = x(time);
      const label = [...owners].map(line => line.label).join("、") + " · 重置";
      const marker = svg(layer, "g", { class: "quota-reset-marker", "aria-label": label });
      const stem = svg(marker, "line", { x1: edge, x2: edge, y1: TOP, y2: BOTTOM });
      const dot = html(frame, "span", "quota-reset-point");
      dot.setAttribute("role", "img");
      dot.setAttribute("aria-label", label);
      const colors = [...owners].map(line => line.color);
      if (colors.length === 1) {
        stem.style.stroke = colors[0];
        dot.style.backgroundColor = colors[0];
      } else {
        dot.style.background = "conic-gradient(" + colors.map((c, i) =>
          c + " " + (i / colors.length) + "turn " + ((i + 1) / colors.length) + "turn").join(",") + ")";
      }
      dot.style.left = edge / W * 100 + "%";
      dot.style.top = TOP / H * 100 + "%";
    }
  }
  const crosshair = svg(canvas, "line", { class: "hover-crosshair", y1: TOP, y2: BOTTOM });
  return { y, crosshair, axis: html(frame, "div", "history-axis") };
}

function bucketLabel(ms) {
  if (ms === HOUR) return "60 分钟";
  if (ms > HOUR && ms % HOUR === 0) return ms / HOUR + " 小时";
  return ms % 60000 === 0 ? ms / 60000 + " 分钟" : ms / 1000 + " 秒";
}

function shortBucketLabel(ms) {
  if (ms === 60000) return "分";
  if (ms === HOUR) return "时";
  if (ms > HOUR && ms % HOUR === 0) return ms / HOUR + "时";
  return ms % 60000 === 0 ? ms / 60000 + "分" : ms / 1000 + "秒";
}

function legendKeys(legend, lines, mixed, quota) {
  legend.replaceChildren();
  for (const line of lines) {
    const label = html(legend, "span", "ts-chart-key");
    const key = html(label, "i", "legend-line");
    key.dataset.provider = line.provider;
    key.style.color = line.color;
    if (line.dash) key.style.borderTopStyle = String(line.dash).startsWith("1 ") ? "dotted" : "dashed";
    const unit = line.bucket && (mixed || line.hour)
      ? (line.averaged ? " · " + bucketLabel(line.bucket) + "均值" : " · 每点 " + bucketLabel(line.bucket)) : "";
    html(label, "span", "", (line.legendLabel ?? line.label) + (line.runs.length ? unit
      : line.points.some(p => p.raw.isInactive) ? " · 未生效" : " · 暂无数据"));
  }
  // Quota keeps a one-line legend: idle spans are not gaps, gap bands are not
  // drawn, and the readout already says "未观测" inside a missing reading.
  if (!quota && lines.some(line => line.runs.length && line.gaps.length)) {
    const key = html(legend, "span", "ts-chart-key");
    html(key, "i", "legend-gap");
    html(key, "span", "", "观测缺口");
  }
  const owners = lines.filter(line => line.points.some(p => p.reset));
  if (owners.length) {
    const key = html(legend, "span", "ts-chart-key");
    const swatch = html(key, "i", "quota-reset-legend");
    if (owners.length === 1) swatch.style.borderLeftColor = owners[0].color;
    html(key, "span", "", "额度重置");
  }
}

function readingValue(line, p, quota, chinese = false) {
  if (quota) return percent.format(p.value) + "%";
  const fmt = chinese ? formatCompactChinese : formatCompactM;
  const total = p.raw.partial ? integer.format(p.nativeValue) : fmt(p.nativeValue);
  if (!line.averaged) return total;
  const interval = line.hour ? "整时" : shortBucketLabel(line.bucket) + "共";
  return fmt(p.value) + "/分（" + interval + " " + total + "）";
}

// Index of the last observed instant at or before the cursor.
function preceding(items, t) {
  let lo = 0, hi = items.length;
  while (lo < hi) {
    const mid = (lo + hi) >>> 1;
    if (items[mid].t <= t) lo = mid + 1;
    else hi = mid;
  }
  return lo - 1;
}

// A pointer snaps to fine curves only. On refresh, equal-width buckets
// overlap most at the nearest start (earlier on a tie). A missing bucket
// must not snap to a neighbour more than half a width away.
function nearestFlowPoint(rows, t, width = 0, radius = 0) {
  let best = null, bestDist = Infinity;
  for (const line of rows) {
    if (width ? line.bucket !== width : line.hour) continue;
    const i = preceding(line.points, t);
    const before = line.points[i], after = line.points[i + 1];
    if (!width && line.bucket && before && after && t >= before.t + line.bucket) continue;
    for (const p of [before, after]) {
      if (!p) continue;
      const dist = Math.abs(p.t - t);
      if (dist < bestDist && dist <= (width ? width / 2 : line.bucket || radius)) {
        bestDist = dist;
        best = { t: p.t, bucket: line.bucket, line };
      }
    }
  }
  return best;
}

function sample(line, t, end, quota, index = preceding(line.points, t)) {
  const a = line.points[index], b = line.points[index + 1];
  if (!a) return null;
  if (!a.gap) {
    if (a.t === t) return a;
    if (line.localObservations) return null;
    if (line.bucket && (t < a.t + line.bucket || t === end && t === a.t + line.bucket)) return a;
    if (quota && !b) {
      if (Number.isFinite(a.raw.resetAt) && t >= a.raw.resetAt) return null;
      return t <= line.through ? a : null;
    }
    if (b && !b.first && !b.gap) return a;
  }
  // When a quota gap sits between two equal readings in the same reset cycle,
  // paths() draws one solid step across it; keep the hover reading and marker on it.
  if (quota) {
    let left = index;
    while (left >= 0 && line.points[left].gap) left--;
    let right = index + 1;
    while (right < line.points.length && line.points[right].gap) right++;
    const prev = line.points[left], next = line.points[right];
    if (prev && next && !next.reset && !next.breakBefore && !next.barrier && !line.localObservations && prev.value === next.value) return prev;
  }
  return null;
}

function render(container, quota, initialOpts = {}) {
  let {
    chartId, series = [], startMs, endMs, adaptiveY = true, explainQuotaGaps = false,
    rangeOptions = [], activeRangeKey = quota ? "1d" : "1h", onRangeChange = null,
    filterOptions = [], activeFilterKey = "all", onFilterChange = null,
    readoutEl = null, legendEl = null, syncBus = null, syncSourceId = "",
    emptyText = quota ? "当前时间范围暂无额度历史观测" : "当前时间范围暂无已核 Token 流记录",
    timezone = "UTC",
  } = initialOpts;
  const id = "ts-chart-" + ++nextId + "-" + String(chartId ?? "").replace(/[^a-zA-Z0-9_-]/g, "-");
  const source = syncSourceId || chartId || id;
  const chineseTokenAxis = providerTokenAxis(chartId);
  let format = timeFormatters(timezone);
  let all = normalize(series, quota);
  let start = 0, end = 1;
  function computeBounds() {
    const dated = all.filter(line => line.points.length);
    start = Number.isFinite(startMs) ? startMs : Math.min(...dated.map(line => line.points[0].t));
    end = Number.isFinite(endMs) ? endMs : Math.max(start + 1,
      ...dated.map(line => line.points.at(-1).t + line.bucket));
  }
  computeBounds();
  const x = t => (W * Math.max(0, Math.min(1, (t - start) / (end - start)))).toFixed(2);
  const controller = new AbortController();
  const { signal } = controller;
  const root = container.ownerDocument.createElement("div");
  root.className = "ts-chart";
  let controls = (rangeOptions.length || filterOptions.length) ? html(root, "div", "ts-chart-controls") : null;
  const frame = html(root, "div", "ts-chart-frame history-chart"
    + (quota ? " ts-chart-quota quota-history-chart" : " ts-chart-flow"));
  const dock = readoutEl ?? html(root, "div", "ts-chart-dock");
  const keys = legendEl ?? html(root, "div", "chart-legend");
  const caption = dock.previousElementSibling?.classList.contains("glance-caption") ? dock.previousElementSibling : null;
  const hidden = dock.hidden;
  const readout = html(dock, "div", "ts-chart-readout");
  const quotaLegend = quota && explainQuotaGaps ? html(keys, "div", "ts-quota-legend") : null;
  const legend = html(quotaLegend ?? keys, "div", "ts-chart-legend");
  const gapDetail = quotaLegend ? html(quotaLegend, "div", "ts-quota-gap-detail") : null;
  let lastGap = null;
  if (readoutEl) dock.replaceChildren(readout);
  if (legendEl) keys.replaceChildren(quotaLegend ?? legend);
  const wasTab = container.getAttribute("tabindex");
  if (wasTab !== null) container.removeAttribute("tabindex");
  container.replaceChildren(root);

  let lines, plot, active = 0, cursor = null, origin = null, flowAnchor = null, selectionOwner = null;
  let times, snapLines, gridLine = null;
  // The readout's fixed cells: one time cell and one slot per drawn series.
  // Pointer, keyboard and bus readings only rewrite their text in place.
  let stamp = null, slots = [];
  let curFilterOptions = filterOptions, curRangeOptions = rangeOptions;
  let curFilterCb = onFilterChange, curRangeCb = onRangeChange;
  let filterGroup = null, rangeGroup = null;
  let filterKeysSig = "", rangeKeysSig = "";
  const optSig = list => list.map(o => o.key + ":" + o.label + ":" + (o.unavailable ?? "")).join("|");
  const resize = () => {
    if (plot) timeAxis(plot.axis, start, end, format, frame.clientWidth || 540);
  };
  const observer = typeof ResizeObserver === "function" ? new ResizeObserver(resize) : null;
  observer?.observe(frame);

  function mark(line, p, t) {
    if (!line.marker) return;
    line.marker.hidden = !p;
    if (!p) return;
    line.marker.style.left = x(quota || line.hour ? t : p.t) / W * 100 + "%";
    line.marker.style.top = plot.y(p.value) / H * 100 + "%";
  }

  function findSeries(rows, ref) {
    return ref ? rows.findIndex(line => line.provider === ref.provider && line.id === ref.id) : -1;
  }

  function lineOrder(owner = selectionOwner) {
    const ordered = lines.map((_, i) => lines[(active + i) % lines.length]);
    if (!lines[active]?.points.length && owner) {
      const i = ordered.indexOf(owner);
      if (i > 0) {
        ordered.splice(i, 1);
        ordered.unshift(owner);
      }
    }
    return ordered;
  }

  function ownerForInstant(t) {
    if (lines[active]?.points.length) return lines[active];
    if (selectionOwner && lines.includes(selectionOwner) && selectionOwner.points.length) return selectionOwner;
    const dated = lineOrder(null).filter(line => line.points.length);
    return dated.find(line => sample(line, t, end, quota) != null
      || line.points[preceding(line.points, t)]?.t === t) ?? dated[0] ?? null;
  }

  function gridLead(owner = selectionOwner) {
    return lines[active]?.points.length ? lines[active] : owner?.points.length ? owner : lines[active];
  }

  function syncGrid(owner = selectionOwner, force = false) {
    const lead = gridLead(owner);
    if (!force && lead === gridLine) return;
    gridLine = lead;
    // A held curve on a different grid can pull the pointer out of a gap.
    // Aligned curves share their snap candidates.
    const staggered = lead?.bucket && !lead.hour && lead.points.length && lines.some(other =>
      other.bucket === lead.bucket && other.points.length && (other.points[0].t - lead.points[0].t) % lead.bucket !== 0);
    snapLines = staggered ? [lead] : lineOrder(owner);
  }

  function activateSeries(index, owner = selectionOwner) {
    active = index;
    syncGrid(owner, true);
    // Quota labels reserve their own space even while the caption is visible.
    if (!quota) return;
    for (let i = 0; i < lines.length; i++) {
      const line = lines[(active + i) % lines.length];
      slots[i].label.dataset.quotaLabel = line.shortLabel ?? line.label;
      slots[i].entry.style.setProperty?.("--pool-ink", line.color);
      // Keep the same visual neighbours after Up/Down, even on narrow
      // cards. The active pool is still the first one read aloud.
      slots[i].entry.style.order = String(1 + (active + i) % lines.length);
    }
  }

  function buildReadout(count) {
    // Browsers always have setProperty; only CSSOM-less test DOMs lack it.
    readout.style.setProperty?.("--ts-cols", String(Math.max(1, count)));
    if (stamp && slots.length === count) return;
    readout.replaceChildren();
    stamp = html(readout, "strong", "ts-readout-time");
    slots = Array.from({ length: count }, () => {
      const entry = html(readout, "span", "ts-chart-reading");
      return {
        entry, color: "",
        label: html(entry, "span", "ts-readout-label"),
        value: html(entry, "b", "ts-readout-val"),
        meta: html(entry, "small", "ts-readout-meta"),
      };
    });
  }

  function fill(slot, label, value, meta) {
    // A note a variant appended to the reading (a partial bucket, say)
    // describes the previous instant.
    while (slot.entry.children.length > 3) slot.entry.children[3].remove();
    write(slot.label, label);
    write(slot.value, value);
    write(slot.meta, meta);
  }

  // Reset mark, the hour a total covers, and the exact components of a lone flow series.
  // The leftmost stamp already shows the cursor time consistently, so individual series
  // never toggle inconsistent per-series clock suffixes.
  function readingNote(line, p, t) {
    let note = p.reset && t === p.t ? " · 重置" : "";
    if (p === line.running) note += " · 还没过完";
    if (!quota && p.raw.partial) note += " · 部分覆盖";
    if (line.hour && !line.averaged) note += " · " + format.clock(p.t) + "–" + format.clock(p.t + HOUR);
    if (!quota && lines.length === 1) {
      const fmt = chineseTokenAxis ? formatCompactChinese : formatCompactM;
      for (const [prop, label] of [["inputTokens", "输入"], ["cachedTokens", "缓存读"], ["outputTokens", "输出"]]) {
        if (Number.isFinite(p.raw[prop])) note += " · " + label + " " + fmt(p.raw[prop]);
      }
    }
    return note;
  }

  function showGapDetail(gap, line) {
    if (!gapDetail) return;
    // Idle summary only. While inspecting a reading don't describe an
    // unrelated gap at a different time. Keep the same space in the legend.
    const idle = !gap;
    gapDetail.style.visibility = idle && cursor != null ? "hidden" : "";
    if (!gap && lastGap) ({ gap, line } = lastGap);
    gapDetail.hidden = !gap;
    if (!gap) {
      write(gapDetail, "");
      return;
    }
    const { before, after } = gap;
    const sameDay = format.day(before.t) === format.day(after.t);
    const seconds = sameDay && format.clock(before.t) === format.clock(after.t);
    const from = sameDay && !seconds ? format.clock(before.t) : format.stamp(before.t, seconds);
    const to = sameDay && !seconds ? format.clock(after.t) : format.stamp(after.t, seconds);
    const first = percent.format(before.nativeValue) + "%", last = percent.format(after.nativeValue) + "%";
    write(gapDetail, line.label + "：" + from + "–" + to + " 没有读数，前后" + (first === last ? "都是 " + first
      : "从 " + first + (before.nativeValue > after.nativeValue ? " 降到 " : " 升到 ") + last));
  }

  function clear(linkedSource = null) {
    cursor = null;
    flowAnchor = null;
    selectionOwner = null;
    origin = linkedSource;
    if (plot) syncGrid(null);
    showGapDetail();
    plot?.crosshair.classList.remove("visible");
    for (const line of lines ?? []) mark(line);
    if (stamp) write(stamp, "");
    for (const slot of slots) fill(slot, "", "", "");
    caption?.classList.remove("ts-reading-active");
    dock.hidden = hidden;
    frame.removeAttribute("aria-valuetext");
  }

  function leave(dismissPeer = false) {
    const owner = origin;
    clear();
    if (owner === source || dismissPeer && owner != null) syncBus?.clear(owner);
  }

  function select(t, sourceId, anchor = null, ownerLine = null) {
    if (!plot || signal.aborted) return;
    if (!Number.isFinite(t)) return clear();
    // Escape can still dismiss the peer when its time is outside this chart.
    const linked = sourceId !== source;
    if (t < start || (linked ? t >= end : t > end)) return clear(linked ? sourceId : null);
    const owner = ownerLine?.points.length ? ownerLine : ownerForInstant(t);
    cursor = t;
    selectionOwner = owner;
    syncGrid(owner);
    flowAnchor = anchor?.bucket && owner?.bucket === anchor.bucket
      ? anchor.provider !== undefined
        ? { t: anchor.t, bucket: anchor.bucket, provider: anchor.provider, id: anchor.id }
        : { t: anchor.t, bucket: anchor.bucket }
      : null;
    origin = sourceId;
    const pos = x(t);
    plot.crosshair.setAttribute("x1", pos);
    plot.crosshair.setAttribute("x2", pos);
    plot.crosshair.classList.add("visible");
    caption?.classList.add("ts-reading-active");
    dock.hidden = false;
    const sharedInterval = !quota && t < end && lines[0].bucket && lines.every(line =>
      !line.hour && line.bucket === lines[0].bucket && line.points[preceding(line.points, t)]?.t === t);
    const seconds = quota && lines.some(line => line.localObservations && sample(line, t, end, quota));
    write(stamp, format.stamp(t, seconds) + (sharedInterval
      ? "–" + format.clock(lines.some(line => line.running?.t === t) ? t + lines[0].bucket : Math.min(end, t + lines[0].bucket)) : ""));
    // Use the first eligible series in the existing selection order for
    // the one gap comparison. Other cells keep their own measured readings.
    let gapReading, gapLine;
    // Up/Down only rotates which series leads; every slot is rewritten here.
    for (let i = 0; i < lines.length; i++) {
      const line = lines[(active + i) % lines.length];
      const index = preceding(line.points, t);
      const p = sample(line, t, end, quota, index);
      const slot = slots[i];
      mark(line, p, t);
      const candidate = !p && line.quotaGaps[preceding(line.quotaGaps, t)];
      const inGap = candidate && t > candidate.t && t < candidate.after.t;
      if (inGap && !gapReading) {
        gapReading = candidate;
        gapLine = line;
      }
      const previous = quota ? line.points[index] : null;
      const flat = quota && p && p.t < t && line.points[index + 1]?.raw.flatBefore;
      const expired = previous && !previous.gap && Number.isFinite(previous.raw.resetAt) && t >= previous.raw.resetAt;
      const state = previous?.raw.conflict ? "冲突" : previous?.raw.isInactive ? "未生效" : inGap ? "缺采"
        : !expired ? "暂无" : line.localObservations ? "已到期" : "已重置";
      fill(slot, (line.shortLabel ?? line.label) + " ", p ? readingValue(line, p, quota, chineseTokenAxis) : state,
        flat ? " · 持平" : p ? readingNote(line, p, t) : previous?.reset && previous.t === t ? " · 重置" : "");
      slot.value.classList.toggle("gap", !p);
      const color = p ? line.color : "";
      if (slot.color !== color) {
        slot.color = color;
        slot.value.style.color = color;
      }
    }
    frame.setAttribute("aria-valuenow", Math.max(0, preceding(times, t)));
    showGapDetail(gapReading, gapLine);
    const readingText = Array.from(readout.children, node => node.textContent);
    if (gapReading) readingText.push(gapDetail.textContent);
    frame.setAttribute("aria-valuetext", readingText.join("；"));
  }

  function local(t, anchor = null, ownerLine = null) {
    if (!plot) return;
    select(t, source, anchor, ownerLine);
    syncBus?.emit(source, t);
  }

  function stepTo(t) {
    const activeLine = lines[active];
    const clippedFirst = activeLine.points.length && t === start && activeLine.points[0].t < start;
    const search = activeLine.points.length ? [activeLine, ...lines] : snapLines;
    const supplier = !quota && !clippedFirst && search.find(row =>
      (!activeLine.points.length || row.bucket === activeLine.bucket)
      && row.points[preceding(row.points, t)]?.t === t);
    const owner = activeLine.points.length ? activeLine : supplier || ownerForInstant(t);
    const staggered = supplier && owner !== supplier && owner?.bucket > 0 && owner.points.length
      && (supplier.points[0].t - owner.points[0].t) % owner.bucket !== 0;
    local(t, supplier?.bucket
      ? staggered ? { t, bucket: supplier.bucket, provider: supplier.provider, id: supplier.id }
        : { t, bucket: supplier.bucket }
      : null, owner);
  }

  function retainedTime(line, at, anchor) {
    if (!anchor?.bucket) return at;
    if (line.bucket !== anchor.bucket || !line.points.length) return null;
    // Always match the original selection, never the last redraw. In a
    // hole, sample at its centre so the preceding bucket cannot leak in.
    const middle = anchor.t + anchor.bucket / 2;
    if (middle <= start) return null;
    const point = nearestFlowPoint([line], anchor.t, anchor.bucket);
    // A real last step can be clipped before its midpoint.
    if (point && point.t < end) return Math.max(start, point.t);
    return middle < end ? middle : null;
  }

  function retainedSelection(rows, ownerRef, leadRef, time, originId, anchor) {
    if (!ownerRef || time == null) return null;
    // A pending sibling can still have an exact match on its old time grid.
    // Ownership stays on ownerRef; a sibling-supplied keyboard step tracks its supplier.
    const ownerIndex = findSeries(rows, ownerRef);
    if (ownerIndex < 0 || !rows[ownerIndex].points.length) return null;
    const owner = rows[ownerIndex];
    const anchorIndex = anchor?.provider !== undefined ? findSeries(rows, anchor) : ownerIndex;
    const target = anchorIndex >= 0 && rows[anchorIndex].points.length ? rows[anchorIndex]
      : owner.bucket > 0 && rows.some(r => r.bucket === owner.bucket && r.points.length
        && (r.points[0].t - owner.points[0].t) % owner.bucket !== 0) ? null : owner;
    const at = target ? retainedTime(target, time, anchor) : time;
    if (!Number.isFinite(at) || at < start || (originId === source ? at > end : at >= end)) return null;
    const leadIndex = findSeries(rows, leadRef);
    return { index: leadIndex >= 0 ? leadIndex : ownerIndex, ownerIndex, at };
  }

  function draw(filter, retain = false) {
    const ownerRef = retain && cursor != null ? selectionOwner : null;
    const leadRef = ownerRef ? lines[active] : null;
    const nextLines = all.filter(line => filter === "all" || line.provider === filter)
      .map(line => inWindow(line, start, end, quota, Boolean(gapDetail)));
    const keep = retainedSelection(nextLines, ownerRef, leadRef, cursor, origin, flowAnchor);
    if (!keep) {
      leave();
      readout.classList.remove("ts-pool-selected");
    }
    frame.replaceChildren();
    plot = null;
    lines = nextLines;
    if (gapDetail) {
      lastGap = null;
      for (const line of lines) {
        // Unasked, name only a gap of a minute or one with another figure behind it. A shorter one still breaks the curve
        // and says so when it is pointed at.
        const gap = line.quotaGaps.findLast(({ before, after }) => after.t - before.t >= 60000 || before.nativeValue !== after.nativeValue);
        if (gap && (!lastGap || gap.after.t > lastGap.gap.after.t)) lastGap = { gap, line };
      }
      showGapDetail();
    }
    buildReadout(lines.length);
    const populated = lines.filter(line => line.runs.length);
    const buckets = new Set(populated.map(line => line.bucket));
    const mixed = buckets.size > 1 && !buckets.has(0);
    frame.classList.toggle("multi-series", populated.length > 1);
    const timeline = new Set();
    let low = Infinity, high = -Infinity;
    for (const line of lines) {
      line.averaged = mixed && line.bucket !== 60000;
      if (line.averaged && line.hour) line.dash ||= "6 4";
      for (const p of line.points) {
        timeline.add(Math.max(start, p.t));
        if (p.gap) continue;
        // Always scale from the native total, including after a filter change.
        p.value = line.averaged ? p.nativeValue / (line.bucket / 60000) : p.nativeValue;
        low = Math.min(low, p.value);
        high = Math.max(high, p.value);
      }
    }
    legendKeys(legend, lines, mixed, quota);
    times = [...timeline].sort((a, b) => a - b).map(t => ({ t }));
    // An unbound flow slot has no timeline to own the selection. Explicit
    // gaps still have timestamps and count as real keyboard steps.
    activateSeries(keep?.index ?? (quota ? 0 : Math.max(0, lines.findIndex(line => line.points.length))),
      keep ? lines[keep.ownerIndex] : null);
    frame.classList.toggle("empty", !Number.isFinite(high) || !(end > start));
    if (frame.classList.contains("empty")) {
      if (keep) leave();
      if (quota) buildReadout(0);
      for (const name of ["tabindex", "role", "aria-label", "aria-valuemin", "aria-valuemax", "aria-valuenow"]) {
        frame.removeAttribute(name);
      }
      html(frame, "div", "empty-state", emptyText);
      return;
    }
    const ticks = quota ? quotaTicks(low, high, adaptiveY) : tokenTicks(high);
    const unit = quota ? "剩余 %" : mixed ? "Token/分" : buckets.size === 1 && populated[0].bucket
      ? "Token/" + shortBucketLabel(populated[0].bucket) : "Token/点";
    html(frame, "span", "chart-y-unit", unit);
    frame.setAttribute("tabindex", "0");
    frame.setAttribute("role", "slider");
    frame.setAttribute("aria-label", (quota ? "剩余额度" : "Token 流") + "，左右键逐点，上下键切换系列，PageUp/PageDown 跳 10 个，Home/End 到首尾，Esc 退出");
    frame.setAttribute("aria-valuemin", 0);
    frame.setAttribute("aria-valuemax", times.length - 1);
    frame.setAttribute("aria-valuenow", times.length - 1);
    plot = paint(frame, lines, ticks, x, quota, id, end - start, end, chineseTokenAxis);
    for (const line of populated) {
      line.marker = html(frame, "span", "point-marker");
      line.marker.style.color = line.color;
      mark(line);
    }
    resize();
    if (keep) {
      if (keep.at !== cursor) local(keep.at, flowAnchor, lines[keep.ownerIndex]);
      else select(keep.at, origin, flowAnchor, lines[keep.ownerIndex]);
    }
  }

  function syncGroup(group, key) {
    if (!group) return;
    for (const btn of group.children) {
      const selected = btn.dataset.filter === key || btn.dataset.range === key;
      btn.classList.toggle("active", selected);
      if (btn.getAttribute("aria-pressed") !== String(selected)) btn.setAttribute("aria-pressed", selected);
    }
  }

  function pills(options, key, kind) {
    if (!options.length || !controls) return null;
    const group = html(controls, "div", "history-range-switcher ts-chart-pills");
    group.setAttribute("role", "group");
    group.setAttribute("aria-label", kind === "filter" ? "供应商" : "时间范围");
    for (const opt of options) {
      const button = html(group, "button", opt.key === key ? "active" : "", opt.label);
      button.type = "button";
      button.dataset[kind] = opt.key;
      button.setAttribute("aria-pressed", opt.key === key);
      // It keeps its place and says why it cannot be chosen now.
      if (opt.unavailable) {
        button.setAttribute("aria-disabled", "true");
        button.setAttribute("aria-label", opt.label + "，" + opt.unavailable);
        button.dataset.why = opt.unavailable;
        continue;
      }
      button.addEventListener("click", () => {
        for (const other of group.children) {
          other.classList.toggle("active", other === button);
          other.setAttribute("aria-pressed", other === button);
        }
        const list = kind === "filter" ? curFilterOptions : curRangeOptions;
        const currentOpt = list.find(item => item.key === opt.key) ?? opt;
        if (kind === "filter") {
          activeFilterKey = currentOpt.key;
          draw(activeFilterKey);
        }
        (kind === "filter" ? curFilterCb : curRangeCb)?.(currentOpt);
      }, { signal });
    }
    return group;
  }

  function rebuildControls(fKey, rKey) {
    if (!controls && (curFilterOptions.length || curRangeOptions.length)) {
      controls = root.ownerDocument.createElement("div");
      controls.className = "ts-chart-controls";
      root.insertBefore(controls, frame);
    }
    if (controls) controls.replaceChildren();
    filterGroup = pills(curFilterOptions, fKey, "filter");
    rangeGroup = pills(curRangeOptions, rKey, "range");
    filterKeysSig = optSig(curFilterOptions);
    rangeKeysSig = optSig(curRangeOptions);
  }

  function locate(event) {
    if (!plot || !Number.isFinite(event.clientX)) return;
    const { left, width } = frame.getBoundingClientRect();
    if (!width) return;
    const t = start + Math.round((end - start) * Math.max(0, Math.min(1, (event.clientX - left) / width)));
    const index = preceding(times, t);
    const a = times[index], b = times[index + 1];
    const nearest = !a || (b && b.t - t < t - a.t) ? b : a;
    const snap = 6 * (end - start) / width;
    // Hourly steps and unsnapped pointer positions select an exact instant.
    const hit = quota ? null : nearestFlowPoint(snapLines, t, 0, snap);
    const activeLine = lines[active];
    // Aligned siblings still block a missing-bucket edge on the leading curve
    // from pulling the pointer into a neighbouring minute, without stealing
    // ownership or forging an anchor on a bucket the leading curve lacks.
    const snapped = hit && (!activeLine.points.length || activeLine.hour || hit.line === activeLine) ? hit : null;
    const point = snapped ? { t: snapped.t, bucket: snapped.bucket } : null;
    const time = quota && Math.abs(nearest.t - t) <= snap ? nearest.t : snapped?.t ?? t;
    const owner = activeLine.points.length ? activeLine : snapped?.line ?? ownerForInstant(time);
    if (cursor !== time || origin !== source || selectionOwner !== owner) local(time, point, owner);
    else if (!point) flowAnchor = null; // A pointer can take over at the exact keyboard step.
  }

  frame.addEventListener("pointermove", event => {
    if (event.pointerType !== "touch") locate(event);
  }, { signal });
  frame.addEventListener("pointerleave", event => {
    if (event.pointerType !== "touch" && origin === source) leave();
  }, { signal });
  frame.addEventListener("click", locate, { signal });
  frame.addEventListener("pointerup", event => {
    if (event.pointerType === "touch") locate(event);
  }, { signal });
  let restoringFocus = false;
  frame.addEventListener("focus", () => {
    if (!restoringFocus && plot && cursor == null) stepTo(times.at(-1).t);
  }, { signal });
  frame.addEventListener("blur", () => {
    if (origin === source) leave();
  }, { signal });
  frame.addEventListener("keydown", event => {
    if (!plot) return;
    const last = times.length - 1;
    const index = cursor == null ? -1 : preceding(times, cursor);
    // A rolling flow window can put the same instant inside a new bucket.
    // Count that bucket once, but don't skip the last point before a hole.
    const at = times[index]?.t;
    const inBucket = !quota && !syncBus && at < cursor && lines.some(line => {
      const p = line.points[preceding(line.points, cursor)];
      return p && Math.max(start, p.t) === at && cursor < p.t + line.bucket;
    });
    const left = at === cursor || inBucket ? index - 1 : index;
    let next;
    switch (event.key) {
      case "Escape": event.preventDefault(); leave(true); return;
      case "Home": next = 0; break;
      case "End": next = last; break;
      case "ArrowUp":
      case "ArrowDown":
        if (lines.length > 1) {
          const nextActive = (active + (event.key === "ArrowUp" ? 1 : -1) + lines.length) % lines.length;
          const nextLine = lines[nextActive];
          const nextOwner = nextLine.points.length ? nextLine : selectionOwner;
          activateSeries(nextActive, nextOwner);
          if (quota) readout.classList.add("ts-pool-selected");
          event.preventDefault();
          if (cursor == null) stepTo(times.at(-1).t);
          else if (nextLine.points.length) {
            const nextAt = retainedTime(nextLine, cursor, flowAnchor);
            local(nextAt ?? cursor,
              nextAt != null && flowAnchor ? { t: flowAnchor.t, bucket: flowAnchor.bucket } : flowAnchor, nextLine);
          } else local(cursor, flowAnchor, selectionOwner);
          return;
        }
        next = cursor == null ? last : event.key === "ArrowUp" ? index + 1 : left;
        break;
      case "ArrowRight": next = index + 1; break;
      case "ArrowLeft": next = cursor == null ? last : left; break;
      case "PageUp": next = cursor == null ? Math.max(0, last - 10) : left - 9; break;
      case "PageDown": next = cursor == null ? last : index + 10; break;
      default: return;
    }
    event.preventDefault();
    stepTo(times[Math.max(0, Math.min(last, next))].t);
  }, { signal });

  rebuildControls(activeFilterKey, activeRangeKey);
  draw(activeFilterKey);
  const unsubscribe = syncBus?.subscribe(({ sourceId, atMs }) => {
    if (atMs === null ? sourceId === origin : sourceId !== source) select(atMs, sourceId);
  });
  const handle = {
    destroy() {
      if (signal.aborted) return;
      controller.abort();
      observer?.disconnect();
      unsubscribe?.();
      leave();
      plot = null;
      root.remove();
      (quotaLegend ?? legend).remove();
      readout.remove();
      if (wasTab !== null) container.setAttribute("tabindex", wasTab);
    },
    setExternalHover(atMs) { select(atMs, null); },
  };
  // Selection and DOM focus are independent. Keep the original bucket
  // across mounts as well as the displayed instant, never the old readings.
  Object.defineProperties(handle, {
    focusState: { get() {
      const owner = cursor != null ? selectionOwner : lines[active];
      const lead = lines[active];
      return {
        provider: owner?.provider, id: owner?.id,
        lead: lead ? { provider: lead.provider, id: lead.id } : null,
        atMs: cursor, sourceId: origin, flowAnchor,
        filter: activeFilterKey, range: activeRangeKey, selected: readout.classList.contains("ts-pool-selected"),
      };
    } },
    restoreFocus: { value(state, { focus = true } = {}) {
      if (!plot) return;
      // Focusing a replacement must not announce or broadcast the last point,
      // especially when Escape already closed the reading.
      if (focus) {
        restoringFocus = true;
        try { frame.focus({ preventScroll: true }); }
        finally { restoringFocus = false; }
      }
      if (state.filter !== activeFilterKey || state.range !== activeRangeKey) return;
      const keep = retainedSelection(lines, state, state.lead ?? state, state.atMs, state.sourceId, state.flowAnchor);
      if (!keep) return;
      activateSeries(keep.index, state.sourceId === source ? lines[keep.ownerIndex] : null);
      if (state.selected) readout.classList.add("ts-pool-selected");
      // A follower keeps its leading series but waits for its live source.
      if (state.sourceId === source) local(keep.at, state.flowAnchor, lines[keep.ownerIndex]);
    } },
  });
  Object.defineProperty(handle, "update", {
    value(next = {}) {
      if (signal.aborted) return;
      if (next.timezone && next.timezone !== timezone) {
        timezone = next.timezone;
        format = timeFormatters(timezone);
      }
      if ("adaptiveY" in next) adaptiveY = next.adaptiveY;
      if ("emptyText" in next) emptyText = next.emptyText;
      if ("startMs" in next) startMs = next.startMs;
      if ("endMs" in next) endMs = next.endMs;
      if ("series" in next) all = normalize(next.series ?? [], quota);
      if ("onFilterChange" in next) curFilterCb = next.onFilterChange;
      if ("onRangeChange" in next) curRangeCb = next.onRangeChange;
      if ("filterOptions" in next) curFilterOptions = next.filterOptions ?? [];
      if ("rangeOptions" in next) curRangeOptions = next.rangeOptions ?? [];
      const nextFilter = "activeFilterKey" in next ? next.activeFilterKey : activeFilterKey;
      const nextRange = "activeRangeKey" in next ? next.activeRangeKey : activeRangeKey;
      computeBounds();
      // A standalone flow selection belongs to [start, end). Don't extend
      // the preceding bucket to a selected instant that just left the window.
      const retain = nextFilter === activeFilterKey && nextRange === activeRangeKey
        && (quota || syncBus || (origin === source && cursor < end));
      activeFilterKey = nextFilter;
      activeRangeKey = nextRange;
      if (optSig(curFilterOptions) !== filterKeysSig || optSig(curRangeOptions) !== rangeKeysSig) {
        rebuildControls(nextFilter, nextRange);
      } else {
        syncGroup(filterGroup, nextFilter);
        syncGroup(rangeGroup, nextRange);
      }
      draw(nextFilter, retain);
    },
  });
  return handle;
}
