using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;
using WpfButton = System.Windows.Controls.Button;
using WpfCursors = System.Windows.Input.Cursors;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace TokenScope.App.Desktop;

internal sealed class NativeOverlayWindow : NativeTelemetryWindowBase
{
    private readonly Action _openFullDashboard;
    private readonly NativeQuickLookPanel? _quick;
    internal bool ShowsBalances => _quick is not null;
    private readonly TextBlock _healthDot;
    private readonly TextBlock _quotaValue;
    private readonly TextBlock _quotaReset;
    private readonly TextBlock _contextValue;
    private readonly TextBlock _activeSessions;
    private readonly TextBlock _todayTokens;
    private readonly TextBlock _cpuValue;
    private readonly TextBlock _memoryValue;
    private readonly TextBlock _memoryDetail;
    private readonly TextBlock _projectValue;
    private readonly TextBlock _modelValue;
    private readonly TextBlock _observedAt;

    public NativeOverlayWindow(
        NativeTelemetrySampler sampler,
        SettingsStore settings,
        Action openFullDashboard, bool balances = false)
        : base(sampler, settings)
    {
        _openFullDashboard = openFullDashboard;
        // The columns below, the border and 104 for the project: narrower than this, texts and the close button were cut off.
        Width = 790;
        Height = 128;
        MinWidth = 790;
        MinHeight = 112;
        MaxHeight = 180;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.Manual;

        var outer = new Border
        {
            Background = SurfaceBrush,
            BorderBrush = ChromeBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 8, 9)
        };
        outer.MouseLeftButtonDown += OnWindowMouseLeftButtonDown;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        outer.Child = grid;

        var brand = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = WpfCursors.Hand
        };
        NativeStrings.Bind(this, () => brand.ToolTip = NativeStrings.T("双击打开完整仪表盘"));
        brand.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 2)
            {
                args.Handled = true;
                _openFullDashboard();
            }
        };
        var brandLine = new StackPanel { Orientation = WpfOrientation.Horizontal };
        _healthDot = new TextBlock
        {
            Text = "●",
            Foreground = StaleBrush,
            FontSize = 9,
            VerticalAlignment = VerticalAlignment.Center
        };
        brandLine.Children.Add(_healthDot);
        brandLine.Children.Add(new TextBlock
        {
            Text = "TokenScope",
            Foreground = PrimaryTextBrush,
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(6, 0, 0, 0)
        });
        brand.Children.Add(brandLine);
        brand.Children.Add(NativeStrings.Label(this, new TextBlock
        {
            Text = "Codex 监测",
            Foreground = SecondaryTextBrush,
            FontSize = 9,
            Margin = new Thickness(0, 3, 0, 0)
        }));
        _observedAt = new TextBlock
        {
            Text = NativeStrings.T("连接中"),
            Foreground = MutedTextBrush,
            FontSize = 9,
            Margin = new Thickness(0, 4, 0, 0)
        };
        brand.Children.Add(_observedAt);
        grid.Children.Add(brand);

        var quota = CreateMetricPanel("额度", 1);
        _quotaValue = CreateValue("--", 20, FontWeights.Bold);
        quota.Children.Add(_quotaValue);
        _quotaReset = CreateDetail(NativeStrings.T("等待样本"));
        quota.Children.Add(_quotaReset);
        grid.Children.Add(quota);

        var context = CreateMetricPanel("上下文", 2);
        _contextValue = CreateValue("--", 20);
        context.Children.Add(_contextValue);
        _activeSessions = CreateDetail(NativeStrings.T("0 活动"));
        context.Children.Add(_activeSessions);
        grid.Children.Add(context);

        var today = CreateMetricPanel("今日精确增量", 3);
        _todayTokens = CreateValue("0", 18);
        _todayTokens.TextTrimming = TextTrimming.None;
        today.Children.Add(_todayTokens);
        today.Children.Add(NativeStrings.Label(this, CreateDetail("本地精确")));
        grid.Children.Add(today);

        var cpu = CreateMetricPanel("处理器", 4);
        _cpuValue = CreateValue("0.0%", 18);
        cpu.Children.Add(_cpuValue);
        cpu.Children.Add(NativeStrings.Label(this, CreateDetail("Codex 进程树")));
        grid.Children.Add(cpu);

        var memory = CreateMetricPanel("当前内存", 5);
        _memoryValue = CreateValue("0 MiB", 18);
        memory.Children.Add(_memoryValue);
        _memoryDetail = CreateDetail(NativeStrings.T("独占 -- · 主 -- / 子 --"));
        memory.Children.Add(_memoryDetail);
        grid.Children.Add(memory);

        var activity = CreateMetricPanel("项目 / 模型", 6);
        _projectValue = CreateValue(NativeStrings.T("等待项目"), 14);
        _projectValue.Margin = new Thickness(0, 5, 0, 0);
        _projectValue.TextWrapping = TextWrapping.Wrap;
        _projectValue.MaxHeight = 40;
        activity.Children.Add(_projectValue);
        _modelValue = CreateDetail(NativeStrings.T("等待模型"));
        _modelValue.TextTrimming = TextTrimming.CharacterEllipsis;
        _modelValue.MaxHeight = 26;
        activity.Children.Add(_modelValue);
        grid.Children.Add(activity);

        var closeButton = new WpfButton
        {
            Content = "×",
            Width = 32,
            Height = 32,
            Background = RaisedBrush,
            Foreground = PrimaryTextBrush,
            BorderBrush = ChromeBorderBrush,
            BorderThickness = new Thickness(1),
            FontSize = 15,
            Cursor = WpfCursors.Hand,
            VerticalAlignment = VerticalAlignment.Top
        };
        closeButton.Click += (_, _) => Close();
        NativeStrings.Bind(this, () =>
        {
            var label = NativeStrings.T("关闭悬浮条");
            closeButton.ToolTip = label;
            AutomationProperties.SetName(closeButton, label);
            Title = NativeStrings.T(balances ? "TokenScope · 四家额度条" : "TokenScope · Codex 悬浮条");
            AutomationProperties.SetName(this, Title);
        });
        Grid.SetColumn(closeButton, 7);
        grid.Children.Add(closeButton);

        if (balances)
        {
            Width = 776;
            MinWidth = 650;
            Height = 156;
            MinHeight = 156;
            MaxHeight = 240;
            _quick = new NativeQuickLookPanel(strip: true);
            var band = new Grid();
            band.ColumnDefinitions.Add(new());
            band.ColumnDefinitions.Add(new() { Width = new GridLength(36) });
            Grid.SetColumn(_quick, 0);
            band.Children.Add(_quick);
            grid.Children.Remove(closeButton);
            Grid.SetColumn(closeButton, 1);
            band.Children.Add(closeButton);
            outer.Child = band;
            NativeStrings.Bind(this, () => outer.ToolTip = NativeStrings.T("额度剩余 · 拖动换位置 · 双击打开完整仪表盘"));
        }
        Content = outer;
        NativeWindowPlacement.Attach(this);
        NativeStrings.OnChange(this, RefreshVisibleSnapshot);
    }

    protected override void OnSourceInitialized(EventArgs args)
    {
        base.OnSourceInitialized(args);
        var handle = new WindowInteropHelper(this).Handle;
        var extendedStyle = GetWindowLongPtr(handle, ExtendedStyleIndex);
        _ = SetWindowLongPtr(
            handle,
            ExtendedStyleIndex,
            new IntPtr(extendedStyle.ToInt64() | NoActivateExtendedStyle));
    }

    protected override bool RenderQuickLook(QuickLookSnapshot? look)
    {
        if (_quick is null) return false;
        _quick.Render(look);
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

        // Two real windows never fitted on one line of this column: one line each.
        var windows = NativeStrings.QuotaText(NativeQuotaSemantics.FormatAllWindows(quota));
        _quotaValue.Text = windows.Length > 12 ? windows.Replace(" · ", Environment.NewLine) : windows;
        _quotaValue.FontSize = windows.Length <= 12 ? 20 : quota.Windows.Count > 2 ? 10 : 13;
        _quotaValue.Foreground = quotaBrush;
        _quotaValue.ToolTip = quota.Windows.Count == 0
            ? NativeStrings.T("额度未知（非 0 / 非无限）")
            : string.Join(
                Environment.NewLine,
                quota.Windows.Select(
                    window => NativeStrings.QuotaText(NativeQuotaSemantics.FormatWindowLine(window))
                              + $" · {NativeStrings.T(NativeQuotaSemantics.SourceLabel(window.Source))}"
                              + NativeStrings.T(" · 抓取 {0:M/d HH:mm:ss}", window.FetchedAt.ToLocalTime())));
        _quotaReset.Text = NativeStrings.QuotaText(NativeQuotaSemantics.FormatLeadDetail(quota));
        _quotaReset.ToolTip = _quotaValue.ToolTip;
        _contextValue.Text = FormatContext(snapshot.MaxActiveContextPercent);
        _contextValue.Foreground = contextBrush;
        _activeSessions.Text = NativeStrings.T("{0:N0} 活动", snapshot.ActiveSessionCount);
        _todayTokens.Text = FormatExactTokens(snapshot.ExactDeltaTokensToday);
        _todayTokens.FontSize = GetExactTokenFontSize(
            _todayTokens.Text,
            18,
            15,
            12,
            9);
        _todayTokens.ToolTip = _todayTokens.Text;
        _cpuValue.Text = $"{snapshot.TotalCpuPercent:0.0}%";
        _memoryValue.Text = FormatMemory(snapshot.TotalWorkingSetBytes);
        var privateBytes = FormatMemory(snapshot.TotalPrivateMemoryBytes);
        _memoryDetail.Text = NativeStrings.T("独占 {0} · 主{1:N0}/子{2:N0}",
            privateBytes, snapshot.RootProcessCount, snapshot.DescendantProcessCount);
        var memoryTooltip = NativeStrings.MemoryDetails(snapshot, _memoryValue.Text, privateBytes);
        _memoryValue.ToolTip = memoryTooltip;
        _memoryDetail.ToolTip = memoryTooltip;
        _projectValue.Text = NativeStrings.ProjectName(snapshot.Project);
        _projectValue.ToolTip = snapshot.Project.ObservedPath
            ?? _projectValue.Text;
        _modelValue.Text = NativeStrings.ModelName(snapshot.Model);
        _modelValue.ToolTip = _modelValue.Text;
        _observedAt.Text = FormatObservedAt(snapshot.GeneratedAt);

        _healthDot.Foreground = quotaSeverity == QuotaAssessmentSeverity.Critical
                                || contextBrush == CriticalBrush
            ? CriticalBrush
            : quotaSeverity == QuotaAssessmentSeverity.Warning
              || contextBrush == WarningBrush
                ? WarningBrush
                : quotaSeverity == QuotaAssessmentSeverity.Stale
                    ? StaleBrush
                    : AccentBrush;
    }

    protected override void RenderRefreshFailure(
        DateTimeOffset? lastSuccessfulSnapshotAt)
    {
        _healthDot.Foreground = StaleBrush;
        _observedAt.Text = lastSuccessfulSnapshotAt is null
            ? NativeStrings.T("数据陈旧 · 无样本")
            : NativeStrings.T("数据陈旧 · {0}", FormatObservedAt(lastSuccessfulSnapshotAt.Value));
    }

    private StackPanel CreateMetricPanel(string label, int column)
    {
        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 1, 9, 1)
        };
        panel.Children.Add(NativeStrings.Label(this, CreateLabel(label)));
        Grid.SetColumn(panel, column);
        return panel;
    }

    private static TextBlock CreateDetail(string text) =>
        new()
        {
            Text = text,
            Foreground = SecondaryTextBrush,
            FontSize = 9,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        };

    private void OnWindowMouseLeftButtonDown(object sender, MouseButtonEventArgs args)
    {
        if (NativeWindowFrame.IsClientResizeZone(args.GetPosition(this), ActualWidth, ActualHeight))
        {
            return;
        }
        if (ShowsBalances && args.ClickCount == 2)
        {
            args.Handled = true;
            _openFullDashboard();
            return;
        }
        if (args.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private const int ExtendedStyleIndex = -20;
    private const long NoActivateExtendedStyle = 0x08000000L;

    private static IntPtr GetWindowLongPtr(IntPtr window, int index) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(window, index)
            : new IntPtr(GetWindowLong32(window, index));

    private static IntPtr SetWindowLongPtr(
        IntPtr window,
        int index,
        IntPtr value) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(window, index, value)
            : new IntPtr(SetWindowLong32(window, index, value.ToInt32()));

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(
        IntPtr window,
        int index,
        int value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(
        IntPtr window,
        int index,
        IntPtr value);
}
