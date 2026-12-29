import assert from "node:assert/strict";
import test from "node:test";
import { createConversions } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { createCapacityHarness, createCodexFixture, createHistoryMix, headline, comparison, support,
  panel } from "./helpers/capacity-harness.mjs";

function world(t) {
  const h = createCapacityHarness();
  t.mock.method(Date, "now", h.now);
  t.after(() => h.dispose());
  const fence = { bootId: "B", scopeEpoch: 7 };
  const figures = [10080,300].map(minutes => ({
    id: minutes === 300 ? "openai.5h" : "openai.7d", provider: "openai", slot: "current", minutes,
    left: minutes === 300 ? 46 : 0, state: "current", readAt:h.stamp(-30000),
    resetsAt:h.stamp(minutes * 30000), staleAt:h.stamp(600000), hold:null,
  }));
  h.pageFigures.current = { all: () => figures, get: id => figures.find(f => f.id === id) };
  const book = createConversions({ fence: () => fence, figures: h.pageFigures.current });
  h.providerState.forecastConversions = book;
  const interval = {value:80,low90:60,high90:110};
  const pools = figures.map(f=>({
    figureId:f.id,slot:"current",windowMinutes:f.minutes,
    observedAt:f.readAt,resetsAt:f.resetsAt,remainingPercent:f.left,
    poolConfidenceTier:"T3",poolRoundUsd:interval,sharing:"exclusive_scenarios",unavailableReason:null,
    models:[{modelId:"gpt-6.3-astra",confidenceTier:"T3",priceTier:"exact_official",
      multiplierBeta:1,roundUsd:interval,leftUsd:f.left * 0.8,usdPerMillion:80,roundTokens:1000000,
      leftTokens:f.left * 10000,relativeHalfWidth90:0.3125,basisCode:"pending_change"}],
  }));
  const packet = { schemaVersion:4,methodVersion:"unified-bayesian-v1",provider:"openai",asOf:h.stamp(), ...fence,pools };
  const legacy = { openai:{models:[]}, anthropic:{accounts:[]}, google:{windows:[]} };
  function take(forecasts) {
    book.take({...legacy,forecastProviders:["openai"],forecasts});
    h.renderForecast();
  }
  return { h, packet,pools,take,book,fence,legacy };
}

test("OpenAI detail follows the short window and keeps the weekly zero, credits and tariff choices", async t=>{
  const {h,packet,take} = world(t);
  const data = createCodexFixture();
  data.capacity.models[0].historyMix = createHistoryMix();
  await h.request(data);
  take([packet]);
  assert.match(headline(h), /官方剩余 46%/u);
  assert.match(headline(h), /value="unified" selected/u);
  assert.match(headline(h), /value="mix"/u);
  assert.match(headline(h), /正在校准[\s\S]*data-value="460000"/u);
  assert.match(comparison(h), /openai\.5h[\s\S]*460,000[\s\S]*openai\.7d[\s\S]*data-value="0"/u);
  assert.match(comparison(h), /整轮折合 API 价（90% 可能的范围）/u);
  assert.match(comparison(h), /这次扣得和预计不同/u);
  assert.match(support(h), /27233\.741339/u);
  assert.equal(h.requested.length, 1, "detail reuses the overview result");
  h.providerState.chosenTariff = "mix";
  h.renderForecast();
  assert.match(headline(h), /value="mix" selected/u);
  assert.doesNotMatch(panel(h), /data-value="460000"/u);
});

test("an empty or T4 pool withdraws estimates, failed refreshes retain a dated value only in the same scope", async t=>{
  const {h,packet,take,pools,book,fence,legacy} = world(t);
  await h.request(createCodexFixture());
  take([packet]);
  take([]);
  assert.match(comparison(h), /上次预估/u);
  assert.match(headline(h), /data-value="460000"/u);
  take([{...packet,pools:pools.map(pool=>({...pool,poolConfidenceTier:"T4",poolRoundUsd:null,models:[],
    unavailableReason:"insufficient_initial_evidence"}))}]);
  assert.match(headline(h), /官方剩余 46%[\s\S]*数据还不够，稍后换算/u);
  assert.doesNotMatch(panel(h), /data-value="460000"|8,800,000/u);
  take([packet]);
  ++fence.scopeEpoch;
  h.renderForecast();
  assert.doesNotMatch(panel(h), /data-value="460000"/u);
  take([{...packet,...fence,pools:[]}]);
  assert.doesNotMatch(panel(h), /data-value="460000"|8,800,000/u);
  book.take(legacy);
  h.renderForecast();
  assert.doesNotMatch(headline(h), /额度预估/u);
});
