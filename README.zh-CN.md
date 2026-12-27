<div align="center">
  <img src="docs/assets/tokenscope-hero-banner.svg" width="100%" alt="TokenScope · Windows 上的 OpenAI、Anthropic、Google 与 DeepSeek 用量监测">
  <h1>TokenScope</h1>
  <p><strong>长任务开始前，在 Windows 托盘看清额度还剩多少、何时重置，换个模型还能用多少 Token。</strong></p>
  <p>
    <img src="https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square" alt="Windows x64">
    <img src="https://img.shields.io/badge/.NET-8-512BD4?style=flat-square" alt=".NET 8">
    <a href="CHANGELOG.md"><img src="https://img.shields.io/badge/Beta-6.7.0--beta.62-40618A?style=flat-square" alt="6.7.0-beta.62"></a>
    <a href="PRIVACY.md"><img src="https://img.shields.io/badge/Local--First-087F68?style=flat-square" alt="本地优先"></a>
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache--2.0-475569?style=flat-square" alt="Apache-2.0"></a>
  </p>
  <p>
    <a href="README.md">English</a> &nbsp;|&nbsp; <b>简体中文</b> &nbsp;·&nbsp; <a href="https://frogjiangs.github.io/TokenScope/?lang=zh">🌐 在线双语官网</a> &nbsp;·&nbsp; <a href="#为什么选择-tokenscope">为什么选它</a> &nbsp;·&nbsp; <a href="#核心工程特性">核心特性</a> &nbsp;·&nbsp; <a href="#界面预览">界面预览</a> &nbsp;·&nbsp; <a href="#快速上手">快速上手</a> &nbsp;·&nbsp; <a href="CHANGELOG.md">更新日志</a>
  </p>
  <a href="docs/assets/zh-overview-light.png"><img src="docs/assets/zh-overview-light.png#gh-light-mode-only" width="100%" alt="浅色总览，查看四个平台的用量、额度曲线与重置时间"></a>
  <a href="docs/assets/zh-overview-dark.png"><img src="docs/assets/zh-overview-dark.png#gh-dark-mode-only" width="100%" alt="深色总览，查看四个平台的用量、额度曲线与重置时间"></a>
  <br>
  <em>总览 · 截图使用模拟数据，点击可查看大图。</em>
</div>

<a name="为什么选择-tokenscope"></a>

## ⚡ 为什么选择 TokenScope？

5 小时额度还剩 **70%**，本周却只剩 **3%**。即使短期额度马上重置，下一轮重构也可能卡在周限额上。
在 TokenScope 里，你可以并排看这两个窗口，也能沿着用量高峰查到具体的 Codex 项目、模型和子代理。

| 遇到的情况 | 普通日志脚本 / 常规监控 | TokenScope |
| --- | --- | --- |
| 从旧会话分叉，稍后续跑 | 逐行累加，父会话的历史也算进来 | 核对父会话指纹，剔除继承记录和重复响应 |
| 同一轮调用出现在 T3 Code 和原生客户端 | 两份报表相加，一次调用算了两遍 | 精确匹配的响应只记一次，归属不明的单列待核 |
| 额度突然显示为零 | 缺失值补零，看不出是采集中断还是额度耗尽 | 区分读数缺失、快照过期和已确认的 0% |
| 切换账号或额度重置 | 折线横跨两个账号，看起来像额度突然回升 | 按账号和确认的重置时刻分段，保留前一段历史 |
| 多个模型共用一笔余额 | 一个百分比，很难判断该选哪个模型 | 按模型分别估算可用 Token，标明共用同一笔余额 |
| 写代码时想瞄一眼余量 | 切到浏览器或终端刷新 | 单击打开原生 WPF 速览，悬浮条常驻也不抢焦点 |

<a name="核心功能"></a>
<a name="核心工程特性"></a>

## 🛠️ 核心工程特性

### 1. 本地精确账本，按响应跨来源去重

Codex 会话分叉时，本地账本逐条比对父会话的事件指纹，剥离继承的历史，把子代理新增的用量记在各自名下。
T3 Code 和原生客户端都记下了同一次调用时，[核算引擎](src/TokenScope.Core/Analytics/OverviewProjection.cs)按会话和轮次核对，精确匹配的只算一次，归属不清的单独列出。
Claude Code 续跑时按消息 ID 去重，经由 Claude Code 发出的 DeepSeek 请求单独记账，不参与 Anthropic 的用量合计和额度换算。

| Codex 账本分层 | 这笔数是怎么算出来的 |
| --- | --- |
| `local exact` | 有可复核的本地事件、顺序和指纹，只计新增量。累计值从 1,000 变成 1,200，再读到 1,200，总共只新增 200。 |
| `estimated` | 能还原总量，但缺少逐次响应的细节。按时间分摊的结果单列为估算。 |
| `legacy_unknown` | 保留来源信息不足的旧记录，排除在精确合计之外。 |

### 2. 按账号和重置边界还原额度历史

**剩余 0%** 表示平台确认额度已用尽，读数缺失时曲线留空，过期快照标出上次读取时间。
切换账号或确认额度重置后，曲线另起一段，预计重置时间的小幅波动不会把同一段曲线切碎。
切到单日视图或启动时暂时没读到数据，都不会覆盖长期记录，重启后仍能查看已保存的完整曲线。

### 3. 共享额度池里，换个模型还能用多少 Token？

同一账号的额度从 70% 降到 65%，这 5 个百分点对应多少 Token？
TokenScope 把两次官方读数之间的本地用量与这段时间的额度变化对齐，按模型换算同一笔余额还能支持多少 Token。
样本不足时保留平台读数，窗口一重置，上一轮估算就自动失效。

> 假设模型 A 还可用约 **8 万 Token**，模型 B 还可用约 **5 万 Token**。两行代表同一笔余额的两种用法，**不能相加成 13 万**。

### 4. 原生 WPF 托盘速览与不抢焦点的悬浮条

单击托盘图标查看余额和重置时间，按 <kbd>Esc</kbd> 收起，也可以把**四家额度条**或 **Codex 性能条**挂在编辑器旁，继续打字。
速览用静态进度条省去逐帧动画，刷新时先比较文字和数值，只更新变化的部分，并启用 `System.GC.ConserveMemory` 减少内存占用。
桌面端与浏览器仪表盘共用 `TokenScope.Core` 核算引擎和采用 WAL 模式的 SQLite 数据库。

### 5. 用 OpenTelemetry 核对事件，修复前先演练

配置 Codex 导出后，可用本机 OTLP 接收端（默认 `127.0.0.1:4319`）独立核对实时事件是否送达，同一笔用量不会重复计入 JSONL 账本。
**来源诊断（Source Doctor）** 按需运行深度检查，修复界面要求先演练、再输入确认。重建前会创建并验证备份，直到重启才尝试替换原库。
在便携目录运行以下只读命令可获得 JSON 报告。CLI 可借助临时快照检查数据库，对原库、WAL 和共享内存文件零写入。

```powershell
.\TokenScope.Cli.exe status          # 查看主库状态与兼容性
.\TokenScope.Cli.exe doctor          # 快速检查一致性
.\TokenScope.Cli.exe doctor --full   # 完整检查数据库
```

退出码固定为 `0` 正常、`1` 降级、`2` 不可用或不兼容、`64` 参数错误。

### 6. 本地优先，发布构建可复核、可追溯

网页仪表盘和桌面端可[分别切换中英文](#中英双语切换)，共用的本机索引默认只收录用量、模型、时间等元数据，不含提问和回复正文。
仪表盘与 OTLP 接收端仅监听本机回环地址，仪表盘 API 还会校验本次启动生成的访问令牌。
发布构建用 `packages.lock.json` 锁定依赖，生成并逐字节核验 CycloneDX 软件物料清单（SBOM），再将 Git 提交号、源码清单和 SBOM 的哈希写入 `*.provenance.json`。

<a name="系统架构"></a>

## 🏗️ 系统架构

```mermaid
flowchart TB
    logs["本地会话日志与原生调用"] --> collect["增量采集 · 识别重复响应"]
    quota["账号与额度快照"] --> collect
    collect --> db[("SQLite · WAL 模式")]
    db --> core["TokenScope.Core · 跨源去重与额度核算"]
    t3["T3 Code 轮次"] --> core
    core --> view["用量明细 · 额度历史 · 模型余量预测"]
    view --> tray["WPF 托盘 · 速览 · 悬浮条"]
    view --> host["本机 ASP.NET Core 服务"]
    otlp["Codex OTLP 事件"] --> check["独立接收与诊断"]
    check --> host
    host --> web["浏览器仪表盘"]
    db -. "只读检查主库" .-> cli["只读 CLI · status / doctor"]
```

[自动化测试](tests/)包含 **2,500+ 条断言**，覆盖分叉回放、重复响应、额度重置和桌面交互等场景。
想跟踪一笔用量，可以从[采集规则](docs/source-collectors.md)读到[跨来源核对](docs/accuracy-and-data-sources.md#reconciling-t3-and-native-records)。

## 界面预览

点击截图查看大图。所有界面均使用模拟数据。

<table>
  <tr>
    <td align="center" width="58%">
      <a href="docs/assets/zh-overview-dark.png#gh-light-mode-only"><img src="docs/assets/zh-overview-dark.png#gh-light-mode-only" width="100%" alt="深色总览中的四平台用量与额度变化曲线"></a>
      <a href="docs/assets/zh-overview-light.png#gh-dark-mode-only"><img src="docs/assets/zh-overview-light.png#gh-dark-mode-only" width="100%" alt="浅色总览中的四平台用量与额度变化曲线"></a><br>
      <strong>明暗双主题</strong> · 配套总览界面
    </td>
    <td align="center" width="42%">
      <a href="docs/assets/zh-quick-look-compact.png"><img src="docs/assets/zh-quick-look-compact.png" width="260" alt="Windows 托盘速览并排显示 5 小时和每周余量"></a><br>
      <strong>托盘速览</strong> · 查看余量与重置时间
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <a href="docs/assets/zh-openai-history.png"><img src="docs/assets/zh-openai-history.png" width="100%" alt="Codex 额度重置前后的历史曲线"></a><br>
      <strong>OpenAI Codex</strong> · 追溯每次额度重置
    </td>
    <td align="center" width="50%">
      <a href="docs/assets/zh-anthropic-pools.png"><img src="docs/assets/zh-anthropic-pools.png" width="100%" alt="Claude Code 各账号的短期、每周及模型专属额度池"></a><br>
      <strong>Anthropic Claude Code</strong> · 按账号对照额度池
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <a href="docs/assets/zh-google-deepseek.png"><img src="docs/assets/zh-google-deepseek.png" width="100%" alt="Gemini 的额度窗口和 DeepSeek 各渠道的 Token 用量"></a><br>
      <strong>Gemini 与 DeepSeek</strong> · 查看额度窗口与渠道用量
    </td>
    <td align="center" width="50%">
      <a href="docs/assets/zh-dev-diagnostics.png"><img src="docs/assets/zh-dev-diagnostics.png" width="100%" alt="来源诊断和本机 OpenTelemetry 事件接收状态"></a><br>
      <strong>来源诊断与 OTel</strong> · 排查采集缺口
    </td>
  </tr>
</table>

## 四平台能力对照

| 平台 | 本地用量来源 | 额度与重置 | 剩余 Token 估算 |
| --- | --- | --- | --- |
| **OpenAI** · Codex | JSONL 响应、分叉会话与子代理 | 取决于当前账号和套餐，含 5 小时与 7 天窗口 | 支持的套餐可按模型估算 |
| **Anthropic** · Claude Code | 消息、缓存读取与写入计数 | 按账号区分 5 小时、7 天及模型专属额度池 | 按账号和模型估算 |
| **Google** · Gemini | Antigravity 逐次调用和符合条件的 T3 Code 轮次 | 各实例分别显示 5 小时与 7 天窗口 | 仅连接一个实例时可估算 |
| **DeepSeek** | Claude Code 消息、T3 Code 关联的 OpenCode 会话 | 仅统计 Token，无余额或重置时间 | 不提供 |

同一 Gemini 会话已有原生调用明细时，T3 Code 的整轮合计不会再叠加。连接多个实例时，速览分别列出各自余额。

## 托盘快捷操作

| 托盘图标 | 操作结果 |
| --- | --- |
| **单击** | 打开**额度速览**，点读数查看来源。可以固定小窗，按 <kbd>Esc</kbd> 关闭。 |
| **双击** | 在浏览器打开本机仪表盘，按平台查看历史或进入**来源诊断**。 |
| **右击** | 显示或收起**四家额度条**或 **Codex 性能条**。前者显示 DeepSeek 今日用量，后者可查看上下文、CPU 和内存。 |

关闭浏览器后，托盘仍在采集。要停止采集，右击托盘图标，选择**退出 TokenScope**。

## 中英双语切换

网页和桌面端默认使用简体中文，分别保存语言偏好。
- **网页仪表盘** · 点击顶部的 **EN / 中文**。在网址中加上 `?lang=en` 可临时切换到英文，已保存的偏好不变。
- **Windows 桌面端** · 右击托盘图标，在 **Language / 语言** 中选择中文或英文，菜单、速览和悬浮条同步切换。

<a name="安装与上手"></a>

## 快速上手

需要 **Windows 10 2004 或更高版本（x64）**，以及至少一个已有本地使用记录的受支持客户端。

安装 **.NET 8 Desktop Runtime (x64)** 和 **ASP.NET Core 8.0 Runtime (x64)**，或直接安装 **.NET 8 SDK**。

### 便携测试版 · 6.7.0-beta.62

1. 获取同一版本的 Windows x64 便携 ZIP 和 `SHA256SUMS.txt`。[测试版尚未签名](docs/signing-and-releases.md)，Windows 可能会提示“未知发布者”。
2. 在下载目录打开 PowerShell，确认文件名与清单一致。仅当以下命令返回 `True` 时继续。

   ```powershell
   $zip = 'TokenScope-6_7_0-beta_62-win-x64-portable.zip'
   $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
   (Get-Content -LiteralPath .\SHA256SUMS.txt) -contains "$hash  $zip"
   ```

3. 完整解压 ZIP，运行 `TokenScope.exe`。单击托盘图标查看额度，双击打开仪表盘。

首次打开时，先核对当前账号和上次读取时间。若某个平台缺少用量，打开**来源诊断**查看文件是否可读、采集是否完成。

### 从源码构建

安装 [global.json](global.json) 指定的 .NET 8 SDK，在仓库根目录用 PowerShell 运行以下命令。

```powershell
dotnet restore TokenScope.sln --locked-mode --configfile NuGet.Config
dotnet build TokenScope.sln -c Release --no-restore
dotnet run --project src/TokenScope.App/TokenScope.App.csproj -c Release --no-build
```

## 近期更新

- **2026-12-27** · [6.7.0-beta.62](CHANGELOG.md) 支持分别设置网页仪表盘和桌面端的语言。
- **2026-12-26** · 额度曲线按账号和重置时间分段，重启后保留已保存的历史。
- **2026-12-20** · 新增托盘速览与悬浮额度条，桌面上就能查看余量。
- **2026-12-19** · DeepSeek 用量可按模型和渠道查看，与 Claude 用量分开统计。

## 深入了解

| 想弄清的问题 | 推荐阅读 |
| --- | --- |
| 为什么本地用量和平台额度不会同步变化？ | [读懂数字](docs/accuracy-and-data-sources.md) · [数据来源](docs/source-collectors.md) |
| 数据存在哪里，哪些操作会联网？ | [隐私与存储](PRIVACY.md) · Codex 刷新额度时可能连接 OpenAI。请勿分享含访问令牌的仪表盘完整网址。 |
| 如何检查本机数据库？ | [系统架构](docs/architecture.md) · [只读命令行诊断](docs/architecture.md#read-only-diagnostics) |
| 如何校验便携包和追溯构建来源？ | [签名与发布](docs/signing-and-releases.md) · [源码验证脚本](scripts/verify.ps1) |

<p align="center">
  <a href="CHANGELOG.md">完整更新日志</a> &nbsp;·&nbsp; <a href="CONTRIBUTING.md">参与贡献</a> &nbsp;·&nbsp; <a href="SECURITY.md">安全说明</a> &nbsp;·&nbsp; <a href="LICENSE">Apache-2.0</a> &nbsp;·&nbsp; <a href="THIRD-PARTY-NOTICES.md">第三方声明</a>
</p>
