using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;
using Border = System.Windows.Controls.Border;
using TextBlock = System.Windows.Controls.TextBlock;

namespace TokenScope.App.Desktop;

internal static class NativeQuotaSemantics
{
    public static double? RemainingPercent(double? usedPercent)
    {
        if (usedPercent is null || !double.IsFinite(usedPercent.Value))
        {
            return null;
        }

        return Math.Clamp(100d - usedPercent.Value, 0d, 100d);
    }

    public static double? RemainingPercent(QuotaWindowStatus? window) =>
        RemainingPercent(window?.UsedPercent);

    public static string FormatValue(QuotaWindowStatus? window)
    {
        var remainingPercent = RemainingPercent(window);
        if (remainingPercent is null)
        {
            return "--";
        }

        return $"{remainingPercent.Value:0.0}% 剩余"
               + (window?.IsStale == true ? " 上次" : string.Empty);
    }

    public static string FormatAllWindows(QuotaAssessment quota)
    {
        var values = new List<string>
        {
            FormatCompactWindow("primary", quota.Primary),
            FormatCompactWindow("secondary", quota.Secondary)
        };
        values.AddRange(
            quota.Windows
                .Where(
                    static item =>
                        !string.Equals(item.WindowName, "primary", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(item.WindowName, "secondary", StringComparison.OrdinalIgnoreCase))
                .Select(static item => FormatCompactWindow(item.WindowName, item)));
        return string.Join(" · ", values);
    }

    public static string FormatWindowLine(QuotaWindowStatus window)
    {
        var duration = FormatDuration(window.WindowMinutes);
        var status = window.HasConflict
            ? "来源冲突"
            : window.IsStale
                ? window.IsLastGood ? "上次有效" : "已过期"
                : "实时";
        return $"{WindowLabel(window.WindowName)}  {RemainingPercent(window):0.0}% 剩余"
               + $" · {duration} · {status}";
    }

    public static string FormatLeadDetail(QuotaAssessment quota)
    {
        var lead = quota.Lead;
        if (lead is null)
        {
            return "额度未知（非 0 / 非无限）";
        }

        var reset = lead.ResetsAt is null
            ? "重置未知"
            : lead.ResetsAt <= DateTimeOffset.UtcNow
                ? "重置时间已过"
                : lead.ResetsAt.Value.ToLocalTime().ToString("M/d HH:mm") + " 重置";
        var flags = lead.HasConflict
            ? " · 来源冲突"
            : lead.IsStale
                ? lead.IsLastGood ? " · 上次有效" : " · 已过期"
                : string.Empty;
        return $"{reset} · {SourceLabel(lead.Source)}{flags}";
    }

    public static string SourceLabel(string source)
    {
        return source switch
        {
            QuotaSources.CodexAppServerV2 => "Codex 官方接口",
            QuotaSources.CodexLocalJsonl => "本地 JSONL",
            QuotaSources.LegacyFlat => "兼容额度",
            _ => "未知来源"
        };
    }

    private static string WindowLabel(string name)
    {
        return name.ToLowerInvariant() switch
        {
            "primary" => "主额度",
            "secondary" => "次额度",
            _ => name
        };
    }

    private static string ShortWindowName(string name)
    {
        return name.ToLowerInvariant() switch
        {
            "primary" => "主",
            "secondary" => "次",
            _ => name.Length <= 5 ? name : name[..5]
        };
    }

    private static string FormatCompactWindow(
        string name,
        QuotaWindowStatus? window)
    {
        return window is null
            ? $"{ShortWindowName(name)} --"
            : $"{ShortWindowName(name)} {RemainingPercent(window):0}% 剩余"
              + (window.IsStale ? "*" : string.Empty);
    }

    private static string FormatDuration(int? minutes)
    {
        if (minutes is null)
        {
            return "窗口未知";
        }

        if (minutes.Value % (24 * 60) == 0)
        {
            return $"{minutes.Value / (24 * 60)} 天";
        }

        if (minutes.Value % 60 == 0)
        {
            return $"{minutes.Value / 60} 小时";
        }

        return $"{minutes.Value} 分钟";
    }

}

internal abstract class NativeTelemetryWindowBase : Window
{
    protected static readonly SolidColorBrush SurfaceBrush = CreateBrush(8, 12, 16);
    protected static readonly SolidColorBrush RaisedBrush = CreateBrush(14, 20, 27);
    protected static readonly SolidColorBrush RaisedHoverBrush = CreateBrush(21, 29, 38);
    protected static readonly SolidColorBrush ChromeBorderBrush = CreateBrush(37, 48, 61);
    protected static readonly SolidColorBrush PrimaryTextBrush = CreateBrush(235, 242, 247);
    protected static readonly SolidColorBrush SecondaryTextBrush = CreateBrush(139, 155, 170);
    protected static readonly SolidColorBrush MutedTextBrush = CreateBrush(91, 108, 123);
    protected static readonly SolidColorBrush AccentBrush = CreateBrush(67, 221, 151);
    protected static readonly SolidColorBrush WarningBrush = CreateBrush(237, 166, 62);
    protected static readonly SolidColorBrush CriticalBrush = CreateBrush(255, 83, 112);
    protected static readonly SolidColorBrush StaleBrush = CreateBrush(167, 120, 255);

    private readonly NativeTelemetrySampler _sampler;
    private readonly SettingsStore _settings;
    private readonly DispatcherTimer _refreshTimer;
    private readonly CancellationTokenSource _disposeCancellation = new();
    private readonly TaskCompletionSource<bool> _firstRenderReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _refreshInFlight;
    private bool _hasActiveSessions = true;
    private bool _released;
    private DateTimeOffset? _lastSuccessfulSnapshotAt;

    protected NativeTelemetryWindowBase(
        NativeTelemetrySampler sampler,
        SettingsStore settings)
    {
        _sampler = sampler;
        _settings = settings;
        Background = SurfaceBrush;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = GetRefreshInterval(settings.Current)
        };
        _refreshTimer.Tick += OnRefreshTimerTick;
        Loaded += OnLoaded;
        Closed += OnClosed;
        StateChanged += OnWindowStateChanged;
        _settings.Changed += OnSettingsChanged;
    }

    internal Task<bool> FirstRenderReady => _firstRenderReady.Task;

    internal bool ResourcesReleased => _released;

    protected TokenScopeSettings CurrentSettings => _settings.Current;

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            // Drawn before the window is up, so its first frame is the reading already in memory.
            _ = RefreshAsync();
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (ShowActivated) Activate();
        UpdateRefreshInterval();
        _ = RefreshAsync();
    }

    public void ShowWithoutActivation()
    {
        if (!IsVisible)
        {
            _ = RefreshAsync();
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        UpdateRefreshInterval();
        _ = RefreshAsync();
    }

    protected override void OnSourceInitialized(EventArgs args)
    {
        base.OnSourceInitialized(args);
        NativeWindowFrame.Attach(this, SurfaceBrush.Color);
    }

    protected abstract void RenderSnapshot(NativeTelemetrySnapshot snapshot);

    // Return true when the view needs only the already-published overview.
    protected virtual bool RenderQuickLook(QuickLookSnapshot? look) => false;
    protected void RefreshVisibleSnapshot() => _ = RefreshAsync();

    protected abstract void RenderRefreshFailure(
        DateTimeOffset? lastSuccessfulSnapshotAt);

    protected static SolidColorBrush GetLevelBrush(
        double? value,
        double warningThreshold,
        double criticalThreshold)
    {
        if (value is null)
        {
            return StaleBrush;
        }

        return value >= criticalThreshold
            ? CriticalBrush
            : value >= warningThreshold
                ? WarningBrush
                : AccentBrush;
    }

    protected static string FormatQuota(double? percent) =>
        percent is null ? "--" : $"{percent:0.0}%";

    protected static string FormatContext(double percent) =>
        percent <= 0 ? "--" : $"{percent:0.0}%";

    protected static string FormatExactTokens(long tokens) =>
        tokens.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);

    protected static double GetExactTokenFontSize(
        string formattedTokens,
        double regular,
        double medium,
        double compact,
        double minimum) =>
        formattedTokens.Length switch
        {
            <= 9 => regular,
            <= 13 => medium,
            <= 17 => compact,
            _ => minimum
        };

    protected static string FormatMemory(long bytes)
    {
        const double gibibyte = 1024d * 1024d * 1024d;
        const double mebibyte = 1024d * 1024d;
        return bytes >= gibibyte
            ? $"{bytes / gibibyte:0.00} GiB"
            : $"{bytes / mebibyte:0} MiB";
    }

    protected static string FormatReset(DateTimeOffset? resetsAt)
    {
        if (resetsAt is null)
        {
            return "等待额度样本";
        }

        var local = resetsAt.Value.ToLocalTime();
        var remaining = local - DateTimeOffset.Now;
        if (remaining > TimeSpan.Zero && remaining <= TimeSpan.FromDays(2))
        {
            if (remaining.TotalHours >= 1)
            {
                return $"{(int)remaining.TotalHours} 小时 {remaining.Minutes} 分后重置";
            }

            return $"{Math.Max(1, remaining.Minutes)} 分后重置";
        }

        return local.ToString("M/d HH:mm") + " 重置";
    }

    protected static string FormatObservedAt(DateTimeOffset observedAt) =>
        observedAt.ToLocalTime().ToString("HH:mm:ss");

    protected static Border CreateCard(UIElement child, Thickness? margin = null) =>
        new()
        {
            Background = RaisedBrush,
            BorderBrush = ChromeBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16),
            Margin = margin ?? new Thickness(0, 0, 0, 10),
            Child = child
        };

    protected static TextBlock CreateLabel(string text) =>
        new()
        {
            Text = text,
            Foreground = SecondaryTextBrush,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
        };

    protected static TextBlock CreateValue(
        string text,
        double fontSize = 22,
        FontWeight? weight = null) =>
        new()
        {
            Text = text,
            Foreground = PrimaryTextBrush,
            FontSize = fontSize,
            FontWeight = weight ?? FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

    protected static SolidColorBrush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static TimeSpan GetRefreshInterval(TokenScopeSettings settings) =>
        TimeSpan.FromMilliseconds(
            Math.Clamp(settings.ActiveRefreshMilliseconds, 1000, 10_000));

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _refreshTimer.Start();
        _ = RefreshAsync();
    }

    private void OnRefreshTimerTick(object? sender, EventArgs args)
    {
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_released || Interlocked.Exchange(ref _refreshInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            if (RenderQuickLook(_sampler.PeekQuickLook()))
            {
                _refreshTimer.Interval = TimeSpan.FromMilliseconds(
                    Math.Clamp(CurrentSettings.ActiveRefreshMilliseconds, 1000, 5000));
                _firstRenderReady.TrySetResult(true);
                return;
            }
            var snapshot = await _sampler.GetSnapshotAsync(
                _disposeCancellation.Token,
                TimeSpan.FromMilliseconds(1500));
            if (_released || _disposeCancellation.IsCancellationRequested)
            {
                return;
            }

            RenderSnapshot(snapshot);
            _lastSuccessfulSnapshotAt = snapshot.GeneratedAt;
            _hasActiveSessions = snapshot.ActiveSessionCount > 0;
            UpdateRefreshInterval();
            _firstRenderReady.TrySetResult(true);
        }
        catch (OperationCanceledException) when (_released)
        {
        }
        catch
        {
            if (!_released)
            {
                RenderRefreshFailure(_lastSuccessfulSnapshotAt);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInFlight, 0);
        }
    }

    private void OnSettingsChanged(object? sender, TokenScopeSettings settings)
    {
        Dispatcher.BeginInvoke(
            new Action(UpdateRefreshInterval),
            DispatcherPriority.Background);
    }

    private void OnWindowStateChanged(object? sender, EventArgs args)
    {
        UpdateRefreshInterval();
        if (WindowState != WindowState.Minimized)
        {
            _ = RefreshAsync();
        }
    }

    private void UpdateRefreshInterval()
    {
        var settings = _settings.Current;
        _refreshTimer.Interval = WindowState == WindowState.Minimized || !IsVisible
            ? TimeSpan.FromMilliseconds(settings.HiddenRefreshMilliseconds)
            : TimeSpan.FromMilliseconds(
                _hasActiveSessions
                    ? Math.Clamp(settings.ActiveRefreshMilliseconds, 1000, 10_000)
                    : settings.IdleRefreshMilliseconds);
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        if (_released)
        {
            return;
        }

        _released = true;
        Loaded -= OnLoaded;
        Closed -= OnClosed;
        StateChanged -= OnWindowStateChanged;
        _settings.Changed -= OnSettingsChanged;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= OnRefreshTimerTick;
        _disposeCancellation.Cancel();
        _firstRenderReady.TrySetResult(false);
        _disposeCancellation.Dispose();
        Content = null;
    }
}
