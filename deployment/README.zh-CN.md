# Windows Chrome 启动器

双击已安装的“TokenScope（Chrome）”即可启动服务并打开 Chrome。已有服务时直接复用；首次启动无需先在后台运行一次。

安装目录沿用以下结构：

```text
Start-TokenScope.ps1
app-current/TokenScope.dll
dotnet/dotnet.exe
data/
claude-attribution/claude_account_reconciler.py
claude-attribution/claude_desktop_run_evidence.py
```

启动器继续使用随包附带的 Microsoft .NET 运行时。只有端点的 owner 确属此安装目录的运行时及 DLL、并且本地 `/health` 返回 `ok` 后才打开 Chrome。连续或并发双击共用一次冷启动。`-Background` 仍只启动服务，不打开浏览器；Claude 账户证据采集继续跟随当前服务 PID。

## 看各供应商的用量

在顶部选择 **OpenAI、Anthropic 或 Google**。用「来源」在原生账本和 T3 记录间切换。要核对两边是否记了同一笔用量，选「跨供应商核对」：确证重叠只算一次，不能把两个来源的总量直接相加。供应商看实际供给渠道，模型名不能证明它消耗了哪个账户的额度。

- **OpenAI**：总览独立读取滚动 48 小时精确用量。选「按模型」查看每 1% 的可用 Token、剩余量和时长。每行假设剩余额度只供这款模型使用；按费率和工作构成换算的估值与联合计量可证范围分开看。
- **Anthropic**：选「账户」查看学校、个人或全部本机记录。用「额度池」看原生读数和重置时刻，「本机预算」单列本机估算。全机重叠不代表当前账户的交集。
- **Google**：从 T3 记录查看 Antigravity 的滚动用量与已缓存的额度窗。先看探测时间；相同组内的窗口不能相加。各供应商的 T3 明细可按模型或实例查看，时间范围同时作用于总量、趋势和明细。实例是调用入口，不是已验证的计费账户。

### 看懂「按模型」里的三个数字

- **每 1%**：假设接下来的输入、缓存命中和输出构成不变，这款模型每消耗一个百分点大约能处理多少 Token。换了工作负载，数字也会变。
- **每小时**：近 60 分钟与近 24 小时各按实际调用汇总，空闲时间也在分母里。套餐单位/h 除以每点标尺才是折算点/h。官方趋势用同窗首末读数的实际间隔，可能不足一天。
- **仅此模型的时长**：假设接下来的全部工作都改用这一款，并维持当前总吞吐。各行是不同方案，不能相加，也不能当作只替换部分代理的效果。

若提示“上次观测”，先看余量旁的时刻。刚刷新的是计算结果，额度读数可能早已过期。要查今天的子代理用量，从「分析」进入「子代理活动」，核对父任务、实际模型和待拆分量；切换协作事件的时间范围不会改变今日小计。

开发者可在源码根目录运行 `node tests/TokenScope.Ui.Specs/t3-dashboard-chrome.spec.mjs`，用本机 Google Chrome 检查模型切换、范围和不同计量状态；加 `--endpoint <安装目录>/data/dashboard-endpoint.json` 可检查正在运行的本地实例。

要验证**新模型落盘后页面自行更新**，运行下例。使用支持 `--fixture-root` 的版本和一个不存在的输出目录。脚本只向这个目录中的合成来源写入数据，在后台 Chrome 等待页面自动更新，再核对同一线程第二轮的新模型曲线。附加 `--include-native true` 可同时验证 Codex 和 Claude 原生记录追加。

```powershell
node tests/TokenScope.Ui.Specs/t3-live-turns-smoke.mjs `
  --runtime C:/TokenScope/dotnet/dotnet.exe --app C:/TokenScope/app-current/TokenScope.dll `
  --output C:/TokenScope-tests/new-live-run
```

## 失败时先看启动日志

- `data/startup.log`：启动进程、就绪时间及失败原因，地址中的认证 fragment 会被移除。
- `data/startup.stderr.log`、`startup.stdout.log`：.NET 子进程的原始错误和输出。
- `data/runtime.log`：应用进入自身启动逻辑之后的错误。

下次冷启动会把上一组启动日志保留为 `.previous`。子进程非零退出会立即报错，不再继续空等 60 秒。

`0x800711C7` 表示 Windows 应用程序控制策略拒绝了程序集。修复发布信任需要使用受信签名的安装包，或由组织管理员批准该版本；启动器不会改变 Windows 策略或改用其他 host 继续尝试。

## 隔离验证候选版本

从源码根目录运行，输出目录必须尚不存在：

```powershell
.\deployment\Test-TokenScopeLauncher.ps1 `
  -RuntimeDirectory 'C:\TokenScope\dotnet' `
  -AppDirectory 'C:\TokenScope\app-current' `
  -OutputDirectory 'C:\TokenScope-tests\new-run'
```

测试复制候选程序及运行时，使用独立数据目录、空会话目录和应用已有的 `--isolated-instance` 模式。它检查运行时早退、策略错误诊断、并发冷启动、启动 PowerShell 退出后的进程寿命、暖启动复用及账户采集器归属；结束时只停止该测试目录中的实例。结果在 `result.json`。

隔离阶段手动启动可用：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Start-TokenScope.ps1 `
  -Background -IsolatedInstance -SessionsRoot .\empty-sessions
```

这条命令应在独立候选安装目录中执行。正式桌面快捷方式保留原来的无参数入口，发布后再从该入口确认 Chrome 实际打开仪表盘。
