// Stories on the whole page, for tests/TokenScope.Ui.Specs/whole-page.spec.mjs. Each runs in a worker of its own and
// tells what a person reads at the moments that matter.
import { parentPort, workerData } from "node:worker_threads";
import { now, minute, hour, words, problems } from "./page.mjs";
import { Session, KEY } from "./session.mjs";

const clock = time => new Date(time).toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const text = (s, selector) => { const el = s.page.$(selector); return el && el._shown ? words(el) : ""; };
const slow = (s, routes, delay, how = "ok") => { for (const route of routes) s.rules.set(route, { delay, how }); };
async function open(tab, options) {
  const s = new Session(options);
  await s.open();
  await s.pass(1000);
  if (tab !== "overview") await s.page.tab(tab);
  await s.pass(4000);
  return s;
}
const googlePool = (s, name) => { const cell = s.page.document.querySelectorAll("#gg-r1b .v3-cell").find(el => words(el).includes(name)); return cell ? words(cell) : ""; };
const googleOnOverview = s => text(s, "#ov-r1a").match(/Google .*?(?= 近 48 小时已用)/)?.[0] ?? "";

const stories = {
  // The window was put away while T3 went on reading, then T3 was closed.
  async googleAway() {
    const s = await open("google"), before = googlePool(s, "5 小时");
    await s.page.hide();
    await s.pass(30 * minute); s.service.observe("google/5h", { left: 80.5 });
    await s.pass(60 * minute); s.service.observe("google/5h", { left: 55.5 });
    const read = clock(now());
    await s.pass(60 * minute);
    await s.page.show(); await s.pass(3000);
    const pool = googlePool(s, "5 小时");
    await s.page.tab("overview"); await s.pass(3000);
    return { before, read, pool, overview: googleOnOverview(s) };
  },
  // The same, and the five hours began anew in the meantime.
  async googleAwayReset() {
    const s = await open("google");
    await s.page.hide();
    await s.pass(4 * hour); s.service.observe("google/5h", { left: 80.5 });
    const read = clock(now());
    await s.pass(40 * minute);
    await s.page.show(); await s.pass(3000);
    return { read, pool: googlePool(s, "5 小时") };
  },
  // Seen at nine, closed, and opened again at five in the afternoon of the same day. The ledger takes 20 seconds.
  async claudeReopened() {
    const s = await open("anthropic", { from: Date.parse("2026-12-21T14:00:00Z") });
    const read = clock(now()), today = text(s, "#claude-periods").match(/今日 ([\d.,]+ ?万?)/)?.[1];
    s.service.use();
    slow(s, ["claude/overview", "claude/timeline", "claude/sessions"], 20000);
    await s.reopen(8 * hour);
    await s.page.tab("anthropic");
    const looks = [];
    for (const wait of [0, 3000, 5000]) {
      await s.pass(wait);
      // Everything around the counts, without the parts that name a time of their own.
      const own = new Set(["claude-exact", "claude-pools", "claude-forecast", "claude-block", "claude-overlap"].map(id => s.page.$("#" + id)));
      const around = (function read(node) { return own.has(node) ? "" : node.nodeType === 3 ? node.data : node.hidden || node.classList?.contains("sr-only") ? "" : [...node.childNodes ?? []].map(read).join(" "); })(s.page.$("#claude-dashboard")).replace(/\s+/g, " ");
      looks.push({ at: clock(now()), top: text(s, "#provider-reading"), periods: text(s, "#claude-periods"), named: around.includes(read), status: text(s, "#claude-read-status") });
    }
    await s.pass(16000);
    return { read, today, looks, later: { periods: text(s, "#claude-periods"), status: s.page.$("#claude-read-status").classList.contains("sr-only") ? "" : text(s, "#claude-read-status") } };
  },
  // Twenty minutes on another page. The ledger then takes 20 seconds.
  async claudeAway() {
    const s = await open("anthropic"), card = () => text(s, "#claude-forecast-body .cf-pool"), before = card(), read = clock(s.service.readings["school/five_hour"].at);
    await s.page.tab("overview");
    await s.pass(20 * minute);
    slow(s, ["claude/overview", "quota-forecast"], 20000);
    await s.page.tab("anthropic");
    const looks = [];
    for (const wait of [0, 1500, 6000]) { await s.pass(wait); looks.push({ card: card(), pools: text(s, "#claude-pools .claude-pool-row") }); }
    return { before, read, looks };
  },
  // Put away in the evening and taken out in the morning. Every answer then takes 20 seconds.
  async nextMorning() {
    const told = {};
    for (const [tab, places] of [["anthropic", { today: "#claude-periods > div:nth-child(1)", yesterday: "#claude-periods > div:nth-child(2)" }],
      ["google", { today: "#gg-r1a .v3-foot-period:nth-child(1)", yesterday: "#gg-r1a .v3-foot-period:nth-child(2)" }], ["deepseek", { today: "#ds-periods button:nth-child(1)", yesterday: "#ds-periods button:nth-child(2)" }]]) {
      const s = await open(tab), read = () => ({ today: text(s, places.today), yesterday: text(s, places.yesterday) }), evening = read();
      await s.page.hide();
      await s.pass(20 * hour);
      slow(s, ["claude/overview", "overview/bootstrap", "overview/snapshot", "scheme-b", "observations", "t3/overview"], 20000);
      await s.page.show();
      const looks = [];
      for (const wait of [0, 1500, 6000]) { await s.pass(wait); looks.push(read()); }
      await s.pass(40000);
      told[tab] = { evening, looks, later: read() };
    }
    return told;
  },
  // Two minutes before midnight the ledger stops answering.
  async midnightWithoutLedger() {
    const midnight = new Date("2026-12-21T17:00:00Z"); midnight.setHours(24, 0, 0, 0);
    const s = await open("anthropic", { from: midnight.getTime() - 3 * minute }), evening = text(s, "#claude-periods > div:nth-child(1)");
    slow(s, ["claude/overview"], 20, "503");
    await s.pass(minute);
    const before = text(s, "#claude-periods > div:nth-child(1)");
    await s.pass(5 * minute);
    return { evening, before, after: text(s, "#claude-periods > div:nth-child(1)"), status: text(s, "#claude-read-status") };
  },
  // The ledger fails once and answers again ten seconds later.
  async ledgerBack() {
    const s = await open("anthropic");
    slow(s, ["claude/overview"], 20, "503");
    await s.pass(9000);
    const failed = { card: text(s, "#claude-forecast-status"), ledger: text(s, "#claude-read-status") };
    s.rules.clear();
    const asked = s.page.asked.length;
    while (!s.page.asked.slice(asked).some(one => one.route.endsWith("claude/overview"))) await s.pass(500);
    await s.pass(3000);
    return { failed, back: { card: text(s, "#claude-forecast-status"), ledger: s.page.$("#claude-read-status").classList.contains("sr-only") ? "" : text(s, "#claude-read-status") } };
  },
  // The ledger fails twice. Then it answers, and the quota request fails for the first time.
  async quotaFailsOnce() {
    const s = await open("anthropic");
    slow(s, ["claude/overview"], 20, "503");
    while (s.page.asked.filter(one => one.route.endsWith("claude/overview") && one.at > Date.parse("2026-12-21T17:00:05Z")).length < 2) await s.pass(500);
    s.rules.clear();
    slow(s, ["quota-forecast"], 20, "503");
    s.service.observe("school/five_hour");
    const asked = s.page.asked.length, failures = () => s.page.asked.slice(asked).filter(one => one.route.endsWith("quota-forecast")).length;
    while (!failures()) await s.pass(500);
    await s.pass(500);
    return { failures: failures(), card: text(s, "#claude-forecast-status") };
  },
  // The quota answer is about an account the ledger does not know.
  async quotaOfNobody() {
    const s = await open("anthropic"), answer = s.service.answer.bind(s.service);
    s.service.answer = path => { const data = answer(path); if (path.includes("quota-forecast") && data.account) data.account = { ...data.account, accountKey: "f".repeat(10) }; return data; };
    s.service.observe("school/five_hour");
    const asked = s.page.asked.length;
    while (!s.page.asked.slice(asked).some(one => one.route.endsWith("quota-forecast"))) await s.pass(500);
    await s.pass(1000);
    return { card: text(s, "#claude-forecast-status"), pool: text(s, "#claude-forecast-body .cf-pool") };
  },
  // The first answer about the limits lacks its list of instances. All later ones have it.
  async limitsWithoutInstances() {
    const s = new Session(), answer = s.service.answer.bind(s.service);
    let first = true;
    s.service.answer = path => { const data = answer(path); if (path.includes("antigravity/limits") && first) { first = false; delete data.instances; } return data; };
    await s.open(); await s.pass(1000); await s.page.tab("google"); await s.pass(4000);
    const before = text(s, "#t3-limits");
    await s.pass(3 * minute);
    return { before, later: text(s, "#t3-limits"), asked: s.page.asked.filter(one => one.route.endsWith("antigravity/limits")).length };
  },
  // Antigravity signs in to another account while the overview is open. The page of Google is opened when the page knows of it.
  async limitsOfAnotherAccount() {
    const s = await open("google"), before = text(s, "#t3-limits"), looks = [];
    await s.page.tab("overview");
    s.service.epoch++; s.service.epochGoogle++; s.service.observe("google/5h", { left: 44.4 });
    while (s.generation !== s.service.boot + "/" + s.service.epoch) await s.pass(250);
    await s.pass(1000);
    slow(s, ["antigravity/limits"], 3000);
    await s.page.tab("google");
    for (const wait of [0, 1000, 3000]) { await s.pass(wait); looks.push(text(s, "#t3-limits")); }
    return { before, looks };
  },
  // The collector has a newer reading and has not caught up yet, so no reading is matched to its account.
  async lagWithNewerReading() {
    const s = await open("anthropic");
    s.service.live = false; s.service.observe("school/five_hour", { left: 80.5 });
    await s.pass(75000);
    return { quick: text(s, "#an-r1a .v3-pool-row"), pools: text(s, "#claude-pools .claude-pool-row"), card: text(s, "#claude-forecast-body .cf-pool") };
  },
  // Each pool above and below on its page: read now, read again while the answer for the part below is still on its way, not
  // read for twenty minutes, and after its round.
  async sameBelow() {
    const told = [];
    for (const [tab, meter, wait, late, above, below] of [
      ["anthropic", "school/five_hour", 3 * hour, "quota-forecast", "#an-r1a .v3-pool-row", "#claude-forecast-body .cf-pool"],
      ["google", "google/5h", 3 * hour, "antigravity/limits", null, "#t3-limits .t3-window"]]) {
      const s = await open(tab), look = when => told.push({ tab, when, above: above ? text(s, above) : googlePool(s, "5 小时"), below: text(s, below) });
      look("read now");
      slow(s, [late], 10 * hour);
      s.service.observe(meter, { left: 61.5 });
      await s.pass(75000);
      look("read again");
      await s.pass(20 * minute);
      look("grown old");
      await s.pass(wait);
      look("after its round");
    }
    return { told };
  },
  async unassigned() {
    const s = await open("anthropic");
    await s.page.pick("#claude-account-scope", "unassigned");
    await s.pass(minute);
    return { chosen: s.page.$("#claude-dashboard").dataset.accountScope, body: text(s, "#claude-forecast-body"), status: text(s, "#claude-forecast-status") };
  },
};
const work = stories[workerData.story];
if (!work) throw new Error("no story " + workerData.story);
const told = await work();
parentPort.postMessage({ ...told, errors: problems.map(p => p.where + ": " + (p.error?.message ?? p.error)) });
void slow; void KEY;
process.exit(0);
