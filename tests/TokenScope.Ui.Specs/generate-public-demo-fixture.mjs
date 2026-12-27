import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";

const root = process.argv[2];
if (!root) {
  throw new Error("Usage: node generate-public-demo-fixture.mjs <sessions-root> [anchor-date]");
}

const requestedAnchor = process.argv[3] || new Date().toISOString().slice(0, 10);
const anchor = new Date(`${requestedAnchor}T12:00:00.000Z`);
if (!Number.isFinite(anchor.getTime())) {
  throw new Error(`Invalid anchor date: ${requestedAnchor}`);
}

const projects = [
  { name: "TokenScope", folder: "TokenScope", model: "gpt-5.6-codex" },
  { name: "Research Radar", folder: "Research-Radar", model: "gpt-5.6" },
  { name: "Caption Studio", folder: "Caption-Studio", model: "gpt-5.5-codex" },
  { name: "UI Playground", folder: "UI-Playground", model: "gpt-5.6-codex" },
  { name: "Robot Companion", folder: "Robot-Companion", model: "gpt-5.5" },
];

const rootTitles = [
  "修复实时额度曲线缩放与悬停精度",
  "Audit historical token reconciliation after archive moves",
  "优化大型会话库首次可用画面",
  "整理 Root、子代理与工作区归属",
  "Build a local-first Source Doctor workflow",
  "核对今日、昨日与七日用量守恒",
  "Review installer rollback and user-data preservation",
  "统一图表日期范围与时间颗粒度",
  "排查匿名任务和重复事件回归",
  "Prepare the GitHub Public Beta onboarding flow",
];

const lines = value => `${JSON.stringify(value)}\n`;
const iso = date => date.toISOString();
const epochSeconds = date => Math.floor(date.getTime() / 1000);
const uuid = number => `00000000-0000-4000-8000-${String(number).padStart(12, "0")}`;

function usage(total, index) {
  const cached = Math.floor(total * 0.42);
  const output = Math.max(40, Math.floor(total * 0.11));
  const reasoning = Math.max(10, Math.floor(output * 0.22));
  const input = total - output;
  return {
    input_tokens: input,
    cached_input_tokens: cached,
    cache_write_input_tokens: Math.floor(total * 0.02),
    output_tokens: output,
    reasoning_output_tokens: reasoning,
    total_tokens: total,
  };
}

function quota(at, index) {
  const cycleStart = new Date(at);
  cycleStart.setUTCMinutes(Math.floor(cycleStart.getUTCMinutes() / 300) * 300, 0, 0);
  const primaryReset = new Date(cycleStart.getTime() + 5 * 60 * 60 * 1000);
  const weeklyReset = new Date(at.getTime() + (7 - (index % 7)) * 24 * 60 * 60 * 1000);
  return {
    plan_type: "pro",
    primary: {
      used_percent: Number((8 + (index * 7.9) % 86).toFixed(1)),
      window_minutes: 300,
      resets_at: epochSeconds(primaryReset),
    },
    secondary: {
      used_percent: Number((12 + (index * 3.7) % 78).toFixed(1)),
      window_minutes: 10080,
      resets_at: epochSeconds(weeklyReset),
    },
  };
}

async function writeSession(sessionId, startedAt, payload, events) {
  const directory = path.join(
    root,
    String(startedAt.getUTCFullYear()),
    String(startedAt.getUTCMonth() + 1).padStart(2, "0"),
    String(startedAt.getUTCDate()).padStart(2, "0"),
  );
  await mkdir(directory, { recursive: true });
  const stamp = iso(startedAt).replaceAll(":", "-").replace(".000Z", "");
  const file = path.join(directory, `rollout-${stamp}-${sessionId}.jsonl`);
  const body = [
    {
      timestamp: iso(startedAt),
      type: "session_meta",
      payload: {
        id: sessionId,
        cli_version: "public-demo-1.0",
        ...payload,
      },
    },
    ...events,
  ].map(lines).join("");
  await writeFile(file, body, "utf8");
  return file;
}

const titleMap = [];
const tagMap = [];
const liveTailMap = [];
let technicalSessions = 0;

for (let index = 0; index < 50; index += 1) {
  const project = projects[index % projects.length];
  const ageDays = Math.floor(index * 88 / 49);
  const startedAt = new Date(
    anchor.getTime()
      - ageDays * 24 * 60 * 60 * 1000
      - (index % 6) * 47 * 60 * 1000,
  );
  const rootId = uuid(index + 1);
  const firstTokenAt = new Date(startedAt.getTime() + 2 * 60 * 1000);
  const secondTokenAt = new Date(startedAt.getTime() + 7 * 60 * 1000);
  const initialTotal = 1_200 + index * 137;
  const finalTotal = initialTotal + 360 + (index % 9) * 91;
  const turnId = `public-demo-turn-${index + 1}`;
  const active = index < 5;
  const events = [
    {
      timestamp: iso(new Date(startedAt.getTime() + 30_000)),
      type: "turn_context",
      payload: {
        cwd: `C:\\Synthetic\\Projects\\${project.folder}`,
        model: project.model,
        turn_id: turnId,
      },
    },
    {
      timestamp: iso(new Date(startedAt.getTime() + 60_000)),
      type: "event_msg",
      payload: {
        type: "task_started",
        turn_id: turnId,
        model_context_window: 258400,
      },
    },
    {
      timestamp: iso(firstTokenAt),
      type: "event_msg",
      payload: {
        type: "token_count",
        info: {
          last_token_usage: usage(initialTotal, index),
          total_token_usage: usage(initialTotal, index),
          model_context_window: 258400,
        },
        rate_limits: quota(firstTokenAt, index),
      },
    },
    {
      timestamp: iso(new Date(startedAt.getTime() + 4 * 60 * 1000)),
      type: "response_item",
      payload: {
        type: "function_call",
        name: ["exec_command", "apply_patch", "web_search", "view_image"][index % 4],
        namespace: "public-demo",
        call_id: `public-demo-call-${index + 1}`,
        arguments: "not collected",
      },
    },
    {
      timestamp: iso(secondTokenAt),
      type: "event_msg",
      payload: {
        type: "token_count",
        info: {
          last_token_usage: usage(finalTotal - initialTotal, index + 1),
          total_token_usage: usage(finalTotal, index + 1),
          model_context_window: 258400,
        },
        rate_limits: quota(secondTokenAt, index + 1),
      },
    },
  ];
  if (!active) {
    events.push({
      timestamp: iso(new Date(startedAt.getTime() + 11 * 60 * 1000)),
      type: "event_msg",
      payload: {
        type: "task_completed",
        turn_id: turnId,
        duration_ms: 10 * 60 * 1000,
      },
    });
  }

  const rootFile = await writeSession(
    rootId,
    startedAt,
    {
      cwd: `C:\\Synthetic\\Projects\\${project.folder}`,
      thread_source: "user",
    },
    events,
  );
  titleMap.push({
    provider: "codex",
    sessionId: rootId,
    title: `${rootTitles[index % rootTitles.length]} · ${project.name}`,
  });
  tagMap.push({
    provider: "codex",
    sessionId: rootId,
    tags: [
      ["核心", "性能", "发布", "交互", "诊断"][index % 5],
      active ? "进行中" : ["已完成", "复核", "历史"][index % 3],
    ],
  });
  const liveDelta = 18_000 + index * 1_137 + (index % 7) * 503;
  const cumulativeTotal = finalTotal + liveDelta;
  const liveAt = new Date(secondTokenAt.getTime() + 60_000);
  liveTailMap.push({
    provider: "codex",
    sessionId: rootId,
    relativePath: path.relative(root, rootFile),
    live: active,
    expectedDeltaTokens: liveDelta,
    event: {
      timestamp: iso(liveAt),
      type: "event_msg",
      payload: {
        type: "token_count",
        info: {
          last_token_usage: usage(liveDelta, index + 2),
          total_token_usage: usage(cumulativeTotal, index + 2),
          model_context_window: 258400,
        },
        rate_limits: quota(liveAt, index + 2),
      },
    },
  });

  for (let childIndex = 0; childIndex < 2; childIndex += 1) {
    const ordinal = 10_000 + index * 2 + childIndex;
    const childId = uuid(ordinal);
    const childStartedAt = new Date(startedAt.getTime() + (childIndex + 2) * 90_000);
    const role = childIndex === 0 ? "auditor" : "worker";
    await writeSession(
      childId,
      childStartedAt,
      {
        session_id: rootId,
        parent_thread_id: rootId,
        forked_from_id: rootId,
        cwd: `C:\\Synthetic\\Projects\\${project.folder}\\.worktrees\\slice-${index + 1}`,
        thread_source: "subagent",
        source: {
          subagent: {
            thread_spawn: {
              parent_thread_id: rootId,
              depth: 1,
              agent_path: `public-demo/${role}-${index + 1}`,
              agent_nickname: `${role}-${index + 1}`,
              agent_role: role,
            },
          },
        },
      },
      [
        {
          timestamp: iso(new Date(childStartedAt.getTime() + 30_000)),
          type: "turn_context",
          payload: {
            cwd: `C:\\Synthetic\\Projects\\${project.folder}\\.worktrees\\slice-${index + 1}`,
            model: project.model,
            turn_id: `public-demo-child-turn-${ordinal}`,
          },
        },
        {
          timestamp: iso(new Date(childStartedAt.getTime() + 60_000)),
          type: "event_msg",
          payload: {
            type: "sub_agent_activity",
            status: childIndex === 0 ? "waiting" : "completed",
            role,
          },
        },
      ],
    );
    technicalSessions += 1;
  }
}

const manifest = {
  schema: "tokenscope.public-demo/v1",
  anchorDate: requestedAnchor,
  rootSessions: titleMap.length,
  technicalSessions,
  titleMap,
  tagMap,
  liveTailMap,
  expectedExactTokenTotal: liveTailMap
    .reduce((sum, item) => sum + item.expectedDeltaTokens, 0),
};
await writeFile(
  path.join(root, "public-demo-manifest.json"),
  `${JSON.stringify(manifest, null, 2)}\n`,
  "utf8",
);
process.stdout.write(`${JSON.stringify({
  schema: manifest.schema,
  anchorDate: manifest.anchorDate,
  rootSessions: manifest.rootSessions,
  technicalSessions: manifest.technicalSessions,
})}\n`);
