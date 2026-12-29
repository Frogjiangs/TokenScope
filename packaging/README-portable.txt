TokenScope for Codex（Windows x64 便携版）

启动
1. 解压整个文件夹，不要只复制 TokenScope.exe。
2. 双击 START_TOKENSCOPE.cmd（或 TokenScope.exe）。
3. 默认打开低开销原生紧凑窗并驻留系统托盘；左键托盘打开紧凑窗，双击托盘用系统浏览器打开完整仪表盘。
4. 悬浮条、完整仪表盘和“退出 TokenScope”均在托盘菜单中；关闭小窗不会退出后台采集。

数据与隐私
- 仅读取 %CODEX_HOME%\sessions 和 %CODEX_HOME%\session_index.jsonl；未设置 CODEX_HOME 时读取 %USERPROFILE%\.codex 下的对应文件。
- 数据库、设置和运行日志保存在 %LOCALAPPDATA%\TokenScope。
- 按本项目需求，默认开启用户/助手文本索引；可在设置中关闭。不会保存工具参数、推理内容、system/developer 消息，所有索引保存在本机。
- Root 会话默认使用智能标题：手工别名优先，其次是 Codex 官方 session_index.jsonl 标题；两者都不存在时明确显示“未命名任务 · ID …”。智能模式不会从 Prompt 猜标题；详细模式才额外展示 Prompt 上下文。子代理优先显示昵称，其次显示 Codex 官方标题，仍无可靠名称时显示“未命名子代理 · ID …”。稳定 ID 模式继续作为可选项保留。
- 项目身份优先采用实际工具 workdir。若外层 Git 工作树中存在带 .sln/.csproj/package.json/pyproject.toml 等明确清单的嵌套项目，界面显示嵌套项目名，同时保留外层工作树与仓库身份用于聚合；不会再把所有子项目都显示成外层目录名。
- 会话目录默认隐藏“来源连续确认缺失至少 2 次、超过 7 天且无 Token、工具、消息、额度、标题、标签或子节点”的非 Root 历史空壳；“显示历史空壳”可随时恢复查看。该功能只改变目录投影，不删除数据，也不改变 exact Token 表。

Codex 官方 OpenTelemetry（可选）
- 完整仪表盘可复制本机安全配置片段；TokenScope 不会自动修改 Codex config.toml。
- 手动合并配置片段后重启 Codex。接收器设置或端口变化后需先重启 TokenScope。
- OTel 数据与本地 JSONL Token 总览分开保存和展示，避免双计。
- OTel 卡片汇总最近 24 小时；原始 OTel 元数据默认保留 14 天且最多 25 万行，每 6 小时逻辑清理。
- “OTEL READY”只表示本机接收器正常；最近批次时间单独表示数据新鲜度，Codex 空闲不会被误报为接收器故障。
- 若关闭接收器，也请在 Codex config.toml 设置 exporter = "none" 并重启 Codex，避免持续重试离线端口。

运行要求
- 64 位 Windows 10 版本 2004（19041）或更高版本。
- 包类型：{{PACKAGE_RUNTIME_REQUIREMENT}}
- 框架依赖包除 .NET 桌面运行时外，还需要 ASP.NET Core 8.0 Runtime（x64）；装了 .NET 8 SDK 则两者都有。
- 完整大屏使用系统默认浏览器；正常托盘、小窗和悬浮条不启动 WebView2 子进程。

校验
- SHA256SUMS.txt 列出包内每个文件的 SHA-256。
- PowerShell 示例：
  (Get-FileHash .\TokenScope.exe -Algorithm SHA256).Hash

只读状态命令
- 查看默认数据目录：.\TokenScope.Cli.exe status
- 检查指定数据目录：.\TokenScope.Cli.exe status --data-dir "D:\path\to\TokenScope"
- 快速完整性诊断：.\TokenScope.Cli.exe doctor --data-dir "D:\path\to\TokenScope"
- 深度完整性诊断：.\TokenScope.Cli.exe doctor --full --data-dir "D:\path\to\TokenScope"
- status 和 doctor 只读打开现有数据库；数据库或目录不存在时不会创建文件。
- 退出码 0 表示健康，1 表示可读取但已降级（例如需要升级 schema），2 表示不可用或不兼容，64 表示命令参数无效。

排错
- 查看 %LOCALAPPDATA%\TokenScope\runtime.log。
- 若提示已经运行，请从系统托盘打开已有实例。

2026-07-27 预览数据库升级
- 第一次使用本最终便携版无需任何操作。
- 如果运行过当天较早的开发预览构建，请先退出旧实例，再直接启动本版本；无需重命名 %LOCALAPPDATA%\TokenScope。
- 本版本会把 v3/v4/v5 数据库事务式升级到 v6：保留已验证的 exact token 行、额度样本和采集 checkpoint，并补齐稳定的仓库/工作树身份、会话谱系、官方标题、来源生命周期及兼容性元数据。升级失败会回滚并保持待修复状态，不会把旧 Prompt 解释成标题，也不会静默全量重算 Token。
- 重要升级前仍建议备份 %LOCALAPPDATA%\TokenScope\tokenscope.db；如 Source Doctor 显示待修复或兼容性告警，请保留备份和 runtime.log 以便诊断。

限制
- “便携版”指应用文件无需安装；用户数据仍保存在 %LOCALAPPDATA%\TokenScope。
- 发布包会在“运行要求”中明确标注自包含或框架依赖模式。
- 完整大屏由系统浏览器承载；紧凑窗和悬浮条是原生 WPF，不常驻 WebView2 子进程。
