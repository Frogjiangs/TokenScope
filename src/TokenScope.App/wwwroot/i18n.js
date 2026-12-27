(() => {
  "use strict";

  const globalObj = typeof window !== "undefined" ? window : globalThis;
  globalObj.__TS_I18N_DICTS = globalObj.__TS_I18N_DICTS || {};

  const STORAGE_KEY = "tokenscope.lang";
  const LANG_EVENT = "tokenscope:langchange";
  const CJK_RE = /[\u4e00-\u9fff]/;
  const CJK_STRICT_PUNCT_RE = /[，。：；！？（）、｜【】《》]/;
  const CJK_OR_PUNCT_RE = /[\u4e00-\u9fff，。：；！？（）、｜【】《》]/;
  const CJK_PUNCT_RE = /[，。：；！？（）、“”‘’｜【】《》]/;
  const TRANSLATABLE_ATTRS = Object.freeze([
    "title",
    "aria-label",
    "placeholder",
    "data-label",
    "data-tooltip",
  ]);
  const OBSERVER_ATTR_FILTER = Object.freeze([
    ...TRANSLATABLE_ATTRS,
    "hidden",
    "data-view",
    "data-ui-variant",
  ]);
  const SKIP_TAGS = new Set([
    "SCRIPT",
    "STYLE",
    "NOSCRIPT",
    "TEMPLATE",
    "TEXTAREA",
    "CODE",
    "PRE",
  ]);
  const SHARD_ORDER = Object.freeze(["core", "providers", "dev"]);
  const MONTH_NAMES = Object.freeze([
    "",
    "Jan",
    "Feb",
    "Mar",
    "Apr",
    "May",
    "Jun",
    "Jul",
    "Aug",
    "Sep",
    "Oct",
    "Nov",
    "Dec",
  ]);
  const WEEKDAY_MAP = Object.freeze({
    一: "Mon",
    二: "Tue",
    三: "Wed",
    四: "Thu",
    五: "Fri",
    六: "Sat",
    日: "Sun",
    天: "Sun",
  });

  // Compact baseline exact dictionary (overridden by shard dicts core/providers/dev).
  const BUILTIN_EXACT = Object.freeze({
    // Navigation & shell
    "总览": "Overview",
    "来源": "Source",
    "导航": "Nav",
    "切换主题": "Toggle theme",
    "显示设置": "Display settings",
    "关闭设置": "Close settings",
    "供应商": "Providers",
    "仪表盘区域": "Dashboard sections",
    "页内导航与视图": "In-page navigation & views",
    "TokenScope · 本机模型用量": "TokenScope · Local Model Usage",
    "TokenScope · 本机模型用量监测": "TokenScope · Local Model Usage Monitor",
    "本机模型用量监测": "Local Model Usage Monitor",
    "TokenScope · 正在读取主题和布局": "TokenScope · Loading theme and layout",
    "TokenScope 设置": "TokenScope Settings",
    "额度速览": "Quota Quick Look",
    "本地时间": "Local time",
    "剩余": "Left",
    "已用": "Used",
    "基础视图": "Basic",
    "高级视图": "Advanced",
    "布局 DIY": "Customize Layout",
    "自动填空": "Auto Pack",
    "布局浏览模式": "Layout view mode",
    "采集连接中": "Connecting",
    "等待总览": "Waiting for overview",
    "来源待确认": "Source pending",
    "容量读取失败": "Capacity read failed",
    "查看本机采集诊断": "View local collector diagnostics",

    // Sections & cards
    "主力模型": "Primary Models",
    "用量": "Usage",
    "额度历史": "Quota History",
    "Token 流": "Token Flow",
    "四家拆解": "Breakdown",
    "四家用量拆解": "4-Provider Usage Breakdown",
    "模型对照": "Model Comparison",
    "模型容量对照": "Model Capacity Comparison",
    "近 48 小时模型实数": "Last 48h Verified Models",
    "Token 用量总览": "Token Usage Overview",
    "额度消耗与重置历史": "Quota Usage & Reset History",
    "近 1 小时 Token 流": "Last 1h Token Flow",
    "近 24 小时额度历史": "Last 24h Quota History",
    "近 48 小时用量": "Last 48h Usage",
    "学校与个人额度": "School & Personal Quotas",
    "Neon 与 Antigravity 额度": "Neon & Antigravity Quotas",
    "Token 用量": "Token Usage",
    "余额预测": "Runway Forecast",
    "模型余额预测": "Model Runway Forecast",
    "实时": "Live",
    "全部模型": "All Models",
    "速度": "Speed",
    "生成速度": "Generation Speed",
    "任务": "Tasks",
    "分析": "Analytics",
    "报表": "Reports",
    "诊断": "Diagnostics",
    "数据诊断": "Data Diagnostics",
    "线路": "Routes",
    "线路用量": "Route Usage",
    "全部线路": "All Routes",
    "模型明细": "Model Details",
    "账户": "Account",
    "额度池": "Quota Pools",
    "模型": "Model",
    "来源核对": "Source Check",
    "本机预算": "Local Budget",
    "近 30 天模型": "Last 30d Models",
    "走势": "Trend",
    "会话": "Sessions",
    "模型与实例": "Models & Instances",
    "数据来源": "Data Sources",
    "官方实时遥测": "Official Live Telemetry",
    "用量与计费明细": "Usage & Billing Details",
    "历史账本对账": "Historical Ledger Reconciliation",
    "使用报表与导出": "Usage Reports & Export",
    "进行中的任务": "Active Tasks",
    "任务与后台活动": "Tasks & Background Activity",
    "Codex 程序资源占用": "Codex Resource Usage",
    "Codex 进程与内存明细": "Codex Processes & Memory",
    "Anthropic 用量总览": "Anthropic Usage Overview",
    "整轮与剩余容量": "Full Cycle & Remaining Capacity",
    "Antigravity 额度": "Antigravity Quotas",
    "已记录 Token": "Recorded Tokens",
    "用量走势": "Usage Trend",
    "Token 用量走势": "Token Usage Trend",
    "原生模型分项": "Native Model Breakdown",

    // Time periods & windows
    "今日": "Today",
    "昨日": "Yesterday",
    "近 7 天": "Last 7d",
    "近 30 天": "Last 30d",
    "近 90 天": "Last 90d",
    "近 180 天": "Last 180d",
    "全部历史": "All Time",
    "全部可用历史": "All Available History",
    "自定义": "Custom",
    "自定义日期": "Custom Range",
    "全部": "All",
    "日": "Day",
    "周": "Week",
    "月": "Month",
    "范围合计": "Range Total",
    "主窗口": "Primary",
    "次窗口": "Secondary",
    "本窗口": "Current Window",
    "刚刚": "Just now",

    // Statuses & badges
    "读取中": "Loading",
    "等待读取": "Waiting",
    "等待数据": "Waiting for data",
    "等待聚合": "Waiting for rollup",
    "连接中": "Connecting",
    "更新中": "Updating",
    "刷新中": "Refreshing",
    "正在初始化": "Initializing",
    "尚未运行": "Not run yet",
    "未知": "Unknown",
    "未记录": "Unrecorded",
    "未设置": "Not set",
    "可选": "Optional",
    "正常": "Healthy",
    "降级": "Degraded",
    "失败": "Failed",
    "更新失败": "Update failed",
    "暂不可用": "Unavailable",
    "精确增量": "Exact Delta",
    "仅精确": "Exact Only",
    "完整（精确 + 估算）": "Full (Exact + Estimated)",
    "系统实时取样": "Live System Sample",
    "本地记录": "Local Record",
    "本机记录": "Local Record",
    "可读取": "Ready",
    "尚无轮次": "No turns yet",
    "未找到本机记录": "Local record not found",
    "读取失败": "Read failed",
    "格式暂不支持": "Unsupported schema",
    "已过重置点": "Past reset",
    "缺重置时刻": "Reset time missing",
    "重置时间未报告": "Reset time unreported",
    "已到重置时间": "Reset due",
    "已重置": "Reset",
    "预览": "Preview",

    // Actions & controls
    "重试": "Retry",
    "筛选": "Filter",
    "清除": "Clear",
    "上一页": "Previous",
    "下一页": "Next",
    "上一段": "Prev",
    "下一段": "Next",
    "取消": "Cancel",
    "保存设置": "Save Settings",
    "应用日期": "Apply Dates",
    "生成报表": "Generate Report",
    "下载 JSON": "Download JSON",
    "下载 CSV": "Download CSV",
    "刷新额度": "Refresh Quota",
    "刷新对账": "Refresh Reconciliation",
    "立即回填一批": "Backfill Batch Now",
    "立即重新扫描": "Rescan Now",
    "查看来源": "View Sources",
    "查看计数来源": "View Count Sources",
    "精确数": "Exact Numbers",
    "按模型": "By Model",
    "按实例": "By Instance",
    "全部渠道": "All Channels",
    "全部本机记录": "All Local Records",
    "跟随桌面账户": "Follow Desktop Account",
    "跟随最近主任务": "Follow Latest Task",
    "不过滤": "No Filter",
    "主任务": "Task",
    "项目": "Project",
    "工具": "Tool",
    "代理": "Agent",
    "状态": "Status",
    "任务名称": "Task Name",
    "真实监测增量": "Observed Delta",
    "上下文占用": "Context Usage",
    "最近活动": "Last Active",
    "数据完整性": "Coverage",
    "周期": "Period",
    "维度": "Dimension",
    "输入": "Input",
    "缓存输入": "Cached Input",
    "输出": "Output",
    "推理输出": "Reasoning Output",
    "总量": "Total",
    "数据覆盖": "Coverage",
    "总 Token": "Total Tokens",
    "时区": "Timezone",
    "轮次": "Turns",
    "渠道": "Channel",
    "范围": "Range",
    "历史范围": "History Range",
    "开始日期": "Start Date",
    "结束日期（含）": "End Date (Incl.)",
    "分组": "Group By",
    "过滤字段": "Filter Field",
    "过滤值": "Filter Value",
    "每页": "Per Page",
    "主题": "Theme",
    "石墨灰": "Graphite",
    "午夜深色": "Midnight",
    "明亮": "Light",
    "色觉友好": "Colorblind Safe",
    "高对比度": "High Contrast",
    "均衡": "Balanced",
    "监测": "Monitoring",
    "学校": "School",
    "个人": "Personal",
    "剩余额度": "Remaining Quota",
    "剩余 %": "Remaining %",
    "来源缺口": "Source Gap",
    "Token 增量": "Token Delta",
    "额度窗口": "Quota Window",
    "本周期已用": "Used This Cycle",
    "近期满额用量": "Recent Full-Cycle Usage",
    "近 48 小时精确用量": "Last 48h Exact Usage",
    "官方窗口": "Official Window",
    "已触顶周期": "Capped Cycles",
    "布局预览": "Layout Preview",
    "停靠": "Dock",
    "退出预览": "Exit Preview",
    "应用混搭": "Apply Mix",
  });

  // Highest-priority canonical exact overrides (275 audited entries from overrides.json
  // with whitespace-padded keys preserved verbatim, plus visual-audit & zero-CJK fixes).
  const OVERRIDE_EXACT = Object.freeze({
    "额度历史": "Quota History",
    "额度池": "Quota Pool",
    "剩余额度": "Remaining Quota",
    "本周期已用": "Used This Cycle",
    "周期": "Cycle",
    "各周期用量": "Usage by Cycle",
    "全部历史": "All Time",
    "全部可用历史": "All Available History",
    "自定义日期": "Custom Dates",
    "读取中": "Loading",
    "读取中…": "Loading…",
    "正在读取…": "Loading…",
    "等待读取": "Waiting to load",
    "正在读取额度观测": "Loading quota observations",
    "容量读取失败": "Capacity read failed",
    "本机缓存读取失败": "Local cache read failed",
    "来源核对": "Source Check",
    "来源缺口": "Source Gap",
    "来源不一致": "Sources disagree",
    "来源已撤回读数": "Source withdrew reading",
    "来源未给重置时刻": "Reset time not provided by source",
    "来源未提供额度窗口": "Source did not provide quota window",
    "等待官方读数": "Awaiting Official Reading",
    "等待读数": "Awaiting Reading",
    "等待官方读数。": "Awaiting official reading.",
    "等待本地日界更新": "Awaiting local day boundary update",
    "新的一天，等新读数": "New day; awaiting new reading",
    "重试额度": "Retry Quota",
    "刷新额度": "Refresh Quota",
    "刷新归属": "Refresh Attribution",
    "刷新内容": "Refresh Content",
    "刷新失败，沿用上次有效快照": "Refresh failed; keeping last valid snapshot",
    "刷新失败，保留同代上次有效数据": "Refresh failed; keeping last valid data from the same generation",
    "按模型": "By Model",
    "全部渠道": "All Channels",
    "全部模型": "All models",
    "全部线路": "All Routes",
    "最近 1 天": "Last 1 Day",
    "近 1 小时": "Last 1 Hour",
    "60 分钟": "60 Minutes",
    "近 7 天": "Last 7 Days",
    "最近 7 天": "Last 7 Days",
    "近 30 天": "Last 30 Days",
    "最近 30 天": "Last 30 Days",
    "近 90 天": "Last 90 Days",
    "最近 90 天": "Last 90 Days",
    "近 48 小时": "Last 48 Hours",
    "近 24 小时": "Last 24 Hours",
    "24 小时": "24 Hours",
    "30 天": "30 Days",
    "最近 180 天": "Last 180 Days",
    "近 24 小时额度历史": "Quota History · Last 24 Hours",
    "近 30 天模型": "Models · Last 30 Days",
    "主窗口": "Main Window",
    "主窗": "Main Window",
    "次窗口": "Secondary Window",
    "周窗": "Weekly",
    "周池": "Weekly Pool",
    " 周池": " Weekly Pool",
    "专属周池": "Dedicated Weekly Pool",
    "模型专属周池": "Model-Scoped Weekly Pool",
    "Opus 周池": "Opus Weekly Pool",
    "Sonnet 周池": "Sonnet Weekly Pool",
    "Cowork 周池": "Cowork Weekly Pool",
    "5 小时池": "5-Hour Pool",
    "5 小时会话池": "5h Session Pool",
    "7 天全模型池": "7d All-Model Pool",
    "7 天 Opus 池": "7-Day Opus Pool",
    "7 天 Sonnet 池": "7-Day Sonnet Pool",
    "7 天 OAuth 应用池": "7-Day OAuth Apps Pool",
    "7 天 Cowork 池": "7-Day Cowork Pool",
    "7 天 Fable 池": "7-Day Fable Pool",
    "7 天专属池": "7-Day Dedicated Pool",
    "7 天额度池": "7-Day Quota Pool",
    "Gemini 额度池": "Gemini Quota Pool",
    "限制池": "Limiting Pool",
    "多池并列": "Multiple Tied Pools",
    "原生剩余额度": "Native Remaining Quota",
    "官方剩余": "Official Remaining",
    "官方额度": "Official Quota",
    "额度剩余": "Quota Remaining",
    "额度池对应": "Quota Pool Mapping",
    "额度池未生效": "Quota Pool Inactive",
    "该池未生效": "Pool Inactive",
    "该池已停用": "Pool Inactive",
    "未生效": "Inactive",
    "实例已停用": "Instance Inactive",
    "实例尚未就绪": "Instance Not Ready",
    "下次重置": "Next reset",
    "重置前": "Before Reset",
    "重置前余": "Before reset, remaining",
    "已过重置": "Reset time passed",
    "已过重置时刻": "Reset time passed",
    "未报告有效期": "Validity not reported",
    "读数已过有效期": "Reading expired",
    "读数不在本轮内": "Reading outside this round",
    "整轮": "Full Round",
    "精确增量": "Exact Delta",
    "真实监测增量": "Actual Monitored Delta",
    "正在换算 Token": "Converting Tokens",
    "换算依据": "Conversion Basis",
    "原生比例 · 未换算 Token": "Native % · Not converted to Tokens",
    "本机观测": "Local Observation",
    "最近观测": "Latest Observation",
    "本机记录": "Local Records",
    "本地记录": "Local Records",
    "数据完整性": "Data Integrity",
    "时间范围": "Time Range",
    "时区": "Time Zone",
    "高对比度": "High Contrast",
    "色觉友好": "Colorblind Friendly",
    "独占内存": "Private Memory",
    "缓存输入": "Cached Input",
    "任务与后台活动": "Tasks & Background Activity",
    "任务名称": "Task Name",
    "上下文占用": "Context Usage",
    "最近活动": "Recent Activity",
    "生成速度": "Generation Speed",
    "内容分析": "Content Analytics",
    "账户未绑定": "Account not linked",
    "账户绑定有歧义": "Ambiguous account binding",
    "正在确认账户": "Confirming account",
    "学校": "School",
    "学校与个人额度": "School & Personal Quotas",
    "完整覆盖": "Complete coverage",
    "已核用量": "Verified Usage",
    "总 Token": "Total Tokens",
    "已记录 Token": "Recorded Tokens",
    "当前余量已撤": "Remaining Quota Withdrawn",
    "余量已撤": "Quota Withdrawn",
    "未取得当前读数": "No current reading",
    "未取得已核记录": "No verified records",
    "未取得已核数": "No Verified Figure",
    "未报告比例": "Percentage not reported",
    "官方比例未报": "Official % not reported",
    "待核对": "Pending check",
    "暂无记录": "No records",
    "无法区分同名额度池": "Cannot distinguish same-named quota pools",
    "存在缺少时间戳的记录，未计入分桶": "Records without timestamps excluded from buckets",
    "无时间记录未计入": "Records without timestamps excluded",
    "必要池缺失或失效": "Required pool missing or inactive",
    "必要池缺失、适用性不明或已失效": "Required pool missing, applicability unclear, or inactive",
    "账户标识冲突": "Account ID conflict",
    "账户短键碰撞": "Account key collision",
    "缺订阅扣量权重": "Missing subscription deduction weights",
    "存在未分 TTL 的缓存写入": "Cache writes without per-entry TTL exist",
    "同池闭合跳变未证实": "Same-pool closure jump unproven",
    "同刻读数冲突，不取任一值": "Same-time readings conflict; neither used",
    "模型与额度池映射尚未证实": "Model-to-pool mapping not yet proven",
    "模型与实例": "Models & Instances",
    "T3 配置格式有误": "T3 config format invalid",
    "T3 尚未获得用量读取权限": "T3 has not been granted usage-read permission",
    "T3 仅提供 60 分钟小时桶，不拆分钟": "T3 provides hourly buckets only (60 min), not per-minute",
    "OpenAI 估算层不可用": "OpenAI estimate layer unavailable",
    "OpenAI 估算差额": "OpenAI estimated delta",
    "接口版本不一致，已保留上一包": "API version mismatch; kept previous packet",
    "同序内容不一致，已保留上一包": "Same-sequence content mismatch; kept previous packet",
    "配置已应用，需重启 Codex": "Configuration applied; restart Codex",
    "清空输入框可取消本机预算。": "Clear the inputs to remove the local budget.",
    "采集在线": "Collector Online",
    "连接中断": "Disconnected",
    "其他与未归属": "Other & Unattributed",
    "旧版兼容来源": "Legacy-Compatible Source",
    "子代理": "Subagents",
    "分钟前": "min ago",
    "低开销历史回填": "Low-Overhead History Backfill",
    "立即回填一批": "Backfill One Batch",
    "记录与覆盖范围": "Records & Coverage",
    "可见任务独立计量": "Visible tasks counted separately",
    "活动主任务": "Active Main Tasks",
    "暂无计时样本": "No timing samples yet",
    "所选范围暂无可验证计时样本。": "No verifiable timing samples in the selected range.",
    "服务返回了未约定的原因（": "Service returned an unexpected reason (",
    "池名待方案 B 读数": "Pool name awaiting Plan B reading",
    "T3 覆盖待核实": "T3 coverage unverified",
    "覆盖待核实": "Coverage unverified",
    "覆盖范围待核": "Coverage unverified",
    "覆盖状态待确认": "Coverage status pending",
    "OpenAI 覆盖状态待确认": "OpenAI coverage status pending",
    "Anthropic 覆盖状态待确认": "Anthropic coverage status pending",
    "Google 覆盖状态待确认": "Google coverage status pending",
    "原生来源覆盖状态待确认": "Native source coverage status pending",
    "原生账本覆盖状态待确认": "Native ledger coverage status pending",
    "T3 覆盖状态待确认": "T3 coverage status pending",
    "读数待核": "Reading Unverified",
    "额度消耗与重置历史": "Quota & Resets",
    "四家拆解表 ↓": "Four-Provider Table ↓",
    "近 48 小时已核 Token": "Verified Tokens · 48h",
    "滚动 Token 消耗窗口": "Rolling Token Windows",
    "实时 Token 增量流图": "Live Token Delta Chart",
    "24 小时官方 Token 旁路": "24h Official Token Stream",
    "历史账本对账": "Ledger Reconciliation",
    "Token 计费去向待核": "Token Billing Unverified",
    "同刻读数冲突": "Same-Time Reading Conflict",
    "同刻观测冲突": "Same-Time Data Conflict",
    "部分用量待核": "Some Usage Unverified",
    "当前额度待核": "Current Quota Unverified",
    "来源重叠待核": "Source Overlap Unverified",
    "今日用量待核": "Today's Usage Unverified",
    "本户用量未核": "Account Usage Unverified",
    "本户快照没有 ": "Account snapshot has no ",
    "本户快照没有": "Account snapshot has no",
    "采集待确认": "Collection Unconfirmed",
    "来源待确认": "Source Unconfirmed",
    "等待账户确认": "Awaiting Account Check",
    "次 · API 等价估算": "calls · est. API value",
    " 次 · API 等价估算 ": " calls · est. API value ",
    "笔 · 其中子代理": "items · incl. subagents",
    " 笔 · 其中子代理 ": " items · incl. subagents ",
    "瓶颈池 · 剩余": "Bottleneck · Remaining",
    "缓存写入 · 未分 TTL": "Cache write · TTL unsplit",
    "近 60 分钟无消耗": "No usage in last 60 min",
    "已有不同读数": "A different reading exists",
    "已配置待确认": "Configured, Unconfirmed",
    "本机周窗·未核": "Local weekly · Unverified",
    "等待异时读数": "Awaiting Cross-Time Data",
    "四家用量拆解": "Four-Provider Breakdown",
    "四家总览状态": "Four-Provider Status",
    "最近活动 · 降序": "Activity · Descending",
    "Codex 程序资源占用": "Codex Resource Usage",
    "Claude 原生额度记录": "Claude Native Quota Log",
    "Codex 配置变更预览": "Codex Config Preview",
    "等待 1 / 5 / 15 / 30 / 60 分钟窗口": "Waiting for minute windows",
    "尚未发现 Codex 进程": "No Codex processes yet",
    "等待会话聚合": "Waiting for aggregation",
    "等待会话聚合。": "Waiting for aggregation.",
    "逐条核对": "Item-by-item check",
    "跨供应商核对": "Cross-Provider Check",
    "后台活动汇总": "Background Activity",
    "实际粒度不符": "Granularity Mismatch",
    "尚无观测快照": "No Observation Snapshot",
    "尚无采集时点": "No Collection Timestamp",
    "未观测 · 不补 0": "Unobserved · no zero-fill",
    "来源缺口 · 不补 0": "Source gap · no zero-fill",
    "已含原生补读": "Incl. native backfill read",
    "，其中原生补读": ", incl. native backfill",
    "Codex CLI 与 OTel 配置": "Codex CLI & OTel Config",
    "T3 仅提供小时桶": "T3: hourly buckets only",
    "Token 序列读取失败：": "Token series read failed:",
    "工作目录识别": "Working Dir Detection",
    "窄屏全宽": "Narrow screens: full width",
    "含保守估算": "With conservative estimate",
    "账户待核对": "Account Pending Check",
    "备份待验证": "Backup Unverified",
    "采集尚未追平": "Collector behind",
    "采集未追平": "Collector behind",
    "采集未追平，已显示部分为已核值": "Collector behind; shown part verified",
    "近 7 天 · 部分覆盖": "Last 7 Days · Partial",
    "近 30 天 · 部分覆盖": "Last 30 Days · Partial",
    "近 90 天 · 部分覆盖": "Last 90 Days · Partial",
    "昨日 · 部分覆盖": "Yesterday · Partial",
    "今日 · 部分覆盖": "Today · Partial",
    "已核 · 部分覆盖": "Verified · Partial",
    "T3 已核 · 部分覆盖": "T3 verified · Partial",
    "本机尚无 Antigravity 读数": "No local Antigravity data yet",
    "本机 T3 未配置 Antigravity。": "Antigravity is not configured in local T3.",
    " · 已用共享周额 ": " · Weekly quota used ",
    " · 占共享周额 ": " · Share of weekly quota ",
    "· 占共享周额": "· Share of weekly quota",
    "· 已用共享周额": "· Weekly quota used",
    " Token 计费去向待核": " Token Billing Unverified",
    "暂缺换算依据": "No conversion basis",
    "等待首笔用量": "Waiting for first usage",
    "尚无历史观测": "No observation history yet",
    "暂无历史观测": "No observation history yet",
    "本窗口无观测": "No observations in window",
    "末报剩余 Token": "Last Reported Remaining",
    "按 Antigravity 原生池查看": "By Antigravity native pool",
    "Token · 当前桶未结束": "Token · bucket unfinished",
    "T3 缓存 · 组内共享": "T3 cache · shared in group",
    "当前余量已撤 ·": "Remaining Quota Withdrawn ·",
    "当前余量已撤 · ": "Remaining Quota Withdrawn · ",
    "Token 缺少适用费率": "No rate for these tokens",
    " Token 缺少适用费率": " No rate for these tokens",
    "1 小时完整 Token 流": "Full Token Flow · 1 Hour",
    "近期满额用量": "Recent Full-Quota Usage",
    "Token 流": "Token Flow",
    "Token 用量总览": "Token Usage Overview",
    "模型余额预测": "Model Balance Forecast",
    "模型容量对照": "Model Capacity Comparison",
    "额度观测明细": "Quota Observation Details",
    "今日占比": "Today's share",
    "预估 API 等值": "Est. API value",
    "预估 API 等价": "Est. API value",
    "仅个人": "Personal only",
    "仅个人号": "Personal only",
    "仅学校": "School only",
    "对应调用缺少速度档，无法核对套餐扣费。": "Missing speed tier on matching calls; plan billing cannot be reconciled.",
    "本机缺口观测": "Local gap observation",
    "间断处不补 0": "No zero-fill across gaps",
    "间断处不补零": "No zero-fill across gaps",
    "悬停或按左右键看详情": "Hover or press Left/Right for details",
    "悬停或按左右键看明细": "Hover or press Left/Right for details",
    "历史日志已扫描": "History logs scanned",
    "历史日志尚未扫完": "History log scan incomplete",
    "校准方式": "Calibration method",
    "5 小时全模型池": "5h All-Model Pool",
    "1m 桶": "1m buckets",
    "1m桶": "1m buckets",
    "1 分钟桶": "1m buckets",
    "已记吞吐": "Recorded throughput",
    "按本池估算": "Estimated from this pool",
    "最新断档": "Latest gap",
    "只显示本地采集后端上报；界面不会探测或执行 Codex CLI。路径、权限错误与 OTel 状态仅在 API 实际提供时显示。": "Shows only local collector backend reports; the UI never probes or executes Codex CLI. Paths, permission errors, and OTel status appear only when provided by the API.",
    "只显示本机采集后端上报；界面不会探测或执行 Codex CLI。路径、权限错误与 OTel 状态仅在 API 实际提供时显示。": "Shows only local collector backend reports; the UI never probes or executes Codex CLI. Paths, permission errors, and OTel status appear only when provided by the API.",
    "只包含版本、布尔设置、来源状态与语义契约；不包含标题、路径、正文或访问令牌。": "Includes only versions, boolean settings, source status, and semantic contracts; excludes titles, paths, message bodies, and access tokens.",
    "按需运行完整数据库完整性检查；展开前不会读取该接口。": "Runs a full database integrity check on demand; this endpoint is not read until expanded.",
    "运行 / 刷新检查": "Run / Refresh Check",
    "数据库修复（始终先演练）": "Database Repair (Dry Run First)",
    "动作": "Action",
    "仅创建验证备份": "Create Verified Backup Only",
    "先执行演练": "Run Dry Run First",
    "先执行安全演练": "Run Dry Run First",
    "经典复制粘贴对称版": "Classic Symmetric Layout",
    "宽屏通栏呼吸主力版": "Widescreen Airy Focus Layout",
    "三厂独立纵柱矩阵版": "Three-Provider Column Matrix",
    "黄金比例焦点联动版": "Golden-Ratio Linked Focus Layout",
    "将执行应用层安全清除并压缩；不承诺底层存储、备份或取证级不可恢复。\n输入 DELETE CONTENT 以继续：": "This will run an application-level purge and vacuum; irrecoverability from underlying storage, backups, or forensics is not guaranteed.\nEnter DELETE CONTENT to continue:",
    "将执行应用层安全清除并压缩；不承诺底层存储、备份或取证级不可恢复。 输入 DELETE CONTENT 以继续：": "This will run an application-level purge and vacuum; irrecoverability from underlying storage, backups, or forensics is not guaranteed. Enter DELETE CONTENT to continue:",
    "保留上次有效记录": "Keeping last valid record",
    "仍为上次的目录": "Still showing last catalog",
    "按全部历史精确 Token 排序": "sorted by all-time exact tokens",
    "不并入 JSONL 总览": "not merged into JSONL overview",
    "不并入 JSONL 总览。": "Not merged into JSONL overview.",
    "查看记录": "View records",
    "上次有效数据": "Last valid data",
    "上次有效": "Last valid",
    "当前请求不可用": "Current request unavailable",
    "余量未知": "Remaining unknown",
    "正在刷新": "Refreshing",
    "分模型 API 等价费": "API-equivalent cost by model",
    "专属池占共享周额": "Dedicated pool share of weekly quota",
    "同池读数": "Same-pool reading",
    "分账户查看": "View by account",
    "各池分开生效，百分比不可相加。": "Each pool applies independently; percentages cannot be summed.",
    "两列、其余已归属和未归属共同构成全机原生用量。": "Both columns, other attributed, and unattributed usage together form machine-wide native usage.",
    "5h 实线、周池虚线、专属池点线": "5h solid, weekly dashed, dedicated dotted",
    "取整条件范围": "Rounding condition range",
    "取样时段": "Sampling period",
    "等新读数": "Awaiting new reading",
    "共享额度，各行不可相加": "Shared quota; rows cannot be summed",
    "本窗观测跨度": "Window observation span",
    "本机未结算": "Local unsettled",
    "付费余额对账": "Paid balance reconciliation",
    "本窗实账": "Window actual ledger",
    "整机精确账": "Machine-wide exact ledger",
    "不含结束时刻": "excluding end time",
    "来源、费率与实账": "Sources, rates & actual ledger",
    "未计入": "Excluded",
    "余量按官方末报": "Remaining based on last official report",
    "余量按官方末报。": "Remaining based on last official report.",
    "5 小时手录供本机核对，原生读数不变。": "5h manual entry for local verification; native readings stay unchanged.",
    "已读部分": "Read portion",
    "仅计已入账部分": "counting only posted entries",
    "仅计已入账部分。": "Counting only posted entries.",
    "Antigravity 调用记录，没有的会话用 T3 轮次": "Antigravity call logs; T3 turns used for missing sessions",
    "+估 仅指 OpenAI，未计入合计": "+est. refers to OpenAI only; excluded from total",
    "仅指 OpenAI，未计入合计": "OpenAI only; excluded from total",
  });

  // High-signal phrase dictionary for Stage 5 longest-match fallback.
  const BUILTIN_PHRASES = Object.freeze({
    "额度消耗与重置历史": "Quota Usage & Reset History",
    "本机模型用量监测": "Local Model Usage Monitor",
    "本机模型用量": "Local Model Usage",
    "官方额度采集": "Official Quota Collector",
    "数据来源深度检查": "Deep Source Check",
    "导出脱敏诊断摘要": "Export Redacted Diagnostic Summary",
    "立即安全清除": "Securely Purge Now",
    "预览配置差异": "Preview Config Diff",
    "确认回滚": "Confirm Rollback",
    "重新预览": "Refresh Preview",
    "安全备份": "Safety Backup",
    "数据库修复": "Database Repair",
    "安全演练": "Dry Run",
    "导出布局": "Export Layout",
    "导入布局": "Import Layout",
    "恢复默认": "Reset Default",
    "模型余额预测": "Model Runway Forecast",
    "模型容量对照": "Model Capacity Comparison",
    "四家用量拆解": "4-Provider Usage Breakdown",
    "Token 用量总览": "Token Usage Overview",
    "用量总览": "Usage Overview",
    "余额预测": "Runway Forecast",
    "额度历史": "Quota History",
    "额度速览": "Quota Quick Look",
    "主力模型": "Primary Models",
    "模型明细": "Model Details",
    "线路用量": "Route Usage",
    "全部线路": "All Routes",
    "全部模型": "All Models",
    "全部历史": "All Time",
    "全部渠道": "All Channels",
    "来源核对": "Source Check",
    "数据来源": "Data Sources",
    "数据诊断": "Data Diagnostics",
    "采集诊断": "Collector Diagnostics",
    "官方遥测": "Official Telemetry",
    "实时遥测": "Live Telemetry",
    "使用报表": "Usage Reports",
    "历史回填": "History Backfill",
    "历史账本": "Historical Ledger",
    "原生账本": "Native Ledger",
    "原生用量": "Native Usage",
    "精确用量": "Exact Usage",
    "精确账本": "Exact Ledger",
    "保守估算": "Conservative Estimate",
    "上下文占用": "Context Usage",
    "会话上下文": "Session Context",
    "输出 Token": "Output Tokens",
    "输入 Token": "Input Tokens",
    "缓存命中": "Cache Hit",
    "缓存写入": "Cache Write",
    "缓存输入": "Cached Input",
    "推理输出": "Reasoning Output",
    "生成速度": "Generation Speed",
    "最近活动": "Last Active",
    "本地时间": "Local time",
    "官方窗口": "Official Window",
    "官方读数": "Official Reading",
    "本机记录": "Local Record",
    "本地记录": "Local Record",
    "本机预算": "Local Budget",
    "本机回环": "Local Loopback",
    "本机换窗": "Local Window Rollover",
    "账户未核实": "Account Unverified",
    "来源缺口": "Source Gap",
    "来源覆盖": "Source Coverage",
    "数据覆盖": "Coverage",
    "数据完整性": "Coverage",
    "剩余容量": "Remaining Capacity",
    "剩余额度": "Remaining Quota",
    "剩余比例": "Remaining %",
    "已用比例": "Used %",
    "重置时刻": "Reset Time",
    "重置时间": "Reset Time",
    "重置记录": "Reset Record",
    "额度重置": "Quota Reset",
    "额度窗口": "Quota Window",
    "额度观测": "Quota Observation",
    "额度池": "Quota Pool",
    "主窗口": "Primary Window",
    "次窗口": "Secondary Window",
    "本周期": "This Cycle",
    "当前窗口": "Current Window",
    "学校账户": "School Account",
    "个人账户": "Personal Account",
    "桌面账户": "Desktop Account",
    "正在读取": "Loading ",
    "正在核对": "Verifying ",
    "正在索引": "Indexing ",
    "正在生成": "Generating ",
    "正在运行": "Running ",
    "正在启动": "Starting",
    "等待读取": "Waiting",
    "等待数据": "Waiting for data",
    "等待读数": "Waiting for reading",
    "等待总览": "Waiting for overview",
    "等待聚合": "Waiting for rollup",
    "暂不可用": "Unavailable",
    "读取失败": "Read failed",
    "更新失败": "Update failed",
    "连接失败": "Connection failed",
    "尚未发现": "Not found: ",
    "尚未收到": "Not received yet: ",
    "尚未运行": "Not run yet",
    "暂无数据": "No data",
    "尚无可展示": "Nothing to show",
    "不补零": "no zero-fill",
    "未报告": "Unreported",
    "未记录": "Unrecorded",
    "未设置": "Not set",
    "未核实": "Unverified",
    "已过重置点": "Past reset",
    "已重置": "Reset",
    "已核": "Verified",
    "已核实": "Verified",
    "已确认": "Confirmed",
    "已归档": "Archived",
    "已停用": "Disabled",
    "已启用": "Enabled",
    "进行中": "Active",
    "后台会话": "Background Sessions",
    "子代理": "Subagents",
    "主进程": "Main Process",
    "子进程": "Child Processes",
    "独占内存": "Private Memory",
    "当前占用": "Current Usage",
    "内存明细": "Memory Details",
    "资源占用": "Resource Usage",
    "系统托盘": "System Tray",
    "仪表盘": "Dashboard",
    "供应商": "Provider",
    "采集器": "Collector",
    "接收器": "Receiver",
    "数据库": "Database",
    "配置文件": "Config File",
    "开始日期": "Start Date",
    "结束日期": "End Date",
    "时间范围": "Time Range",
    "统计周期": "Period",
    "统计范围": "Range",
    "显示设置": "Display Settings",
    "布局预设": "Layout Presets",
    "基础视图": "Basic View",
    "高级视图": "Advanced View",
    "完整视图": "Full View",
    "切换主题": "Toggle Theme",
    "减少动态效果": "Reduce Motion",
    "消息正文": "Message Content",
    "数据治理": "Data Governance",
    "告警阈值": "Alert Threshold",
    "警告阈值": "Warning Threshold",
    "严重阈值": "Critical Threshold",
    "等价美元": "API-equivalent USD",
    "等价成本": "API-equivalent Cost",
    "读取中": "Loading",
    "连接中": "Connecting",
    "更新中": "Updating",
    "刷新中": "Refreshing",
    "总览": "Overview",
    "今日": "Today",
    "昨日": "Yesterday",
    "本周": "This Week",
    "本月": "This Month",
    "全部": "All",
    "明细": "Details",
    "摘要": "Summary",
    "覆盖": "Coverage",
    "观测": "Observed",
    "抓取": "Fetched",
    "核实": "Verified",
    "校准": "Calibrate",
    "手录": "Manual",
    "自动": "Auto",
    "手动": "Manual",
    "精确": "Exact",
    "估算": "Estimated",
    "完整": "Full",
    "剩余": "Remaining",
    "已用": "Used",
    "重置": "Reset",
    "额度": "Quota",
    "用量": "Usage",
    "容量": "Capacity",
    "模型": "Model",
    "账户": "Account",
    "会话": "Session",
    "任务": "Task",
    "项目": "Project",
    "工具": "Tool",
    "代理": "Agent",
    "渠道": "Channel",
    "线路": "Route",
    "来源": "Source",
    "诊断": "Diagnostics",
    "设置": "Settings",
    "状态": "Status",
    "正常": "Healthy",
    "降级": "Degraded",
    "失败": "Failed",
    "未知": "Unknown",
    "历史": "History",
    "走势": "Trend",
    "实时": "Live",
    "速度": "Speed",
    "内存": "Memory",
    "进程": "Process",
    "窗口": "Window",
    "周期": "Cycle",
    "范围": "Range",
    "筛选": "Filter",
    "清除": "Clear",
    "重试": "Retry",
    "刷新": "Refresh",
    "导出": "Export",
    "导入": "Import",
    "备份": "Backup",
    "重建": "Rebuild",
    "回滚": "Rollback",
    "保存": "Save",
    "取消": "Cancel",
    "应用": "Apply",
    "复制": "Copy",
    "预览": "Preview",
    "关闭": "Close",
    "开启": "On",
    "学校": "School",
    "个人": "Personal",
    "输入": "Input",
    "输出": "Output",
    "缓存": "Cache",
    "推理": "Reasoning",
    "总量": "Total",
    "合计": "Total",
    "均值": "Avg",
    "平均": "Avg",
    "最大": "Max",
    "最小": "Min",
    "上限": "Limit",
    "预算": "Budget",
    "轮次": "Turns",
    "消息": "Messages",
    "字符": "Chars",
    "文件": "Files",
    "目录": "Folder",
    "端口": "Port",
    "时区": "Timezone",
    "主题": "Theme",
    "布局": "Layout",
    "卡片": "Card",
    "视图": "View",
    "图表": "Chart",
    "曲线": "Curve",
    "样本": "Samples",
    "读数": "Reading",
    "日志": "Log",
    "计时": "Timing",
    "本地": "Local",
    "本机": "Local",
    "官方": "Official",
    "上次": "Last",
    "最近": "Recent",
    "当前": "Current",
    "活跃": "Active",
    "空闲": "Idle",
    "等待": "Waiting",
    "可用": "Available",
    "不可用": "Unavailable",
    "成功": "Succeeded",
    "警告": "Warning",
    "错误": "Error",
    "说明": "Note",
    "详情": "Details",
    "帮助": "Help",
    "默认": "Default",
    "可选": "Optional",
    "必填": "Required",
    "精确数据": "Exact Data",
    "缓存读": "Cache read",
    "缓存写": "Cache write",
    "今日占比": "Today's share",
    "预估 API 等值": "Est. API value",
    "预估 API 等价": "Est. API value",
    "下次重置": "Next reset",
    "仅个人": "Personal only",
    "仅学校": "School only",
    "本机缺口观测": "Local gap observation",
    "历史日志已扫描": "History logs scanned",
    "历史日志尚未扫完": "History log scan incomplete",
    "校准方式": "Calibration method",
    "已记吞吐": "Recorded throughput",
    "按本池估算": "Estimated from this pool",
    "最新断档": "Latest gap",
    "5 小时会话池": "5h Session Pool",
    "5 小时全模型池": "5h All-Model Pool",
    "7 天全模型池": "7d All-Model Pool",
    "周窗": "Weekly",
    "上次有效数据": "Last valid data",
    "上次有效": "Last valid",
    "正在刷新": "Refreshing",
    "查看记录": "View records",
    "余量未知": "Remaining unknown",
    "已读部分": "Read portion",
    "未计入": "Excluded",
    "等新读数": "Awaiting new reading",
    "本窗观测跨度": "Window observation span",
    "本机未结算": "Local unsettled",
    "付费余额对账": "Paid balance reconciliation",
    "本窗实账": "Window actual ledger",
    "整机精确账": "Machine-wide exact ledger",
    "不含结束时刻": "excluding end time",
    "取整条件范围": "Rounding condition range",
    "取样时段": "Sampling period",
    "分账户查看": "View by account",
    "同池读数": "Same-pool reading",
    "分模型 API 等价费": "API-equivalent cost by model",
    "专属池占共享周额": "Dedicated pool share of weekly quota",
    "保留上次有效记录": "Keeping last valid record",
    "仍为上次的目录": "Still showing last catalog",
    "当前请求不可用": "Current request unavailable",
    "不并入 JSONL 总览": "not merged into JSONL overview",
    "余量按官方末报": "Remaining based on last official report",
    "仅计已入账部分": "counting only posted entries",
    "其他": "Other",
    "无": "None",
  });

  function formatCompactDecimal(value) {
    const rounded = Math.round(value * 100) / 100;
    return rounded.toFixed(2).replace(/\.?0+$/, "");
  }

  function parseGroupedNumber(raw) {
    return parseFloat(String(raw).replace(/,/g, ""));
  }


  // High-priority multi-word & structural patterns that MUST run BEFORE shard patterns
  // and single-char replacements (preventing mid-word splits on 仅/下次/池/桶/点/至/观/周).
  const PRE_PATTERNS = Object.freeze([
    // Visual-audit multi-word & compound inline patterns
    [/5\s*小时会话池/g, "5h Session Pool"],
    [/5\s*小时全模型池/g, "5h All-Model Pool"],
    [/7\s*天全模型池/g, "7d All-Model Pool"],
    [/(\d+[hd])\s*会话池/gi, "$1 Session Pool"],
    [/(\d+[hd])\s*全模型池/gi, "$1 All-Model Pool"],
    [/5h\s*Sessions\s*池/gi, "5h Session Pool"],
    [/7d\s*All\s*models\s*池/gi, "7d All-Model Pool"],
    [/本机\s*5\s*小时窗(?!口)/g, "Local 5h Window"],
    [/5\s*小时窗(?!口)/g, "5h Window"],
    [/5h\s*窗(?!口)/g, "5h Window"],
    [/今日占比(?=\s|$|[\d%—·，；。])/g, "Today's share"],
    [/预估\s*API\s*(?:等[值价]|价值)\s*余\s*/g, "Est. API value left "],
    [/预估\s*API\s*等[值价]/g, "Est. API value"],
    [/下次重置/g, "Next reset"],
    [/仅个人号/g, "Personal only"],
    [/仅个人(?=[\s·，；。|]|$)/g, "Personal only"],
    [/仅学校(?=[\s·，；。|]|$)/g, "School only"],
    [/(\d[\d,]*)\s*条线路/g, "$1 routes"],
    [/对应调用缺少速度档[，,]\s*无法核对套餐扣费[.。]?/g, "Missing speed tier on matching calls; plan billing cannot be reconciled."],
    [/对应\s*Calls\s*缺少\s*Speed\s*档[，,]\s*(?:None|无)法\s*Reconcile\s*套餐扣费[.。]?/gi, "Missing speed tier on matching calls; plan billing cannot be reconciled."],
    [/(\d[\d,]*)\s*次账户确认重置/g, (_, n) => (n === "1" ? "1 account-confirmed reset" : `${n} account-confirmed resets`)],
    [/(\d[\d,]*)\s*个?补充观测/g, (_, n) => (n === "1" ? "1 supplemental observation" : `${n} supplemental observations`)],
    [/本机缺口观测/g, "Local gap observation"],
    [/间断处不补[零0]/g, "No zero-fill across gaps"],
    [/悬停或按左右键看(?:详情|明细)/g, "Hover or press Left/Right for details"],
    [/历史日志已扫描/g, "History logs scanned"],
    [/历史日志尚未扫完/g, "History log scan incomplete"],
    [/(\d[\d,]*)\s*个?时间段有记录/g, "$1 active buckets"],
    [/校准方式/g, "Calibration method"],
    [/(\d[\d,]*)\s*条池线/g, (_, n) => (n === "1" ? "1 pool line" : `${n} pool lines`)],
    [/(\d+(?:\.\d+)?\s*[smhd](?:\s*\/\s*\d+(?:\.\d+)?\s*[smhd])*)\s*桶/gi, "$1 buckets"],
    [/(\d+(?:\.\d+)?)\s*分钟桶/g, "$1m buckets"],
    [/(\d[\d,]*)\s*个?时间桶/g, "$1 buckets"],
    [/(?:已接入|已连|连接)\s*(\d[\d,]*)\s*个?对话目录/g, "$1 transcript folders connected"],
    [/已记吞吐/g, "Recorded throughput"],
    [/按本池估算/g, "Estimated from this pool"],
    [/7\s*天周窗/g, "7d Weekly"],
    [/周窗口/g, "Weekly Window"],
    [/(?<=\S\s*)周窗/g, " Weekly"],
    [/^周窗(?=[\s·]|$)/g, "Weekly"],
    [/\b(Fable|Opus|Sonnet|Haiku|Gemini|Codex)\s+周(?![\u4e00-\u9fff])/gi, "$1 Weekly"],
    [/降\s*([0-9]+(?:\.[0-9]+)?)\s*(?:点|pts)/gi, "-$1 pts"],
    [/升\s*([0-9]+(?:\.[0-9]+)?)\s*(?:点|pts)/gi, "+$1 pts"],
    [/最新断档/g, "Latest gap"],
    [/(\d[\d,]*)\s*个?检查点文件完成/g, "$1 checkpoint files done"],
    [/检查完成[:：]\s*([^；;]+?)\s*[；;]\s*未执行任何修复[.。]?/g, "Check complete: $1; no repair performed."],
    [/(?:共记录|记录了)\s*(\d[\d,]*)\s*[个次]有退避或恢复历史的路径操作/g, "$1 path operations with backoff or recovery history"],
    [/数据库修复[（(]始终先演练[）)]/g, "Database Repair (Dry Run First)"],
    [/仅创建验证备份/g, "Create Verified Backup Only"],
    [/先执行(?:安全)?演练/g, "Run Dry Run First"],

    // Live Chrome DOM & backend API patterns (overview/anthropic/openai/google/settings)
    [/周池\s*(\d[\d,]*)\s*次重置/g, (_, n) => (n === "1" ? "Weekly pool 1 reset" : `Weekly pool ${n} resets`)],
    [/5\s*小时池\s*(\d[\d,]*)\s*次重置/g, (_, n) => (n === "1" ? "5h pool 1 reset" : `5h pool ${n} resets`)],
    [/(\d[\d,]*)\s*个?样本/g, (_, n) => (n === "1" ? "1 sample" : `${n} samples`)],
    [/整池按此模型折算\s*·\s*二选一[，,]\s*不可相加/g, "Entire pool converted using this model · Mutually exclusive, cannot be summed"],
    [/整池按此模型折算/g, "Entire pool converted using this model"],
    [/同户\s*Opus\s*与\s*Fable\s*同池替代[，,]\s*不可相加/g, "Opus & Fable share the same pool on this account, cannot be summed"],
    [/同池替代[，,]\s*不可相加/g, "Same-pool alternatives, cannot be summed"],
    [/二选一[，,]\s*不可相加/g, "Mutually exclusive, cannot be summed"],
    [/各池分开生效[，,]\s*百分比不可相加[.。]?/g, "Each pool applies independently; percentages cannot be summed."],
    [/共享额度[，,]\s*各行不可相加/g, "Shared quota; rows cannot be summed"],
    [/整组共用一个池/g, "Entire group shares one pool"],
    [/不可相加/g, "cannot be summed"],
    [/原生比例/g, "Native %"],
    [/仅官方比例/g, "Official % only"],
    [/整轮\s*约\s*/g, "Full round ~"],
    [/满额\s*约\s*/g, "Full round ~"],
    [/(?:最近|过去|近)\s*(\d+)\s*小时/g, "Last $1h"],
    [/(?:最近|过去|近)\s*(\d+)\s*分钟/g, "Last $1m"],
    [/每\s*(\d+)\s*分钟\s*的原生\s*Token\s*用量/g, "Native token usage per $1 min"],
    [/每\s*(\d+)\s*小时\s*的原生\s*Token\s*用量/g, "Native token usage per $1h"],
    [/每\s*(\d+)\s*分钟/g, "per $1 min"],
    [/本地今日精确用量中[，,]\s*子代理共\s*([0-9.,]+\s*[KMB万亿]?\s*Token)/gi, "Of today's local exact usage, subagents account for $1"],
    [/套餐\s*未上报\s*单位/g, "Plan units not reported"],
    [/套餐\s*([^\s·]+)\s*单位/g, "Plan $1 units"],
    [/按付费价折合\s*/g, "Converted at paid rate "],
    [/已应用\s*(\d[\d,]*)\s*天保留策略并逻辑移除到期内容[；;]\s*安全清除与压缩仅在手动清除时执行[.。]?/g, "Applied $1d retention policy and logically removed expired items; secure purge and compaction run only on manual clear."],
    [/(\d[\d,]*)\s*段未计量/g, "$1 segments unmetered"],
    [/(\d[\d,]*)\s*组斜率/g, "$1 slope pairs"],
    [/(\d[\d,]*)\s*项其他不可见活动/g, "$1 other hidden activities"],
    [/(\d[\d,]*)\s*笔(?![\u4e00-\u9fff])/g, "$1 items"],
    [/内容索引有\s*(\d[\d,]*)\s*条记录[.。]?/g, "Content index has $1 records. "],
    [/子代理和分支活动的\s*Token\s*已归入所属任务/g, "Tokens from subagents and branch activity are attributed to their owning task"],
    [/未覆盖区间不以\s*0\s*代替[.。]?/g, "Uncovered intervals are not replaced with 0."],
    [/缺少单次调用的池归属与扣费时刻/g, "Per-call pool attribution and settlement time missing"],
    [/含原生索引的周占比(?:暂)?不可用/g, "Weekly shares with native index unavailable"],
    [/当前可见的正式命名\s*Codex\s*任务/g, "Codex tasks currently visible with a formal name"],
    [/左右键逐点[，,]\s*上下键切换系列[，,]\s*Home\/End\s*到首尾[，,]\s*Esc\s*退出/g, "Left/Right to step points, Up/Down to switch series, Home/End for ends, Esc to exit"],
    [/左右键逐点[，,]\s*上下键换线[，,]\s*PageUp\/PageDown\s*跳\s*10\s*个[，,]\s*Home\/End\s*到首尾[，,]\s*Esc\s*恢复摘要/g, "Left/Right to step points, Up/Down to switch lines, PageUp/PageDown jump 10, Home/End for ends, Esc to restore summary"],
    [/左右键逐点[，,]\s*Esc\s*恢复摘要/g, "Left/Right to step points, Esc to restore summary"],
    [/左右方向键查看各时间段[.。]?/g, "Use Left/Right arrow keys to inspect periods."],
    [/其中\s*T3\s*记录到的/g, "recorded by T3"],
    [/总览\s*·\s*四家\s*·\s*TokenScope/g, "Overview · Four Providers · TokenScope"],
    [/(?<!占)四家(?=[\s·]|$)/g, "Four Providers"],
    [/官方变化\s*([0-9]+(?:\.[0-9]+)?)\s*个?百分点/g, "Official delta $1 pp"],
    [/已用变化\s*([0-9]+(?:\.[0-9]+)?)\s*个?百分点/g, "Used delta $1 pp"],
    [/仅观测到区间增量\s*([0-9]+(?:\.[0-9]+)?)\s*个?百分点/g, "Only observed interval delta of $1 pp"],
    [/实测\s*([0-9]+(?:\.[0-9]+)?)\s*个?百分点\/h/g, "Measured $1 pp/h"],
    [/([0-9]+(?:\.[0-9]+)?)\s*个?百分点/g, "$1 pp"],
    [/实线为记录起点[，,]\s*虚线为推算起点/g, "Solid: recorded start; dashed: inferred start"],
    [/已核对账户与额度池/g, "Verified accounts & quota pools"],
    [/T3\s*未提供回合发生时的计费账户关联[，,]\s*只能核对全机交集[.。]?/g, "T3 does not provide per-turn billing account attribution; only machine-wide intersection can be reconciled."],
    [/按每个额度池的官方读数分别计算[.。]\s*未提供套餐额度与\s*Token\s*的兑换率[，,]\s*API\s*等价美元只用于记账[.。]?/g, "Calculated per quota pool from official readings. Plan-to-token conversion rates are not provided; API-equivalent USD is for accounting only. "],
    [/按消息核对/g, "Reconciled by message"],
    [/含今天/g, "incl. today"],
    [/含子代理\s*([^\s)，,]+)\s*Token/g, "incl. $1 subagent tokens"],
    [/其中\s*(\d[\d,]*)\s*轮缺少用量/g, "incl. $1 turns missing usage"],
    [/(\d[\d,]*)\s*轮部分记录/g, "$1 turns partially recorded"],
    [/快照已更新/g, "Snapshot updated"],
    [/套餐额度/g, "Plan quota"],
    [/(\d[\d,]*)\s*个?已归档对话/g, "$1 archived conversations"],
    [/本机今日精确用量中[，,]\s*子代理合计\s*([^\s，,]+)\s*Token/g, "In today's local exact usage, subagents total $1 tokens"],
    [/无异时读数对/g, "No cross-time reading pairs"],
    [/([\d,KMB.]+)\s*个?消耗段/g, "$1 usage segments"],
    [/([\d,KMB.]+)\s*个?数据缺口/g, "$1 data gaps"],
    [/未运行或记录无法核实的时段/g, "periods while stopped or unverified"],
    [/第\s*(\d[\d,]*)\s*\/\s*(\d[\d,]*)\s*页/g, "Page $1 / $2"],
    [/近\s*(\d+)\s*小时没有该会话的上下文读数[.。]?/g, "No context readings for this session in the last $1h."],
    [/请选择要查看上下文的会话[.。]?/g, "Select a session to view context."],
    [/多账户[:：]\s*无账户证据的调用不归入所选账户[.。]?/g, "Multi-account: calls without account proof are not attributed to the selected account. "],
    [/官方读数上涨时未见本机调用[，,]\s*可能有其他共享消耗或本机漏采[.。]?/g, "Official readings rose without local calls; there may be other shared usage or missed local capture."],
    [/未读到同账户[、,]\s*同窗的余额观测[.。]?/g, "No same-account, same-window balance observation found."],
    [/[“"]项目[”"]是任务实际工作的文件夹或\s*Git\s*仓库[，,]\s*不是任务名称[.。]?/g, '"Project" is the folder or Git repository where the task actually ran, not the task name. '],
    [/日界按\s*(\S+)\s*当地零点[，,]\s*时刻按本地时间显示[.。]?/g, "Day boundary at $1 midnight; timestamps shown in local time."],
    [/保留任务尚未运行[.。]?/g, "Retention task not run yet."],
    [/保留任务失败[:：]\s*(.+?)[.。]?/g, "Retention task failed: $1."],
    [/T3\s*夹具/g, "T3 Fixture"],
    [/夹具模式/g, "Fixture Mode"],
    [/截至\s*([\d/:.-]+(?:\s+[\d:]+)?)/g, "As of $1"],
    [/观测\s*([\d/:.-]+(?:\s+[\d:]+)?)/g, "Observed $1"],

    // Full-corpus structural & dynamic templates across all 36+ wwwroot files
    [/^重置前余\s*([<>]?\d+(?:\.\d+)?%)$/g, "Before reset, remaining $1"],
    [/重置前余\s*([<>]?\d+(?:\.\d+)?%)/g, "Before reset, remaining $1"],
    [/^数据库精确数据覆盖[:：]\s*(.+?)\s+至\s+(.+)$/, "Exact database coverage: $1 to $2"],
    [/^精确观测截至\s+(.+)$/, "Exact observations through $1"],
    [/^汇总窗口从\s+(.+?)\s+至今$/, "Summary window from $1 to now"],
    [/^(.+?)\s*的读数$/, "$1 reading"],
    [/^(.+?)真实监测增量按任务项目归因$/, "$1 actual monitored delta attributed by task project"],
    [/^(.+?)真实监测增量按任务模型归因$/, "$1 actual monitored delta attributed by task model"],
    [/^真实监测增量按任务项目归因$/, "Actual monitored delta attributed by task project"],
    [/^真实监测增量按任务模型归因$/, "Actual monitored delta attributed by task model"],
    [/^按(.+?)精确\s*Token\s*排序$/, "sorted by $1 exact tokens"],
    [/缓存读\s+(\S+)/g, "Cache read $1"],
    [/缓存写\s+(\S+)/g, "Cache write $1"],
    [/^每桶\s+(.+)$/, "Per bucket $1"],
    [/^请求\s+(.+?)\s*秒[，,]\s*服务端保留下采样$/, "requested $1s, server kept downsampling"],
    [/^刻度\s+0\s+至\s+(.+)$/, "Scale 0 to $1"],
    [/^以下为上一会话的读数[:：]\s*(.+)$/, "Showing reading from previous session: $1"],
    [/^(\d[\d,]*)\s*次\s*(.+?)\s*[（(]已聚合[）)]$/, "$1× $2 (aggregated)"],
    [/^检出区间\s+(.+?)\s+至\s+(.+)$/, "Detected window $1 to $2"],
    [/^([\d,KMB.]+)\s*个展示点$/, "$1 display points"],
    [/^缺口内另有\s+([\d,KMB.]+)\s*个本机观测点$/, "$1 more local observation points inside gap"],
    [/^上次成功缓存\s+(.+)$/, "Last cached success $1"],
    [/^已核记录(.*)$/, "Verified records$1"],
    [/^(.+?)\s+各池分开生效[，,]\s*百分比不可相加[.。]?$/, "$1 Each pool applies independently; percentages cannot be summed."],
    [/^(\d[\d,]*)\s*条观测序列$/, "$1 observation series"],
    [/^按本期标准档[，,]\s*每百万\s*Token\s+(.+?)\s*个套餐单位$/, "At current standard tier, $1 plan units per 1M tokens"],
    [/^每百万\s*Token\s*的\s*API\s*等值\s+(.+)$/, "API-equivalent $1 per 1M tokens"],
    [/^整轮等值\s+(.+)$/, "Full-round equivalent $1"],
    [/^(.+?)\s+约\s+(.+?)\s*Token[，,]\s*查看精确值与计费依据$/, "$1 ~$2 tokens; view exact values & billing basis"],
    [/^实测\s+(.+?)\s*个百分点\/h$/, "Measured $1 pp/h"],
    [/^官读净扣减\s+(.+?)\s*credits$/, "Official net deduction $1 credits"],
    [/^(.+?)\s*次升[、,]\s*(.+?)\s*次降$/, "$1 increases, $2 decreases"],
    [/^本机调用按付费价卡\s+(.+?)\s*credits$/, "Local calls at paid rate card $1 credits"],
    [/^(.+?)\s*个来源$/, "$1 sources"],
    [/^(.+?)\s*项费率(.*)$/, "$1 rates$2"],
    [/^含\s+(.+)$/, "incl. $1"],
    [/^另有\s+(.+?)\s*笔本机记录待核对[，,]\s*未再次扣减[.。]?$/, "$1 additional local records pending check; not deducted again."],
    [/^全机未归属\s+(.+?)\s*Token[，,]\s*另列不计入[.。]?$/, "Machine-wide unattributed $1 tokens, listed separately and excluded."],
    [/^截至\s+(.+?)\s*[，,]\s*仅计已入账部分[.。]?$/, "As of $1, counting only posted entries."],
    [/^每\s+(.+?)\s*的原生\s*Token\s*用量$/, "Native token usage per $1"],
    [/^(.+?)\s+扫描完成[:：]\s*从头核对\s+(.+?)\s*个记录文件[、,]\s*(.+?)\s*MB[，,]\s*用时\s+(.+?)\s*秒$/, "$1 scan complete: verified $2 log files ($3 MB) from scratch in $4s"],
    [/^扫描失败[:：]\s*(.+)$/, "Scan failed: $1"],
    [/^记录读数失败[:：]\s*(.+)$/, "Failed to record reading: $1"],
    [/^已记录\s+(.+?)[，,]\s*可与原生读数核对[.。]?$/, "Recorded $1; ready to reconcile with native readings."],
    [/^与(.+?)的统计时段不同$/, "Covers a different period from $1"],
    [/^(.+?)为\s+(.+?)\s*Token[，,]\s*同一时段的账本已变化$/, "$1 is $2 tokens; the ledger for the same period has changed"],
    [/^与(.+?)小计相符$/, "Matches $1 subtotal"],
    [/^观测\s*([\s\S]+)$/, "Observed $1"],
    [/^其中子代理至少\s+(.+)$/, "Incl. at least $1 from subagents"],
    [/^(\d[\d,]*)\s*个模型未报告$/, "$1 models unreported"],
    [/^(.+?)原生额度池\s*·\s*点按池条在额度图中只看(.+?)[，,]\s*再点恢复全部$/, "$1 native quota pool · Click a bar to filter chart to $2, click again to reset"],
    [/^合计是\s+(.+?)[，,]\s*各模型等新读数$/, "Total is $1; models awaiting new readings"],
    [/^约\s+(.+?)×\s*扣量$/, "~$1× deduction weight"],
    [/^(\d+(?:\.\d+)?)\s*小时手录供本机核对[，,]\s*原生读数不变[.。]?$/, "$1h manual entry for local verification; native readings stay unchanged."],
    [/未补零[、,]\s*未跨越拟合/g, "not zero-filled, no bridge across gap"],
    [/未补零/g, "not zero-filled"],
    [/未跨越拟合/g, "no bridge across gap"],
    [/等新读数/g, "Awaiting new reading"],
    [/\+估\s+/g, "+est. "],
    [/仅指\s+OpenAI/g, "OpenAI only"],
    [/[不未]计入合计/g, "excluded from total"],
    [/^按\s+(.+)$/, "by $1"],
    [/^余\s+([^%]+)$/, "$1 left"],
    [/^剩\s+([^%]+)$/, "$1 left"],
    [/^·\s*(.+?)\s+轮$/, "· $1 turns"],
    [/^(\S+?)\s*至\s*(\S+?)$/, "$1 to $2"],
    [/^截至\s+(.+)$/, "As of $1"],
  ]);

  // Built-in core fallback regex patterns (applied AFTER shard patterns).
  const BUILTIN_PATTERNS = Object.freeze([
    // Compact Chinese number units: 亿 -> M (×100; >= 10亿 -> B), 万 -> K (×10; >= 100万 -> M)
    [
      /([-+−]?)(\d[\d,]*(?:\.\d+)?)\s*亿(?=\s*([\u4e00-\u9fffA-Za-z])?)/g,
      (_, sign, raw, nextChar) => {
        const n = parseGroupedNumber(raw);
        if (!Number.isFinite(n)) return _;
        const out = n >= 10
          ? `${sign}${formatCompactDecimal(n / 10)}B`
          : `${sign}${formatCompactDecimal(n * 100)}M`;
        return nextChar && CJK_RE.test(nextChar) ? `${out} ` : out;
      },
    ],
    [
      /([-+−]?)(\d[\d,]*(?:\.\d+)?)\s*万(?=\s*([\u4e00-\u9fffA-Za-z])?)/g,
      (_, sign, raw, nextChar) => {
        const n = parseGroupedNumber(raw);
        if (!Number.isFinite(n)) return _;
        const out = n >= 100
          ? `${sign}${formatCompactDecimal(n / 100)}M`
          : `${sign}${formatCompactDecimal(n * 10)}K`;
        return nextChar && CJK_RE.test(nextChar) ? `${out} ` : out;
      },
    ],

    // Quota & status prefixes (most specific first)
    [/重置前余\s*([<>]?\d+(?:\.\d+)?%)/g, "$1 left before reset"],
    [/重置前已用\s*([<>]?\d+(?:\.\d+)?%)/g, "$1 used before reset"],
    [/剩余\s*([<>]?\d+(?:\.\d+)?%)/g, "$1 left"],
    [/([<>]?\d+(?:\.\d+)?%)\s*剩余/g, "$1 left"],
    [/余\s*([<>]?\d+(?:\.\d+)?%)/g, "$1 left"],
    [/已用\s*([<>]?\d+(?:\.\d+)?%)/g, "$1 used"],
    [/([<>]?\d+(?:\.\d+)?%)\s*已用/g, "$1 used"],
    [/上次\s*([<>]?\d+(?:\.\d+)?%)/g, "Last $1"],
    [/上次\s+(\d{1,2}:\d{2}(?::\d{2})?)/g, "Last $1"],
    [/上次成功\s+(\S+)/g, "Last ok $1"],
    [/上次核实于\s+(\S+)/g, "Last verified $1"],
    [/读取于\s+(\S+)/g, "Read at $1"],
    [/观测\s+(\d{1,2}[:/]\d{2}(?::\d{2})?)/g, "Observed $1"],
    [/抓取\s+(\d{1,2}[:/]\d{2}(?::\d{2})?)/g, "Fetched $1"],
    [/截至\s+(\S+)/g, "As of $1"],

    // Reset phrases with countdowns (must run before generic "...后" rules)
    [/(\d+)\s*天\s*(\d+)\s*小时后重置/g, "$1d $2h until reset"],
    [/(\d+)\s*小时\s*(\d+)\s*分(?:钟)?后重置/g, "$1h $2m until reset"],
    [/(\d+)\s*天后重置/g, "$1d until reset"],
    [/(\d+)\s*小时后重置/g, "$1h until reset"],
    [/(\d+)\s*分(?:钟)?后重置/g, "$1m until reset"],
    [/(\d+)\s*秒后重置/g, "$1s until reset"],
    [/重置于\s*/g, "Resets at "],
    [/\s*后重置/g, " until reset"],
    [/重置\s+(\d{1,2}[:/-]\d{1,2}[^\s·，；。]*)/g, "Resets $1"],

    // Dates & weekdays
    [
      /(\d{4})\s*年\s*(\d{1,2})\s*月\s*(\d{1,2})\s*日/g,
      (m, y, mo, d) => {
        const month = MONTH_NAMES[Number(mo)];
        return month ? `${month} ${Number(d)}, ${y}` : m;
      },
    ],
    [
      /(\d{1,2})\s*月\s*(\d{1,2})\s*日/g,
      (m, mo, d) => {
        const month = MONTH_NAMES[Number(mo)];
        return month ? `${month} ${Number(d)}` : m;
      },
    ],
    [
      /(?:星期|周)([一二三四五六日天])/g,
      (m, ch) => WEEKDAY_MAP[ch] || m,
    ],

    // Relative time & compound durations
    [/(\d+)\s*天\s*(\d+)\s*小时后/g, "in $1d $2h"],
    [/(\d+)\s*小时\s*(\d+)\s*分(?:钟)?后/g, "in $1h $2m"],
    [/(\d+)\s*天\s*(\d+)\s*小时/g, "$1d $2h"],
    [/(\d+)\s*小时\s*(\d+)\s*分(?:钟)?/g, "$1h $2m"],
    [/(\d+)\s*分钟前/g, "$1m ago"],
    [/(\d+)\s*小时前/g, "$1h ago"],
    [/(\d+)\s*秒前/g, "$1s ago"],
    [/(\d+)\s*天前/g, "$1d ago"],
    [/(\d+)\s*分钟后/g, "in $1m"],
    [/(\d+)\s*小时后/g, "in $1h"],
    [/(\d+)\s*秒后/g, "in $1s"],
    [/(\d+)\s*天后/g, "in $1d"],
    [/刚刚/g, "Just now"],

    // Rolling windows & rates
    [/(?:最近|过去|近)\s*(\d+)\s*天/g, "Last $1d"],
    [/(?:最近|过去|近)\s*(\d+)\s*小时/g, "Last $1h"],
    [/(?:最近|过去|近)\s*(\d+)\s*分钟/g, "Last $1m"],
    [/(\d+(?:\.\d+)?)\s*小时池/g, "$1h Pool"],
    [/(\d+(?:\.\d+)?)\s*天池/g, "$1d Pool"],
    [/(\d+(?:\.\d+)?)\s*小时\/点/g, "$1h/pt"],
    [/(\d+(?:\.\d+)?)\s*分钟\/点/g, "$1m/pt"],
    [/Token\/(\d+)\s*分钟/gi, "Tokens/$1m"],
    [/Token\/分(?:钟)?/gi, "Tokens/min"],
    [/\/\s*分钟/g, "/min"],
    [/(\d+(?:\.\d+)?)\s*小时/g, "$1h"],
    [/(\d+(?:\.\d+)?)\s*天/g, "$1d"],
    [/(\d+(?:\.\d+)?)\s*分钟/g, "$1m"],
    [/(\d+(?:\.\d+)?)\s*秒/g, "$1s"],

    // Common counts & telemetry templates
    [/连续\s*(\d+)\s*次失败/g, "$1 consecutive failures"],
    [/覆盖\s*(\d+(?:\.\d+)?)\s*m\b/g, "Covers $1m"],
    [/覆盖\s*(\d+(?:\.\d+)?)\s*h\b/g, "Covers $1h"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*个读数/g, "$1 readings"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*个文件/g, "$1 files"],
    [/最多\s*([0-9.,]+[KMB]?)\s*行/g, "up to $1 rows"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*行/g, "$1 lines"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*轮(?![\u4e00-\u9fff])/g, "$1 turns"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*条(?![\u4e00-\u9fff])/g, "$1 items"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*项(?![\u4e00-\u9fff])/g, "$1 items"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*个/g, "$1"],
    [/(\d[\d,]*(?:\.\d+)?[KMB]?)\s*次(?![\u4e00-\u9fff])/g, "$1×"],
  ]);

  function isRegExp(value) {
    return value instanceof RegExp || Object.prototype.toString.call(value) === "[object RegExp]";
  }

  function escapeRegExp(str) {
    return str.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  }

  function normalizeLang(value) {
    if (typeof value !== "string") return null;
    const lower = value.trim().toLowerCase();
    if (!lower) return null;
    if (lower === "en" || lower.startsWith("en-") || lower.startsWith("en_")) return "en";
    if (lower === "zh" || lower.startsWith("zh-") || lower.startsWith("zh_")) return "zh";
    return null;
  }

  // Compiled dictionary cache with object-id + size fingerprint invalidation.
  let compiledDict = null;
  let compiledFingerprint = "";
  let nextObjId = 1;
  const objIds = new WeakMap();
  const translationCache = new Map();
  const MAX_CACHE_ENTRIES = 8192;

  function objectId(obj) {
    if (!obj || typeof obj !== "object") return 0;
    let id = objIds.get(obj);
    if (!id) {
      id = nextObjId++;
      objIds.set(obj, id);
    }
    return id;
  }

  function computeDictFingerprint(dicts) {
    if (!dicts || typeof dicts !== "object") return "";
    const keys = Object.keys(dicts).sort();
    const parts = [String(objectId(dicts))];
    for (const k of keys) {
      const shard = dicts[k];
      if (!shard || typeof shard !== "object") continue;
      const exactCount = shard.exact && typeof shard.exact === "object"
        ? Object.keys(shard.exact).length
        : 0;
      const patCount = Array.isArray(shard.patterns) ? shard.patterns.length : 0;
      parts.push(
        `${k}#${objectId(shard)}:${objectId(shard.exact)}/${exactCount}:${objectId(shard.patterns)}/${patCount}`,
      );
    }
    return parts.join("|");
  }

  function getCompiledDict() {
    const dicts = globalObj.__TS_I18N_DICTS || {};
    const fp = computeDictFingerprint(dicts);
    if (compiledDict && fp === compiledFingerprint) return compiledDict;

    const exact = Object.create(null);
    for (const [k, v] of Object.entries(BUILTIN_EXACT)) {
      exact[k] = v;
    }

    const patterns = [];
    const seenShards = new Set();
    const orderedKeys = [
      ...SHARD_ORDER.filter(k => Object.prototype.hasOwnProperty.call(dicts, k)),
      ...Object.keys(dicts).filter(k => !SHARD_ORDER.includes(k)),
    ];

    for (const key of orderedKeys) {
      if (seenShards.has(key)) continue;
      seenShards.add(key);
      const shard = dicts[key];
      if (!shard || typeof shard !== "object") continue;

      if (shard.exact && typeof shard.exact === "object") {
        for (const [zh, en] of Object.entries(shard.exact)) {
          if (typeof zh === "string" && typeof en === "string" && zh.length > 0) {
            exact[zh] = en;
            const trimmedZh = zh.trim();
            if (trimmedZh && trimmedZh !== zh && !Object.prototype.hasOwnProperty.call(exact, trimmedZh)) {
              exact[trimmedZh] = en.trim();
            }
          }
        }
      }
      if (Array.isArray(shard.patterns)) {
        for (const entry of shard.patterns) {
          if (Array.isArray(entry) && entry.length >= 2) {
            const [re, rep] = entry;
            if (isRegExp(re) && (typeof rep === "string" || typeof rep === "function")) {
              patterns.push([re, rep]);
            }
          }
        }
      }
    }

    // Apply highest-priority audited overrides AFTER core/providers/dev shards merge.
    // Keys with intentional leading/trailing whitespace are preserved verbatim without .trim().
    for (const [zh, en] of Object.entries(OVERRIDE_EXACT)) {
      exact[zh] = en;
    }

    // Classify and specificity-sort shard patterns so broad/punctuation patterns never
    // poison specific templates or SPLIT_RULES.
    const specificWithScore = [];
    const broadWithScore = [];
    for (let i = 0; i < patterns.length; i++) {
      const [re, rep] = patterns[i];
      const source = re.source || "";
      const cjkCount = (source.match(/[\u4e00-\u9fff]/g) || []).length;
      const asciiLiteral = source.replace(/\\[dDsSwWbB]/g, "").replace(/[^A-Za-z0-9]/g, "");

      // Skip pure-punctuation-only patterns (e.g. /；/g, /^(.+?)：(.+)$/) so SPLIT_RULES
      // and later CJK patterns keep original delimiters intact; normalizeEnglishPunctuation handles them.
      if (cjkCount === 0 && asciiLiteral.length < 3) {
        continue;
      }

      // Guard bare unspaced "至" range pattern from splitting inside 截至/至少/至今/甚至.
      let safeRe = re;
      if (source === "^([\\s\\S]*?)\\s*至\\s*([\\s\\S]*?)$") {
        safeRe = /^([\s\S]*?[^\u4e00-\u9fff])\s*至\s*([^\u4e00-\u9fff][\s\S]*?)$/u;
      } else if (source === "^([\\s\\S]+?)\\s+次([\\s\\S]+?)$" && rep === "$1 $2") {
        // Avoid silently dropping "次" before untranslated CJK text.
        continue;
      }

      const item = { entry: [safeRe, rep], cjkCount, len: source.length, order: i };
      if (cjkCount >= 2 || (cjkCount === 0 && asciiLiteral.length >= 3)) {
        specificWithScore.push(item);
      } else {
        broadWithScore.push(item);
      }
    }
    const bySpecificity = (a, b) => (b.cjkCount - a.cjkCount) || (b.len - a.len) || (a.order - b.order);
    specificWithScore.sort(bySpecificity);
    broadWithScore.sort(bySpecificity);

    // Build longest-match phrase map from BUILTIN_PHRASES + balanced short shard exact entries.
    const phraseMap = Object.create(null);
    for (const [k, v] of Object.entries(BUILTIN_PHRASES)) {
      phraseMap[k] = v;
    }
    for (const [k, v] of Object.entries(exact)) {
      if (
        k === k.trim() &&
        k.length >= 2 &&
        k.length <= 24 &&
        CJK_RE.test(k) &&
        !k.includes("。") &&
        k.includes("（") === k.includes("）") &&
        k.includes("(") === k.includes(")")
      ) {
        phraseMap[k] = v;
      }
    }
    const sortedPhrases = Object.keys(phraseMap).sort((a, b) => b.length - a.length);
    const phraseRegex = sortedPhrases.length
      ? new RegExp(sortedPhrases.map(escapeRegExp).join("|"), "g")
      : null;

    compiledDict = {
      exact,
      prePatterns: PRE_PATTERNS,
      specificShardPatterns: specificWithScore.map(x => x.entry),
      broadShardPatterns: broadWithScore.map(x => x.entry),
      builtinPatterns: BUILTIN_PATTERNS,
      phraseMap,
      phraseRegex,
    };
    compiledFingerprint = fp;
    translationCache.clear();
    return compiledDict;
  }

  function applyPatternList(text, list) {
    let out = text;
    for (let i = 0; i < list.length; i++) {
      const [re, rep] = list[i];
      try {
        if (re.global || re.sticky) re.lastIndex = 0;
        const next = out.replace(re, rep);
        if (next !== out) {
          out = next;
          if (!CJK_RE.test(out)) break;
        }
      } catch {
        // Guard against any malformed external pattern replacer.
      }
    }
    return out;
  }

  function normalizeEnglishPunctuation(text) {
    if (!CJK_PUNCT_RE.test(text)) return text;
    return text
      .replace(/（/g, " (")
      .replace(/）/g, ") ")
      .replace(/【/g, " [")
      .replace(/】/g, "] ")
      .replace(/《/g, '"')
      .replace(/》/g, '"')
      .replace(/[“”]/g, '"')
      .replace(/[‘’]/g, "'")
      .replace(/：\s*/g, ": ")
      .replace(/；\s*/g, "; ")
      .replace(/、\s*/g, ", ")
      .replace(/，\s*/g, ", ")
      .replace(/。\s*/g, ". ")
      .replace(/！\s*/g, "! ")
      .replace(/？\s*/g, "? ")
      .replace(/\s*｜\s*/g, " | ")
      .replace(/\(\s+/g, "(")
      .replace(/\[\s+/g, "[")
      .replace(/\s+([,.;:!?)\]])/g, "$1")
      .replace(/\s{2,}/g, " ")
      .trim();
  }

  function appendWithSpacing(out, piece) {
    if (!piece) return out;
    if (!out) return piece;
    const last = out[out.length - 1];
    const first = piece[0];
    if (/[A-Za-z0-9%)]/.test(last) && /[A-Za-z0-9(]/.test(first)) {
      return out + " " + piece;
    }
    return out + piece;
  }

  function applyLongestPhraseFallback(text, dict) {
    if (!dict.phraseRegex || !CJK_RE.test(text)) return text;
    dict.phraseRegex.lastIndex = 0;
    let out = "";
    let lastIndex = 0;
    let m;
    while ((m = dict.phraseRegex.exec(text)) !== null) {
      if (m.index > lastIndex) {
        out = appendWithSpacing(out, text.slice(lastIndex, m.index));
      }
      const match = m[0];
      const replacement = dict.phraseMap[match];
      out = appendWithSpacing(out, replacement != null ? replacement : match);
      lastIndex = dict.phraseRegex.lastIndex;
      if (m[0].length === 0) dict.phraseRegex.lastIndex++;
    }
    if (lastIndex < text.length) {
      out = appendWithSpacing(out, text.slice(lastIndex));
    }
    return out;
  }

  function cleanupSpacing(text) {
    return text
      .replace(/\s+([,.;:!?)\]])/g, "$1")
      .replace(/([(\[])\s+/g, "$1")
      .replace(/\s{2,}/g, " ")
      .trim();
  }

  // Compound delimiter split specs (ordered from broadest to finest).
  const SPLIT_RULES = [
    {
      test: s => s.includes("。"),
      run: (s, rec) => {
        const trailing = /。\s*$/.test(s);
        const parts = s.split(/。\s*/).filter((p, idx, arr) => idx < arr.length - 1 || p.length > 0);
        if (parts.length < 2) return null;
        const translated = parts.map(p => rec(p)).filter(Boolean);
        if (!translated.length) return null;
        let joined = translated
          .map((seg, i) => (i < translated.length - 1 ? seg.replace(/\.$/, "") : seg))
          .join(". ");
        if (trailing && !/[.!?]$/.test(joined)) joined += ".";
        return joined;
      },
    },
    {
      test: s => s.includes("；"),
      run: (s, rec) => {
        const parts = s.split(/\s*；\s*/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join("; ").replace(/;\s*$/, "");
      },
    },
    {
      test: s => s.includes("·"),
      run: (s, rec) => {
        const parts = s.split(/\s*·\s*/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join(" · ");
      },
    },
    {
      test: s => /[｜|]/.test(s),
      run: (s, rec) => {
        const parts = s.split(/\s*[｜|]\s*/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join(" | ");
      },
    },
    {
      test: s => /\s+\/\s+/.test(s),
      run: (s, rec) => {
        const parts = s.split(/\s+\/\s+/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join(" / ");
      },
    },
    {
      test: s => s.includes("："),
      run: (s, rec) => {
        const parts = s.split(/：\s*/);
        if (parts.length < 2) return null;
        const translated = parts.map(p => (p ? rec(p) : ""));
        if (translated.length === 2 && !translated[1]) return `${translated[0]}:`;
        return translated.join(": ");
      },
    },
    {
      test: s => s.includes("、"),
      run: (s, rec) => {
        const parts = s.split(/\s*、\s*/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join(", ");
      },
    },
    {
      test: s => s.includes("，"),
      run: (s, rec) => {
        const parts = s.split(/\s*，\s*/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join(", ");
      },
    },
    {
      test: s => /\S\s*\+\s*\S/.test(s) && CJK_RE.test(s),
      run: (s, rec) => {
        const parts = s.split(/\s*\+\s*/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join(" + ");
      },
    },
    {
      test: s => s.includes("→") && CJK_RE.test(s),
      run: (s, rec) => {
        const parts = s.split(/\s*→\s*/);
        if (parts.length < 2) return null;
        return parts.map(p => (p ? rec(p) : "")).join(" → ");
      },
    },
  ];

  function translateCore(core, dict, depth) {
    if (!core || !CJK_RE.test(core)) return core;

    // Step 2: Exact dictionary match (direct & whitespace-normalized)
    if (Object.prototype.hasOwnProperty.call(dict.exact, core)) {
      return dict.exact[core];
    }
    const collapsed = core.replace(/\s+/g, " ");
    if (collapsed !== core && Object.prototype.hasOwnProperty.call(dict.exact, collapsed)) {
      return dict.exact[collapsed];
    }

    // Step 3a: High-priority specific multi-word patterns first, then specific shard patterns
    let current = applyPatternList(core, dict.prePatterns);
    if (!CJK_RE.test(current)) {
      return cleanupSpacing(normalizeEnglishPunctuation(current));
    }
    current = applyPatternList(current, dict.specificShardPatterns);
    if (!CJK_RE.test(current)) {
      return current !== core ? cleanupSpacing(normalizeEnglishPunctuation(current)) : current;
    }

    // Step 4: Recursive decomposition on parentheses and compound separators
    if (depth < 4) {
      const recurse = part => translateCore(part.trim(), dict, depth + 1);

      // Handle parenthetical segments: （...） and (...)
      if (/[（(][^（）()]+[）)]/.test(current)) {
        const parenRe = /([（(])([^（）()]+)([）)])/g;
        const segments = [];
        let lastIndex = 0;
        let m;
        while ((m = parenRe.exec(current)) !== null) {
          if (m.index > lastIndex) {
            const outer = current.slice(lastIndex, m.index).trim();
            if (outer) segments.push(recurse(outer));
          }
          const inner = recurse(m[2]);
          segments.push(`(${inner})`);
          lastIndex = parenRe.lastIndex;
        }
        if (lastIndex < current.length) {
          const tail = current.slice(lastIndex).trim();
          if (tail) segments.push(recurse(tail));
        }
        const joined = cleanupSpacing(segments.join(" "));
        if (!CJK_RE.test(joined)) {
          return cleanupSpacing(normalizeEnglishPunctuation(joined));
        }
        current = joined;
      }

      // Split on compound delimiters
      for (let i = 0; i < SPLIT_RULES.length; i++) {
        const rule = SPLIT_RULES[i];
        if (!rule.test(current)) continue;
        const splitResult = rule.run(current, recurse);
        if (splitResult != null && splitResult !== current) {
          current = splitResult;
          if (!CJK_RE.test(current)) {
            return cleanupSpacing(normalizeEnglishPunctuation(current));
          }
        }
      }
    }

    // Step 5a: Re-run prePatterns on residual fragments, then built-in patterns, then broad shard patterns
    current = applyPatternList(current, dict.prePatterns);
    if (!CJK_RE.test(current)) {
      return cleanupSpacing(normalizeEnglishPunctuation(current));
    }
    current = applyPatternList(current, dict.builtinPatterns);
    if (!CJK_RE.test(current)) {
      return cleanupSpacing(normalizeEnglishPunctuation(current));
    }
    current = applyPatternList(current, dict.broadShardPatterns);
    if (!CJK_RE.test(current)) {
      return cleanupSpacing(normalizeEnglishPunctuation(current));
    }

    // Re-check exact after partial transforms
    const trimmed = current.trim();
    if (Object.prototype.hasOwnProperty.call(dict.exact, trimmed)) {
      return dict.exact[trimmed];
    }

    // Step 5b: Longest-match phrase replacement
    const phrased = applyLongestPhraseFallback(current, dict);
    if (phrased !== current) {
      current = phrased;
    }

    if (current !== core) {
      current = normalizeEnglishPunctuation(current);
      current = cleanupSpacing(current);
    }
    return current;
  }

  function translateText(input, targetLang = "en") {
    if (typeof input !== "string" || !input) return input;
    const lang = normalizeLang(targetLang) || "en";
    if (lang === "zh") return input;
    if (!CJK_RE.test(input)) {
      if (!CJK_STRICT_PUNCT_RE.test(input)) return input;
      return normalizeEnglishPunctuation(input);
    }

    const dict = getCompiledDict();
    const cached = translationCache.get(input);
    if (cached !== undefined) return cached;

    // Step 0: Exact untrimmed match first (preserves intentional whitespace-padded override keys)
    if (Object.prototype.hasOwnProperty.call(dict.exact, input)) {
      const direct = dict.exact[input];
      if (translationCache.size >= MAX_CACHE_ENTRIES) {
        translationCache.clear();
      }
      translationCache.set(input, direct);
      return direct;
    }

    // Step 1: Trim leading/trailing whitespace, preserving outer spacing
    const wsMatch = input.match(/^(\s*)([\s\S]*?)(\s*)$/);
    const lead = wsMatch ? wsMatch[1] : "";
    const core = wsMatch ? wsMatch[2] : input;
    const trail = wsMatch ? wsMatch[3] : "";

    const translatedCore = translateCore(core, dict, 0);
    const result = lead + translatedCore + trail;

    if (translationCache.size >= MAX_CACHE_ENTRIES) {
      translationCache.clear();
    }
    translationCache.set(input, result);
    return result;
  }

  // ---- Runtime state & lossless DOM storage ----

  function readQueryLang() {
    try {
      const search = globalObj.location?.search || "";
      if (!search) return null;
      const params = new URLSearchParams(search);
      return normalizeLang(params.get("lang"));
    } catch {
      return null;
    }
  }

  function readStoredLang() {
    try {
      return normalizeLang(globalObj.localStorage?.getItem(STORAGE_KEY));
    } catch {
      return null;
    }
  }

  function writeStoredLang(lang) {
    try {
      globalObj.localStorage?.setItem(STORAGE_KEY, lang);
    } catch {
      // Storage unavailable or blocked.
    }
  }

  function syncUrlLangIfPresent(lang) {
    try {
      const loc = globalObj.location;
      if (!loc?.search || typeof globalObj.history?.replaceState !== "function") return;
      const params = new URLSearchParams(loc.search);
      if (!params.has("lang")) return;
      if (normalizeLang(params.get("lang")) === lang) return;
      params.set("lang", lang);
      const nextUrl = `${loc.pathname || ""}?${params.toString()}${loc.hash || ""}`;
      globalObj.history.replaceState(globalObj.history.state, "", nextUrl);
    } catch {
      // Ignore history errors in restricted contexts.
    }
  }

  let currentLang = readQueryLang() || readStoredLang() || "zh";

  const textOriginals = new WeakMap();
  const attrOriginals = new WeakMap();
  let titleOriginal = null;
  let titleLastTranslated = null;

  let observer = null;
  let isApplying = false;
  let flushScheduled = false;
  const pendingNodes = new Set();
  const pendingAttrs = new Map();
  let pendingTitle = false;
  let pendingToggleCheck = false;
  let toggleButton = null;

  function syncHtmlLangAttributes(lang) {
    const doc = globalObj.document;
    const html = doc?.documentElement;
    if (!html) return;
    const htmlLang = lang === "en" ? "en" : "zh-CN";
    if (html.lang !== htmlLang) html.lang = htmlLang;
    if (html.dataset) {
      if (html.dataset.lang !== lang) html.dataset.lang = lang;
    } else if (typeof html.setAttribute === "function") {
      html.setAttribute("data-lang", lang);
    }
  }

  function isSkippedElement(el) {
    if (!el || el.nodeType !== 1) return false;
    const tag = String(el.tagName || el.nodeName || "").toUpperCase();
    if (SKIP_TAGS.has(tag)) return true;
    if (typeof el.hasAttribute === "function") {
      if (el.hasAttribute("data-i18n-skip") || el.hasAttribute("data-i18n-toggle")) return true;
    }
    return false;
  }

  function hasSkippedAncestor(node) {
    let cur = node && node.nodeType === 1 ? node : node?.parentNode;
    while (cur && cur.nodeType === 1) {
      if (isSkippedElement(cur)) return true;
      cur = cur.parentNode;
    }
    return false;
  }

  function translateTextNode(node) {
    if (!node || node.nodeType !== 3) return;
    if (hasSkippedAncestor(node)) return;
    const val = node.nodeValue;
    if (typeof val !== "string" || !val) return;

    const existing = textOriginals.get(node);
    if (existing && val === existing.lastTranslated) {
      return;
    }

    if (!CJK_OR_PUNCT_RE.test(val)) {
      // App wrote new non-CJK text over a previously tracked node; refresh record.
      if (existing) {
        textOriginals.delete(node);
      }
      return;
    }

    const translated = translateText(val, "en");
    textOriginals.set(node, { orig: val, lastTranslated: translated });
    if (translated !== val) {
      node.nodeValue = translated;
    }
  }

  function restoreTextNode(node) {
    if (!node || node.nodeType !== 3) return;
    const existing = textOriginals.get(node);
    if (!existing) return;
    if (node.nodeValue === existing.lastTranslated && existing.orig !== node.nodeValue) {
      node.nodeValue = existing.orig;
    }
    textOriginals.delete(node);
  }

  function translateElementAttr(el, attr) {
    if (!el || el.nodeType !== 1 || hasSkippedAncestor(el)) return;
    if (typeof el.hasAttribute === "function" && !el.hasAttribute(attr)) {
      const map = attrOriginals.get(el);
      map?.delete(attr);
      return;
    }
    const val = el.getAttribute?.(attr);
    if (typeof val !== "string" || !val) return;

    let map = attrOriginals.get(el);
    const existing = map?.get(attr);
    if (existing && val === existing.lastTranslated) {
      return;
    }

    if (!CJK_RE.test(val)) {
      if (existing) map.delete(attr);
      return;
    }

    const translated = translateText(val, "en");
    if (!map) {
      map = new Map();
      attrOriginals.set(el, map);
    }
    map.set(attr, { orig: val, lastTranslated: translated });
    if (translated !== val) {
      el.setAttribute(attr, translated);
    }
  }

  function restoreElementAttrs(el) {
    if (!el || el.nodeType !== 1) return;
    const map = attrOriginals.get(el);
    if (!map || map.size === 0) return;
    for (const [attr, record] of map.entries()) {
      const current = el.getAttribute?.(attr);
      if (current === record.lastTranslated && record.orig !== current) {
        el.setAttribute(attr, record.orig);
      }
    }
    attrOriginals.delete(el);
  }

  function translateDocumentTitle() {
    const doc = globalObj.document;
    if (!doc || typeof doc.title !== "string") return;
    const val = doc.title;
    if (titleOriginal !== null && val === titleLastTranslated) return;
    if (!CJK_RE.test(val)) {
      titleOriginal = null;
      titleLastTranslated = null;
      return;
    }
    const translated = translateText(val, "en");
    titleOriginal = val;
    titleLastTranslated = translated;
    if (translated !== val) {
      doc.title = translated;
    }
  }

  function restoreDocumentTitle() {
    const doc = globalObj.document;
    if (!doc || titleOriginal === null) return;
    if (doc.title === titleLastTranslated && titleOriginal !== doc.title) {
      doc.title = titleOriginal;
    }
    titleOriginal = null;
    titleLastTranslated = null;
  }

  function walkSubtree(root, mode) {
    if (!root) return;
    const isEn = mode === "en";

    if (root.nodeType === 3) {
      if (isEn) translateTextNode(root);
      else restoreTextNode(root);
      return;
    }

    const visitElement = el => {
      if (isSkippedElement(el)) return false;
      if (isEn) {
        for (let i = 0; i < TRANSLATABLE_ATTRS.length; i++) {
          translateElementAttr(el, TRANSLATABLE_ATTRS[i]);
        }
      } else {
        restoreElementAttrs(el);
      }
      return true;
    };

    if (root.nodeType === 1) {
      if (!visitElement(root)) return;
    }

    const stack = [];
    const pushChildren = parent => {
      const children = parent.childNodes;
      if (!children || !children.length) return;
      for (let i = children.length - 1; i >= 0; i--) {
        stack.push(children[i]);
      }
    };
    pushChildren(root);

    while (stack.length > 0) {
      const node = stack.pop();
      if (!node) continue;
      if (node.nodeType === 3) {
        if (isEn) translateTextNode(node);
        else restoreTextNode(node);
      } else if (node.nodeType === 1) {
        if (visitElement(node)) {
          pushChildren(node);
        }
      }
    }
  }

  function drainObserverRecords() {
    if (isApplying || !observer || typeof observer.takeRecords !== "function") return;
    let queued;
    try {
      queued = observer.takeRecords();
    } catch {
      return;
    }
    if (Array.isArray(queued) && queued.length > 0) {
      handleMutations(queued);
    }
  }

  function runWithGuard(fn) {
    if (isApplying) return;
    drainObserverRecords();
    isApplying = true;
    try {
      fn();
    } finally {
      try {
        observer?.takeRecords?.();
      } catch {
        // Ignore if mock observer lacks takeRecords.
      }
      isApplying = false;
    }
  }

  // ---- Bilingual toggle button ----

  function updateToggleButtonState() {
    if (!toggleButton) return;
    const isEn = currentLang === "en";
    toggleButton.setAttribute("data-lang", currentLang);
    toggleButton.setAttribute("aria-pressed", String(isEn));
    toggleButton.setAttribute(
      "title",
      isEn ? "Switch language to Chinese (EN / 中文)" : "Switch to English (EN / 中文)",
    );
    toggleButton.setAttribute(
      "aria-label",
      isEn
        ? "Switch language to Chinese (currently English)"
        : "切换语言：当前中文，点击切换为 English",
    );
    const enSpan = toggleButton.querySelector?.('[data-lang-opt="en"]');
    const zhSpan = toggleButton.querySelector?.('[data-lang-opt="zh"]');
    enSpan?.classList?.toggle("is-active", isEn);
    zhSpan?.classList?.toggle("is-active", !isEn);
  }

  function createToggleButton(doc) {
    const btn = doc.createElement("button");
    btn.id = "lang-toggle";
    btn.type = "button";
    btn.className = "ts-lang-toggle";
    btn.setAttribute("data-i18n-toggle", "true");
    btn.setAttribute("data-i18n-skip", "true");

    const enOpt = doc.createElement("span");
    enOpt.className = "ts-lang-opt";
    enOpt.setAttribute("data-lang-opt", "en");
    enOpt.textContent = "EN";

    const sep = doc.createElement("span");
    sep.className = "ts-lang-sep";
    sep.setAttribute("aria-hidden", "true");
    sep.textContent = "/";

    const zhOpt = doc.createElement("span");
    zhOpt.className = "ts-lang-opt";
    zhOpt.setAttribute("data-lang-opt", "zh");
    zhOpt.textContent = "中文";

    btn.appendChild(enOpt);
    btn.appendChild(sep);
    btn.appendChild(zhOpt);
    btn.addEventListener("click", () => {
      toggle();
    });
    return btn;
  }

  function isElementVisuallyShown(el) {
    if (!el) return false;
    if (el.hidden) return false;
    if (el.style?.display === "none" || el.style?.visibility === "hidden") return false;
    try {
      const view = el.ownerDocument?.defaultView || globalObj;
      if (typeof view.getComputedStyle === "function") {
        const cs = view.getComputedStyle(el);
        if (cs && (cs.display === "none" || cs.visibility === "hidden")) return false;
      }
      if (typeof el.getBoundingClientRect === "function") {
        const rect = el.getBoundingClientRect();
        if (rect && rect.width === 0 && rect.height === 0) return false;
      }
    } catch {
      // Fall back to attribute/inline style checks in mock DOMs.
    }
    return true;
  }

  function syncTogglePlacement() {
    const doc = globalObj.document;
    if (!doc || !doc.body) return;

    if (!toggleButton) {
      toggleButton = doc.querySelector?.("[data-i18n-toggle]") || createToggleButton(doc);
    }

    const appShell = doc.getElementById?.("app-shell");
    const blocker = doc.getElementById?.("stale-dashboard-blocker");
    const topbar = doc.querySelector?.(".topbar");
    const actions = doc.querySelector?.(".topbar-actions");
    const themeToggle = doc.getElementById?.("theme-toggle");

    const blockerVisible = Boolean(blocker && !blocker.hidden);
    const isOverlay = doc.body.dataset?.view === "overlay";
    const appShellHidden = Boolean(appShell && appShell.hidden);

    // Park inside .topbar-actions while #app-shell is hidden during startup splash,
    // or whenever .topbar and .topbar-actions are visible.
    const canMountInTopbar = Boolean(
      actions &&
      topbar &&
      !blockerVisible &&
      !isOverlay &&
      (appShellHidden || (isElementVisuallyShown(topbar) && isElementVisuallyShown(actions))),
    );

    if (canMountInTopbar) {
      toggleButton.classList?.remove("ts-lang-toggle--floating");
      toggleButton.style?.removeProperty?.("--ts-lang-float-top");
      if (toggleButton.parentNode !== actions) {
        if (themeToggle && themeToggle.parentNode === actions) {
          actions.insertBefore(toggleButton, themeToggle);
        } else {
          actions.appendChild(toggleButton);
        }
      }
    } else {
      toggleButton.classList?.add("ts-lang-toggle--floating");
      const previewBar = doc.getElementById?.("a55-preview-bar");
      if (previewBar && previewBar.hasAttribute?.("data-docked")) {
        const offset = (previewBar.offsetHeight || 44) + 10;
        toggleButton.style?.setProperty?.("--ts-lang-float-top", `${offset}px`);
      } else {
        toggleButton.style?.removeProperty?.("--ts-lang-float-top");
      }
      if (toggleButton.parentNode !== doc.body) {
        doc.body.appendChild(toggleButton);
      }
    }

    updateToggleButtonState();
  }

  // ---- MutationObserver with microtask batching ----

  function flushPending() {
    flushScheduled = false;
    if (isApplying) {
      if (pendingNodes.size || pendingAttrs.size || pendingTitle || pendingToggleCheck) {
        scheduleFlush();
      }
      return;
    }

    drainObserverRecords();
    const nodes = Array.from(pendingNodes);
    const attrs = Array.from(pendingAttrs.entries());
    const doTitle = pendingTitle;
    const doToggle = pendingToggleCheck;

    pendingNodes.clear();
    pendingAttrs.clear();
    pendingTitle = false;
    pendingToggleCheck = false;

    runWithGuard(() => {
      if (doToggle) {
        syncTogglePlacement();
      }
      if (currentLang !== "en") return;

      if (doTitle) {
        translateDocumentTitle();
      }
      for (let i = 0; i < nodes.length; i++) {
        const node = nodes[i];
        if (!node || node.isConnected === false) continue;
        walkSubtree(node, "en");
      }
      for (let i = 0; i < attrs.length; i++) {
        const [el, attrSet] = attrs[i];
        if (!el || el.isConnected === false) continue;
        for (const attr of attrSet) {
          translateElementAttr(el, attr);
        }
      }
    });
  }

  function scheduleFlush() {
    if (flushScheduled) return;
    flushScheduled = true;
    const enqueue = typeof queueMicrotask === "function"
      ? queueMicrotask
      : fn => Promise.resolve().then(fn);
    enqueue(flushPending);
  }

  function handleMutations(records) {
    if (isApplying || !Array.isArray(records) || records.length === 0) return;

    let hasWork = false;
    for (let i = 0; i < records.length; i++) {
      const rec = records[i];
      if (!rec) continue;

      if (rec.type === "attributes") {
        const name = rec.attributeName;
        if (name === "hidden" || name === "data-view" || name === "data-ui-variant") {
          pendingToggleCheck = true;
          hasWork = true;
          continue;
        }
        if (currentLang === "en" && TRANSLATABLE_ATTRS.includes(name) && rec.target) {
          if (!hasSkippedAncestor(rec.target)) {
            let set = pendingAttrs.get(rec.target);
            if (!set) {
              set = new Set();
              pendingAttrs.set(rec.target, set);
            }
            set.add(name);
            hasWork = true;
          }
        }
        continue;
      }

      if (rec.type === "characterData") {
        if (currentLang === "en" && rec.target && !hasSkippedAncestor(rec.target)) {
          pendingNodes.add(rec.target);
          hasWork = true;
        }
        continue;
      }

      if (rec.type === "childList") {
        const targetTag = String(rec.target?.tagName || "").toUpperCase();
        if (targetTag === "TITLE" && rec.target?.parentNode?.tagName?.toUpperCase() === "HEAD") {
          if (currentLang === "en") {
            pendingTitle = true;
            hasWork = true;
          }
          continue;
        }

        if (rec.removedNodes && rec.removedNodes.length) {
          for (let j = 0; j < rec.removedNodes.length; j++) {
            if (rec.removedNodes[j] === toggleButton) {
              pendingToggleCheck = true;
              hasWork = true;
            }
          }
        }

        if (rec.addedNodes && rec.addedNodes.length) {
          for (let j = 0; j < rec.addedNodes.length; j++) {
            const added = rec.addedNodes[j];
            if (!added || added === toggleButton) continue;
            if (added.nodeType === 1 && added.id === "a55-preview-bar") {
              pendingToggleCheck = true;
              hasWork = true;
            }
            if (currentLang === "en" && !hasSkippedAncestor(added)) {
              pendingNodes.add(added);
              hasWork = true;
            }
          }
        }
      }
    }

    if (hasWork) {
      scheduleFlush();
    }
  }

  function startObserver() {
    if (observer) return;
    const doc = globalObj.document;
    const target = doc?.documentElement || doc?.body;
    const ObserverCtor = globalObj.MutationObserver;
    if (!target || typeof ObserverCtor !== "function") return;
    observer = new ObserverCtor(handleMutations);
    observer.observe(target, {
      childList: true,
      characterData: true,
      subtree: true,
      attributes: true,
      attributeFilter: Array.from(OBSERVER_ATTR_FILTER),
    });
  }

  // ---- Visible untranslated CJK auditor ----

  function isElementVisibleForAudit(el, root) {
    let cur = el;
    while (cur && cur.nodeType === 1) {
      if (isSkippedElement(cur)) return false;
      if (cur.hidden) return false;
      const tag = String(cur.tagName || "").toUpperCase();
      if (tag === "DIALOG" && !cur.hasAttribute?.("open") && !cur.open) return false;
      if (cur.style?.display === "none" || cur.style?.visibility === "hidden") return false;
      if (cur.classList?.contains("sr-only")) return false;

      // Skip children inside closed <details> except its direct <summary>.
      const parent = cur.parentNode;
      if (parent && parent.nodeType === 1 && String(parent.tagName || "").toUpperCase() === "DETAILS") {
        const isOpen = Boolean(parent.open || parent.hasAttribute?.("open"));
        if (!isOpen && tag !== "SUMMARY") return false;
      }

      try {
        const view = cur.ownerDocument?.defaultView || globalObj;
        if (typeof view.getComputedStyle === "function") {
          const cs = view.getComputedStyle(cur);
          if (cs && (cs.display === "none" || cs.visibility === "hidden" || cs.opacity === "0")) {
            return false;
          }
        }
      } catch {
        // Ignore in minimal mock DOMs.
      }

      if (cur === root) break;
      cur = parent;
    }

    // Check layout box on leaf element when available (skip check for <option> / SVG <title>).
    const leafTag = String(el?.tagName || "").toUpperCase();
    if (leafTag !== "OPTION" && leafTag !== "TITLE") {
      try {
        if (typeof el.getBoundingClientRect === "function") {
          const rect = el.getBoundingClientRect();
          if (rect && rect.width === 0 && rect.height === 0) return false;
        }
      } catch {
        // Ignore in minimal mock DOMs.
      }
    }
    return true;
  }

  function findUntranslatedCjk(root) {
    const doc = globalObj.document;
    const target = root || doc?.body;
    const found = new Set();

    if ((!root || root === doc?.documentElement) && typeof doc?.title === "string") {
      const title = doc.title.trim();
      if (title && CJK_RE.test(title)) {
        found.add(title);
      }
    }

    if (!target) return Array.from(found);

    const stack = [target];
    while (stack.length > 0) {
      const node = stack.pop();
      if (!node) continue;

      if (node.nodeType === 3) {
        const text = typeof node.nodeValue === "string" ? node.nodeValue.trim() : "";
        if (text && CJK_RE.test(text)) {
          const parent = node.parentNode;
          if (!parent || isElementVisibleForAudit(parent, target)) {
            found.add(text);
          }
        }
        continue;
      }

      if (node.nodeType === 1) {
        if (isSkippedElement(node)) continue;
        if (node.hidden) continue;

        // Check visible placeholder on inputs
        const tag = String(node.tagName || "").toUpperCase();
        if (tag === "INPUT") {
          const ph = node.getAttribute?.("placeholder")?.trim() || "";
          if (ph && CJK_RE.test(ph) && isElementVisibleForAudit(node, target)) {
            found.add(ph);
          }
        }

        const children = node.childNodes;
        if (children && children.length) {
          for (let i = children.length - 1; i >= 0; i--) {
            stack.push(children[i]);
          }
        }
      }
    }

    return Array.from(found);
  }

  // ---- Public API ----

  function getLang() {
    return currentLang;
  }

  function apply(root) {
    const doc = globalObj.document;
    const target = root || doc?.body;
    getCompiledDict();
    syncHtmlLangAttributes(currentLang);

    runWithGuard(() => {
      syncTogglePlacement();
      const applyTitle = !root || root === doc?.body || root === doc?.documentElement;
      if (currentLang === "en") {
        if (applyTitle) translateDocumentTitle();
        if (target) walkSubtree(target, "en");
      } else {
        if (applyTitle) restoreDocumentTitle();
        if (target) walkSubtree(target, "zh");
      }
    });
  }

  function dispatchLangChange(lang) {
    const EventCtor = globalObj.CustomEvent;
    if (typeof globalObj.dispatchEvent !== "function" || typeof EventCtor !== "function") return;
    try {
      globalObj.dispatchEvent(new EventCtor(LANG_EVENT, { detail: { lang } }));
    } catch {
      // Ignore in restricted runtimes.
    }
  }

  function setLang(lang, options = {}) {
    const normalized = normalizeLang(lang);
    if (!normalized) return currentLang;
    const { persist = true, silent = false } = options || {};
    const changed = normalized !== currentLang;
    currentLang = normalized;

    if (persist) {
      writeStoredLang(currentLang);
      syncUrlLangIfPresent(currentLang);
    }

    apply();

    if (!silent && changed) {
      dispatchLangChange(currentLang);
    }
    return currentLang;
  }

  function toggle() {
    return setLang(currentLang === "en" ? "zh" : "en", { persist: true });
  }

  const api = {
    getLang,
    setLang,
    toggle,
    translateText,
    apply,
    findUntranslatedCjk,
  };
  globalObj.__tsI18n = api;

  // ---- Bootstrap ----

  syncHtmlLangAttributes(currentLang);

  function bootstrapDom() {
    startObserver();
    if (currentLang === "en") {
      apply();
    } else {
      runWithGuard(() => {
        syncTogglePlacement();
      });
    }
    if (typeof globalObj.addEventListener === "function") {
      globalObj.addEventListener("resize", () => {
        runWithGuard(syncTogglePlacement);
      });
      globalObj.addEventListener("load", () => {
        runWithGuard(syncTogglePlacement);
      });
    }
  }

  const doc = globalObj.document;
  if (doc) {
    if (doc.readyState === "loading" && typeof doc.addEventListener === "function") {
      doc.addEventListener("DOMContentLoaded", bootstrapDom, { once: true });
    } else {
      bootstrapDom();
    }
  }
})();
