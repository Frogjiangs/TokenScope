// A provider turn is written while the real Chrome dashboard stays open.
// Uses only a synthetic T3 home and isolated TokenScope data. No model calls.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import {DatabaseSync} from 'node:sqlite';
import {setTimeout as delay} from 'node:timers/promises';

const args=Object.fromEntries(process.argv.slice(2).reduce((pairs,v,i,all)=>i%2?pairs:[...pairs,[v,all[i+1]]],[]));
for(const k of ['--runtime','--app','--output']) assert.ok(args[k], `${k} is required`);
const out=path.resolve(args['--output']), host=path.resolve(args['--runtime']), app=path.resolve(args['--app']);
const chrome=args['--chrome']||path.join(process.env.ProgramFiles,'Google','Chrome','Application','chrome.exe');
assert.ok(fs.existsSync(host)&&fs.existsSync(app)&&fs.existsSync(chrome),'Runtime, application or Chrome is absent.');
fs.mkdirSync(out); // Never reuse or delete a pre-existing fixture.
const file=(...parts)=>path.join(out,...parts);
for(const name of ['fixture/t3_home/userdata','data','fixture/codex_home/sessions','fixture/codex_home/archived_sessions','fixture/.claude/projects/fixture','profile']) fs.mkdirSync(file(name),{recursive:true});
fs.writeFileSync(file('data/settings.json'),JSON.stringify({schemaVersion:2,codexOtelEnabled:false,startMinimized:true}));
const includeNative = args["--include-native"] === "true";
const session = "a1000000-0000-4000-8000-000000000011";
const cwd = file("fixture");
const codex = file("fixture/codex_home/sessions", "rollout-2026-12-12T00-00-00-" + session + ".jsonl");
const claude = file("fixture/.claude/projects/fixture", session + ".jsonl");
const reset = Math.floor(Date.now()/1000) + 86400;
const jsonLines = (name, entries) => fs.appendFileSync(name, entries.map(row => JSON.stringify(row)+"\n").join(""));
const usage = n => ({input_tokens:n,cached_input_tokens:0,output_tokens:0,reasoning_output_tokens:0,total_tokens:n});
function record(at,id,n,total,used) {
  jsonLines(codex, [
    ...(n ? [{timestamp:new Date(at-4),type:"token_usage_record",payload:{response_id:id,thread_id:session,
      turn_id:"fixture",model:"gpt-6.2-sol",usage:usage(n)}}] : []),
    {timestamp:new Date(at),type:"event_msg",payload:{type:"token_count",
      info:{total_token_usage:usage(total),last_token_usage:usage(n),model_context_window:100000},
      rate_limits:{limit_id:"codex",plan_type:"pro",primary:{used_percent:used,window_minutes:10080,resets_at:reset}}}}
  ]);
}
function message(id,n) {
  jsonLines(claude, [{type:"assistant",uuid:id,timestamp:new Date(),sessionId:session,cwd,
    requestId:"req_"+id,version:"2.1.332",isSidechain:false,
    message:{id:"msg_"+id,type:"message",role:"assistant",model:"claude-opus-5-5",content:[],
      usage:{input_tokens:n,output_tokens:0,cache_creation_input_tokens:0,cache_read_input_tokens:0}}}]);
}
if(includeNative){
  const start=Date.now()-60000;
  jsonLines(codex,[
    {timestamp:new Date(start),type:"session_meta",payload:{id:session,timestamp:new Date(start),cwd,model_provider:"openai"}},
    {timestamp:new Date(start+1),type:"turn_context",payload:{turn_id:"fixture",cwd,model:"gpt-6.2-sol"}}
  ]);
  // A completed prefix is a baseline in the live collector, not a delta.
  record(start+1000,"baseline",0,0,10);
  message("b1000000-0000-4000-8000-000000000001",144);
}
const db=new DatabaseSync(file('fixture/t3_home/userdata/statev2.sqlite'));
db.exec(`CREATE TABLE orchestration_v2_projection_provider_threads(provider_thread_id TEXT PRIMARY KEY, driver TEXT, provider_instance_id TEXT, payload_json TEXT);
CREATE TABLE orchestration_v2_projection_provider_turns(provider_turn_id TEXT PRIMARY KEY,provider_thread_id TEXT,run_attempt_id TEXT,status TEXT,started_at TEXT,completed_at TEXT,payload_json TEXT);
CREATE TABLE orchestration_v2_projection_run_attempts(attempt_id TEXT PRIMARY KEY,run_id TEXT);
CREATE TABLE orchestration_v2_projection_runs(run_id TEXT PRIMARY KEY,payload_json TEXT);
INSERT INTO orchestration_v2_projection_provider_threads VALUES('one-thread','codex','fixture-instance','{}');`);
function addTurn(id,model,inputTokens,outputTokens){
  const at=new Date().toISOString();
  db.prepare("INSERT INTO orchestration_v2_projection_provider_turns VALUES (?,'one-thread',NULL,'completed',?,?,?)").run(id,at,at,JSON.stringify({model,turnTokenUsage:{usageScope:'main_agent',usageStatus:'complete',inputTokens,outputTokens,models:[model]}}));
}
const first='fixture-previous-model',next='fixture-newly-released-model'; addTurn('turn-1',first,100,19);
let svc,browser,sock,seq=0;const calls=new Map();
async function until(f,label,ms=12000){const end=Date.now()+ms;while(Date.now()<end){const value=await f();if(value)return value;await delay(200);}throw Error('Timed out: '+label);}
function send(method,params={}){return new Promise((ok,fail)=>{const id=++seq;const t=setTimeout(()=>{calls.delete(id);fail(Error('Chrome did not respond to '+method));},5000); calls.set(id,r=>{clearTimeout(t);r.error?fail(Error('Chrome rejected '+method)):ok(r.result)});sock.send(JSON.stringify({id,method,params}));});}
const evaluate=async expression=>(await send('Runtime.evaluate',{expression,returnByValue:true})).result.value;
async function watchTotal(selector,baseline,expected,append,maxMs){
  const field=JSON.stringify(selector);
  const initial=await until(()=>evaluate(`(()=>{
    const e=document.querySelector(${field});
    if(!e?.getClientRects().length)return null;
    const n=e.textContent.match(/[0-9][0-9,]*/)?.[0]?.replaceAll(",","");
    return Number(n)===${baseline} ? n : null;
  })()`),"initial real reading: "+selector,maxMs);
  const first=Number(initial);
  assert.equal(first,baseline);
  // Inspect at paint boundaries, including the transition. Never inject readings
  // or advance product timers. Stop if the dashboard ever blanks or goes back.
  await evaluate(`(()=>{
    const log=window.liveTest={values:[],start:performance.now(),sawNewAt:null};
    const sample=()=>{
      const e=document.querySelector(${field});
      const n=e?.getClientRects().length&&document.visibilityState==="visible"
        ? Number(e.textContent.match(/[0-9][0-9,]*/)?.[0]?.replaceAll(",","")):null;
      if(n!==log.values.at(-1))log.values.push(n);
      if(n===${first+expected}&&log.sawNewAt===null)log.sawNewAt=performance.now();
      if(!log.stop)requestAnimationFrame(sample);
    };
    sample();
  })()`);
  append();
  const seen=await until(()=>evaluate(`(()=>{
    const t=window.liveTest;
    if(t.sawNewAt===null||performance.now()-t.sawNewAt<750)return null;
    t.stop=true;
    return {values:t.values,elapsedMs:Math.round(t.sawNewAt-t.start)};
  })()`),"unchanged active page: "+selector,maxMs);
  assert.deepEqual(seen.values,[first,first+expected],"Missing, duplicate or stale reading: "+selector);
  return seen;
}
try {
  svc=spawn(host,[app,'--data-dir',file('data'),'--fixture-root',file('fixture'),'--startup','--isolated-instance'],{cwd:path.dirname(app),windowsHide:true,stdio:'ignore',env:{...process.env,TOKENSCOPE_ENDPOINT_FILE:file('data/dashboard-endpoint.json')}});
  const en=await until(()=>{if(svc.exitCode!=null)throw Error('Isolated real application exited: '+svc.exitCode);try {const x=JSON.parse(fs.readFileSync(file('data/dashboard-endpoint.json'),'utf8').replace(/^\uFEFF/,''));return x.processId===svc.pid&&x;}catch{return false;}},'isolated endpoint',30000);
  assert.equal(new URL(en.url).hostname,'127.0.0.1');
  browser=spawn(chrome,['--headless=new','--no-first-run','--no-default-browser-check','--disable-extensions','--disable-background-networking','--remote-debugging-port=0','--user-data-dir='+file('profile'),'about:blank'],{stdio:'ignore',windowsHide:true});
  const port=await until(()=>{try{return Number(fs.readFileSync(file('profile/DevToolsActivePort'),'utf8').split(/\r?\n/)[0]);}catch{return 0}},'Chrome');
  const target=(await (await fetch('http://127.0.0.1:'+port+'/json/list')).json()).find(t=>t.type==='page');
  sock=new WebSocket(target.webSocketDebuggerUrl); await new Promise((ok,fail)=>{sock.onopen=ok;sock.onerror=fail});
  sock.onmessage=e=>{const r=JSON.parse(e.data);const f=calls.get(r.id);if(f){calls.delete(r.id);f(r);}};
  await send('Page.navigate',{url:en.url});
  await until(()=>evaluate(`document.readyState==='complete' && !!document.querySelector('#usage-source option[value=all]')`),'dashboard loaded');
  const native={};
  if(includeNative){
    const ledger=new DatabaseSync(file("data/tokenscope.db"),{readOnly:true});
    try {
      await until(()=>ledger.prepare("SELECT COUNT(*) AS n FROM token_samples WHERE is_baseline=1 AND total_tokens=0").get().n===1,"collector baseline committed");
    } finally { ledger.close(); }
    native.openai=await watchTotal('[data-capacity-metric="rolling48"] strong',0,121,()=>record(Date.now(),"c",121,121,11),95000);
    await evaluate(`document.querySelector('#provider-switch [data-provider="anthropic"]').click()`);
    await until(()=>evaluate(`!document.querySelector('#claude-exact')?.hasAttribute('aria-busy') && !!document.querySelector('#claude-account-scope option[value="all"]')`),"Anthropic account scope");
    await evaluate(`(()=>{const scope=document.querySelector("#claude-account-scope");scope.value="all";scope.dispatchEvent(new Event("change"));})()`);
    native.anthropic=await watchTotal('#claude-exact > strong',144,137,()=>message("b1000000-0000-4000-8000-000000000002",137),45000);
    assert.equal(native.anthropic.values[0],144);
  }
  await evaluate(`(()=>{const picker=document.querySelector('#usage-source');picker.value='all';picker.dispatchEvent(new Event('change'));})()`);
  const rendered=()=>evaluate(`({n:document.querySelector('#t3-total')?.textContent?.replace(/[^0-9]/g,''),models:[...(document.querySelector('#t3-trend-model')?.options||[])].map(x=>x.textContent),visible:document.visibilityState})`);
  await until(async()=>{const s=await rendered();return s.n==='119'&&s.models.some(x=>x.includes(first))},'first committed turn');
  const live=await watchTotal('#t3-total',119,213,()=>addTurn('turn-2',next,200,13),45000);
  // From here until the new model is seen: no focus change, reload, click, or HTTP mock.
  const observed=await until(async()=>{const s=await rendered();return s.n==='332'&&s.models.some(x=>x.includes(first))&&s.models.some(x=>x.includes(next))&&s.visible==='visible'&&s;},'natural refresh from committed turn',45000);
  const elapsed=live.elapsedMs;
  await evaluate(`(()=>{const el=document.querySelector('#t3-trend-model');el.value=[...el.options].find(x=>x.textContent.includes('${next}')).value;el.dispatchEvent(new Event('change'));})()`);
  const chart=await evaluate(`document.querySelector('#t3-plot-detail')?.textContent`);
  assert.ok(chart?.includes('213')&&chart.includes('1 轮'),'The new-model chart did not show 213 tokens and one turn.');
  const result={status:'passed',window:observed.visible,firstTokens:119,updatedTokens:332,addedModelTokens:213,elapsedMs:elapsed,source:'committed SQLite provider turn, same thread',interveningActions:0,live,native};
  fs.writeFileSync(file('result.json'),JSON.stringify(result,null,2));console.log(JSON.stringify(result));
} finally {
  if(sock?.readyState===WebSocket.OPEN){try{await send('Browser.close')}catch{} sock.close();}
  if(browser&&browser.exitCode===null)browser.kill(); if(svc&&svc.exitCode===null)svc.kill();db.close();
}
