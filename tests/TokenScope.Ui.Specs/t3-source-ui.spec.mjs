// Read-only presentation contracts shared by the ordinary dashboards.
import assert from "node:assert/strict";
import {formatTokens, overlapMarkup, reasonText} from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";

for (const [value,text] of [
  [null,"未知"], [NaN,"未知"], [0,"0"], [9999,"9,999"], [10000,"1.0 万"],
  [9_999_000,"999.9 万"], [9_999_999,"1,000.0 万"], [70_087_000,"7,008.7 万"],
  [-55_000_000,"-5,500.0 万"], [99_999_999,"10,000.0 万"], [100_000_000,"1.00 亿"]
]) assert.equal(formatTokens(value),text);
assert.equal(formatTokens(undefined,"本轮未报告"),"本轮未报告");
for (const reasonCode of ["post_limit","no_scale"]) {
  assert.match(reasonText({unavailable:true,reasonCode}), /未约定的原因/);
}
for (const detail of ["本时段的调用均在触顶后，不计入套餐。","尚未从同窗读数得到正的每点标尺。"]) {
  assert.equal(reasonText({unavailable:true,reasonCode:"no_closed_span",detail}),detail);
}

const codexTokens={
  basis:"turn_id", confirmed:100, nativeOnly:40, t3Only:30,
  matchedTurns:4, unmatchedTurns:2, unmatchedTurnsWithoutUsage:1, unmatchedTurnsWithoutKey:1,
  confirmedResponses:5, nativeOnlyResponses:4, nativeResponses:14,
  nativeOnlySubagentTokens:22, nativeOnlySubagentResponses:2, nativeOnlyResponsesWithoutKey:3,
  unverified:{
    mismatched:{spans:1,nativeTokens:20,t3Tokens:10,nativeResponses:3},
    t3MissingUsage:{spans:1,nativeTokens:25,t3Tokens:0,nativeResponses:2}
  }
};
const render = c => overlapMarkup({supplier:"openai",overlap:{codexTokens:c}},true);
const html = render(codexTokens);
const rows = [...html.matchAll(/<tr><th scope="row">([^<]+)<\/th>\s*<td>(\d+)<small>(\d+) 笔<\/small><\/td><td>(\d+)<small>(\d+) 轮<\/small><\/td><\/tr>/g)];
assert.deepEqual(rows.map(r=>r.slice(1)),[
  ["确证重叠","100","5","100","2"],["仅本侧","40","4","30","2"],
  ["两侧不符","20","3","10","1"],["T3 缺量","25","2","0","1"],["已记合计","185","14","140","6"]
]);
for (const text of ["仅原生中，子代理 22 Token（2 笔）","仅原生 3 笔、T3 未匹配 1 轮缺少原生会话或轮次标识","原生与 T3 不可相加"]) {
  assert.ok(html.includes(text),text);
}
assert.doesNotMatch(html,/未分列|未返回完整/);
const legacy = render({...codexTokens,nativeOnlyResponses:undefined});
assert.match(legacy,/未返回完整的原生响应笔数/);
assert.doesNotMatch(legacy,/40<small>2 笔/);
const zero = render({...codexTokens,nativeOnlyResponses:0,nativeOnly:0,nativeOnlySubagentResponses:0,
  nativeOnlySubagentTokens:0,nativeOnlyResponsesWithoutKey:0,nativeResponses:10});
assert.match(zero,/仅本侧<\/th>\s*<td>0<small>0 笔/);
const unavailable=render({unavailable:true,reasonCode:"observations_missing",detail:"未读到原生逐响应账本"});
assert.match(unavailable,/未读到原生逐响应账本/);
assert.doesNotMatch(unavailable,/0 笔|0 轮|确证重叠/);
console.log("PASS: grouped 万 values, raw precision, distinct native response/T3 turn counts, partial and missing evidence");
