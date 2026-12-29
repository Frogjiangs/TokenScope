import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { renderMultiQuotaChart, renderMultiTokenFlowChart } from "../../src/TokenScope.App/wwwroot/shared-charts-ui.js";

const css = readFileSync(new URL("../../src/TokenScope.App/wwwroot/shared-charts-ui.css", import.meta.url), "utf8");

test("quota entries wrap as units at the card width, independently of the desktop flow grid", () => {
  // At 640px the 9em clock and 10px gutters left 123px per pool for four
  // lines, or 56.5px for eight. The actual readings needed 86–186px.
  const quota = css.match(/^\.ts-chart-readout:has\(\[data-quota-label\]\) \{[\s\S]*?^\}/m)?.[0] ?? "";
  assert.match(quota, /display:\s*flex;\s*flex-wrap:\s*wrap;/, "four or eight readings must not share one fixed row");
  assert.match(quota, /block-size:\s*auto !important;/, "override v2/v4 fixed heights");
  assert.match(quota, /overflow:\s*visible !important;/, "no hidden or scrolling last percentage");
  assert.match(quota, /\.ts-readout-time\s*\{[^}]*flex:\s*0 0 9em;/);
  assert.match(quota, /\.ts-chart-reading\s*\{[^}]*display:\s*grid;[^}]*grid-template-columns:\s*minmax\(0, max-content\) 4\.25em 3em;[^}]*max-inline-size:\s*100%;/);
  assert.match(quota, /\.ts-readout-label\s*\{[^}]*white-space:\s*normal !important;[^}]*overflow-wrap:\s*anywhere;/);
  assert.match(quota, /\.ts-readout-val[^{}]*::before\s*\{[^}]*background:\s*var\(--pool-ink, currentColor\);/);
  assert.match(css, /\.plot-readout\[hidden\]:has\([^)]*\[data-quota-label\]\)\s*\{[^}]*display:\s*block !important;[^}]*visibility:\s*hidden;/);
  assert.match(css, /\.ts-readout-label:empty::before\s*\{[^}]*content:\s*attr\(data-quota-label\);/);
});

test("four or more quota pools reserve separate columns for percentages and reset notes", () => {
  // The clock is the first child, so the fourth pool activates this override.
  const multi = css.match(/^\.ts-chart-readout:has\(\[data-quota-label\]\):has\(>\s*\.ts-chart-reading:nth-child\(5\)\)\s*\{[\s\S]*?^\}/m)?.[0] ?? "";
  assert.match(multi, /grid-template-columns:\s*repeat\(auto-fit, minmax\(min\(100%, 16\.5em\), 1fr\)\);/);
  assert.match(multi, /&\s*>\s*\.ts-chart-reading\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*1fr\)\s+4\.25em\s+3em;/);
});

// Only the DOM operations used by the shared renderer, with an external dock like v3.
const doc = { createElement: () => new Element(), createElementNS: () => new Element() };
class ClassList extends Set {
  contains(name) { return this.has(name); }
  remove(name) { this.delete(name); }
  toggle(name, on) { on ? this.add(name) : this.delete(name); }
}
class Element extends EventTarget {
  ownerDocument = doc;
  children = [];
  dataset = {};
  style = { setProperty(name, value) { this[name] = value; } };
  attrs = new Map();
  classList = new ClassList();
  textContent = "";
  getAttribute(key) { return this.attrs.get(key) ?? null; }
  setAttribute(key, value) { this.attrs.set(key, value); }
  removeAttribute(key) { this.attrs.delete(key); }
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) { this.children = items; }
  remove() {}
}

const start = Date.UTC(2026, 11, 24, 14, 33);
const resetAt = start + 180000;
const pools = ["Gemini 5h", "Gemini 周窗", "Claude and GPT session 5h", "Claude and GPT 周窗"];
for (const days of [1, 7]) {
  test(`Google ${days}d preserves the footprint of every pool on entry, gap, reset, leave and replacement`, t => {
    const names = days === 1 ? pools : pools.concat(pools.map(label => label + "（旧）"));
    const series = names.map(shortLabel => ({
      id: shortLabel, provider: "google", label: "Google · " + shortLabel, shortLabel, color: "#168666",
      points: [
        { at: start, remainingPercent: 99.55, resetAt },
        { at: start + 120000, remainingPercent: 65.67, resetAt, breakBefore: true },
        { at: resetAt, remainingPercent: 100, isReset: true },
      ],
    }));
    const host = new Element(), dock = new Element(), legend = new Element();
    dock.hidden = true;
    const chart = renderMultiQuotaChart(host, {
      series, startMs: start, endMs: resetAt + 1, readoutEl: dock, legendEl: legend, explainQuotaGaps: true,
    });
    t.after(() => chart.destroy());
    const [time, ...entries] = dock.children[0].children;
    const reserved = () => entries.map(entry => entry.children[0].dataset.quotaLabel);
    assert.deepEqual(reserved(), names);
    chart.setExternalHover(start);
    assert.match(time.textContent, /14:33/);
    for (const [i, entry] of entries.entries()) {
      const [label, value] = entry.children;
      assert.equal(label.textContent.trim(), names[i]);
      assert.equal(value.textContent, "99.55%");
      assert.equal(value.style.color, "#168666");
      assert.equal(entry.style["--pool-ink"], "#168666");
    }
    chart.setExternalHover(start + 60000);
    assert.ok(entries.every(entry => entry.children[1].textContent === "缺采"));
    const detail = legend.children[0].children[1];
    assert.match(detail.textContent, /没有读数，前后从 99\.55% 降到 65\.67%/);
    assert.notEqual(detail.style.visibility, "hidden");
    chart.setExternalHover(resetAt);
    assert.ok(entries.every(entry => entry.children[2].textContent.includes("重置")));
    const frame = host.children[0].children[0];
    frame.dispatchEvent(Object.assign(new Event("keydown"), { key: "ArrowUp" }));
    const rotated = [...names.slice(1), names[0]];
    assert.deepEqual(entries.map(entry => entry.children[0].textContent.trim()), rotated);
    const visual = () => entries.toSorted((a, b) => Number(a.style.order) - Number(b.style.order))
      .map(entry => entry.children[0].dataset.quotaLabel);
    assert.deepEqual(visual(), names);
    chart.setExternalHover(null);
    assert.equal(dock.hidden, true);
    assert.deepEqual(reserved(), rotated);
    assert.deepEqual(visual(), names);
    chart.update({ series: series.toReversed() });
    assert.deepEqual(reserved(), names.toReversed());
  });
}

test("mixed provider cards reserve the displayed name even without a short label", t => {
  const dock = new Element();
  const series = [
    { provider: "openai", label: "OpenAI · 周窗口", shortLabel: "OpenAI 周窗" },
    { provider: "anthropic", label: "个人 Fable" },
    { provider: "google", label: "Google · Gemini", shortLabel: "Google" },
  ].map(line => ({ ...line, points: [{ at: start, remainingPercent: 80 }] }));
  const chart = renderMultiQuotaChart(new Element(), { readoutEl: dock, series });
  t.after(() => chart.destroy());
  const labels = dock.children[0].children.slice(1).map(entry => entry.children[0]);
  assert.deepEqual(labels.map(label => label.dataset.quotaLabel), ["OpenAI 周窗", "个人 Fable", "Google"]);
  chart.setExternalHover(start);
  for (const label of labels) assert.equal(label.textContent.trim(), label.dataset.quotaLabel);
});

test("token flow slots never opt into quota sizing", t => {
  const dock = new Element();
  const chart = renderMultiTokenFlowChart(new Element(), {
    readoutEl: dock, series: [{ provider: "google", points: [{ at: start, totalTokens: 30 }] }],
  });
  t.after(() => chart.destroy());
  chart.setExternalHover(start);
  assert.equal(dock.children[0].children[1].children[0].dataset.quotaLabel, undefined);
});

test("unasked, the chart names the last gap of a minute or with another figure behind it, and any gap when it is pointed at", t => {
  const legend = new Element(), minute = 60000, reading = (after, remainingPercent, more) => ({ at: start + after, remainingPercent, resetAt, ...more });
  const chart = renderMultiQuotaChart(new Element(), { readoutEl: new Element(), legendEl: legend, explainQuotaGaps: true, startMs: start, endMs: resetAt,
    series: [{ provider: "google", label: "Gemini · 7 天额度", points: [reading(0, 80), reading(minute, 80, { breakBefore: true }), reading(minute + 1000, 80, { breakBefore: true })] }] });
  t.after(() => chart.destroy());
  const detail = legend.children[0].children[1];
  assert.equal(detail.textContent, "Gemini · 7 天额度：14:33–14:34 没有读数，前后都是 80%");
  chart.setExternalHover(start + minute + 500);
  assert.match(detail.textContent, /14:34:00–.*14:34:01 没有读数，前后都是 80%$/);
  chart.update({ series: [{ provider: "google", label: "Gemini", points: [reading(0, 80), reading(1000, 80, { breakBefore: true })] }] });
  chart.setExternalHover(null);
  assert.equal(detail.hidden, true, "one second without a change is not worth a line");
  chart.update({ series: [{ provider: "google", label: "Gemini", points: [reading(0, 80), reading(1000, 79.5, { breakBefore: true })] }] });
  assert.match(detail.textContent, /前后从 80% 降到 79\.5%$/);
});
