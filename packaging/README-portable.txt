TokenScope 6.7.0-beta.62 | Windows x64 portable Public Beta
Windows 10 version 2004 (build 19041) or later
Runtime: {{PACKAGE_RUNTIME_REQUIREMENT}}
Note: Framework-dependent packages also require ASP.NET Core 8.0 Runtime (x64), or the .NET 8 SDK.

Get started
1. Check the ZIP against SHA256SUMS.txt from the same release. In PowerShell,
   run Get-FileHash .\your-download.zip -Algorithm SHA256 using the actual name.
   This beta is unsigned. Windows may show an unknown-publisher warning.
2. Extract the entire ZIP to a new folder. Run TokenScope.exe or
   START_TOKENSCOPE.cmd. Keep the DLLs and wwwroot folder together.
3. Click the tray icon for Quick Look. Double-click for the browser dashboard.
   Select a provider and check the observation time beside its quota. Open
   Source Doctor if a reading is missing. Only available sources show data.
4. Closing a window leaves collection running. Use Exit TokenScope in the
   tray menu to stop collection before upgrading or backing up your data.

Local data
The default folder is %LOCALAPPDATA%\TokenScope. It holds databases, settings
and runtime.log even after you remove the program folder. Message capture is
off by default. Titles, account labels and paths can still be sensitive.
Keep dashboard URLs, real logs and databases private. The local OpenTelemetry
receiver defaults to 127.0.0.1:4319. Client export is configured separately.

Read-only diagnostics (PowerShell in the extracted folder)
- .\TokenScope.Cli.exe status
- .\TokenScope.Cli.exe doctor
- .\TokenScope.Cli.exe doctor --full
- Append --data-dir "path\to\data" if you use a custom data directory.
- Exit codes: 0 healthy, 1 degraded, 2 unavailable or incompatible, 64 invalid arguments.
If a non-empty SQLite write-ahead log is active, status is limited. Exit the
app before running doctor. The SHA256SUMS.txt inside the ZIP covers its files.

简体中文 | 快速上手
1. 需要 Windows 10 2004 或更高版本（x64）。先对照同一发布页的 SHA256SUMS.txt
   核验压缩包。此测试版未签名，Windows 可能提示发布者未知。
2. 完整解压到新文件夹，运行 TokenScope.exe 或 START_TOKENSCOPE.cmd。
3. 单击托盘图标打开速览，双击打开浏览器仪表盘。缺少读数时查看来源诊断。
4. 关闭窗口后仍会采集。升级或备份前，请从托盘菜单选择“退出 TokenScope”。
5. 数据默认保存在 %LOCALAPPDATA%\TokenScope，删除程序目录后仍会保留。
   默认关闭消息正文索引。请勿公开仪表盘地址、真实日志、账号信息或数据库。
