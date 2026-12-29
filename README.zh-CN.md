# TokenScope

[English](README.md) · 简体中文

Windows 托盘小程序。Codex、Claude Code、Gemini 和 DeepSeek 还剩多少额度、几点重置、今天用了多少 Token，放在一处看。

<!--dl--><a href="https://github.com/Frogjiangs/TokenScope/releases/download/v6.8.0-beta.8/TokenScope-win-x64.zip">下载 6.8.0-beta.8</a><!--/dl--> · [网页](https://frogjiangs.github.io/TokenScope/zh/)

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/zh-overview-dark.png"><img src="docs/assets/zh-overview-light.png" alt="TokenScope 总览页：四家的剩余额度、重置时间和用量"></picture>

总览页。图里的数是模拟的。

## 平时怎么用

单击托盘图标，弹出一块小面板，看完按 <kbd>Esc</kbd> 收起。

双击，在浏览器里打开完整页面：额度是怎么一点点掉下来的，哪个钟头用得最多，用在哪个模型、哪个项目上。

右键，可以在屏幕边上挂一条额度条。它浮在最前面，但不抢键盘，你接着打字就行。

<img src="docs/assets/zh-quick-look-compact.png" width="300" alt="托盘小面板：每家 5 小时和 7 天额度的剩余与重置时间">

## 一张卡怎么读

<img src="docs/assets/zh-card-light.png" width="340" alt="总览上的一张模型卡">

- **百分比和重置时间**：官方给的，原样显示。
- **约多少 Token**：TokenScope 估的：剩下的额度全拿来跑这个模型，大概还能跑多少。两个模型共用一份额度时，两张卡上的数不能相加。
- **整轮**：从 100% 用到 0%，大概一共能跑多少。
- **余几美元**：按官方 API 标价折算的，用来比较，不是账单。
- **“上次”**：官方读数超过 15 分钟没更新。这之后本机又用掉的，会从剩余里扣掉，旁边写明扣了多少。

## 哪些准，哪些是估的

| 数字 | 从哪来 | 准不准 |
| --- | --- | --- |
| 剩余百分比、重置时间 | 各家客户端存在本机的官方读数 | 和官方一样。客户端不更新，它也不会更新，会标出是几点的读数。 |
| 用了多少 Token | 客户端写在本机的日志，逐条去重后相加 | 拿一整天的原始日志重数过一遍，两边都有的记录，Token 全部相同。 |
| 剩余美元 | 看额度每掉 1%，本机用掉了多少钱 | 一半的时候误差在 4% 到 8% 以内。 |
| 剩余 Token | 把剩余美元按最近的用法折成 Token | 只当大概。误差的中位数：OpenAI 9%，Google 20%，Claude 26% 到 41%。偶尔会差一半以上。 |

后两行的误差，是拿一台电脑两周的真实使用算的：当时估的数，对照后来官方额度实际掉了多少。你的用法不同，误差也会不同。

## 认得哪些工具

| 工具 | 剩余额度 | 用量 |
| --- | --- | --- |
| Codex（OpenAI） | 5 小时、7 天，看你的套餐有哪几种 | 有，能看到每个项目、任务和子代理 |
| Claude Code（Anthropic） | 5 小时、7 天、单个模型的专用额度；多个账号分开算 | 有，包括它在后台搜索、抓网页、压缩对话用掉的 |
| Antigravity（Google） | 5 小时、7 天，要装 T3 Code，读数由它来取 | 有 |
| DeepSeek | 没有 | 有，走 Ollama、OpenCode 或 Claude Code 的都算 |
| Gemini CLI、OpenCode、Cursor、Cline、Roo Code、Continue、Goose、Aider | 没有 | 有。Aider 只能估，还要先登记项目目录 |

## 做不到的

- 只有 Windows 版。
- 网页版 ChatGPT、claude.ai 里聊掉的 Token 看不到。它们和编程工具共用额度时，你只会看到百分比往下掉。
- 刚装上时没有“约多少 Token”。要等额度先掉几个百分点，才有东西可算。
- 不告诉你几点会用完，只告诉你现在剩多少。
- 不会自己更新，新版本要回来下载。

## 安装

1. 装 [.NET 8](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0) 的 ASP.NET Core 运行时和桌面运行时（x64）。用 winget 的话：

   ```powershell
   winget install Microsoft.DotNet.AspNetCore.8 Microsoft.DotNet.DesktopRuntime.8
   ```

2. 下载 ZIP，整个解压到一个文件夹。
3. 运行 `TokenScope.exe`，图标会出现在托盘里。

程序还没有代码签名，第一次打开时 Windows 可能提示“未知发布者”。想先核对文件，用下面这行算出 SHA-256，和发布页上的 `SHA256SUMS.txt` 比：

```powershell
Get-FileHash .\下载的文件.zip
```

需要 Windows 10 2004 或更新的版本，64 位。

## 你的数据

都在本机的 `%LOCALAPPDATA%\TokenScope` 里。默认记用量、模型、时间、项目路径和任务标题，不存你的提问和模型的回答。

程序自己不联网，没有统计，也没有上传。刷新 OpenAI 额度时，它会叫本机的 Codex 客户端去问官方，和你自己打开 Codex 是一回事。

页面只开在 `127.0.0.1` 上，别的电脑打不开。

## 从源码编译

需要 .NET 8 SDK，版本见 `global.json`。

```powershell
dotnet build TokenScope.sln -c Release
```

怎么算的：[docs/accuracy-and-data-sources.md](docs/accuracy-and-data-sources.md)。改代码前请看 [CONTRIBUTING.md](CONTRIBUTING.md)。许可证：[Apache-2.0](LICENSE)。

独立的个人项目，和 OpenAI、Anthropic、Google、DeepSeek 没有关系，产品名归各自的公司。
