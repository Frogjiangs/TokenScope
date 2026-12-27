// One page, one service and whatever happens between them.
import { Page, pass, problems, settle, now, minute, hour, day, start, jump } from "./page.mjs";
import { Service, KEY, METERS } from "./service.mjs";
import { read, wrongs, unsettled } from "./judge.mjs";

export class Session {
  // Nothing of the page's own has been changed by a hidden window; the first look after it compares with the last one.
  constructor({ version = "new", storage, change, www, from = start, service } = {}) {
    // The page sets the clock. The first readings of the service are read from it.
    this.page = new Page({ version, storage, change, from, ...(www ? { www } : {}) });
    this.service = service ?? new Service({ legacy: version === "old" });
    this.found = [];
    this.log = [];
    this.allowed = new Set();
    this.before = null;
    this.rules = new Map(); // route part -> { delay, how, early }
    this.normal = { delay: 40, how: "ok", early: false };
    this.page.onask = one => this.take(one);
    this.day = new Date(now()).toDateString();
    this.told = new Map(); // feed + key -> the newest that has arrived
    this.generation = this.service.boot + "/" + this.service.epoch;
    this.changing = false; // from a change of the generation until its first numbers have arrived
    this.changedAt = -Infinity;
    this.shownSince = now();
  }
  rule(one) { for (const [part, rule] of this.rules) if (one.route.includes(part)) return rule; return this.normal; }
  take(one) {
    const rule = this.rule(one);
    if (rule.how === "hold") { one.held = rule.early ? this.service.answer(one.path) : null; return; }
    const early = rule.early ? this.service.answer(one.path) : null;
    globalThis.setTimeout(() => this.reply(one, rule.how, early), typeof rule.delay === "function" ? rule.delay(one) : rule.delay);
  }
  reply(one, how, made = null) {
    if (one.done) return;
    const data = made ?? this.service.answer(one.path);
    if (how === "ok" && data !== undefined) this.arrived(one, data);
    if (how === "ok") return data === undefined ? one.respond({ status: 404, data: {} }) : one.respond({ data });
    if (how === "network") return one.fail(new TypeError("Failed to fetch"));
    if (how === "garbage") return one.respond({ text: (JSON.stringify(data) ?? "{}").slice(0, 40) });
    if (how === "empty") return one.respond({ text: "" });
    if (how === "null") return one.respond({ data: null });
    if (how === "bare") return one.respond({ data: {} });
    if (how === "lack") { const copy = data && structuredClone(data); if (copy) { const keys = Object.keys(copy); delete copy[keys[(one.at / 1000 + this.log.length) % keys.length | 0]]; } return one.respond({ data: copy }); }
    return one.respond({ status: Number(how), data: { error: "x" } });
  }
  arrived(one, data) {
    if (data?.bootId && data.bootId + "/" + data.scopeEpoch === this.service.boot + "/" + this.service.epoch && data.bootId + "/" + data.scopeEpoch !== this.generation) {
      this.generation = data.bootId + "/" + data.scopeEpoch;
      this.changedAt = now();
      this.told.clear();
    }
    const feed = { "/api/v1/claude/scheme-b": "scheme", "/api/v1/t3/antigravity/observations": "observations", "/api/v1/overview/bootstrap": "overview", "/api/v1/overview/snapshot": "overview" }[one.route];
    if (!feed || data.bootId + "/" + data.scopeEpoch !== this.generation) return;
    for (const [key, value] of data.carries ?? []) {
      const last = this.told.get(feed + " " + key);
      if (!last || (typeof value === "object" ? value.at >= last.value.at : value >= last.value || value === 0)) this.told.set(feed + " " + key, { value, at: now(), seq: data.snapshotSeq });
    }
  }
  // Every open request is answered now.
  async release(how = "ok", part = "") { for (const one of [...this.page.waiting]) if (one.route.includes(part)) this.reply(one, how, one.held ?? null); await settle(); }
  async open() { await this.page.open(); await pass(300); }
  // The page is closed and opened again, in the same tab or in a new one, with what the browser kept of it.
  async reopen(gap, { reload = false } = {}) {
    const { storage, version, www, change, tabStorage } = this.page;
    await this.page.close();
    jump(gap);
    this.page = new Page({ version, storage, www, change, keepClock: true, reload, ...(reload ? { tab: tabStorage } : {}) });
    this.page.onask = one => this.take(one);
    this.before = null; this.told.clear(); this.allowed.clear(); this.shownSince = now(); this.day = new Date(now()).toDateString();
    this.generation = this.service.boot + "/" + this.service.epoch;
    await this.open();
  }
  allow(...names) { for (const name of names) this.allowed.add(name); }
  look(label) {
    // Another account scope or run of the service empties all pages until its first packets are there. That is known.
    if (this.service.boot + "/" + this.service.epoch !== this.generation || now() - this.changedAt < 20000) this.allow("epoch");
    const today = new Date(now()).toDateString();
    if (today !== this.day) { this.allow("day"); this.day = today; }
    if (this.page.document.hidden) { this.shownSince = Infinity; return null; }
    if (this.shownSince === Infinity) this.shownSince = now();
    const seen = read(this.page, this.service);
    if (this.before && this.before.view !== seen.view) this.shownSince = now();
    for (const one of wrongs(seen, this.service, this.before, this.allowed, { told: this.told, shownFor: now() - this.shownSince })) this.found.push({ at: this.log.length, label, ...one });
    for (const p of problems.splice(0)) this.found.push({ at: this.log.length, label, kind: "页面报错", place: p.where, detail: String(p.error?.stack ?? p.error).split("\n").slice(0, 3).join(" / ") });
    this.before = seen;
    this.allowed.clear();
    return seen;
  }
  // Time goes by in small steps, so that nothing that shows only for a moment is missed.
  async pass(ms, label = "") {
    const end = now() + ms;
    for (;;) {
      const left = end - now();
      if (left <= 0) break;
      await pass(Math.min(left, ms > 5 * minute ? 20000 : ms > 20000 ? 2500 : 500));
      this.look(label);
    }
  }
  settled() { const seen = read(this.page, this.service); for (const one of unsettled(seen, this.service)) this.found.push({ at: this.log.length, label: "恢复后", ...one }); return seen; }
}
export { KEY, METERS, minute, hour, day };
