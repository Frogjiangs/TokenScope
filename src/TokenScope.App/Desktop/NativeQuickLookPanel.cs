using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TokenScope.Core.Domain;

namespace TokenScope.App.Desktop;

/// <summary>Both native entry points display the same small, already published read model.</summary>
internal sealed class NativeQuickLookPanel : StackPanel
{
    private static readonly Brush Ink = ColorBrush(235, 242, 247);
    private static readonly Brush Muted = ColorBrush(167, 185, 191);
    private static readonly Brush Line = ColorBrush(41, 54, 64);
    private static readonly Brush Low = ColorBrush(250, 185, 86);
    private static readonly Brush Empty = ColorBrush(255, 130, 148);
    private static readonly Brush[] Brands =
        [ColorBrush(91, 168, 255), ColorBrush(255, 138, 79), ColorBrush(41, 202, 161), ColorBrush(182, 157, 249)];

    private readonly bool _strip;
    private readonly Panel _list;
    private readonly List<ReadingRow> _rows = [];
    private QuickLookSnapshot? _last;
    private string? _language;
    private bool _wasToday;

    private static Brush ColorBrush(byte r, byte g, byte b)
    {
        var bgr = new SolidColorBrush(Color.FromRgb(r, g, b));
        bgr.Freeze();
        return bgr;
    }

    private static TextBlock Text(string label, double size, Brush brush, bool bold = false) => new()
    {
        Text = label, FontSize = size, Foreground = brush,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap
    };

    private static Grid Columns()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1.03, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new());
        return grid;
    }

    private static void Put(Grid grid, UIElement child, int column)
    {
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    internal NativeQuickLookPanel(bool strip = false)
    {
        _strip = strip;
        _list = strip ? new UniformGrid { Rows = 1 } : new StackPanel();
        Children.Add(_list);
        Render(null);
    }

    internal void Render(QuickLookSnapshot? data)
    {
        var today = DateTimeOffset.Now.Date;
        if (_language == NativeStrings.Language && ReferenceEquals(data, _last)
            && _wasToday == (data?.AsOf.LocalDateTime.Date == today)) return;
        if (!_strip && _language != NativeStrings.Language)
        {
            if (_language is not null) Children.RemoveAt(0);
            var top = Columns();
            Put(top, Text(NativeStrings.T("账户 · 点看来源"), 11, Muted), 0);
            Put(top, Text(NativeStrings.T("5 小时剩余"), 12, Muted), 1);
            Put(top, Text(NativeStrings.T("7 天剩余"), 12, Muted), 2);
            top.Margin = new Thickness(0, 0, 0, 6);
            Children.Insert(0, top);
        }
        _language = NativeStrings.Language;
        _last = data;
        _wasToday = data?.AsOf.LocalDateTime.Date == today;
        // The limits of an account as a whole. Those of a single model are on the page.
        var rows = (data?.Quota ?? []).Where(r => r.Provider == "openai" || r.Id.EndsWith(".5h", StringComparison.Ordinal)
            || r.Id.EndsWith(".7d", StringComparison.Ordinal)).ToArray();
        var google = rows.Where(r => r is { Provider: "google", Slot: "gemini" }).Select(Slot).Distinct().ToArray();
        var groups = new List<(int Brand, string Provider, string Slot, string Title, string Label)>
        {
            (0, "openai", "current", "OpenAI", "Codex"),
            (1, "anthropic", "personal", "Anthropic", NativeStrings.T("个人")),
            (1, "anthropic", "school", "Anthropic", NativeStrings.T("机构"))
        };
        if (google.Length < 2) groups.Add((2, "google", google.FirstOrDefault() ?? "google", "Google", "Gemini"));
        else if (_strip) groups.Add((2, "google", "multiple", "Google", NativeStrings.T("{0} 个实例", google.Length)));
        else
            for (var i = 0; i < google.Length; ++i)
                groups.Add((2, "google", google[i], "Google", $"Gemini {i+1}"));
        groups.Add((3, "deepseek", "", "DeepSeek", NativeStrings.T("本机")));
        if (_rows.Count != groups.Count)
        {
            _list.Children.Clear();
            _rows.Clear();
            foreach (var item in groups)
            {
                var row = new ReadingRow(_strip);
                _rows.Add(row);
                _list.Children.Add(row.Root);
            }
        }
        for (var i = 0; i < groups.Count; i++)
        {
            var (brand, provider, slot, title, label) = groups[i];
            var source = rows.Where(r => r.Provider == provider && Slot(r) == slot).ToArray();
            _rows[i].Show(title, label, Brands[brand], source, data, slot == "multiple");
        }
    }

    // Google may have several accounts. The name of the figure tells them apart.
    private static string Slot(QuotaFigure row) => row is { Provider: "google", Slot: "gemini" } ? row.Id[..row.Id.IndexOf('.')] : row.Slot;

    private static string Local(DateTimeOffset? instant, bool day = false)
    {
        if (instant is not { } value) return NativeStrings.T("未报告");
        var when = value.ToLocalTime();
        return when.ToString(day && when.Date != DateTime.Now.Date ? "MM/dd HH:mm" : "HH:mm", CultureInfo.InvariantCulture);
    }

    private static string Percent(double value) => value switch
    {
        > 0 and < 0.1 => "<0.1%",
        > 99.9 and < 100 => ">99.9%",
        _ => value.ToString("0.#", CultureInfo.InvariantCulture) + "%"
    };

    // As on the pages (formatTokens in t3-dashboard.js, plus i18n-translate.js in English).
    internal static string Tokens(long value)
    {
        if (!NativeStrings.IsEnglish)
        {
            return value switch
            {
                >= 100_000_000 => $"{value / 100_000_000d:0.00} 亿",
                >= 10_000 => $"{value / 10_000d:#,##0.0} 万",
                _ => $"{value:N0}"
            };
        }
        static string Compact(decimal n, string suffix) =>
            Math.Round(n, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture) + suffix;
        decimal amount = value;
        if (Math.Abs(amount) >= 100_000_000m)
        {
            var yi = Math.Round(amount / 100_000_000m, 2, MidpointRounding.AwayFromZero);
            return Math.Abs(yi) >= 10m ? Compact(yi / 10m, "B") : Compact(yi * 100m, "M");
        }
        if (Math.Abs(amount) >= 10_000m)
        {
            var wan = Math.Round(amount / 10_000m, 1, MidpointRounding.AwayFromZero);
            return Math.Abs(wan) >= 100m ? Compact(wan / 100m, "M") : Compact(wan * 10m, "K");
        }
        return value.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string Source(QuotaFigure row) => row.Source switch
    {
        "codex_app_server_v2" => NativeStrings.T("Codex 应用服务"),
        "codex_jsonl" => NativeStrings.T("Codex 会话记录"),
        "claude_native" => NativeStrings.T("Claude 原生额度记录"),
        "antigravity" => "Antigravity · Gemini Models",
        _ => NativeStrings.T("本机记录")
    };

    private sealed class ReadingRow
    {
        private readonly bool _strip;
        private readonly TextBlock _title = Text("", 13, Ink, true);
        private readonly TextBlock _label = Text("", 11, Muted);
        private readonly TextBlock _source = Text("", 11, Muted);
        private readonly TextBlock[] _values = [Text("", 18, Ink, true), Text("", 18, Ink, true)];
        private readonly TextBlock[] _times = [Text("", 10.5, Muted), Text("", 10.5, Muted)];
        private readonly TextBlock[] _stamps = [Text("", 10.5, Muted), Text("", 10.5, Muted)];
        private readonly StackPanel[] _cells = [new(), new()];
        private readonly Button? _button;
        internal Border Root { get; } = new();

        internal ReadingRow(bool strip)
        {
            _strip = strip;
            var stack = new StackPanel();
            var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var grid = Columns();
            if (strip)
            {
                Root.Padding = new Thickness(8, 0, 4, 0);
                Root.BorderThickness = new Thickness(1, 0, 0, 0);
                stack.Children.Add(_title);
                stack.Children.Add(_label);
            }
            else
            {
                grid.Background = Brushes.Transparent;
                Root.Padding = new Thickness(0, 7, 0, 7);
                Root.BorderThickness = new Thickness(0, 1, 0, 0);
                identity.Children.Add(_title);
                identity.Children.Add(_label);
                Put(grid, identity, 0);
                var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
                presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
                _button = new Button
                {
                    Template = new ControlTemplate(typeof(Button)) { VisualTree = presenter },
                    Content = grid, Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                _source.Margin = new Thickness(2, 6, 0, 0);
                _source.Visibility = Visibility.Collapsed;
                _button.Click += (_, _) => _source.Visibility =
                    _source.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                stack.Children.Add(_button);
                stack.Children.Add(_source);
            }
            for (var i = 0; i < 2; i++)
            {
                var cell = _cells[i];
                cell.VerticalAlignment = VerticalAlignment.Center;
                cell.Children.Add(_values[i]);
                cell.Children.Add(_times[i]);
                cell.Children.Add(_stamps[i]);
                if (strip) stack.Children.Add(cell);
                else Put(grid, cell, i + 1);
            }
            Root.BorderBrush = Line;
            Root.Child = stack;
        }

        internal void Show(string title, string label, Brush accent, QuotaFigure[] rows,
            QuickLookSnapshot? data, bool multiple)
        {
            _title.Foreground = accent;
            _title.Text = _strip && title == "Anthropic" ? "Claude · " + label : title;
            _label.Text = label;
            _label.Visibility = _strip ? Visibility.Collapsed : Visibility.Visible;
            _cells[1].Visibility = title == "DeepSeek" || multiple ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumnSpan(_cells[0], title == "DeepSeek" ? 2 : 1);
            string detail;
            if (title == "DeepSeek")
            {
                _values[0].Text = data?.DeepSeekToday is long total ? Tokens(total) : NativeStrings.T("待核");
                _values[0].FontSize = _strip ? 15 : 18;
                _times[0].Text = NativeStrings.T("今日已核 Token");
                _times[0].Visibility = Visibility.Visible;
                _stamps[0].Text = data?.DeepSeekToday is null ? "" :
                    (data.DeepSeekCoverage == "partial" ? NativeStrings.T("部分来源 · ") : "") + Local(data.AsOf);
                _stamps[0].Visibility = _strip && string.IsNullOrEmpty(_stamps[0].Text) ? Visibility.Collapsed : Visibility.Visible;
                detail = data?.DeepSeekToday is long n
                    ? NativeStrings.T("本机已核 {0:N0} Token · 截至 {1}，不代表渠道余额。", n, Local(data.AsOf, true))
                    : NativeStrings.T("尚未取得本日用量。");
            }
            else if (multiple)
            {
                _values[0].FontSize = 13;
                _values[0].Text = label;
                _times[0].Text = NativeStrings.T("在速览中分开看");
                _times[0].Visibility = Visibility.Visible;
                _stamps[0].Text = "";
                _stamps[0].Visibility = Visibility.Collapsed;
                detail = NativeStrings.T("多个 Gemini 实例，未合并额度。");
            }
            else
            {
                ShowCell(0, rows.FirstOrDefault(r => r.Minutes == 300));
                ShowCell(1, rows.FirstOrDefault(r => r.Minutes == 10080));
                detail = rows.Length == 0 ? NativeStrings.T("还没有可核实的额度窗口。") : string.Join(Environment.NewLine,
                    rows.Select(r => Source(r) + " · "
                        + (r.Minutes == 10080 ? NativeStrings.T("7 天") : NativeStrings.T("{0:0.#} 小时", r.Minutes / 60d))
                        + " · " + Local(r.ReadAt, true)
                        + (r.Hold == "unconfirmed" ? NativeStrings.T(" 本机读数，账户待确认") : "")
                        + (!Counts(r) && r.Left is { } old ? NativeStrings.T(" · 上次 {0}", Percent(old)) : "")
                        + (r.Left.HasValue && r.ResetsAt.HasValue ? NativeStrings.T(" · {0} 重置", Local(r.ResetsAt, true)) : "")
                        + (r.Minutes is not (300 or 10080) && Counts(r) ? NativeStrings.T(" · 余 {0}", Percent(r.Left!.Value)) : "")));
            }
            _source.Text = detail;
            Root.ToolTip = detail;
            if (_button is not null)
                AutomationProperties.SetName(_button, NativeStrings.T("{0} {1}，{2}，{3}。查看读数来源",
                    title, label, _values[0].Text, _values[1].Text));
        }

        // Only these are what is left now.
        private static bool Counts(QuotaFigure? r) => r?.State is "current" or "idle";

        private void ShowCell(int i, QuotaFigure? r)
        {
            var label = i == 0 ? "5h" : NativeStrings.T("周");
            var value = Counts(r) ? r!.Left : null;
            var last = r?.Left is { } old ? NativeStrings.T("上次 {0}", Percent(old)) : "";
            var text = value.HasValue ? Percent(value.Value) : r?.State == "last" ? last : NativeStrings.T(
                r?.State switch { "reset" => "已重置", "conflict" => "来源不一致", "off" => "未生效", _ => "暂无读数" });
            _values[i].Text = !_strip ? text : value.HasValue ? NativeStrings.T("{0} 余 {1}", label, text) : label + " " + text;
            _values[i].FontSize = _strip ? (value.HasValue ? 13 : 11) : value.HasValue ? 18 : 13;
            _values[i].Foreground = value switch { null => Muted, 0 => Empty, <= 10 => Low, _ => Ink };
            // An old reading still tells when its limit begins anew. What is wrong with it goes beside its own time then.
            var dated = r?.State == "last" && r.ResetsAt > DateTimeOffset.Now;
            var read = r?.ReadAt is null ? "" : Local(r.ReadAt, true);
            // Beside the time there is room for four characters at the smallest width. A day takes that of "读数" too.
            var day = dated && read.Contains('/');
            var why = r?.State == "last" ? NativeStrings.T(r.Hold switch
            {
                "unconfirmed" => dated ? "账户待核" : "账户待确认", "waiting" => dated ? "新数待核" : "新读数待核对",
                "lost" => dated ? "读不到" : "暂时读不到", _ => "已过期"
            }) : "";
            _times[i].Text = value.HasValue || dated
                ? r!.ResetsAt.HasValue ? NativeStrings.T("{0} 重置", Local(r.ResetsAt, true)) : NativeStrings.T("未报重置时间")
                : r?.State switch { "last" => why, "reset" => NativeStrings.T("等新读数"), "conflict" => last, _ => "" };
            _times[i].Foreground = !dated && r?.State is "last" or "reset" ? Low : Muted;
            _times[i].Visibility = _strip && string.IsNullOrEmpty(_times[i].Text) ? Visibility.Collapsed : Visibility.Visible;
            _stamps[i].Text = read.Length == 0 ? "" : day ? read + " " + why
                : NativeStrings.T("{0} 读数", read) + (dated ? " · " + why : "");
            _stamps[i].Foreground = dated ? Low : Muted;
            _stamps[i].Visibility = _strip && string.IsNullOrEmpty(_stamps[i].Text) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
