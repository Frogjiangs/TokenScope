# Changelog

All notable public changes to TokenScope will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). TokenScope is currently a Public Beta and does not yet claim a stable public API.

## [Unreleased]

## [6.8.0-beta.8] - 2026-12-28

> **中文摘要**
>
> - 新增：OpenAI 已核实实时卡片在官方周额度连续多降出至少 2 个百分点、且 30 分钟后仍未回退时，提示“可能有账本外用量（例如其他设备或网页端）”；仅作说明，不改官方百分比或剩余预估，中英双语均支持。
> - 改进：总览中的 DeepSeek 按日切片缓存并复用未变动的回合，同时热转录复查、历史清点与重解析点检查改用轻量文件属性查询，进一步降低后台处理器占用与内存分配。
> - 修正：英文快捷面板与网页总览的 DeepSeek 今日用量统一十进制舍入规则，消除中点附近的尾数差异；英文顶栏状态在读数过期时立刻变橙，无变化时不再重复改写属性。
> - 修正：Anthropic 全部已列专用池与个人 5 小时池在过期、冲突或重置后逐项点名提醒；补齐近 48 小时未归属/其他账户与全账号读数英文译文；修复中文 Google 总览汇总卡“读数”二字折行拆开；模拟数据模式可直接只读加载夹具内的 OpenCode 数据库而不生成旁文件。

### Added

- OpenAI live quota cards now note possible off-ledger usage (such as another device or web chat) when the official weekly limit drops by at least 2 points beyond local ledger usage and holds for 30 minutes. Official percentages and remaining estimates are unchanged.

### Changed

- Cached daily DeepSeek overview slices and switched hot transcript checks, history inventory, and reparse-point checks to lightweight Windows file attribute queries, cutting background CPU and allocations on unrelated updates.
- Fixture mode now reads a local OpenCode database inside the fixture root read-only without creating WAL/SHM sidecar files or reading the host user profile.

### Fixed

- Unified decimal half-away-from-zero token rounding between the web dashboard and the English quick-look panel so both surfaces show the same numbers at rounding midpoints, and guarded extreme signed values against overflow.
- Top-bar quota status now updates immediately when a reading ages from current to last without waiting for the next fetch, and skips redundant English attribute writes when unchanged.
- Listed Anthropic scoped pools and the personal 5h pool now report aged, conflicting, or reset states consistently; filled remaining English phrasing for 48h unassigned/other-account lines and all-account timestamps; kept the Chinese Google summary timestamp suffix on one line.

## [6.8.0-beta.7] - 2026-12-28

> **中文摘要**
>
> - 新增：网页、托盘、快捷面板与悬浮条支持中英双语切换；已有本机数据时默认保持中文，中文模式下不加载英文词典也不增加监听开销。
> - 改进：Claude 整轮扫描跳过未变动的对话目录重列并只增量读取新增额度读数，显著降低无新内容与稳态运行时的处理器占用，扫描频率与入账时机不变。
> - 修正：Claude 官方快照（一位小数）与整数事件交替到达时，不再在未重置的情况下来回跳动；真实大幅回升、重置与同刻冲突照常保留。
> - 改进：同一账号同时生效两份额度时，若另一份额度剩得更少，卡片直接写出受限上限；Google 两张预估卡颜色与右侧圆环统一；首屏数据齐全时状态角标显示“更新于”，真缺项按项点名。
> - 改进：总览 1280 宽四列对齐；DeepSeek 今日无用量写“今天没用”并动态标出 Token 流时段；Anthropic 活动改写“用量只算一半”，点账户大字直接切到该账户明细表，整轮诊断折进“排查用”，长时段保留置灰账号按钮并提示原因；OpenAI 计费说明改为每降 1 个百分点的取样口径；重写项目主页与双语 README。

### Added

- Bilingual Chinese and English interface across the web dashboard, tray menu, quick-look panel, compact window, and overlay strip. Existing installations stay in Chinese with zero translation overhead; new installations follow the system or browser language.

### Changed

- Quiet Claude scan rounds reuse unchanged folder listings and read only new quota rows, cutting steady-state CPU usage without reducing scan frequency or delaying usage recording.
- When two active limits apply to the same account and the other limit leaves fewer tokens, the card states the tighter cap directly. Google estimate cards now share the same low-balance color thresholds as the quota rings.
- Card headers and top-bar status show when numbers were updated once every visible figure is current, and name specific missing readings instead of showing an unexplained partial badge.
- Tightened overview labels for 1280px alignment, moved the Anthropic all-accounts daily total under the usage section, folded Anthropic forecast traces under Diagnostics, updated official offer wording to "use counts half", kept disabled account filter buttons on longer Anthropic flow ranges with an explanation, updated DeepSeek flow titles to track the selected range, and changed OpenAI billing notes to report plan units per 1% used.
- Rewrote the project web page and bilingual README files as a plain-language manual.

### Fixed

- Kept compatible finer Claude quota readings when whole-percent events arrive between decimal snapshots, cutting spurious upward bounces while preserving genuine quota increases, resets, and same-instant conflict detection.
- Fixed Windows path, CRLF checkout, and bilingual label checks in the public test suite.

## [6.8.0-beta.6] - 2026-12-28

A local beta. This entry is not a publication record.

> **中文摘要**
>
> - 改进：额度读数停更以后（超过约 15 分钟），剩余 Token 和美元会扣掉本机此后又用的，旁边写明“几点的百分之几 − 此后用的多少”。官方百分比照旧显示原读数和时刻。用两周的真实读数检验，停了 1–3 小时的误差：Claude 5 小时额度从约 18 个百分点降到约 1 个。Codex 读数停了以后的调用认不出账户，不扣。
> - 修正：账号认不出时，搜索和抓网页的用量计入“未归属”，不再漏掉。
> - 修正：点了 Anthropic 卡片的链接后，少数情况下会一直停在“正在核对账户”；只有后台调用的账户在账本重读时，当天的数会短暂消失。
> - 改进：DeepSeek 页的时间按钮也写成“1 小时”“7 天”。

### Changed

- Once a reading of a limit is old, what this computer has used since is taken
  off the Tokens and dollars it left, and the card says from which reading and
  how much. The official percentage stays the one that was read. A Codex call
  after the last reading names no account, so nothing is taken off there.
- The DeepSeek page writes its time spans as the other pages do.

### Fixed

- Searches and page reads of an account nobody knows count as unassigned.
- A clicked account card no longer waits for good when it learns late which
  account it is.
- An account with only Claude Code's own calls keeps its count while the ledger
  is read again.

## [6.8.0-beta.5] - 2026-12-28

A local beta. This entry is not a publication record.

> **中文摘要**
>
> - 新增：Claude 的各处用量合计加上 Claude Code 在后台另发的请求（搜索、抓网页、压缩上下文等），Anthropic 页单独写出其中多少。
> - 新增：Anthropic 两张账户卡先写“今日”；第一张卡写全部账户今日的合计，和总览是同一个数。
> - 改进：共用一份额度的两个模型写成“只用 Astra 时剩余 Token”“只用 Sol 时剩余 Token”，不会被当成可以相加的两份。
> - 改进：旧估算写明是按哪个时刻的百分之几算的；新估算到了，剩余、整轮和依据一起换，下面的卡片不移位。
> - 改进：Anthropic 卡上的“各模型用量”打开的就是这个账户的表；账本还没认出这个账户时先不跳，写“正在核对账户”。
> - 改进：确认用完的额度写“已用完”和重置时间；Fable 写明按共用还是专用额度算；Google 上方合计与 T3 记录两个数并列；时间范围统一写成“1 小时”“7 天”。
> - 改进：托盘先写重置时间，再写读数时间。

### Added

- The requests that Claude Code sends on its own are in every total of Claude:
  the overview, the periods, windows, models and charts of the Anthropic page.
  That page names their part and what they were for.
- The account cards say what was used today. The first one has the total of all
  accounts, the same number as the overview, and says when a part is missing.

### Changed

- Two models that draw on one limit say "if only this one is used", so their
  amounts do not read as two to add up.
- An older estimate names the reading that it was made from, beside the number.
- The link of an account card opens the tables of that account. While the ledger
  cannot name the account yet, the page stays where it is and says so.
- A limit that is confirmed to be used up says so with its reset. The card of
  Fable names the limit that counts. The two counts of a Google model stand side
  by side. Ranges are written in one way on all pages.
- The tray names the reset before the time of the reading.

## [6.8.0-beta.4] - 2026-12-28

A local beta. This entry is not a publication record.

> **中文摘要**
>
> - 修正：Claude Code 在后台另发的请求（网页搜索、压缩上下文等）以前只记了次数，没有记用量，额度换算因此有时报高。现在按 Claude Code 每轮自报的用量补上，用在额度换算里。用量页的合计下一版再加。
> - 修正：Anthropic 官方限时翻倍（到美东 1 月 3 日 19:00）一结束，“整轮”和“余”当场按平时的口径给，不再多报一倍。活动期间 Anthropic 页写明。
> - 改进：托盘的状态用词和 Token 写法与页面一致；没有剩余时写 $0。
> - 改进：查 Google 会话记录有没有变化时不再逐个打开。
> - 修正：Anthropic 页写着官方活动时，两张账户卡底部的用量行被模型卡盖住。

### Added

- The requests that Claude Code sends beside a conversation (web searches,
  compaction and others) are counted from what each turn reports about itself,
  and count in the value of a percent of a Claude limit. The usage totals on the
  pages do not include them yet.
- A table of published offers. While Anthropic's offer lets use count half, and
  from the moment it ends, a limit is worth what the official page says. The
  Anthropic page names the offer while it runs.

### Changed

- The tray uses the words and the Token format of the pages.
- Whether a transcript of Google Antigravity changed is asked by name, without
  opening the file.

### Fixed

- Searches sent in the same millisecond are all recorded, not one of them.
- No money left is written $0, not $0.0.
- While the Anthropic page names an offer, the line with the use of an account
  is no longer covered by the cards of its models.

## [6.8.0-beta.3] - 2026-12-28

A local beta. This entry is not a publication record.

> **中文摘要**
>
> - 修正：TokenScope 没开时用过的 Claude，补进账本后约 15 分钟内就进单价，不再最多等一天。
> - 修正：Codex 正在用时重开页面，OpenAI 的 Token 换算不再有最长 15 分钟的空档；详情里的读数时间不再往回跳。
> - 修正：Google 页下方的额度块和上方卡片用同一份读数。
> - 修正：总览的 Token 流和各家页面用同一套格子：按整分钟、整刻钟、整点切，过完的点不再变高变矮；没观测到的时段断开，不画成 0；最后没走完的一点画成空心。
> - 修正：Claude 走势选“24 小时”就是整 24 小时，和同页的模型用量表对得上。
> - 改进：查会话文件有没有变化时不再逐个打开，后台占用的处理器时间约少三成到四成。
> - 改进：任务表不再每行重复“原始记录正在活动”；图例里虚线画成虚线。

### Changed

- The task table says something about the original record of a task only when
  that record is archived, missing or unknown.
- Looking up the account of Claude messages from the desktop app starts from
  the receipts that still wait, not from every message (54 ms to 8 ms a round).

- Whether a conversation file changed is asked from Windows by name, without
  opening the file (Windows 11 24H2 and later; older versions work as before).
  The background work takes about 30 to 40 % less processor time.
- The last point of a Token flow that is still running is a hollow point with a
  dashed line leading to it.

### Fixed

- The Token flow of the overview is cut at whole minutes, quarters and hours for
  every provider, so a finished point keeps its amount. A time in which Codex
  was not observed is a gap by the rule of the OpenAI page, and no zero.
- The 24 hours of the Claude usage timeline are exactly 24 hours and add up to
  the model table of the same page.
- Claude usage that is stored more than a day after it happened counts in the
  price of a million tokens at the next renewal, not up to a day later.
- An OpenAI reading that names no account keeps its conversion when the one
  that proves whose it is becomes old first.
- The time of a verified reading in the OpenAI details no longer goes forward
  and back again while unnamed readings repeat it.
- The quota block at the foot of the Google page finds its reading by the id of
  the window when the source names no group.
- The legend of the charts draws a dashed line as dashed.

## [6.8.0-beta.2] - 2026-12-28

A local beta. This entry is not a publication record.

> **中文摘要**
>
> - 改进：Claude 的剩余 Token 按最近一天的用法折算，不再按近 30 天平均。原来的数普遍偏多。
> - 修正：官方读数变旧后，重开页面或重启服务，Token 换算不再消失，并注明是按几点的读数算的。Google 上最常见。
> - 修正：Google 的 5 小时额度到点后，旧格子不再和新格子重名并排。

### Changed

- The price of a million Claude tokens comes from the last day of use of that
  account and model, with at least a hundred calls, instead of the average of
  thirty days. Replayed over two weeks, the median error of the tokens left
  fell from 53% to 26% on one account and from 48% to 41% on the other.

### Fixed

- An official reading that has only grown old keeps its conversion to tokens
  after the page is opened again or the service restarts, with the time of the
  reading, until its round is over. This holds for OpenAI, Claude and Google.
  A reset, another account or plan, a conflict or a withdrawn reading still
  ends it.
- An older Google reading no longer returns beside the later one of the same
  limit once both rounds are over. The chart names the pools as the cells do.
- "明天" on the Google page turns into "今天" at once after a night in the
  background, and the Opus card no longer says the same thing twice.

## [6.8.0-beta.1] - 2026-12-28

A local beta. This entry is not a publication record.

> **中文摘要**
>
> - 新增：总览可按工具查看用量，覆盖 Gemini CLI、OpenCode、Cursor、Cline、Roo Code、Continue、Goose 和登记过的 Aider 项目。支持 Claude Opus 5.6 与 Sonnet 5.6 的官方标价。新的统一额度预估默认关闭，可按供应商开启。
> - 改进：重开页面或重启后先显示上次的数字并注明时间，新数到了再替换。各页、小窗和托盘对同一额度给出同一个数。额度曲线在重置、换号和缺数处断开。刷新、首屏和任务表读取更快。额度统一按时长称呼，当天和次日的重置写成“今天”“明天”。
> - 修正：换号后不再沿用前一个账号的数字，提前重置能及时认出，重置次数各页一致。Claude 未写完的回复会换成最终用量。原生窗口的白边、裁字和白色首帧已去掉。

### Added

- Overview can break usage down by tool as well as by provider. It reads local
  records of Gemini CLI, OpenCode, Cursor, Cline, Roo Code, Continue and Goose,
  and of Aider projects listed under `aiderProjectRoots` in `settings.json`. A
  call that several tools record counts once if the records can be matched.
  Windsurf and Copilot CLI are detected, but their usage is not read.
- Other tools can report usage to the local OpenTelemetry receiver. The tool
  panel offers setup snippets with the secret left out. Tools inside WSL are
  found only after `wslLocalDiscoveryEnabled` is turned on.
- Claude Opus 5.6 and Sonnet 5.6 have their list prices, so their usage shows
  an API-equivalent cost.
- A unified quota forecast for OpenAI, Claude and Google shows the Tokens left,
  the likely range and the evidence behind them. It is off by default. The
  `TOKENSCOPE_UNIFIED_FORECAST` environment variable enables it per provider.

### Changed

- A page opens with the numbers of its last look and says when they were read.
  They stay until something newer arrives, also while a source is slow or
  fails. A reset, another account or a withdrawn reading still removes them.
- After a restart through the bundled launcher the dashboard keeps its address,
  so an open tab goes on by itself and a new one starts with the last numbers.
- Every page, the compact window, the quota strip and the tray take a quota
  from the same list. The same pool no longer shows two numbers or two states.
- Quota curves break at confirmed resets, account changes and missing readings
  instead of drawing a line across them. The history survives restarts, range
  changes and a second tab.
- The time selected in a chart stays selected while the chart refreshes.
- The Claude page counts days from local midnight, as Overview does. Each
  period names its account and the usage that belongs to none.
- The OpenAI page shows the same counts as Overview, with estimates beside the
  exact number.
- An OpenAI model that was used too little in this weekly round takes its
  estimate from an earlier round, and the card says so. Without such a round it
  shows no estimate.
- New usage, new quota readings and T3 turns are read by themselves instead of
  rereading the whole history. Refreshes finish sooner and use less processor
  time, and the first view after a start no longer waits for a full preload.
- Long sums are rounded, with the exact figure under the pointer. The two
  half-empty rows on the OpenAI and Claude pages are filled.
- A limit goes by its length on every page ("7 天额度", "5 小时额度"), an account
  of Claude by one name, and a reset of today or tomorrow by its day. Older
  readings of a limit that is still read stand below, under "以前的读数".
- The minute that is still running is a hollow point at the end of the OpenAI
  Token flow, so that it no longer looks like a fall in use.
- The task list on the OpenAI page opens in under a second after a break,
  instead of two, and the ends of the flow chart are read in milliseconds.

### Fixed

- The numbers of a previous login no longer appear under the next one, on any
  provider page or in the small windows.
- An early Codex reset is confirmed by the next poll. An early Claude reset is
  accepted at once or with the next reading. Both could wait much longer, and
  one odd reading could hold back all later ones.
- Overview and the provider pages count the same resets, including those of the
  five-hour pools and rounds that a provider refills before they end.
- A Claude response first stored while it was still running now takes the
  finished counts. Responses already stored that way are corrected once.
- After a start, DeepSeek and Google begin with the last known T3 records, and
  mark them as partial. DeepSeek used to show a total that lacked T3 usage.
- Gemini usage whose source names no model is listed as "模型未记录" (model not
  recorded).
- The Codex coverage note names only real gaps. Empty files and oversized
  records without usage no longer count as unread.
- Reading the conversion no longer fails when a quota round is first seen after
  its own end.
- The native windows lost their white strip, hairline and white first frame.
  The quick look panel and the Codex strip show all text at their smallest
  size.
- Cancelling a Windows shutdown no longer leaves TokenScope stuck halfway
  through its exit.

## [6.7.0-beta.62] - 2026-12-20

This entry is not a publication record.

### Implemented in source

- The classic overview leaves a disputed balance unpriced until a newer
  reading arrives. Other accounts and windows keep their readings. Zero
  remains a valid balance.
- OpenAI model amounts expire at reset. The capacity card distinguishes
  measurements from this window, the previous window and both together.
  Conflicting endpoint values no longer produce a consumption rate.
- Claude Code records the API-equivalent cost of input, output and cache
  reads at their respective rates. It keeps refusals, manually recorded
  percentages and local USD budgets separate from official pool balances.
- Claude Code prompt counts no longer include the summary a compaction
  writes ("This session is being continued…") or the "[Request interrupted
  by user]" marker; a store counted by the older rule forgets its prompts
  once and re-reads every transcript (usage merges by message id).
- Unfinished history-backfill progress never rounds up: 99.99995 % shows as
  "99.9%", not "历史回填未完成 100%".
- Opening a newer instance's address in a tab that already shows the
  dashboard adopts its token. Only the fragment changed, so the page did not
  reload and kept the stale token, ending on "旧实例页面已停止".
- The Codex period totals refresh every minute instead of every five; the
  host already rebuilds the summary as new usage lands, so the dashboard
  showed totals up to several minutes behind for no saving.
- The Claude five-hour window reports recent spend over 15 minutes and
  the average across recorded activity. A refused request appears with
  its timestamp. Only a configured budget supplies a local spending limit.
- A Claude window now opens at the request that started it: the prompt typed
  shortly before the first reply, not the reply, which is written only when
  it finishes and can fall in the next ten-minute slot.
- "立即重新扫描" re-reads every Claude Code transcript from its first byte
  (rows are merged by message id, so nothing is counted twice), shows that it
  is running, and reports the files, size, time and anything it added. It
  used to repeat the incremental pass the live watcher had already done, so
  it visibly did nothing.
- Claude transcripts longer than one 32 MiB read are read to the end in one
  pass; a line cut by the read size was taken for a line still being written,
  so a large backlog advanced one chunk per pass.
- The Claude usage timeline can frame the current five-hour window
  ("本窗口": from its start to its reset, five-minute buckets on the window's
  own edges, the time still ahead shaded) and marks window starts and limit
  hits on the longer ranges.
- A first launch now opens what a later launch asks a running instance for:
  the dashboard for a plain launch, or the view named by `--start-view`.
  Startup launches and plain launches with "start minimized" still stay in
  the tray. The desktop's own launch branches sat after the production
  branch of an if/else chain and could never run, so a first double-click
  only started the tray icon and the dashboard opened on the second one.
- Claude Code five-hour windows follow Claude's own rule: a window opens at
  the first request after the previous one closed, rounded down to ten
  minutes (it used to round to the hour, which matched none of the recorded
  resets). A rejected request's `quotaLimits` (window type and exact reset
  epoch) is now read, and older notices recover their reset from the printed
  "resets 7:10pm (Asia/Shanghai)"; a recorded reset fixes its window's bounds.
- Repeated Claude limit notices in the same window count as one hit.
  Manual readings submitted to `POST /api/v1/claude/calibration` keep the
  original percentage and observation time alongside the local usage.
- Fork children no longer wait for parent pages that the parent opened after
  the fork: such a page holds nothing the child could have copied. A parent
  page that is still growing can release a child once its replayed prefix
  provably covers the fork (the next unreplayed token record is later than
  the fork plus a five-minute margin); children forked closer to the live
  tail keep waiting. A child whose every surviving parent page postdates the
  fork is reported as parent-unavailable instead of waiting forever.
- A targeted-root deferral is released to ordinary replay once its source
  leaves strict root scope (a newer page took over the session). The
  deferral used to persist indefinitely and blocked the page and every fork
  child waiting on it. Replayed rows carry ledger-ordinal keys, so events the
  collector already stored merge instead of being counted twice.
- The live collector seeds a fork child from its parent's anchor only when
  the child's first observed token is exactly one turn on top of that anchor.
  A sub-agent that counts from zero could overtake a small parent total and
  produce one inflated exact delta.
- A session model that was never recorded is filled by any observation,
  including a turn context older than the row's latest event; a recorded
  model is still never replaced by an older one. A once-per-process repair
  recovers missing models of already replayed sources from their turn
  context, so sub-agent usage is attributed to its own model.
- Codex usage keeps the execution model and service tier recorded for
  the turn. The rate card prices the different components of each response.
  Missing prices leave the amount unpriced. The older personalized
  exhaustion forecasts remain available only in offline replay tests.
- History backfill no longer stalls when Codex moves a rollout into
  `archived_sessions`: a vanished priority candidate is skipped instead of
  throwing on every batch, which had left every later source pending.
- Oversized records whose head proves a non-token type (Codex `compacted`
  histories above 16 MiB) no longer break the exact-delta chain in the live
  collector or the history replay. A one-time repair replays sources that an
  older build had rebased at such a record.
- Source-gap markers ignore baseline rows that a later exact row superseded.
- Per-model Codex quota forecast: a quota cost per million tokens is fitted
  for each model from past reset cycles (identity-link Poisson fit, recency
  weighting, prior toward the pooled rate, gap and external-usage exclusion)
  and shown with a rolling 14-day backtest against a single overall rate.
  Forked tasks and sub-agents inherit their parent's model.
- Claude Code provider: transcripts under `~/.claude/projects` are followed
  incrementally into a separate `claude-code.db`, with API-equivalent cost,
  per-model usage, five-hour windows, weekly pace, user budgets and limit
  calibration from transcript notices. The dashboard gains a provider switch.
- Plain-language labels for capacity, task, process and coverage cards.
- Expensive lifetime summary, capacity and complete task-catalog scans now use
  independent 5/15/10-minute snapshot-aged clocks with attempt pacing and run
  serially. One
  failed slice no longer forces every other slice to retry on the next minute,
  while live/process and chart refreshes retain their existing cadence.
- Foreground recovery no longer invalidates historical usage caches. The live
  endpoint returns the last published exact summary immediately and refreshes
  an expired generation single-flight in the background after the live query,
  so focus changes cannot make current cards wait on a full-ledger scan.
- Complete task catalogs have a bounded, generation-safe shared server cache,
  deduplicating the same query across browser tabs. Title, alias, tag, content
  purge/retention and settings changes invalidate presentation data, while
  title events and user paging continue through the lightweight catalog path.
- Usage-summary and capacity freshness now comes from the payload's real
  `generatedAt`; cached responses show their age instead of being relabelled as
  freshly generated when the HTTP request completes.

- Dashboard focus recovery now starts the expensive auxiliary generation only
  once. A queued live retry respects the auxiliary attempt clock instead of
  forcing another catalog/summary/capacity pass, so a slow local query cannot
  sustain its own retry loop.
- Dimensional usage and content aggregation now validate once per request key
  during an active dashboard lifetime instead of cold-expiring on a fixed
  timer. Failed automatic attempts back off for five minutes; range changes or
  the explicit refresh buttons can regenerate a snapshot while keeping the
  last-good value visible. Snapshot age still comes from the payload's real
  `generatedAt`, and the age label advances without another API request.
- The cold dimensional aggregation runs alone before content analysis and uses
  its own bounded two-minute deadline. A first-load ledger scan can therefore
  finish and seed last-good data instead of timing out while competing with a
  second disk-heavy optional query.
- Session-title notifications are completion-paced, single-flight and
  coalesced. Cards hidden by layout or an ancestor (including overlay pages)
  remain cold, while a visible authoritative catalog acknowledges all title
  events it actually covered without aborting user paging or sorting.

- The ten-second live snapshot no longer recomputes each recent session's
  lifetime exact-token ledger or materializes the complete attribution model.
  It reads only the recent Codex rows needed by live cards, while the slower
  authoritative session catalog retains exact values during browser merges.
- The frequent live task slice reads canonical sessions and source lifecycle
  directly instead of trusting the derived attribution projection. Full catalog
  routes retain their per-read projection completeness gate and legacy fallback,
  so reducing live reads does not weaken fail-closed attribution behavior.

- Official quota samples no longer remain permanently pending when a reset
  target changes or a low-watermark poll is missed. Strict low-watermark proof
  alone creates a reset event; other two-sample official transitions become
  current without inventing a reset. Existing pending rows can be reconciled
  only through a hash-bound, copy-first CLI workflow that preserves raw quota,
  terminal admissions, resets, and unresolved HOLD evidence.
- The live dashboard reuses one generation-bound usage summary instead of
  rescanning the complete token ledger every few seconds. Foreground catch-up
  rejects summaries from an invalidated generation while sharing a fresh
  same-generation build with concurrent visible cards.
- Browser API requests now have a bounded deadline. A hung endpoint can no
  longer retain global loading or foreground locks indefinitely; focus and
  hidden-to-visible recovery cancel the old request generation and preserve
  independently settled last-good slices.

- History replay now orders each uniquely identified parent source before its
  dependent child sources. A one-file batch can therefore finish a grown
  parent before retrying a conservatively blocked fork, instead of repeatedly
  consuming its only slot on the child. Parent identity, current trusted EOF,
  complete fingerprints, copied-prefix matching, semantic conflict quarantine,
  and exactly-once publication remain mandatory. Case-only stale path aliases
  are merged for ordering only, while aliases that disagree on their parent
  remain fail-closed.

- Strict no-history root replay now uses a three-state eligibility decision:
  missing collector EOF, a continuity marker, lifecycle, or unique-session
  proof is durably deferred and can never fall back to ordinary exact replay.
  The one legacy-marker exception is a genuine untrusted
  `startup_cold_replay_deferred` source: it may enter complete byte-zero replay,
  but only a newly derived v2 full-file proof can be published. Stable rejected
  evidence consumes the bounded assessment budget without repeated issue
  writes, changed evidence can be reconsidered, and both ordinary and targeted
  reads obey real file and byte limits without incomplete-line livelock.
  Canonical event timestamps and the normal local display timezone remain
  unchanged.

- Application exit now bounds single-instance IPC, History scheduler, and
  derived-read cleanup waits. The final WPF exit path observes only completed
  scheduler tasks and leaves process-lifetime synchronization primitives intact
  if cancellation misses the deadline, preventing a hidden process from
  retaining the dashboard ports indefinitely.

- Strict byte-zero root repair now works while Codex retains an idle append
  handle on the source JSONL. The proven prefix is locked only for the final
  verification and atomic publication window, so retained writers no longer
  cause a manual History batch to fail with HTTP 500; in-place changes remain
  fail-closed and later appends are reconciled as a trusted suffix.
- Every bounded History batch now prioritizes one database-proven, sealed
  parentless root before walking the ordinary historical inventory. This keeps
  strict byte-zero repair from being starved behind thousands of older files;
  the same full-file proof, fork rejection, byte budget, atomic publication,
  and exactly-once rules remain unchanged.
- A sealed, parentless root with no History checkpoint can now recover exact
  accounting only through a complete byte-zero JSONL replay. Admission binds
  collector EOF and continuity evidence, rejects forks, ambiguous identity,
  malformed or oversized records, and publishes samples, ordinals,
  fingerprints, session usage, checkpoint, and History marker in one SQLite
  transaction. Rejected evidence is durably deferred without a hot retry loop;
  already accepted events remain unchanged and a second replay is a no-op.
- Dashboard startup now binds the stable local host even when it begins in the
  background, and an already open stale page is blocked with an explicit
  recovery message. Token source gaps remain discontinuities and are visibly
  marked at every length; quota history remains one official straight-segment
  series and preserves its last valid path during refresh failures.

- A large canonical root that was conservatively deferred at startup can now
  resume exact live accounting from its independently verified History v2
  prefix without waiting for global idle. Admission requires a parentless root,
  a complete contiguous ordinal/fingerprint sequence, zero parse or oversized
  gaps, and a full continuity proof; fork and incomplete evidence remain
  baseline-only. Previously stored baseline observations remain immutable while
  their canonical ordinal rows are added exactly once, including across a
  restart.

- Returning to the dashboard now performs one bounded foreground catch-up. It
  flushes pending JSONL paths, probes at most 32 recently active known paths for
  a silently missed append, bypasses the established five-second live cache
  once, and refreshes visible Token, quota, and analysis surfaces in parallel.
  Unchanged catch-ups perform no database or WAL write, while normal background
  collection retains its one-second quiet / five-second maximum coalescing
  window.
- Quota history now renders exactly one current official series with straight
  `M/L` segments, preserves real reset discontinuities, and keeps the last
  proven path visible during refresh failures. The quota stroke has no glow or
  shadow, removing both Bezier fitting and the visual impression of a second
  overlaid curve.
- The quota view reports measured 60-minute, 12-hour and 24-hour rates.
  Capacity follows the observed reset cycle. Expired readings stay in
  history and no longer appear as current usage in replay summaries.
- Live and historical token ingestion recover a trusted `last_token_usage`
  delta after a cumulative-counter reset. Zero-token quota refreshes still
  advance their ordinal and checkpoint but no longer create zero-valued exact
  sample rows or inflate report sample counts.
- Codex resource totals now include the full subtree of a strictly verified
  OpenAI Codex desktop host as well as standalone exact `codex` roots. The Web
  dashboard removes the task-start heatmap, standalone prompt/response search,
  duplicate today card, price-equivalent fields, and task rename/tag controls;
  process rows retain full technical details behind concise role grouping.
- History backfill again has a bounded background scheduler. It obeys the
  stored enable/idle preferences, shares one gate with manual batches, rechecks
  activity after waiting for that gate, and reports scheduling, last-observed
  inventory, and evidence quality as separate states. The UI no longer equates
  a completed observed batch with a complete exact lifetime ledger.
- Valid compacted JSONL records up to 16 MiB now preserve the adjacent Token
  anchor across live collection, restart snapshots, and historical replay.
  Larger or unproven records remain fail-closed; zero-delta envelopes advance
  their ordinal evidence without creating a stored zero-valued Token row.

- The quota-consumption and reset history no longer applies a Bezier fitting
  curve between samples. Displayed samples are connected by straight segments,
  so the chart cannot visually invent intermediate rises or falls that were not
  observed; account boundaries and confirmed reset markers remain disconnected.
- Startup now loads the collector checkpoint catalogue once instead of issuing
  per-file SQLite reads across the history. Source lifecycle rows are written
  only for real present/missing/unknown transitions, and missing confirmations
  stop at the two-scan decision threshold, removing redundant WAL writes and
  letting the existing database serve the first dashboard view sooner. A new
  warm source larger than 16 MiB receives only a bounded foreground baseline;
  its full ordinal proof waits for the existing idle-maintenance gate, so
  opening the dashboard no longer waits for a multi-hundred-megabyte replay.
  Fingerprint-v10 startup discovery now reads the compact backfill source
  catalogue instead of union-scanning millions of legacy fingerprint rows;
  ongoing fingerprint writes retain their existing explicit dirty-source mark.
- Completed historical JSONL sources with an unchanged, conservative
  `untrusted` ordinal boundary are no longer reread in full at every cold
  startup. A later append remains baseline-only and advances the checkpoint;
  TokenScope does not promote an ambiguous generation to exact merely to save
  I/O. This removes a repeated 20.6 GB formal-library scan while preserving the
  existing rewrite and truncation fail-closed rules.
- The quota-consumption history now separates raw hover samples from a
  viewport-aware display path. It preserves series boundaries, endpoints and
  local extrema while bounding drawn points; confirmed reset anchors are
  clustered only for display and retain their aggregate counts and time range.
- Current quota-window lookup now uses the existing window/source/time index
  to select at most the two relevant candidates per series instead of ranking
  the full admitted history. On the formal database this reduced the isolated
  lookup from about 712 MiB of process reads to 0.24 MiB without changing the
  selected window or provenance. The shared dashboard snapshot also reuses one
  same-generation usage summary instead of scanning exact totals twice.
- Live JSONL changes are coalesced after one second of quiet and at least every
  five seconds during continuous activity. Repeated healthy-tail diagnostics
  are persisted at most once per 30 seconds, and pooled SQLite connections use
  an 8192-page automatic checkpoint interval so hot pages are not copied back
  to the main database after every default 1000-page WAL burst. A bounded
  10-second formal activity probe reduced collector writes from about 23.5 MiB
  to 13.1 MiB while exact token, rewrite, truncation and checkpoint tests stayed
  unchanged.
- OTel history loading, OTel retention, content retention, cold replay and
  source-lifecycle maintenance no longer compete with startup or the first
  dashboard request. Historical work begins only after its explicit grace and
  quiet/idle gate; live collection and the current summary remain available.

- The live overview and fixed usage summary now use independent bounded caches,
  so a live refresh no longer drags the full lifetime ledger through the shared
  dashboard snapshot. Frequent collector notifications preserve an established
  cache until its short TTL expires instead of invalidating it immediately.
- User-triggered task sorting, filtering, and paging omit the unchanged
  archived/other aggregate and retain the last proven aggregate in the UI.
  Advanced mode also defers low-priority report/content queries instead of
  starting every expensive read in one burst.
- Fixed-height two-column metric cards now adapt their inner spacing and size
  their content against the real card body. Resizing no longer creates a
  scrollbar solely because the content wrapper incorrectly consumed the title
  area twice; genuinely long tables and process lists remain independently
  scrollable.
- Trusted v2 JSONL appends now use the existing bounded edge-block continuity
  verification instead of rereading the complete committed source after every
  append. Initial indexing, legacy migration, and metadata-drift recovery keep
  full verification.
- Startup and watcher reconciliation load collector checkpoints in bounded
  snapshots instead of issuing one SQLite lookup per source. Completed sources
  whose length and timestamp still match their atomic checkpoint and continuity
  marker are reused without rereading their JSONL blocks; changed sources retain
  the existing fail-closed continuity verification and rebuild path.

- The 48-hour capacity summary no longer presents a negative or otherwise
  rejected quota change as consumption. Unavailable estimates now show the
  existing sample-insufficient state, and browser acceptance rejects a visible
  negative consumption value.

- Compact cards now use content-sized grid rows so persisted full-dashboard
  heights cannot collapse their tracks and overlap neighbouring cards. The
  overlay strip also clears its initial hidden state only in overlay mode.
  Multi-viewport acceptance now fails on compact card intersections or a blank
  overlay instead of treating zero-width hidden content as a pass.

- Removed the experimental canonical-exact aggregate indexes after real-database
  profiling showed no material reduction in live-overview reads, while initial
  construction added about 63 MiB to the database and about 221 MiB of process
  writes. Existing copies are dropped during initialization; the proven
  in-memory SQLite temporary workspace optimization remains enabled.

- Dashboard aggregation now keeps SQLite transient sort and materialization
  B-trees in memory instead of spilling read-only query workspace to the
  Windows temp directory. Canonical samples, quota admission, attribution and
  persisted database semantics are unchanged.

- Foreground Web refresh pacing is now measured from the completion of the
  previous live query rather than its start. Continuous Codex telemetry can no
  longer turn a slow large-database refresh into an immediate back-to-back
  query loop; in-flight SSE notifications remain coalesced and the existing
  recovery polling remains available after the cooldown.
- Real-corpus performance acceptance found that a visible large-database page
  still spent too much CPU on recovery reads. Live SSE refreshes now coalesce
  behind a ten-second completion cooldown, historical/catalog recovery runs at
  most once per minute, and automatic advanced-flow recovery runs at most once
  per 30 seconds while active. User-triggered range, sort, search, and layout
  actions remain immediate.

- Completed, unchanged JSONL sources now reuse a verified legacy continuity
  marker without automatically hashing the entire file to migrate it to v2 on
  startup. A real append still publishes a v2 proof through normal ingestion.
  This removes a second source of severe startup/cold-index disk amplification
  without changing exact-token accounting or deleting historical evidence.
- Automatic history backfill no longer treats an already complete file as
  pending work solely because its continuity marker is legacy v1. It also no
  longer loads the full continuity-marker catalog to find such migrations.
- Startup no longer launches automatic history-backfill batches or the full
  accounting-quality diagnostic. Historical recovery remains available through
  the explicit bounded "run backfill" action, and Source Doctor remains the
  explicit integrity-check path. This prevents idle launches from repeatedly
  scanning or rewriting a multi-gigabyte database.
- Hidden tray polling reuses the canonical shared dashboard result for up to
  five minutes instead of rebuilding the full usage/session snapshot every
  five seconds. Opening a compact, overlay, or full view still performs the
  existing immediate native/dashboard refresh; calculation and attribution
  logic are unchanged.
- Hidden runtime operation no longer schedules automatic history-fingerprint
  compaction. A single small fingerprint delta previously marked a source dirty
  and could make the five-minute maintenance loop rebuild that source's full
  legacy and compact history, causing severe SQLite temporary/main-file read and
  write amplification. The explicit CLI maintenance path remains available.
- The explicitly requested manual backfill path remains bounded to 4-16 files
  and 64-256 MiB per batch, holds the shared maintenance lease, and publishes
  its mutations to the collector only after the batch succeeds.
- The portable packaging contract now requires the merged payload to contain
  `TokenScope.Cli.exe` and its managed dependency/runtime files.
- The CLI exposes machine-readable, strictly read-only `status`, `doctor`, and
  `doctor --full` commands with an optional `--data-dir`. Exit codes are `0`
  for healthy, `1` for degraded, `2` for unavailable or incompatible, and `64`
  for invalid usage.
- A live non-empty WAL is handled without opening SQLite: `status` performs a
  bounded main-file header read and reports degraded, while both doctor modes
  fail closed. Full database and integrity inspection is reserved for a
  quiescent database so the source DB, WAL, and SHM remain byte-for-byte
  untouched.
- The process-tree sampler now distinguishes non-enforcing `observe` from
  explicit `EnforceBudget`, independently evaluates working set and private
  memory, and uses total-tree limits of 120 MiB (`hidden`), 250 MiB (`compact`),
  and 650 MiB (`dashboard`).
- Candidate metadata is aligned on `6.7.0-beta.33`; assembly compatibility
  remains `6.7.0.0` and the Windows file version is `6.7.0.33`.
- Quota-history paths now honor backend `SeriesKey` and `BreakBefore`
  evidence, so account/provenance changes create visible gaps instead of
  misleading vertical spikes or cross-series smoothing.
- The CLI keeps a portable `net8.0` target for the test harness and adds the
  same Windows Desktop target used by the App for the packaged `win-x64`
  executable. The packaging command selects that target explicitly and still
  rejects every same-name App/CLI payload whose SHA-256 differs.

### Focused source verification

- Synthetic read-only CLI specifications cover quiescent and live-WAL
  behavior, stable states and exit codes, corrupt/missing/incompatible inputs,
  invalid usage, and zero changes to the database directory snapshot.
- The short disposable-process resource contract passed all seven scenarios,
  including observe, custom pass/fail, incomplete collection, and parent-child
  total-tree aggregation. PowerShell parsing and verification-profile
  registration checks also passed.
- The beta.25 source baseline passed the 20-step full verification profile. Its
  first real portable publish then failed closed with `NU1004` because the CLI
  lock file lacked the `win-x64` runtime graph. Beta.26 recorded that graph and
  passed locked restore; its second real publish produced both App and CLI but
  the closed-world merge correctly rejected different same-name runtime-pack
  assemblies. Beta.27 aligns the packaged CLI with the App runtime pack; a
  locked restore and byte-for-byte shared-payload check passed before the next
  package trial.
- The beta.27 source candidate passed the expanded 21-step full verification
  profile: all .NET suites, architecture and SBOM contracts, resource/source/
  notice contracts, Web and desktop static checks, API smoke, and runtime
  accuracy completed with no failed or skipped steps.
- The beta.27 real publish then passed the App/CLI closed-world merge and failed
  closed when the license inventory could not attribute
  `Microsoft.Windows.SDK.NET.dll`. Beta.28 binds that assembly to the Windows
  targeting-pack version selected by the pinned .NET SDK, verifies the package
  content hash, archive hash and signature, and matches the published assembly
  to the verified nupkg entry. The vendor license URL and copyright are retained
  explicitly because this targeting-pack nupkg has no embedded legal file.
- The beta.28 source candidate passed all 21 full-verification steps with no
  failures or skips, including the strengthened unsigned targeting-pack
  substitution rejection.
- The beta.28 portable package assembled successfully and then exposed three
  verifier defects: the new CLI target-framework log field was not parsed,
  Windows PowerShell did not materialize redirected child-process exit codes
  until its process handle was acquired, and the active writer-lock file was
  treated as hash-readable. Beta.29 fixes those verifier contracts. The
  corrected verifier subsequently validated the existing beta.28 archive,
  CLI read-only commands, isolated App smoke, and preservation of the running
  formal TokenScope process and immutable user files.
- The frozen beta.29 source candidate passed the complete 21-step verification
  profile with no failed or skipped steps before release assembly.
- The beta.29 portable archive then passed the current package verification,
  including isolated App and CLI execution and preservation of formal user
  state. Installer assembly correctly failed closed because its expected live
  runtime exclusion set had not yet incorporated the verified writer-lock
  file. Beta.30 aligns that consumer contract and locks it in the source-
  snapshot test rather than bypassing the release gate.
- The beta.30 pre-commit source passed all 21 verification steps. A subsequent
  independent audit strengthened the installer-exclusion test from a whole-
  file string check to an exact seven-item AST contract with a comment-only
  negative case; that final focused contract also passed.
- The beta.30 portable package and installer passed their artifact gates, and a
  schema-10 online backup from the running formal database migrated in an
  isolated directory to schema 12 with all canonical row counts and the token
  delta vector conserved. The enforced hidden-resource run then failed closed:
  private memory remained below 51 MiB without abnormal growth, but total-tree
  working set peaked at 134.07 MiB against the 120 MiB limit.
- A controlled comparison with the official session-title index unavailable
  reduced hidden working set by about 13 MiB. Beta.31 therefore keeps the title
  service constructed and available but starts its refresh loop only when a
  dashboard or native view is requested; the dashboard path still performs its
  existing immediate refresh before serving data. This releases genuine hidden
  background work instead of manipulating the metric with `EmptyWorkingSet`.
- The frozen beta.31 source candidate passed all 21 full-verification steps
  with no failures or skips after the title-maintenance lifecycle change.
- The beta.31 hidden-resource candidate reduced peak working set from
  134.07 MiB to 125.93 MiB but still failed the 120 MiB gate. A controlled
  same-binary run with only the OTel listener disabled peaked at 114.81 MiB.
  Kestrel HTTP/1-only and connection-limit tuning still peaked at 125.39 MiB,
  confirming that the loaded web-host surface, rather than idle buffers, was
  the cost.
  Beta.32 therefore replaces the single loopback-only OTel endpoint's full
  ASP.NET/Kestrel host with a bounded IPv4 loopback transport while
  retaining exact path, bearer authentication, payload limits, response
  codes, health evidence, and cancellation semantics.
- The final beta.32 controlled hidden-state run completed all 45 samples as a
  single process and passed the 120 MiB gate: working-set maximum 116.12 MiB,
  P95 115.77 MiB, private-memory maximum 40.48 MiB, with no abnormal sustained
  growth. A separate fresh-database run against the real session tree peaked
  at 337.91 MiB working set and 243.36 MiB private memory while cold-indexing;
  it is retained as a failed cold-start boundary and is not represented as a
  hidden steady-state pass.
- The beta.32 pre-commit source candidate passed all 21 full-verification
  steps with no failures or skips. A subsequent narrow lifecycle-audit fix was
  followed by a complete OTel run (26/26) and App Release build with no warnings
  or errors; the full matrix was not redundantly rerun after that two-line state
  correction.
- The beta.33 source candidate passed all 21 full-verification steps with no
  failures or skips after quota-history rendering was aligned with the existing
  backend series-boundary contract.

### Package and release gates still open

- No beta.33 portable archive or installer has been assembled or installed,
  and package lifecycle checks remain to be run on the frozen candidate.
- The final installed-runtime gate must still confirm that the actual Codex
  OTLP/HTTP exporter is accepted by the bounded transport with clean receiver
  health; synthetic `HttpClient` and raw-socket coverage do not replace it.
- Release assembly must start from a clean Git revision snapshot, regenerate
  offline third-party notices from tracked lock files and verified local
  package inputs, then regenerate and verify hashes, SBOM, and provenance.
- This remains an unsigned pre-release. Signing credentials, timestamping, and
  any hosted build or release attestation are external release boundaries; no
  artifact has been signed, attested, or published.

## [6.7.0-beta.24] - 2026-08-11

### Added

- Schema 12 adds bounded source-observation validation, aggregated metering
  anomaly evidence, quota admission decisions, and immutable confirmed-reset
  sidecars. Epoch 1 remains authoritative and epoch 2 remains inactive.
- Quota history now carries additive `SeriesKey` and `BreakBefore` evidence so
  consumers can preserve account-switch boundaries without inferring identity.
- The supported one-shot Codex App Server adapter reads quota and optional
  account evidence in one initialized stdio process. Managed ChatGPT email is
  normalized, hashed immediately, and never returned or persisted as raw text.

### Changed

- Token parsing distinguishes absent usage fields from explicit numeric zero
  while preserving existing epoch-1 values and public DTO compatibility.
- Quota polling is driven by accepted JSONL activity and explicit dashboard
  demand instead of treating a long-lived Codex process as perpetual activity.
- Transient failures use bounded exponential retry with jitter and a minimum
  cooldown; permission, read-only, full-disk, protocol, and environment failures
  use a slow probe that ordinary background activity cannot bypass.
- Quota current state, history, and Runway consume admitted samples only.
  Suspicious drops remain pending until corroborated, while legacy unscoped
  samples remain explicitly visible for compatibility.

### Fixed

- Repeated watcher events, empty files, and old files rediscovered during
  reconciliation no longer create false activity wakeups or App Server loops.
- Same-minute quota observations with materially different values are retained
  without allowing caller-supplied fingerprints to bypass deduplication.
- `80 -> 0 -> 80` islands are rejected, terminal `80 -> 0` remains pending,
  and `80 -> 0 -> 1` yields one confirmed reset.
- Account A/B/A switches now create hard storage, history, and Runway segment
  boundaries; reset inference cannot cross an account switch.
- Optional account lookup timeout no longer discards an already received quota
  response, and every partial/timeout path still reaps the child process and
  releases the shared execution gate.

### Verification

- Release solution build: 0 warnings and 0 errors.
- Usage 9/9, core contracts 108/108, OTel 26/26, reliability 99/99,
  analytics 20/20, and history 41/41 passed (303/303 total).
- Schema-12 focused integrity tests passed 43 assertion sites; independent
  Slice C core audit reports no open P0 or P1 findings.
- The installed beta.21 process and schema-v10 user database were not stopped,
  migrated, copied, or modified.

### Known boundary

- The Core API now exposes quota series breaks, but the current Web renderer
  does not yet consume them. This beta does not claim the visible Web curve is
  segmented across account switches; that visual-layer work remains deferred.

## [6.7.0-beta.23] - 2026-08-11

### Added

- An inactive schema-v11 canonical metering foundation separates immutable
  source observations, uniquely owned token events, and supporting evidence.
  Epoch 1 remains the only active product-accounting epoch.
- Usage reports now expose additive Direct, Family, Inherited, and Unresolved
  exact-token attribution. Inherited fork context is provenance-only and
  therefore contributes zero tokens.
- Web, tray, compact, and overlay surfaces now consume one generation-safe
  Core dashboard snapshot instead of independently recomputing quota, current
  usage, and task identity.

### Changed

- Manual aliases affect display text only; they no longer promote technical or
  unattributed sessions into user tasks. Activity heatmaps, catalogs, and
  reports share attribution contract v2.
- The shared dashboard snapshot uses a five-second monotonic cache, one
  in-flight refresh, bounded consistency retries, and a visibly aged last-good
  result for at most 30 seconds during sustained concurrent writes.

### Fixed

- Missing session dimensions remain in exact totals as unresolved technical
  evidence without inflating user task counts.
- Snapshot invalidation during a build can no longer republish an obsolete
  generation or create an unbounded sequential retry storm.
- The original public 15-parameter `LocalDashboardHost` constructor remains
  available for binary compatibility while explicit snapshot injection uses a
  separate non-optional overload.

### Verification

- Release solution build: 0 warnings and 0 errors.
- Usage 9/9, core contracts 104/104, OTel 24/24, reliability 99/99,
  analytics 20/20, and history 41/41 passed (297/297 total).
- Independent Slice B audit: no open P0 or P1 findings.
- The installed beta.21 process and schema-v10 user database were inspected
  read-only and were not migrated, copied, stopped, or replaced.

## [6.7.0-beta.22] - 2026-08-11

### Changed

- Derived task-attribution refreshes no longer make dashboard requests wait for
  a full rebuild. Complete time-expired snapshots may be served while one
  coordinated refresh converges; dirty or incomplete snapshots fail closed to
  the canonical legacy query.
- Attribution rebuilds now prepare lineage and filesystem identity outside the
  SQLite write transaction, then publish atomically only when the source
  revision still matches.
- Automatic repository maintenance now requires an explicit lifecycle owner.
  The App and CLI share one maintenance coordinator; standalone repositories
  remain free of hidden background tasks and retain explicit rebuild support.
- Content retention waits for the collector's actual warm-index completion
  boundary instead of relying on timing.

### Fixed

- App and CLI shutdown drain background attribution work before releasing the
  maintenance coordinator or database process lease.
- Repeated collector startup is rejected instead of creating multiple workers
  for a single-reader channel.
- CLI endpoint discovery is published atomically, preventing readers from
  observing a partially written or exclusively locked endpoint file.

### Verification

- Release solution build: 0 warnings and 0 errors.
- Focused usage/attribution suite: 8/8 passed.
- Core contract suite: 103/103 passed.
- Reliability suite: 99/99 passed.
- Independent Slice A audit: no open P0 or P1 findings.

## [6.7.0-beta.1] - 2026-07-31

### Added

- Basic and advanced dashboard views, explicit layout-edit mode, per-display
  preferences, bounded heatmap dates, and consistent chart range controls.
- An authenticated, redacted support-summary download that excludes titles,
  paths, message bodies, and access tokens.
- Deterministic synthetic demo data and multi-viewport visual acceptance.
- Public repository documentation for architecture, accuracy, privacy,
  security, contribution, and release verification.
- Windows CI and focused, Public Beta, and full local verification profiles.
- Apache License 2.0.

### Changed

- Prompt and assistant-response indexing is disabled by default for new
  settings; an existing explicit opt-in is preserved.
- The dashboard uses progressive disclosure and clearer Chinese labels across
  the browser, tray, compact window, and overlay.
- Live Token Flow uses full-width, gap-preserving, gently smoothed geometry
  with fixed-pixel circular hover markers.

### Fixed

- Recoverable SQLite busy, locked, read-only, I/O, full-disk, authorization,
  and open failures no longer permanently stop quota polling.
- Basic-view metric cards align to the quota card, and the remaining history
  chart uses the full row when advanced cards are hidden.

### Release boundaries

- This Public Beta is an unsigned pre-release for Windows x64.
- It is Codex-only and does not claim parity with provider billing.
- Exact, estimated, and `legacy_unknown` accounting remain separate.
- Every binary asset must ship with a SHA-256 manifest from the same release
  set.

Historical private builds and internal release candidates are not public releases and are intentionally not assigned public version entries here.
