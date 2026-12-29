# TokenScope

English · [简体中文](README.zh-CN.md)

A Windows tray app. It shows in one place what is left of your Codex, Claude Code and Gemini plans, when each one resets, and how many tokens you have used today, DeepSeek included.

<!--dl--><a href="https://github.com/Frogjiangs/TokenScope/releases/download/v6.8.0-beta.8/TokenScope-win-x64.zip">Download 6.8.0-beta.8</a><!--/dl--> · [Web page](https://frogjiangs.github.io/TokenScope/)

<picture><source media="(prefers-color-scheme: dark)" srcset="docs/assets/en-overview-dark.png"><img src="docs/assets/en-overview-light.png" alt="The TokenScope overview: quota left, reset times and usage of four providers"></picture>

The overview. The numbers in the pictures are made up.

## Day to day

Click the tray icon and a small panel opens. <kbd>Esc</kbd> closes it.

Double-click for the full page in your browser: how the quota went down over the day, which hour used the most, and which model and project it went to.

Right-click to keep a thin quota bar on the screen. It stays on top and never takes the keyboard from the window you are typing in.

<img src="docs/assets/en-quick-look-compact.png" width="300" alt="The tray panel: what is left of each 5-hour and 7-day limit, and when it resets">

## Reading a card

<img src="docs/assets/en-card-light.png" width="340" alt="One model card from the overview">

- **Percentage and reset time**: From the provider, shown as they are.
- **About so many tokens**: An estimate by TokenScope: how far the rest of the quota goes if you spend all of it on this model. When two models share a quota, don't add their cards together.
- **Full round**: Roughly what one whole quota is worth, from 100% down to 0%.
- **Dollars left**: The same amount at the provider's API prices. It is for comparison and is not a bill.
- **“Last”**: The provider's reading is more than 15 minutes old. Whatever this PC has used since is taken off what is left, and the card says how much.

## How far to trust the numbers

| Number | Where it comes from | How good it is |
| --- | --- | --- |
| Percentage left, reset time | The provider's own reading, as its client stores it on your PC | Same as the provider's. If the client stops updating it, so does TokenScope, and the time of the reading is shown. |
| Tokens used | The logs your clients write, with duplicates removed | We recounted one full day from the raw logs. Every record found on both sides had the same tokens. |
| Dollars left | What your PC spent for each 1% the quota dropped | Half the time within 4% to 8%. |
| Tokens left | Dollars left, converted by how you have been working lately | A rough guide. Median error: OpenAI 9%, Google 20%, Claude 26% to 41%. Now and then it is off by more than half. |

The errors in the last two rows come from two weeks of real use on one PC: each estimate was compared with how far the provider's quota then dropped. Yours will differ if you work differently.

## What it can read

| Tool | Quota left | Usage |
| --- | --- | --- |
| Codex (OpenAI) | 5-hour and 7-day, whichever your plan has | Yes, down to project, task and subagent |
| Claude Code (Anthropic) | 5-hour, 7-day and single-model limits, separately for each account | Yes, including its own background searches, page fetches and compaction |
| Antigravity (Google) | 5-hour and 7-day. Needs T3 Code, which fetches the reading | Yes |
| DeepSeek | No | Yes, through Ollama, OpenCode or Claude Code |
| Gemini CLI, OpenCode, Cursor, Cline, Roo Code, Continue, Goose, Aider | No | Yes. Aider is an estimate, and you have to register its project folders first |

## What it can't do

- It runs on Windows only.
- It can't see tokens spent in ChatGPT or claude.ai in the browser. If they share a quota with your coding tool, you will only see the percentage fall.
- There is no token estimate right after you install it. The quota has to drop a few percent first.
- It tells you what is left now. It doesn't guess when you will run out.
- It doesn't update itself. New versions are here.

## Install

1. Install the ASP.NET Core Runtime and the Desktop Runtime of [.NET 8](https://dotnet.microsoft.com/download/dotnet/8.0) (x64). With winget:

   ```powershell
   winget install Microsoft.DotNet.AspNetCore.8 Microsoft.DotNet.DesktopRuntime.8
   ```

2. Download the ZIP and extract all of it into a folder.
3. Run `TokenScope.exe`. The icon appears in the tray.

The program isn't signed yet, so Windows may warn about an unknown publisher the first time. To check the file, compare its SHA-256 with `SHA256SUMS.txt` on the release page:

```powershell
Get-FileHash .\the-file-you-downloaded.zip
```

You need 64-bit Windows 10 version 2004 or later.

## Your data

It stays in `%LOCALAPPDATA%\TokenScope` on your PC. By default that is usage, models, times, project paths and task titles. Your prompts and the answers are not stored.

The program makes no network calls of its own. There is no telemetry and nothing is uploaded. To refresh the OpenAI quota it asks the Codex client on your PC, which contacts OpenAI just as it does when you open it yourself.

The page is served on `127.0.0.1`, so other computers can't open it.

## Building from source

You need the .NET 8 SDK; `global.json` names the version.

```powershell
dotnet build TokenScope.sln -c Release
```

How the numbers are made: [docs/accuracy-and-data-sources.md](docs/accuracy-and-data-sources.md). Before you change code, see [CONTRIBUTING.md](CONTRIBUTING.md). License: [Apache-2.0](LICENSE).

An independent personal project, not affiliated with OpenAI, Anthropic, Google or DeepSeek. Product names belong to their owners.
