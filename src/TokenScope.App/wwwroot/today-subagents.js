const reasons = {
  role_unverified: "缺少可核的会话角色",
  fork_ambiguous: "分支与子代理身份未分清",
  parent_missing: "缺少完整父任务链",
  parent_conflict: "父任务记录有冲突",
  unpaired: "增量未配到单次响应",
  ambiguous_response: "同一读数对应多条记录",
  amount_mismatch: "增量与配对响应的 Token 不等",
  no_record_model: "响应未记录执行模型",
};
const sections = [
  ["attributed", "已核父任务和响应模型"],
  ["unsplit", "已核子代理中待拆分"],
  ["unverified", "身份未核 · 不计入小计"],
];
const pageSize = 5;
const day = value => new Date(value).toLocaleDateString("zh-CN");
const clock = value => new Date(value).toLocaleTimeString("zh-CN", { hour12: false });

// The range buttons and activity limit belong to the event ranking, not
// this calendar-day ledger. All pages come from a single response.
export function createTodaySubagents({ api, context, escapeHtml, formatInteger }) {
  const fmt = formatInteger;
  const html = escapeHtml;
  let panel, requestKey, revision = 0, page = 0, data, pending, error;

  function comparison(ledger, cached) {
    if (pending) return "正在更新，显示上次明细";
    if (error) return error + "，显示上次明细";
    if (!ledger || !Number.isFinite(ledger.todaySubagentTokens)) return "总览小计尚未读取";
    if (ledger.scope !== data.scope) return "总览统计范围未对齐";
    const label = cached ? "上次总览" : "总览";
    if (ledger.todayFrom !== data.todayFrom || ledger.to !== data.to)
      return `与${label}的统计时段不同`;
    if (ledger.todaySubagentTokens !== data.todaySubagentTokens)
      return `${label}为 ${fmt(ledger.todaySubagentTokens)} Token，同一时段的账本已变化`;
    return `与${label}小计相符`;
  }

  function entry(row) {
    const task = row.taskKey
      ? `${html(row.taskTitle || "父任务")} · ${html(row.taskKey)}` : "父任务未核实";
    const hint = row.modelSource === "model_event" ? "（当时模型事件）"
      : row.modelSource === "turn_evidence" ? "（轮次设置）"
      : row.modelSource === "unallocated_record" ? "（配对响应，未分摊）" : "";
    const model = row.modelId ? html(row.modelId) + hint : "执行模型未知";
    const times = row.firstAt === row.lastAt ? clock(row.firstAt)
      : `${clock(row.firstAt)} 至 ${clock(row.lastAt)}`;
    const calls = Number.isInteger(row.calls) ? `${fmt(row.calls)} 次响应调用`
      : `${fmt(row.records)} 笔增量 · 调用未核实`;
    const why = row.reasons.map(code => reasons[code] || "归属待核").join("；");
    return `<li class="subagent-entry" data-kind="${html(row.status)}">
      <div><strong>${task}</strong><b>${fmt(row.tokens)} Token</b></div>
      <div><span>${model}</span><span>${calls}</span></div>
      <small>记账 ${times} · ${row.status === "unverified" ? "会话" : "子会话"} ${html(row.sessionKey)}</small>
      ${why ? `<small class="subagent-reason">${html(why)}</small>` : ""}
    </li>`;
  }

  function render() {
    if (!data) {
      panel.textContent = error || "正在核对今日子代理用量…";
      return;
    }
    const { ledger, cached } = context();
    const checked = comparison(ledger, cached);
    const rows = sections.flatMap(([status]) => data.rows.filter(row => row.status === status));
    const pages = Math.max(1, Math.ceil(rows.length / pageSize));
    page = Math.min(page, pages - 1);
    const visible = rows.slice(page * pageSize, (page + 1) * pageSize);
    const focus = panel.querySelector("button:focus")?.dataset.tracePage;
    const totals = `已拆分 ${fmt(data.attributedTokens)} + 待拆分 ${fmt(data.unsplitTokens)}`;
    panel.innerHTML = `
      <div class="subagent-day"><strong>今日已核子代理</strong><b>${fmt(data.todaySubagentTokens)} Token</b></div>
      <p>本地 ${day(data.todayFrom)} 00:00 至 ${clock(data.to)} · ${html(checked)}</p>
      <p>${totals} · 另有 ${fmt(data.unverifiedTokens)} Token 身份未核</p>
      ${!rows.length ? "<p>今天还没有已核子代理的精确用量记录。</p>" : ""}
      ${pages > 1 ? `<div class="subagent-pages">
        <button type="button" class="secondary-action" data-trace-page="-1" ${page === 0 ? "disabled" : ""}>上一页</button>
        <span>明细 ${page + 1} / ${pages}</span>
        <button type="button" class="secondary-action" data-trace-page="1" ${page + 1 === pages ? "disabled" : ""}>下一页</button>
      </div>` : ""}
      ${sections.map(([status, heading]) => {
        const group = visible.filter(row => row.status === status);
        return group.length ? `<h4>${heading}</h4><ul>${group.map(entry).join("")}</ul>` : "";
      }).join("")}`;
    if (focus) {
      const next = panel.querySelector(`[data-trace-page="${focus}"]:enabled`)
        || panel.querySelector("[data-trace-page]:enabled");
      next?.focus({ preventScroll: true });
    }
  }

  function changePage(event) {
    const step = event.target.closest("[data-trace-page]")?.dataset.tracePage;
    if (!step) return;
    page += Number(step);
    render();
    panel.parentElement.scrollTop = 0;
  }

  async function sync(target, force = false) {
    const { ledger, stableTitles } = context();
    const currentDay = day(Date.now());
    const asOf = ledger?.scope === "local_all_accounts" && day(ledger.to) === currentDay ? ledger.to : null;
    const key = JSON.stringify([currentDay, asOf, ledger?.todayFrom, ledger?.todaySubagentTokens, stableTitles]);
    if (!force && panel === target && key === requestKey) return;
    if (panel !== target) {
      panel = target;
      panel.addEventListener("click", changePage);
      page = 0;
    }
    if (data && (day(data.to) !== currentDay || stableTitles && !data.stableTitles)) data = null;
    const ticket = ++revision;
    requestKey = key;
    error = null;
    pending = true;
    render();
    try {
      const result = await api("/api/v1/usage/today-subagents" + (asOf ? "?asOf=" + encodeURIComponent(asOf) : ""));
      if (ticket !== revision) return;
      if (result?.scope !== "local_all_accounts" || !Array.isArray(result.rows)
          || !Number.isFinite(result.todaySubagentTokens)) throw new Error("invalid ledger");
      data = { ...result, stableTitles };
    } catch (failure) {
      if (ticket !== revision) return;
      if (failure.name === "AbortError") requestKey = null;
      error = failure.status === 409 ? "已跨本地日，请刷新归属" : "今日子代理明细读取失败，请刷新归属";
    } finally {
      if (ticket === revision) {
        pending = false;
        render();
      }
    }
  }

  return { sync };
}
