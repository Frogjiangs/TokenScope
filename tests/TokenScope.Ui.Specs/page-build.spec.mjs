// A page that stays open while its program is replaced starts anew as the new build, but never under the eyes of
// somebody who is reading it, and never over and over.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { watchBuild } from "../../src/TokenScope.App/wwwroot/page-build.js";

function open({ hidden, own = "0123456789abcdef" }) {
  const seen = { reloads: 0 };
  const document = { hidden, addEventListener(type, work) { assert.equal(type, "visibilitychange"); seen.turn = work; } };
  const note = watchBuild({ document, reload: () => { seen.reloads++; }, own });
  return { answer: build => note({ headers: new Headers(build ? { "X-TokenScope-Page": build } : {}) }), note, seen,
    show(yes) { document.hidden = !yes; seen.turn(); } };
}

test("a page that is put away starts anew at once, one that is being read when it is put away", () => {
  const away = open({ hidden: true });
  away.answer("fedcba9876543210");
  assert.equal(away.seen.reloads, 1);
  const read = open({ hidden: false });
  read.answer("fedcba9876543210");
  read.answer("fedcba9876543210");
  assert.equal(read.seen.reloads, 0, "nothing moves while somebody looks");
  read.show(true);
  assert.equal(read.seen.reloads, 0);
  read.show(false);
  assert.equal(read.seen.reloads, 1);
});

test("the same build, an older service without the name, a page without a build and an answer without headers change nothing", () => {
  const same = open({ hidden: true });
  same.answer("0123456789abcdef");
  same.answer(null);
  same.note({});
  same.show(true);
  same.show(false);
  assert.equal(same.seen.reloads, 0);
  const plain = open({ hidden: true, own: null });
  plain.answer("fedcba9876543210");
  assert.equal(plain.seen.reloads, 0);
});

test("every answer the page asks for passes by here", async () => {
  const source = await readFile(new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
  const api = source.slice(source.indexOf("async function api("), source.indexOf("function escapeHtml("));
  assert.match(api, /const response = await [^\n]+\n    noteBuild\(response\);/);
  const service = await readFile(new URL("../../src/TokenScope.Core/Hosting/LocalDashboardHost.cs", import.meta.url), "utf8");
  assert.match(service, /Headers\.Append\("X-TokenScope-Page", version\)/);
});
