# 日志采集的冷热分层规则

任何按轮询方式读取“只追加的日志文件”的采集循环，不论哪个平台，都必须通过
`src/TokenScope.Core/IO/SourceFileTiering.cs` 的 `SourceFileTiering` 决定“完整一轮 / 热集一轮”，
不得自己手写完整轮间隔、热集判定或时钟回退逻辑。

## 组件规则

- 完整一轮在以下任一情况发生：首次运行；距上一次完整一轮**结束**已满完整间隔；
  单调时钟读数回退；调用了 `RequireFull()` / `Fail()`；上一次 `Begin` 给出的完整一轮没有以 `CompleteFull` 收尾
  （调用方漏写 `Fail()` 也安全）；当 `unlistedNameForcesFull: true` 时，收到上一次完整一轮没有列出的点名。
  间隔从结束算起：完整一轮无论多慢，两次之间都留有一整个间隔的热集一轮，机器越忙越不能把更多时间花在完整一轮上。
- 完整一轮结束时调用 `CompleteFull(开始毫秒, 当前 UTC, 本轮看到的文件, completedMilliseconds: 同一时钟的当前读数)`，每个文件给出路径、修改时间、
  `Unfinished`（是否未收尾）和可选 tag；它同时替换组件保存的“上次列出文件”。
- 热集由三部分组成：上次完整一轮时写入时间仍在热窗口内的文件、上次完整一轮标记为未收尾的文件、
  此后通过 `Name(path)` 点名的文件。热集一轮不列目录，只处理 `HotFiles`，不改完整轮的结论。
- 点名：`Name(path)` 可在任意线程调用；已列出的路径返回上次存储的拼写，未列出的按原样返回；
  `Named` 在 `Begin` 时一次性取走。
- 出错回退：列目录失败、读取失败或本轮抛异常时调用 `RequireFull()`（或 `Fail()`），下一轮必为完整一轮；
  热集里发现文件不存在或读不了时同样回退，文件保留到下一次完整一轮再判定是否已删除。
- 时钟：只用单调毫秒（`Environment.TickCount64`、`Stopwatch` 或可注入的 `Func<long>`）；读数回退按到期处理。

## 接入步骤

1. 加默认关闭的开关 `ColdFileTiering`（关闭时行为与原逻辑完全一致，每轮完整一轮），
   并加可注入的单调毫秒时钟供规格使用。
2. 每个独立目录或采集范围持有一个 `SourceFileTiering(完整间隔, 热窗口, unlistedNameForcesFull)`；
   有监听器或外部通知时调用 `Name(path)`，需要先知道文件拼写时把 `unlistedNameForcesFull` 设为 `true`。
3. 每轮用 `Begin(开始毫秒)` 决定完整或热集；完整一轮沿用原逻辑并在结束后 `CompleteFull`；
   热集只遍历 `HotFiles`，逐文件处理代码与完整一轮抽成同一段共用，不得复制。
4. 依赖“本轮看到全部文件”的状态或结论（如文件计数、过期游标清理）在热集一轮沿用上一次完整一轮的值。
   “完整 / 已追平”这类结论例外：热集一轮只能把它由真改为假（本轮有文件读失败、丢行或没读完），不能由假改回真。
5. 点名来源不只是文件监听：另一份数据若引用了这些日志（例如 T3 的轮次引用 Antigravity 会话），那份数据一变就要点名对应文件，
   或直接 `RequireFull()`，保证“日志不比引用它的数据旧”。
6. 任何一轮（完整或热集）读到新内容的文件，调用 `MarkRead(path)`：组件让它留在热集直到再下一次完整一轮。
   写入方一直不关闭文件时，最后写入时间可能不更新。本轮读失败的文件在 `CompleteFull` 里标为 `Unfinished: true`。
7. 在应用构造处（非夹具路径）把开关设为 `true`；夹具模式保持关闭。

## 必须补的测试

- 开关关闭时每轮都是完整一轮，行为不变；
- 首轮完整，完整间隔内是热集（新增文件间隔内不可见，到下一次完整一轮可见）；
- 热文件追加在热集一轮读到，且结果与完整一轮一致；
- 冷文件（超过热窗口且已收尾）追加要等到下一次完整一轮；
- 点名后热集读到（未列入的文件按开关决定是否触发完整一轮）；
- 列目录或读取失败（或本轮抛异常）后下一轮为完整一轮；
- 时钟读数回退触发完整一轮。

## 全 Harness 接入矩阵

前六行是既有接入，完整间隔、热窗口与上面的组件规则保持不变；后四行是新增的本地 Harness 日志采集器，同样必须通过 `SourceFileTiering`。

| 位置 | 完整间隔 | 热窗口 | `unlistedNameForcesFull` |
| --- | --- | --- | --- |
| `Ingestion/CodexResponseLedgerService`（逐响应主账） | 10 秒 | 10 分钟 | 否 |
| `Collectors/CodexRateLimitObservationCollector`（限流观测） | 30 秒 | 10 分钟 | 否 |
| `Collectors/CodexSpeedMonitor`（速度监测） | 30 秒 | 10 分钟 | 否 |
| `ClaudeCode/ClaudeCodeCollector`（Claude 转录采集） | 30 秒 | 10 分钟 | 是 |
| `T3Code/AntigravityTranscriptLedger`（Antigravity 转录日志） | 30 秒 | 10 分钟 | 否 |
| `ClaudeCode/ClaudeQuotaSignalCollector`（Claude 额度信号日志） | 60 秒 | 10 分钟 | 否 |
| `Harnesses/Collectors/GeminiCliCollector`（Gemini CLI 会话快照和追加日志） | 30 秒 | 10 分钟 | 否 |
| `Harnesses/Collectors/ClineRooCollector`（Cline / Roo Code 任务消息） | 30 秒 | 10 分钟 | 否 |
| `Harnesses/Collectors/AiderHistoryCollector`（Aider 仅已知工作区历史） | 60 秒 | 10 分钟 | 否 |
| `Harnesses/Collectors/ContinueCollector`（Continue.dev JSONL） | 30 秒 | 10 分钟 | 否 |

新增日志型采集器要点：

- 每个独立根目录持有一个 `SourceFileTiering(完整间隔, 热窗口, unlistedNameForcesFull: false)`；完整轮枚举失败、文件解析失败或热集文件丢失时调用 `RequireFull()` 并保留旧缓存；热集一轮只处理 `HotFiles ∪ Named`，不列目录，也不调用 `CompleteFull`。
- `GeminiCliCollector`（`gemini_cli`，T1）：Windows `%USERPROFILE%\.gemini\tmp`（`GEMINI_CLI_HOME` 可覆盖）与 WSL `~/.gemini/tmp` 下的 `<hash>/chats/session-*.json` 和 `session-*.jsonl`。快照用流式 `Utf8JsonReader` 跳过正文。JSONL 从上次完整换行处续读，截断或前缀首尾指纹变化时重读。超过 4 MiB 的行跳过并计入跳过数。会话 ID 取首行的 `sessionId`，缺失时用文件名去掉扩展名。同一 `gemini` 消息 ID 后补的用量覆盖原记录，工具调用更新不重复计数。缺时间戳或同时缺 `input` 和 `output` 时跳过，单边缺失按零处理。仅当报告的 `total` 与分项合计不符时标为 `partial`。
- `ClineRooCollector`（按构造参数区分 `cline` / `roo_code`，T3）：`%APPDATA%\<Code, Code - Insiders, Cursor, Windsurf>\User\globalStorage\{saoudrizwan.claude-dev,rooveterinaryinc.roo-cline}\tasks\<taskId>\ui_messages.json`（WSL 为 `~/.vscode-server` / `~/.cursor-server` 下的同名目录）。流式解析仅抽 `say == "api_req_started"` 内嵌 JSON 的 token 与成本字段，其余正文按字节跳过；缺缓存拆分时标 `partial`，`text` 超过 64 KiB 时按无效事件跳过。
- `AiderHistoryCollector`（`aider`，T4）：只读用户显式登记或已知活跃项目根下的 `.aider.chat.history.md`，绝不枚举 home 或全盘扫描；从尾注汇总行解析发送/接收/缓存与 `Cost`，全部标 `estimated`，不进入 `local exact` 合计。
- `ContinueCollector`（`continue_dev`，T3）：Windows `%USERPROFILE%\.continue\dev_data\*.jsonl` 与 WSL `~/.continue/dev_data/*.jsonl`。经 `SharedJsonlReader` 只读取完整换行并推进偏移，只接受 `timestamp`、`promptTokens`、`completionTokens` 均有效的行并记为 `exact`（不要求缓存拆分）；不完整尾行不推进检查点，截断或指纹变化时从头重读但以稳定事件键幂等。
- 日志型采集器在内存累计脏检查点，距首次变脏满 30 秒才批量写 `harness_checkpoints`；不得每轮写库。无新事件且无脏检查点的轮次不调用事件或检查点写入接口，`DisposeAsync` 在 2 秒预算内尝试补刷。

## SQLite 外部只读采集器规则

读取第三方 SQLite 库的采集器不走 `SourceFileTiering`，也不得复用 `HarnessUsageStore` 的连接（其连接为池化）。它们遵守同一套只读、签名增量与诚实降级规则：

| 采集器 | Harness / 权威层 | 外部库与候选位置 | 增量游标与关键约束 |
| --- | --- | --- | --- |
| `OpenCodeStandaloneCollector` | `opencode`（T1）；T3 关联会话归因为 `t3_code`，`inner_harness_id = opencode`，层级仍为 T1 | Windows `%LOCALAPPDATA%\opencode\opencode.db`、`%USERPROFILE%\.local\share\opencode\opencode.db`（`OPENCODE_DATA_DIR` 可覆盖）与 WSL `~/.local/share/opencode/opencode.db` | 校验 `session_v2` 与 `session_message`；只发射带完成时间且已定稿的 `assistant` 行；按会话 `seq` 增量，`parent_id` 映射父/根会话血缘；全模型全供应商，不再限定 DeepSeek 或 T3 会话 |
| `CursorUsageCollector` | `cursor`（T3） | Windows `%APPDATA%\Cursor\User\globalStorage\state.vscdb` 的 `cursorDiskKV` 表 | `rowid > $lastRowid` 且 `key LIKE 'bubbleId:%'`；SQL 只做 `json_extract` 标量列，不整段读取 `value`；每轮最多 512 行 × 8 批；WSL 只探测 `~/.cursor`（probe-only，不扫描 WSL 数据库） |
| `GooseCollector` | `goose`（T3） | Windows `%APPDATA%\Block\goose\data\sessions\sessions.db` 与 WSL `~/.local/share/goose/sessions/sessions.db` | 只接受显式契约的 `sessions` 表列；按会话累计快照计算正差值发射，累计值回退时重置基线；未知 schema 不解码 |

强制规则：

- **只读连接**：外部库一律使用 `Mode=ReadOnly; Pooling=False; DefaultTimeout=1`，在延迟只读事务内查询，`using` 在单轮结束时释放句柄，避免锁住 Cursor / OpenCode / Goose 自身写入；绝不读取凭据或认证表，也不调用厂商 API。
- **签名先行**：先调用 `SqliteFileSignature.Capture(path)` 读取主库与 `-wal` / `-shm` 文件头（最多 228 字节，不打开 SQLite 连接）；返回 `null` 视为不稳定，本轮跳过且不推进检查点；签名与上次相同且非全量扫描时直接跳过（0 次打开 SQLite、0 数据页读取）；签名变化才建立只读连接。签名未变化只代表不需要打开数据库，并不表示签名本身是零字节读取。
- **schema 守卫与诚实降级**：先校验必需表、列、`rowid`（如 Cursor 的 `cursorDiskKV` 不能是 `WITHOUT ROWID`）、JSON1 可用性与锚点字段；任何不符时返回 `ErrorCode = "unsupported_schema"`、`EventsRead = 0`，不伪造零值事件、不推进检查点、不抛未处理异常，并缓存该签名避免同签名重复打开。未知 schema 只允许新增显式适配器，不允许猜列。
- **定稿事件与游标**：`OpenCode` 用每会话 `seq`（T3 引用集合变化时重读受影响会话，并复用原 `EventKey` 重标归因）；`Cursor` 用 `rowid`（库中最大 `rowid` 小于已存游标时归零重扫）；`Goose` 用会话累计快照差值。游标写入 `harness_checkpoints.cursor_token`，随检查点按 30 秒合并延迟刷盘；空轮不写库。同一事件键只更新归因/去重状态，不重复改数值。
- **内存约束**：不得对大型 JSON 列或整库使用 `SELECT *`；已解析会话状态使用上限 64 的 LRU；单轮只在存在事件时提交一次 `UpsertUsageEventsAsync`。

## Probe-First 未安装零开销规则

所有本地 Harness 采集器实现 `IHarnessCollector`，先探测、后采集：

- **`ProbeAsync` 对每个候选根仅查元数据 stat**：采集器可按序探测多个候选根（如 Windows 默认路径、多 IDE 存储目录与已可达 WSL home），但每个候选根只允许路径拼接与属性/时间戳 stat（`FileInfo` / `DirectoryInfo`、`Directory.Exists` / `File.Exists` / `GetLastWriteTimeUtc`）；禁止打开 SQLite、读取文件内容、枚举目录或启动任何进程。单工具探测预算小于 1 毫秒，全部未安装探针合计小于 5 毫秒。
- **未安装零开销**：候选根不存在时返回 `NotInstalled`，`RootLocatorHash = null`；`CollectOnceAsync` 见到 `NotInstalled` / `Disabled` 直接返回全 0，不接触 store。调度器不为它创建 `SourceFileTiering`、不注册文件监听，也不在界面显示空卡；首次就是未安装的槽位不写 `source_diagnostics` 或 `harness_registry`，每 10 分钟复探一次，或由用户手动触发重新发现。
- **已安装调度与手动重扫**：`HarnessDiscoveryService` 在首屏启动后延后 3 秒开始首轮探测；最近 10 分钟有活动为 `Active`（每 30 秒采集），否则为 `InstalledIdle`（每 5 分钟）；探测/采集失败为 `Unavailable`（每 10 分钟重试）；配置禁用的工具只返回 `Disabled`，不探测。写盘语义按三类路径严格区分：（1）**首次未发现或从未可见的禁用槽位**：不采集用量，也不写 `harness_registry`（在尚无侧表历史的冷库上，`HarnessDiscoveryService` 自身保持 SQLite 0 写盘）；（2）**历史已持久化的可见槽位转为 `NotInstalled` 或 `Disabled`**：不采集用量（`collectedCount = 0`），允许写一次退役或禁用登记到 `harness_registry`，后续无变化轮次 `registryWrites = 0`；（3）**已安装槽位**：首次发现、有效状态或被跟踪元数据（如 `LastActivityAt`、`LastErrorCode`、`RootLocatorHash` 等）发生变化时更新 `harness_registry`，并在有新事件或脏检查点时写入本地观测侧表。手动调用 `POST /api/v1/harnesses/rescan` 会触发一次受限流且单飞串行化的 `HarnessDiscoveryService.RefreshAsync(forceProbe: true)` 发现与增量同步刷新：对所有第三方配置与外部数据源保持严格只读，遵循上述三类写盘规则并在响应中如实返回探测、采集与写入计数；在尚未建表的冷库上，无论是否已挂接 `HarnessUsageStore`，`GET /api/v1/harnesses/sources` 与未建表只读来源读取（包括无写入轮次的 `POST /api/v1/harnesses/rescan` 来源读取）均以 `Mode=ReadOnly` 与 `PRAGMA query_only=ON` 执行严格零建表、零写盘检查，侧表建表 DDL（`HarnessUsageStore.EnsureSchemaAsync()`）仅在主动采集写入或显式持久化写入（事件、检查点或登记行）时才会触发。
- **probe-only 采集器**：`ProbeOnlyHarnessCollector` 用于 Windsurf 与 Copilot CLI；`CursorUsageCollector` 在只有 WSL `~/.cursor` 时也只探测。`ProbeAsync` 返回 `InstalledIdle` 或 `NotInstalled`（配置禁用时返回 `Disabled`，元数据访问失败时返回 `Unavailable` 及受控机器错误码），`CollectOnceAsync` 恒返回 0 事件且不调用 store，`MetadataJson` 为 `{"collector":"probe_only"}`；不逆向 Windsurf 私有 `.pb`，不读取 cookie / token，不调用厂商 API。
- **Source Doctor 可选源**：`harness:<id>` 与 `otel:<slug>` 是可选源，`not_installed` / `installed_idle` / `disabled` 为中性状态；可选源不可用或 `unsupported_schema` 只反映在可选状态，绝不让核心 `CoreState` 变红。既有 Codex / Claude Code / Antigravity 核心源判定保持不变。
- **退出清理**：服务停止时取消循环并在有界超时内释放采集器（`DisposeAsync` 总预算 2 秒），采集器补刷尚未落盘的检查点。

## WSL2 本地 UNC 安全白名单规则

Windows 宿主上的 WSL2 本地发行版由 `WslLocalHomeResolver` 发现，默认关闭（需在 `settings.json` 中显式设置 `wslLocalDiscoveryEnabled: true` 才会探测，避免访问 `\\wsl.localhost\...` 通过 Plan9 唤醒已停止的发行版），开启后不经由 shell：

- **零进程唤醒**：只读注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss`（`DistributionName`、`DefaultUid`、`State`），绝不调用 `wsl.exe` 或任何第三方子进程；排除 `docker-desktop*`；`State == 0` 的发行版直接跳过，不触发启动。
- **只放行本地 WSL 回环 UNC**：仅接受 `\\wsl.localhost\<已登记发行版>\home\<user>\...` 与 `\\wsl$\<已登记发行版>\home\<user>\...`（正斜杠等价接受，规范输出统一为 `\\wsl.localhost\...`）。发行版必须命中注册表已登记集合；路径必须且只能以 `home\<user>` 开头，拒绝 `.` / `..`、空段、`:`（备用数据流）、控制字符与通配符；`/etc/...`、`/mnt/...` 等越界路径拒绝。
- **其他 UNC 100% 拒绝**：`\\fileserver\share`、`\\192.168.x.x\...`、`//server/share` 等全部继续拒绝。`ClaudeProjectRoots` 与 `T3NativeEvidenceReader` 只放行经 `WslLocalHomeResolver` 验证的本地 WSL 路径，其余 `\\` 路径仍按原逻辑返回“网络路径不采集”。
- **有界探测与退避**：可达性探测单次超时 150 毫秒；失败记 `wsl_stopped`，5 分钟内不再探测；可达后读取 `/etc/passwd`（最多 64 KiB）按 `DefaultUid` 解析 home，失败记 `wsl_home_unresolved` 并同样退避 5 分钟；探测成功的结果也按 5 分钟刷新，同一发行版不堆积并发探测。
- **逃逸校验与槽位隔离**：WSL 路径逐段检查 `ReparsePoint`，防止符号链接逃出 home；WSL 路径统一用 `WslLocalHomeResolver.CombinePath` / `CombineHomePath` 拼接。WSL 槽位记为 `wsl:<distro>`，与 Windows 的 `windows` 槽位独立保存检查点；`/mnt/c/...` 指向同一物理目录时依靠去重指纹防止双计。
- **当前可用的 WSL 根**：Claude Code（`~/.claude`）、T3 实例配置中指向 WSL 本地路径的 `homePath`（原生证据路径门）、OpenCode（`~/.local/share/opencode/opencode.db`）、Gemini CLI（`~/.gemini/tmp`）、Cline / Roo Code（`~/.vscode-server` / `~/.cursor-server` 的 globalStorage）、Aider（已登记的 WSL 项目根）、Continue（`~/.continue/dev_data`）、Goose（`~/.local/share/goose/sessions/sessions.db`）与 Copilot CLI（`~/.copilot/session-state`，仅探测）。WSL Cursor 只探测 `~/.cursor`，不扫描 WSL 数据库；既有 Codex 主会话采集器不在本白名单的自动扩根范围内，仍使用其配置的本地根。
