using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;

namespace TokenScope.App.Desktop;

public sealed class TrayIconController : IDisposable
{
    private static readonly TimeSpan CriticalFlashDuration = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan CriticalAlertCooldown = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MinimumActiveRefreshInterval = TimeSpan.FromSeconds(5);

    private readonly App _application;
    private readonly NativeTelemetrySampler _sampler;
    private readonly SettingsStore _settings;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly TrayClickArbitrator _clickArbitrator;
    private readonly DispatcherTimer _refreshTimer;
    private readonly CancellationTokenSource _disposeCancellation = new();
    private bool _disposed;
    private bool _alertsMuted;
    private bool _flashOn;
    private bool _hasActiveSessions;
    private DateTimeOffset _criticalFlashUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCriticalAlertAt = DateTimeOffset.MinValue;
    private Icon? _currentIcon;
    private int _lastIconPercent = int.MinValue;
    private AlertLevel _lastIconLevel;
    private bool _lastIconFlash;
    private int _refreshInFlight;

    internal TrayIconController(
        App application,
        NativeTelemetrySampler sampler,
        SettingsStore settings)
    {
        _application = application;
        _sampler = sampler;
        _settings = settings;
        NativeStrings.LoadPreference(application.DataDirectory);
        _notifyIcon = new Forms.NotifyIcon
        {
            Visible = true,
            Text = NativeStrings.T("TokenScope · 正在读取 Codex"),
            ContextMenuStrip = BuildMenu()
        };
        _clickArbitrator = new TrayClickArbitrator(
            Forms.SystemInformation.DoubleClickTime,
            _application.ShowCompactWindow,
            _application.ShowMainWindow);
        _notifyIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                _clickArbitrator.RegisterSingleClick();
            }
        };
        _notifyIcon.MouseDoubleClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                _clickArbitrator.RegisterDoubleClick();
            }
        };

        SetIcon(null, AlertLevel.Stale, false);
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _refreshTimer.Tick += OnRefresh;
        _refreshTimer.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _disposeCancellation.Cancel();
        _refreshTimer.Stop();
        _clickArbitrator.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
        _disposeCancellation.Dispose();
    }

    private Forms.ContextMenuStrip BuildMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        var compact = menu.Items.Add("", null, (_, _) => _application.ShowCompactWindow());
        var dashboard = menu.Items.Add("", null, (_, _) => _application.ShowMainWindow());
        var balances = menu.Items.Add("", null, (_, _) => _application.ToggleOverlay(balances: true));
        var performance = menu.Items.Add("", null, (_, _) => _application.ToggleOverlay());
        var muteAlerts = new Forms.ToolStripMenuItem { CheckOnClick = true };
        muteAlerts.CheckedChanged += (_, _) =>
        {
            _alertsMuted = muteAlerts.Checked;
            _flashOn = false;
            _criticalFlashUntil = DateTimeOffset.MinValue;
            _nextCriticalAlertAt = DateTimeOffset.MinValue;
            UpdateRefreshInterval();
            OnRefresh(null, EventArgs.Empty);
        };
        menu.Items.Add(muteAlerts);
        var language = new Forms.ToolStripMenuItem("Language / 语言");
        var chinese = new Forms.ToolStripMenuItem("中文");
        var english = new Forms.ToolStripMenuItem("English");
        language.DropDownItems.Add(chinese);
        language.DropDownItems.Add(english);
        menu.Items.Add(language);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var exit = menu.Items.Add("", null, async (_, _) => await _application.ExitApplicationAsync());

        void UpdateLabels()
        {
            compact.Text = NativeStrings.T("额度速览（紧凑视图）");
            dashboard.Text = NativeStrings.T("打开完整仪表盘（浏览器）");
            balances.Text = NativeStrings.T("显示或收起四家额度条");
            performance.Text = NativeStrings.T("显示或收起 Codex 性能条");
            muteAlerts.Text = NativeStrings.T("静默提醒（仍显示状态颜色）");
            muteAlerts.ToolTipText = NativeStrings.T("本次运行不闪烁；额度与上下文严重状态仍显示为红色");
            chinese.Checked = !NativeStrings.IsEnglish;
            english.Checked = NativeStrings.IsEnglish;
            exit.Text = NativeStrings.T("退出 TokenScope");
        }

        void SelectLanguage(string code)
        {
            NativeStrings.SetLanguage(code, _application.DataDirectory);
            UpdateLabels();
            OnRefresh(null, EventArgs.Empty);
        }

        chinese.Click += (_, _) => SelectLanguage("zh");
        english.Click += (_, _) => SelectLanguage("en");
        UpdateLabels();
        return menu;
    }

    private async void OnRefresh(object? sender, EventArgs args)
    {
        if (_disposed || Interlocked.Exchange(ref _refreshInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            var summary = await _sampler.GetTraySummaryAsync(
                _disposeCancellation.Token);
            if (_disposed)
            {
                return;
            }

            var settings = _settings.Current;
            var quotaSeverity = summary.Severity(
                settings.QuotaWarningPercent,
                settings.QuotaCriticalPercent);
            var maxContext = summary.MaxActiveContextPercent;
            var level = maxContext >= settings.ContextCriticalPercent
                        || quotaSeverity == QuotaAssessmentSeverity.Critical
                ? AlertLevel.Critical
                : maxContext >= settings.ContextWarningPercent
                  || quotaSeverity == QuotaAssessmentSeverity.Warning
                    ? AlertLevel.Warning
                    : quotaSeverity == QuotaAssessmentSeverity.Stale
                        ? AlertLevel.Stale
                        : AlertLevel.Normal;
            SetIcon(
                summary.Left,
                level,
                AdvanceCriticalFlash(level, DateTimeOffset.UtcNow));
            _hasActiveSessions = summary.ActiveSessionCount > 0;
            UpdateRefreshInterval();
            var quotaSources = summary.Quota.Count == 0
                ? NativeStrings.T("来源未知")
                : string.Join(
                    "+",
                    summary.Quota
                        .Select(static window => NativeStrings.T(NativeQuotaSemantics.SourceLabel(window.Source)))
                        .Distinct(StringComparer.OrdinalIgnoreCase));
            var contextText = maxContext <= 0 ? "--" : $"{maxContext:0}%";
            _notifyIcon.Text = Truncate(
                NativeStrings.T("TokenScope · 额度 {0} · {1} · 上下文 {2} · {3} 活动",
                    NativeStrings.QuotaText(summary.QuotaText), quotaSources, contextText, summary.ActiveSessionCount)
                + (_alertsMuted ? NativeStrings.T(" · 提醒静默") : ""));
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch
        {
            if (_disposed)
            {
                return;
            }

            SetIcon(null, AlertLevel.Stale, false);
            _notifyIcon.Text = NativeStrings.T("TokenScope · 数据暂时不可用");
            _hasActiveSessions = false;
            UpdateRefreshInterval();
        }
        finally
        {
            Interlocked.Exchange(ref _refreshInFlight, 0);
        }
    }

    private bool AdvanceCriticalFlash(AlertLevel level, DateTimeOffset now)
    {
        if (_alertsMuted)
        {
            _flashOn = false;
            _criticalFlashUntil = DateTimeOffset.MinValue;
            _nextCriticalAlertAt = DateTimeOffset.MinValue;
            return false;
        }

        if (level != AlertLevel.Critical)
        {
            _flashOn = false;
            _criticalFlashUntil = DateTimeOffset.MinValue;
            _nextCriticalAlertAt = DateTimeOffset.MinValue;
            return false;
        }

        if (now >= _nextCriticalAlertAt)
        {
            _criticalFlashUntil = now + CriticalFlashDuration;
            _nextCriticalAlertAt = now + CriticalAlertCooldown;
        }

        if (now >= _criticalFlashUntil)
        {
            _flashOn = false;
            return false;
        }

        _flashOn = !_flashOn;
        return _flashOn;
    }

    private void SetIcon(double? percent, AlertLevel level, bool flash)
    {
        var percentBucket = percent is null
            ? -1
            : (int)Math.Round(Math.Clamp(percent.Value, 0, 100));
        if (_currentIcon is not null
            && percentBucket == _lastIconPercent
            && level == _lastIconLevel
            && flash == _lastIconFlash)
        {
            return;
        }

        var next = CreateIcon(percent, level, flash);
        var previous = _currentIcon;
        _currentIcon = next;
        _lastIconPercent = percentBucket;
        _lastIconLevel = level;
        _lastIconFlash = flash;
        _notifyIcon.Icon = next;
        previous?.Dispose();
    }

    private void UpdateRefreshInterval()
    {
        var settings = _settings.Current;
        if (!_alertsMuted && DateTimeOffset.UtcNow < _criticalFlashUntil)
        {
            _refreshTimer.Interval = TimeSpan.FromSeconds(1);
            return;
        }

        _refreshTimer.Interval = _hasActiveSessions
            ? TimeSpan.FromMilliseconds(
                Math.Max(
                    MinimumActiveRefreshInterval.TotalMilliseconds,
                    Math.Clamp(settings.ActiveRefreshMilliseconds, 1000, 10_000)))
            : TimeSpan.FromMilliseconds(settings.IdleRefreshMilliseconds);
    }

    private static Icon CreateIcon(double? percent, AlertLevel level, bool flash)
    {
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);
        var baseColor = level switch
        {
            AlertLevel.Warning => Color.FromArgb(255, 237, 166, 62),
            AlertLevel.Critical => flash ? Color.FromArgb(255, 255, 62, 92) : Color.FromArgb(255, 113, 23, 39),
            AlertLevel.Stale => Color.FromArgb(255, 167, 120, 255),
            _ => Color.FromArgb(255, 67, 221, 151)
        };
        using var track = new Pen(Color.FromArgb(150, 54, 67, 79), 3.5f);
        using var progress = new Pen(baseColor, 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawEllipse(track, 3.5f, 3.5f, 25, 25);
        if (percent is not null)
        {
            graphics.DrawArc(
                progress,
                3.5f,
                3.5f,
                25,
                25,
                -90,
                (float)(Math.Clamp(percent.Value, 0, 100) * 3.6));
        }
        using var brush = new SolidBrush(baseColor);
        graphics.FillEllipse(brush, 12, 12, 8, 8);

        var handle = bitmap.GetHicon();
        try
        {
            using var icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static string Truncate(string value)
    {
        var limit = NativeStrings.IsEnglish ? 127 : 63;
        return value.Length <= limit ? value : value[..limit];
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    private enum AlertLevel
    {
        Normal,
        Warning,
        Critical,
        Stale
    }
}
