using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;

namespace TokenScope.App.Desktop;

internal static class NativeStrings
{
    private const string PreferenceFile = "ui-language.txt";
    private static string? EnvironmentLanguage =>
        Environment.GetEnvironmentVariable("TOKENSCOPE_UI_LANG")?.Trim().ToLowerInvariant();

    internal static string Language { get; private set; } = EnvironmentLanguage == "en" ? "en" : "zh";
    internal static bool IsEnglish => Language == "en";
    private static event Action? Changed;

    internal static void LoadPreference(string directory)
    {
        if (EnvironmentLanguage is "zh" or "en") return;
        try
        {
            var path = Path.Combine(directory, PreferenceFile);
            if (File.Exists(path) && File.ReadAllText(path).Trim() == "en") Language = "en";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Keep the default when the preference cannot be read.
        }
    }

    internal static void SetLanguage(string language, string directory)
    {
        if (language is not ("zh" or "en") || language == Language) return;
        Language = language;
        Changed?.Invoke();
        try
        {
            File.WriteAllText(Path.Combine(directory, PreferenceFile), language);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The selection still applies for this session in a read-only profile.
        }
    }

    internal static void OnChange(Window owner, Action update)
    {
        Changed += update;
        owner.Closed += (_, _) => Changed -= update;
    }

    internal static void Bind(Window owner, Action update)
    {
        update();
        OnChange(owner, update);
    }

    internal static TextBlock Label(Window owner, TextBlock block)
    {
        var key = block.Text;
        Bind(owner, () => block.Text = T(key));
        return block;
    }

    internal static string ProjectName(ProjectIdentity project) =>
        project.Source == ProjectIdentityResolver.UnknownSource
        && project.DisplayName == ProjectIdentityResolver.UnattributedDisplayName
            ? T(project.DisplayName) : project.DisplayName;

    internal static string ModelName(string model) => model == "等待模型样本" ? T(model) : model;

    internal static string MemoryDetails(NativeTelemetrySnapshot snapshot, string workingSet, string privateBytes) =>
        T("当前占用内存 {0}{1}独占内存 {2}{1}{3:N0} 主进程 + {4:N0} 子进程 = {5:N0} 进程",
            workingSet, Environment.NewLine, privateBytes, snapshot.RootProcessCount,
            snapshot.DescendantProcessCount, snapshot.ProcessCount);

    // Only the shared quota formatters emit preformatted Chinese phrases.
    internal static string QuotaText(string text)
    {
        if (!IsEnglish) return text;
        if (text is "未知(非0/非无限)" or "额度未知（非 0 / 非无限）") return T(text);
        const string previous = " 剩余 上次";
        if (text.EndsWith(previous, StringComparison.Ordinal)) return T("上次 {0}", text[..^previous.Length]);
        return Regex.Replace(text, @"[\u4e00-\u9fff]+", static match => T(match.Value));
    }

    internal static string T(string key, params object?[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, T(key), args);

    internal static string T(string key)
    {
        if (!IsEnglish) return key;
        return key switch
        {
            // Tray and application dialogs
            "TokenScope · 正在读取 Codex" => "TokenScope · Reading Codex data",
            "额度速览（紧凑视图）" => "Quick look (compact view)",
            "打开完整仪表盘（浏览器）" => "Open full dashboard in browser",
            "显示或收起四家额度条" => "Toggle multi-provider quota bar",
            "显示或收起 Codex 性能条" => "Toggle Codex performance bar",
            "静默提醒（仍显示状态颜色）" => "Mute alerts (keep status colors)",
            "本次运行不闪烁；额度与上下文严重状态仍显示为红色" => "Stop flashing for this session. Critical quota and context levels still appear in red.",
            "退出 TokenScope" => "Exit TokenScope",
            "来源未知" => "Unknown source",
            "TokenScope · 额度 {0} · {1} · 上下文 {2} · {3} 活动" => "TokenScope · Quota {0} · {1} · Context {2} · {3} active",
            " · 提醒静默" => " · Muted",
            "TokenScope · 数据暂时不可用" => "TokenScope · Data temporarily unavailable",
            "TokenScope 已在运行，但暂时无法激活现有窗口。请使用系统托盘打开。" => "TokenScope is already running. Open it from the system tray.",
            "TokenScope 启动失败：\n" => "TokenScope failed to start.\n",
            "完整仪表盘暂时无法打开，请查看 runtime.log。" => "Unable to open the dashboard. See runtime.log for details.",

            // Quick look and balances
            "TokenScope · 额度速览" => "TokenScope · Quota quick look",
            "TokenScope 四家额度速览" => "TokenScope quota quick look for four providers",
            "账户 · 点看来源" => "Account · See source",
            "5 小时剩余" => "5h left",
            "周窗剩余" => "7d left",
            "个人" => "Personal",
            "学校" => "School",
            "{0} 个实例" => "{0} instances",
            "本机" => "Local",
            "未报告" => "Not reported",
            "Codex 应用服务" => "Codex app server",
            "Codex 会话记录" => "Codex session log",
            "Claude 原生额度记录" => "Claude native quota log",
            "本机记录" => "Local log",
            "待核" => "Pending",
            "今日已核 Token" => "Tokens verified today",
            "部分来源 · " => "Partial · ",
            "本机已核 {0:N0} Token · 截至 {1}，不代表渠道余额。" => "{0:N0} tokens verified locally as of {1}. Provider balance is separate.",
            "尚未取得本日用量。" => "Today's usage is unavailable.",
            "在速览中分开看" => "See quick look",
            "多个 Gemini 实例，未合并额度。" => "Gemini instances have separate quotas.",
            "还没有可核实的额度窗口。" => "No verified quota windows yet.",
            "周窗" => "Weekly",
            "{0:0.#} 小时" => "{0:0.#} h",
            " 本机读数，账户待核" => " Local reading, account unverified",
            " · 上次 {0}" => " · Last {0}",
            " · {0} 重置" => " · Resets {0}",
            " · 余 {0}" => " · {0} left",
            "{0} {1}，{2}，{3}。查看读数来源" => "{0} {1}, {2}, {3}. View reading sources",
            "周" => "7d",
            "上次 {0}" => "Last {0}",
            "已重置" => "Reset",
            "冲突" => "Conflict",
            "未生效" => "Inactive",
            "{0} 余 {1}" => "{0} {1} left",
            "{0} 重置" => "Resets {0}",
            "未报重置时间" => "Reset time unknown",
            "账户待核" => "Account unverified",
            "新读数待核" => "Pending verification",
            "暂时读不到" => "Unavailable",
            "已过期" => "Expired",
            "等新读数" => "Awaiting update",
            "{0} 读数" => "Read {0}",

            // Compact view
            "OpenAI · Codex 用量与进程" => "OpenAI · Codex usage and processes",
            "官方额度剩余" => "Official quota remaining",
            "等待额度样本" => "Awaiting quota",
            "等待本机额度记录" => "Awaiting local quota data",
            "最大上下文占用" => "Peak context usage",
            "0 个活动会话" => "0 active sessions",
            "最大活动上下文使用率" => "Peak active context usage",
            "今日精确用量" => "Exact usage today",
            "不含启动基线" => "Excludes startup baseline",
            "Codex 进程树处理器" => "Codex process tree CPU",
            "当前占用内存" => "Memory in use",
            "独占 0 MiB · 0 主进程 + 0 子进程" => "Private 0 MiB · Roots 0 + children 0",
            "最近活动项目 / 模型" => "Recent project / model",
            "等待项目样本" => "Awaiting project",
            "等待模型样本" => "Awaiting model",
            "未归属项目" => "Unassigned project",
            "正在读取本地会话…" => "Reading local sessions…",
            "本地时间" => "Local time",
            "等待读数" => "Awaiting data",
            " · 抓取 {0:HH:mm:ss}" => " · Fetched {0:HH:mm:ss}",
            "来源冲突" => "Source conflict",
            "上次有效" => "Last valid",
            "实时" => "Live",
            "{0:N0} 个活动会话" => "Active sessions {0:N0}",
            "独占 {0} · {1:N0} 主进程 + {2:N0} 子进程" => "Private {0} · Roots {1:N0} + children {2:N0}",
            "本地数据 · {0} 刷新" => "Local data · Updated {0}",
            "额度来源冲突" => "Quota conflict",
            "额度待样本" => "Awaiting quota",
            "额度部分陈旧" => "Partly stale",
            "数据陈旧" => "Stale",
            "数据陈旧 · 尚无成功样本" => "Stale · No readings yet",
            "数据陈旧 · 最后成功 {0}" => "Stale · Last update {0}",
            "主额度未提供（未知，非 0 / 非无限）" => "Primary quota unknown (neither zero nor unlimited)",
            "次额度未提供（未知，非 0 / 非无限）" => "Secondary quota unknown (neither zero nor unlimited)",
            "连接中" => "Connecting",
            "固定" => "Pin",
            "已固定" => "Pinned",
            "取消固定" => "Unpin",
            "固定窗口，点别处时保留" => "Keep this window open when you click elsewhere",
            "在系统浏览器打开完整仪表盘" => "Open the full dashboard in your default browser",
            "关闭紧凑视图" => "Close compact view",

            // Overlay and shared telemetry
            "TokenScope · Codex 悬浮条" => "TokenScope · Codex performance bar",
            "TokenScope · 四家额度条" => "TokenScope · Multi-provider quota bar",
            "双击打开完整仪表盘" => "Double-click to open the full dashboard",
            "Codex 监测" => "Codex monitor",
            "额度" => "Quota",
            "等待样本" => "Awaiting data",
            "上下文" => "Context",
            "0 活动" => "0 active",
            "今日精确增量" => "Today's increase",
            "本地精确" => "Exact local count",
            "处理器" => "CPU",
            "Codex 进程树" => "Codex tree",
            "当前内存" => "Memory",
            "独占 -- · 主 -- / 子 --" => "Private -- · Roots -- / children --",
            "项目 / 模型" => "Project / model",
            "等待项目" => "Awaiting project",
            "等待模型" => "Awaiting model",
            "关闭悬浮条" => "Close overlay",
            "额度剩余 · 拖动换位置 · 双击打开完整仪表盘" => "Remaining quota · Drag to move · Double-click to open the full dashboard",
            "额度未知（非 0 / 非无限）" => "Quota unknown (neither zero nor unlimited)",
            " · 抓取 {0:M/d HH:mm:ss}" => " · Fetched {0:M/d HH:mm:ss}",
            "{0:N0} 活动" => "{0:N0} active",
            "独占 {0} · 主{1:N0}/子{2:N0}" => "Private {0} · Roots {1:N0}/children {2:N0}",
            "当前占用内存 {0}{1}独占内存 {2}{1}{3:N0} 主进程 + {4:N0} 子进程 = {5:N0} 进程" => "Memory in use {0}{1}Private memory {2}{1}Roots {3:N0} + children {4:N0} = {5:N0} total",
            "数据陈旧 · 无样本" => "Stale · No data",
            "数据陈旧 · {0}" => "Stale · {0}",

            // Quota labels from the shared read model
            "未知(非0/非无限)" => "Unknown (not 0 or unlimited)",
            "Codex 官方接口" => "Codex API",
            "本地 JSONL" => "Local JSONL",
            "兼容额度" => "Legacy quota",
            "未知来源" => "Unknown source",
            "官方接口" => "API",
            "本地" => "Local",
            "主额度" => "Primary",
            "次额度" => "Secondary",
            "主" => "Pri",
            "次" => "Sec",
            "剩余" => "left",
            "上次" => "Last",
            "重置未知" => "Reset unknown",
            "重置时间已过" => "Reset time passed",
            "重置" => "reset",
            "窗口未知" => "Unknown window",
            "天" => "d",
            "小时" => "h",
            "分钟" => "min",
            "分后重置" => "min until reset",
            _ => key
        };
    }
}
