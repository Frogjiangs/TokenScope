using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;
using WpfButton = System.Windows.Controls.Button;
using WpfBrush = System.Windows.Media.Brush;
using WpfCursors = System.Windows.Input.Cursors;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfProgressBar = System.Windows.Controls.ProgressBar;

namespace TokenScope.App.Desktop;

internal sealed class NativeCompactWindow : NativeTelemetryWindowBase
{
    private static readonly ControlTemplate StaticProgressBarTemplate =
        CreateStaticProgressBarTemplate();
    private static Style? s_darkScrollBarStyle;
    private readonly Action _openFullDashboard;
    private readonly NativeQuickLookPanel _quick = new();
    private readonly Expander _processDetails;
    private bool _pinned;
    internal event Action? DetailsRequested;
    private TextBlock _healthDot = null!;
    private TextBlock _healthText = null!;
    private readonly TextBlock _quotaValue;
    private readonly TextBlock _quotaReset;
    private readonly TextBlock _quotaSource;
    private readonly StackPanel _quotaWindows;
    private readonly Dictionary<string, TextBlock> _quotaWindowRows =
        new(StringComparer.OrdinalIgnoreCase);
    private string[] _quotaWindowRowOrder = [];
    private readonly WpfProgressBar _quotaProgress;
    private readonly TextBlock _contextValue;
    private readonly TextBlock _activeSessions;
    private readonly WpfProgressBar _contextProgress;
    private readonly TextBlock _todayTokens;
    private readonly TextBlock _cpuValue;
    private readonly TextBlock _memoryValue;
    private readonly TextBlock _processCount;
    private readonly TextBlock _projectValue;
    private readonly TextBlock _modelValue;
    private readonly TextBlock _observedAt;

    public NativeCompactWindow(
        NativeTelemetrySampler sampler,
        SettingsStore settings,
        Action openFullDashboard)
        : base(sampler, settings)
    {
        _openFullDashboard = openFullDashboard;
        NativeStrings.Bind(this, () => Title = NativeStrings.T("TokenScope · 额度速览"));
        Width = 410;
        Height = 522;
        // Narrower than this the state covers the name and a dated reading takes a second line, which brings a scroll bar.
        MinWidth = 396;
        MinHeight = 500;
        MaxWidth = 520;
        MaxHeight = 760;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;

        var root = new Grid
        {
            Background = SurfaceBrush
        };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = BuildHeader();
        root.Children.Add(header);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = SurfaceBrush,
            Padding = new Thickness(14, 2, 14, 14)
        };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] =
            s_darkScrollBarStyle ??= CreateDarkScrollBarStyle();
        Grid.SetRow(scroll, 1);
        var stack = new StackPanel();
        var content = new StackPanel();
        scroll.Content = content;
        root.Children.Add(scroll);
        var summary = CreateCard(_quick);
        summary.Padding = new Thickness(13, 12, 11, 6);
        content.Children.Add(summary);
        _processDetails = new Expander
        {
            Content = stack,
            Foreground = SecondaryTextBrush, FontSize = 13, Padding = new Thickness(0, 8, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        NativeStrings.Bind(this, () => _processDetails.Header = NativeStrings.T("OpenAI · Codex 用量与进程"));
        content.Children.Add(_processDetails);
        _processDetails.Expanded += (_, _) =>
        {
            DetailsRequested?.Invoke();
            RefreshVisibleSnapshot();
        };
        _processDetails.Collapsed += (_, _) => RefreshVisibleSnapshot();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Deactivated += (_, _) =>
        {
            if (_pinned || !IsVisible || !ShowActivated) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_pinned && IsVisible && !IsActive && !IsMouseCaptureWithin) Close();
            }), System.Windows.Threading.DispatcherPriority.Background);
        };

        var quotaGrid = new Grid();
        quotaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        quotaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        quotaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        quotaGrid.Children.Add(NativeStrings.Label(this, CreateLabel("官方额度剩余")));
        _quotaValue = CreateValue("--", 34, FontWeights.Bold);
        _quotaValue.Margin = new Thickness(0, 5, 0, 0);
        Grid.SetRow(_quotaValue, 1);
        quotaGrid.Children.Add(_quotaValue);
        var quotaFooter = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        quotaFooter.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        quotaFooter.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        quotaFooter.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        quotaFooter.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _quotaProgress = CreateStaticProgressBar(
            "QuotaUsageProgress",
            "官方额度剩余");
        quotaFooter.Children.Add(_quotaProgress);
        _quotaReset = new TextBlock
        {
            Text = NativeStrings.T("等待额度样本"),
            Foreground = SecondaryTextBrush,
            FontSize = 11,
            Margin = new Thickness(0, 7, 0, 0)
        };
        Grid.SetRow(_quotaReset, 1);
        quotaFooter.Children.Add(_quotaReset);
        _quotaSource = new TextBlock
        {
            Text = NativeStrings.T("等待本机额度记录"),
            Foreground = MutedTextBrush,
            FontSize = 10,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(_quotaSource, 2);
        quotaFooter.Children.Add(_quotaSource);
        _quotaWindows = new StackPanel
        {
            Margin = new Thickness(0, 7, 0, 0)
        };
        Grid.SetRow(_quotaWindows, 3);
        quotaFooter.Children.Add(_quotaWindows);
        Grid.SetRow(quotaFooter, 2);
        quotaGrid.Children.Add(quotaFooter);
        stack.Children.Add(CreateCard(quotaGrid));

        var metrics = new Grid();
        metrics.ColumnDefinitions.Add(new ColumnDefinition());
        metrics.ColumnDefinitions.Add(new ColumnDefinition());
        var contextPanel = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        contextPanel.Children.Add(NativeStrings.Label(this, CreateLabel("最大上下文占用")));
        _contextValue = CreateValue("--", 24);
        _contextValue.Margin = new Thickness(0, 5, 0, 0);
        contextPanel.Children.Add(_contextValue);
        _activeSessions = new TextBlock
        {
            Text = NativeStrings.T("0 个活动会话"),
            Foreground = SecondaryTextBrush,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 7)
        };
        contextPanel.Children.Add(_activeSessions);
        _contextProgress = CreateStaticProgressBar(
            "ActiveContextProgress",
            "最大活动上下文使用率");
        contextPanel.Children.Add(_contextProgress);
        metrics.Children.Add(contextPanel);

        var todayPanel = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        todayPanel.Children.Add(NativeStrings.Label(this, CreateLabel("今日精确用量")));
        _todayTokens = CreateValue("0", 24);
        _todayTokens.Margin = new Thickness(0, 5, 0, 0);
        _todayTokens.TextTrimming = TextTrimming.None;
        todayPanel.Children.Add(_todayTokens);
        var exactLabel = new TextBlock
        {
            Text = "不含启动基线",
            Foreground = SecondaryTextBrush,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0)
        };
        todayPanel.Children.Add(NativeStrings.Label(this, exactLabel));
        Grid.SetColumn(todayPanel, 1);
        metrics.Children.Add(todayPanel);
        stack.Children.Add(CreateCard(metrics));

        var runtime = new Grid();
        runtime.ColumnDefinitions.Add(new ColumnDefinition());
        runtime.ColumnDefinitions.Add(new ColumnDefinition());
        var cpuPanel = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        cpuPanel.Children.Add(NativeStrings.Label(this, CreateLabel("Codex 进程树处理器")));
        _cpuValue = CreateValue("0.0%", 22);
        _cpuValue.Margin = new Thickness(0, 5, 0, 0);
        cpuPanel.Children.Add(_cpuValue);
        runtime.Children.Add(cpuPanel);
        var memoryPanel = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
        memoryPanel.Children.Add(NativeStrings.Label(this, CreateLabel("当前占用内存")));
        _memoryValue = CreateValue("0 MiB", 22);
        _memoryValue.Margin = new Thickness(0, 5, 0, 0);
        memoryPanel.Children.Add(_memoryValue);
        _processCount = new TextBlock
        {
            Text = NativeStrings.T("独占 0 MiB · 0 主进程 + 0 子进程"),
            Foreground = SecondaryTextBrush,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        memoryPanel.Children.Add(_processCount);
        Grid.SetColumn(memoryPanel, 1);
        runtime.Children.Add(memoryPanel);
        stack.Children.Add(CreateCard(runtime));

        var activity = new Grid();
        activity.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        activity.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        activity.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        activity.Children.Add(NativeStrings.Label(this, CreateLabel("最近活动项目 / 模型")));
        _projectValue = CreateValue(NativeStrings.T("等待项目样本"), 17);
        _projectValue.Margin = new Thickness(0, 7, 0, 0);
        Grid.SetRow(_projectValue, 1);
        activity.Children.Add(_projectValue);
        _modelValue = new TextBlock
        {
            Text = NativeStrings.T("等待模型样本"),
            Foreground = SecondaryTextBrush,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 4, 0, 0)
        };
        Grid.SetRow(_modelValue, 2);
        activity.Children.Add(_modelValue);
        stack.Children.Add(CreateCard(activity, new Thickness(0, 0, 0, 8)));

        _observedAt = new TextBlock
        {
            Text = NativeStrings.T("正在读取本地会话…"),
            Foreground = MutedTextBrush,
            FontSize = 10,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 2, 2, 0)
        };
        stack.Children.Add(_observedAt);

        Content = root;
        NativeWindowPlacement.Attach(this);

        NativeStrings.Bind(this, () => AutomationProperties.SetName(this, NativeStrings.T("TokenScope 四家额度速览")));
        NativeStrings.OnChange(this, RefreshVisibleSnapshot);
    }

    protected override bool RenderQuickLook(QuickLookSnapshot? look)
    {
        _quick.Render(look);
        if (_processDetails.IsExpanded || !ShowActivated) return false;
        var any = look?.Quota.Any(r => r.State is "current" or "idle") == true || look?.DeepSeekToday is not null;
        SetTextIfChanged(_healthText, any ? NativeStrings.T("本地时间") : NativeStrings.T("等待读数"));
        SetForegroundIfChanged(_healthDot, any ? AccentBrush : StaleBrush);
        return true;
    }

    protected override void RenderSnapshot(NativeTelemetrySnapshot snapshot)
    {
        var settings = CurrentSettings;
        var quota = snapshot.QuotaAssessment;
        var quotaSeverity = QuotaAssessmentPolicy.GetSeverity(
            quota,
            settings.QuotaWarningPercent,
            settings.QuotaCriticalPercent);
        var quotaBrush = quotaSeverity switch
        {
            QuotaAssessmentSeverity.Critical => CriticalBrush,
            QuotaAssessmentSeverity.Warning => WarningBrush,
            QuotaAssessmentSeverity.Stale => StaleBrush,
            _ => AccentBrush
        };
        var contextBrush = GetLevelBrush(
            snapshot.MaxActiveContextPercent,
            settings.ContextWarningPercent,
            settings.ContextCriticalPercent);

        var primary = quota.Primary ?? quota.Lead;
        SetTextIfChanged(_quotaValue, NativeStrings.QuotaText(NativeQuotaSemantics.FormatValue(primary)));
        SetForegroundIfChanged(_quotaValue, quotaBrush);
        SetProgressValueIfChanged(
            _quotaProgress,
            NativeQuotaSemantics.RemainingPercent(primary) ?? 0);
        SetVisibilityIfChanged(
            _quotaProgress,
            primary is null ? Visibility.Collapsed : Visibility.Visible);
        SetForegroundIfChanged(_quotaProgress, quotaBrush);
        SetTextIfChanged(
            _quotaReset,
            primary is null ? NativeStrings.T("等待额度样本") : NativeStrings.QuotaText(FormatReset(primary.ResetsAt)));
        SetTextIfChanged(
            _quotaSource,
            primary is null
                ? NativeStrings.T("等待本机额度记录")
                : $"{primary.WindowName} · {NativeStrings.T(NativeQuotaSemantics.SourceLabel(primary.Source))}"
                  + NativeStrings.T(" · 抓取 {0:HH:mm:ss}", primary.FetchedAt.ToLocalTime())
                  + " · " + NativeStrings.T(primary.HasConflict ? "来源冲突" : primary.IsStale ? "上次有效" : "实时"));
        RenderQuotaWindowRows(quota, primary);

        SetTextIfChanged(
            _contextValue,
            FormatContext(snapshot.MaxActiveContextPercent));
        SetForegroundIfChanged(_contextValue, contextBrush);
        SetProgressValueIfChanged(
            _contextProgress,
            snapshot.MaxActiveContextPercent);
        SetForegroundIfChanged(_contextProgress, contextBrush);
        SetTextIfChanged(
            _activeSessions,
            NativeStrings.T("{0:N0} 个活动会话", snapshot.ActiveSessionCount));

        var exactTokenText = FormatExactTokens(snapshot.ExactDeltaTokensToday);
        SetTextIfChanged(_todayTokens, exactTokenText);
        SetFontSizeIfChanged(
            _todayTokens,
            GetExactTokenFontSize(exactTokenText, 24, 19, 16, 13));
        SetToolTipIfChanged(_todayTokens, exactTokenText);
        SetTextIfChanged(_cpuValue, $"{snapshot.TotalCpuPercent:0.0}%");
        var workingSetText = FormatMemory(snapshot.TotalWorkingSetBytes);
        var privateBytesText = FormatMemory(snapshot.TotalPrivateMemoryBytes);
        SetTextIfChanged(_memoryValue, workingSetText);
        var memoryDetail = NativeStrings.MemoryDetails(snapshot, workingSetText, privateBytesText);
        SetToolTipIfChanged(_memoryValue, memoryDetail);
        SetTextIfChanged(
            _processCount,
            NativeStrings.T("独占 {0} · {1:N0} 主进程 + {2:N0} 子进程",
                privateBytesText, snapshot.RootProcessCount, snapshot.DescendantProcessCount));
        SetToolTipIfChanged(_processCount, memoryDetail);
        SetTextIfChanged(_projectValue, NativeStrings.ProjectName(snapshot.Project));
        SetToolTipIfChanged(
            _projectValue,
            snapshot.Project.ObservedPath ?? _projectValue.Text);
        SetTextIfChanged(_modelValue, NativeStrings.ModelName(snapshot.Model));
        SetToolTipIfChanged(_modelValue, _modelValue.Text);
        SetTextIfChanged(
            _observedAt,
            NativeStrings.T("本地数据 · {0} 刷新", FormatObservedAt(snapshot.GeneratedAt)));

        var levelBrush = quotaSeverity == QuotaAssessmentSeverity.Critical
                         || contextBrush == CriticalBrush
            ? CriticalBrush
            : quotaSeverity == QuotaAssessmentSeverity.Warning
              || contextBrush == WarningBrush
                ? WarningBrush
                : quotaSeverity == QuotaAssessmentSeverity.Stale
                    ? StaleBrush
                    : AccentBrush;
        SetForegroundIfChanged(_healthDot, levelBrush);
        SetTextIfChanged(
            _healthText,
            quota.HasConflict
                ? NativeStrings.T("额度来源冲突")
                : !quota.HasFresh
                    ? NativeStrings.T("额度待样本")
                    : quota.HasStale ? NativeStrings.T("额度部分陈旧") : NativeStrings.T("实时"));
    }

    protected override void RenderRefreshFailure(
        DateTimeOffset? lastSuccessfulSnapshotAt)
    {
        SetForegroundIfChanged(_healthDot, StaleBrush);
        SetTextIfChanged(_healthText, NativeStrings.T("数据陈旧"));
        SetTextIfChanged(
            _observedAt,
            lastSuccessfulSnapshotAt is null
                ? NativeStrings.T("数据陈旧 · 尚无成功样本")
                : NativeStrings.T("数据陈旧 · 最后成功 {0}", FormatObservedAt(lastSuccessfulSnapshotAt.Value)));
    }

    private void RenderQuotaWindowRows(
        QuotaAssessment quota,
        QuotaWindowStatus? primary)
    {
        var rows = BuildQuotaWindowRows(quota, primary);
        var desiredOrder = rows.Select(static row => row.Key).ToArray();
        if (!QuotaWindowOrderMatches(desiredOrder))
        {
            SynchronizeQuotaWindowRows(desiredOrder);
        }

        foreach (var rowState in rows)
        {
            var row = GetOrCreateQuotaWindowRow(rowState.Key);
            if (SetTextIfChanged(row, rowState.Text))
            {
                AutomationProperties.SetName(row, rowState.Text);
            }

            SetForegroundIfChanged(row, rowState.Foreground);
            SetToolTipIfChanged(row, rowState.ToolTip);
            if (row.TextTrimming != rowState.TextTrimming)
            {
                row.TextTrimming = rowState.TextTrimming;
            }
        }
    }

    private static List<QuotaWindowRowState> BuildQuotaWindowRows(
        QuotaAssessment quota,
        QuotaWindowStatus? primary)
    {
        var rows = new List<QuotaWindowRowState>(quota.Windows.Count + 2);
        if (quota.Primary is null)
        {
            rows.Add(
                new QuotaWindowRowState(
                    "missing:primary",
                    NativeStrings.T("主额度未提供（未知，非 0 / 非无限）"),
                    MutedTextBrush,
                    null,
                    TextTrimming.None));
        }

        if (quota.Secondary is null)
        {
            rows.Add(
                new QuotaWindowRowState(
                    "missing:secondary",
                    NativeStrings.T("次额度未提供（未知，非 0 / 非无限）"),
                    MutedTextBrush,
                    null,
                    TextTrimming.None));
        }

        var windowNameOccurrences = new Dictionary<string, int>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var window in quota.Windows)
        {
            if (ReferenceEquals(window, primary))
            {
                continue;
            }

            var windowName = window.WindowName.Trim();
            windowNameOccurrences.TryGetValue(windowName, out var occurrence);
            occurrence++;
            windowNameOccurrences[windowName] = occurrence;
            var key = occurrence == 1
                ? $"window:{windowName}"
                : $"window:{windowName}:{occurrence}";
            rows.Add(
                new QuotaWindowRowState(
                    key,
                    NativeStrings.QuotaText(NativeQuotaSemantics.FormatWindowLine(window)),
                    window.HasConflict
                        ? WarningBrush
                        : window.IsStale ? StaleBrush : SecondaryTextBrush,
                    NativeStrings.QuotaText(NativeQuotaSemantics.FormatLeadDetail(quota with { Primary = window })),
                    TextTrimming.CharacterEllipsis));
        }

        return rows;
    }

    private bool QuotaWindowOrderMatches(IReadOnlyList<string> desiredOrder)
    {
        if (_quotaWindowRowOrder.Length != desiredOrder.Count)
        {
            return false;
        }

        for (var index = 0; index < desiredOrder.Count; index++)
        {
            if (!string.Equals(
                    _quotaWindowRowOrder[index],
                    desiredOrder[index],
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void SynchronizeQuotaWindowRows(string[] desiredOrder)
    {
        var desired = desiredOrder.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var existingKey in _quotaWindowRowOrder)
        {
            if (!desired.Contains(existingKey)
                && _quotaWindowRows.TryGetValue(existingKey, out var obsoleteRow))
            {
                _quotaWindows.Children.Remove(obsoleteRow);
            }
        }

        for (var index = 0; index < desiredOrder.Length; index++)
        {
            var row = GetOrCreateQuotaWindowRow(desiredOrder[index]);
            var currentIndex = _quotaWindows.Children.IndexOf(row);
            if (currentIndex == index)
            {
                continue;
            }

            if (currentIndex >= 0)
            {
                _quotaWindows.Children.RemoveAt(currentIndex);
            }

            _quotaWindows.Children.Insert(index, row);
        }

        _quotaWindowRowOrder = desiredOrder;
    }

    private TextBlock GetOrCreateQuotaWindowRow(string key)
    {
        if (_quotaWindowRows.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var created = new TextBlock
        {
            FontSize = 10,
            Margin = new Thickness(0, 2, 0, 0)
        };
        _quotaWindowRows.Add(key, created);
        return created;
    }

    private static bool SetTextIfChanged(TextBlock target, string value)
    {
        if (string.Equals(target.Text, value, StringComparison.Ordinal))
        {
            return false;
        }

        target.Text = value;
        return true;
    }

    private static void SetForegroundIfChanged(TextBlock target, WpfBrush value)
    {
        if (!Equals(target.Foreground, value))
        {
            target.Foreground = value;
        }
    }

    private static void SetFontSizeIfChanged(TextBlock target, double value)
    {
        if (!target.FontSize.Equals(value))
        {
            target.FontSize = value;
        }
    }

    private static void SetForegroundIfChanged(
        WpfProgressBar target,
        WpfBrush value)
    {
        if (!Equals(target.Foreground, value))
        {
            target.Foreground = value;
        }
    }

    private static void SetProgressValueIfChanged(
        WpfProgressBar target,
        double value)
    {
        if (!target.Value.Equals(value))
        {
            target.Value = value;
        }
    }

    private static void SetVisibilityIfChanged(
        UIElement target,
        Visibility value)
    {
        if (target.Visibility != value)
        {
            target.Visibility = value;
        }
    }

    private static void SetToolTipIfChanged(
        FrameworkElement target,
        string? value)
    {
        if (!Equals(target.ToolTip, value))
        {
            target.ToolTip = value;
        }
    }

    private FrameworkElement BuildHeader()
    {
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var brand = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        var mark = new Border
        {
            Width = 25,
            Height = 25,
            CornerRadius = new CornerRadius(7),
            Background = AccentBrush,
            Child = new TextBlock
            {
                Text = "T",
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = SurfaceBrush,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            }
        };
        brand.Children.Add(mark);
        brand.Children.Add(new TextBlock
        {
            Text = "TokenScope",
            Foreground = PrimaryTextBrush,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0)
        });
        header.Children.Add(brand);

        var health = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 8, 0)
        };
        _healthDot = new TextBlock
        {
            Text = "●",
            Foreground = StaleBrush,
            FontSize = 9,
            VerticalAlignment = VerticalAlignment.Center
        };
        _healthText = new TextBlock
        {
            Text = NativeStrings.T("连接中"),
            Foreground = SecondaryTextBrush,
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };
        health.Children.Add(_healthDot);
        health.Children.Add(_healthText);
        Grid.SetColumn(health, 1);
        header.Children.Add(health);

        var pin = CreateHeaderButton("");
        pin.Width = 52;
        pin.FontSize = 12;
        void UpdatePin()
        {
            pin.Content = NativeStrings.T(_pinned ? "已固定" : "固定");
            pin.Foreground = _pinned ? AccentBrush : PrimaryTextBrush;
            var tooltip = NativeStrings.T(_pinned ? "取消固定" : "固定窗口，点别处时保留");
            pin.ToolTip = tooltip;
            AutomationProperties.SetName(pin, tooltip);
        }
        NativeStrings.Bind(this, UpdatePin);
        pin.Click += (_, _) =>
        {
            _pinned = !_pinned;
            Topmost = _pinned;
            UpdatePin();
        };
        Grid.SetColumn(pin, 2);
        header.Children.Add(pin);

        var fullButton = CreateHeaderButton("↗", "在系统浏览器打开完整仪表盘");
        fullButton.Click += (_, _) => _openFullDashboard();
        Grid.SetColumn(fullButton, 3);
        header.Children.Add(fullButton);

        var closeButton = CreateHeaderButton("×", "关闭紧凑视图");
        closeButton.Click += (_, _) => Close();
        Grid.SetColumn(closeButton, 4);
        header.Children.Add(closeButton);

        var container = new Border
        {
            Background = SurfaceBrush,
            Padding = new Thickness(15, 0, 10, 0),
            Cursor = WpfCursors.SizeAll,
            Child = header
        };
        container.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ButtonState == MouseButtonState.Pressed
                && !NativeWindowFrame.IsClientResizeZone(args.GetPosition(this), ActualWidth, ActualHeight))
            {
                DragMove();
            }
        };
        return container;
    }

    private static Style CreateDarkScrollBarStyle()
    {
        const string xaml = """
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="{x:Type ScrollBar}">
              <Setter Property="Width" Value="8"/>
              <Setter Property="MinWidth" Value="8"/>
              <Setter Property="Margin" Value="0,2,6,12"/>
              <Setter Property="Background" Value="#080C10"/>
              <Setter Property="Focusable" Value="False"/>
              <Setter Property="IsTabStop" Value="False"/>
              <Setter Property="SnapsToDevicePixels" Value="True"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="{x:Type ScrollBar}">
                    <Grid Background="{TemplateBinding Background}" SnapsToDevicePixels="True">
                      <Track x:Name="PART_Track" IsDirectionReversed="True">
                        <Track.DecreaseRepeatButton>
                          <RepeatButton Command="ScrollBar.PageUpCommand" Focusable="False" IsTabStop="False">
                            <RepeatButton.Template>
                              <ControlTemplate TargetType="{x:Type RepeatButton}">
                                <Border Background="Transparent"/>
                              </ControlTemplate>
                            </RepeatButton.Template>
                          </RepeatButton>
                        </Track.DecreaseRepeatButton>
                        <Track.Thumb>
                          <Thumb Focusable="False" IsTabStop="False" MinHeight="28">
                            <Thumb.Template>
                              <ControlTemplate TargetType="{x:Type Thumb}">
                                <Border x:Name="ThumbBar"
                                        Background="#25303D"
                                        CornerRadius="3"
                                        Margin="1,0"/>
                                <ControlTemplate.Triggers>
                                  <Trigger Property="IsMouseOver" Value="True">
                                    <Setter TargetName="ThumbBar" Property="Background" Value="#5B6C7B"/>
                                  </Trigger>
                                  <Trigger Property="IsDragging" Value="True">
                                    <Setter TargetName="ThumbBar" Property="Background" Value="#8B9BAA"/>
                                  </Trigger>
                                </ControlTemplate.Triggers>
                              </ControlTemplate>
                            </Thumb.Template>
                          </Thumb>
                        </Track.Thumb>
                        <Track.IncreaseRepeatButton>
                          <RepeatButton Command="ScrollBar.PageDownCommand" Focusable="False" IsTabStop="False">
                            <RepeatButton.Template>
                              <ControlTemplate TargetType="{x:Type RepeatButton}">
                                <Border Background="Transparent"/>
                              </ControlTemplate>
                            </RepeatButton.Template>
                          </RepeatButton>
                        </Track.IncreaseRepeatButton>
                      </Track>
                    </Grid>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """;
        var style = (Style)XamlReader.Parse(xaml);
        style.Seal();
        return style;
    }

    private WpfProgressBar CreateStaticProgressBar(
        string automationId,
        string automationName)
    {
        var progressBar = new WpfProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = false,
            Height = 5,
            Background = ChromeBorderBrush,
            BorderThickness = new Thickness(0),
            Foreground = AccentBrush,
            Focusable = false,
            IsTabStop = false,
            Template = StaticProgressBarTemplate
        };
        AutomationProperties.SetAutomationId(progressBar, automationId);
        NativeStrings.Bind(this, () => AutomationProperties.SetName(progressBar, NativeStrings.T(automationName)));
        return progressBar;
    }

    private static ControlTemplate CreateStaticProgressBarTemplate()
    {
        var track = new FrameworkElementFactory(typeof(Border))
        {
            Name = "PART_Track"
        };
        track.SetValue(
            Border.BackgroundProperty,
            new TemplateBindingExtension(
                System.Windows.Controls.Control.BackgroundProperty));
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(2.5));
        track.SetValue(UIElement.ClipToBoundsProperty, true);
        track.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

        var indicator = new FrameworkElementFactory(typeof(Border))
        {
            Name = "PART_Indicator"
        };
        indicator.SetValue(
            Border.BackgroundProperty,
            new TemplateBindingExtension(
                System.Windows.Controls.Control.ForegroundProperty));
        indicator.SetValue(Border.CornerRadiusProperty, new CornerRadius(2.5));
        indicator.SetValue(
            FrameworkElement.HorizontalAlignmentProperty,
            System.Windows.HorizontalAlignment.Left);
        indicator.SetValue(
            FrameworkElement.VerticalAlignmentProperty,
            VerticalAlignment.Stretch);
        track.AppendChild(indicator);

        return new ControlTemplate(typeof(WpfProgressBar))
        {
            VisualTree = track
        };
    }

    private WpfButton CreateHeaderButton(string text, string? tooltip = null)
    {
        var button = new WpfButton
        {
            Content = text,
            Width = 32,
            Height = 32,
            Margin = new Thickness(2, 0, 0, 0),
            Background = RaisedBrush,
            Foreground = PrimaryTextBrush,
            BorderBrush = ChromeBorderBrush,
            BorderThickness = new Thickness(1),
            FontSize = 16,
            Cursor = WpfCursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (tooltip is not null)
        {
            NativeStrings.Bind(this, () =>
            {
                var label = NativeStrings.T(tooltip);
                button.ToolTip = label;
                AutomationProperties.SetName(button, label);
            });
        }
        return button;
    }

    private readonly record struct QuotaWindowRowState(
        string Key,
        string Text,
        WpfBrush Foreground,
        string? ToolTip,
        TextTrimming TextTrimming);
}
