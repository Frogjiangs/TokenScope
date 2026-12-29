using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using TokenScope.Core.Configuration;
using TokenScope.Core.Hosting;

namespace TokenScope.App.Desktop;

public sealed class DashboardWindow : Window
{
    private readonly App _application;
    private readonly LocalDashboardHost _host;
    private readonly SettingsStore _settings;
    private readonly string _view;
    private readonly WebView2 _browser;
    private readonly TextBlock _loading;
    private readonly TaskCompletionSource<bool> _navigationReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _initialized;
    private bool _browserReleased;

    public Task<bool> NavigationReady => _navigationReady.Task;

    internal bool BrowserReleased => _browserReleased;

    public DashboardWindow(
        App application,
        LocalDashboardHost host,
        SettingsStore settings,
        string view)
    {
        _application = application;
        _host = host;
        _settings = settings;
        _view = view;
        Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(10, 14, 18));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var grid = new Grid();
        _browser = new WebView2
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            VerticalAlignment = System.Windows.VerticalAlignment.Stretch,
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 10, 14, 18)
        };
        _loading = new TextBlock
        {
            Text = NativeStrings.T("TokenScope 正在连接本地数据源…"),
            Foreground = System.Windows.Media.Brushes.White,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize = 16,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        grid.Children.Add(_browser);
        grid.Children.Add(_loading);
        Content = grid;

        Loaded += OnLoaded;
        Closing += OnClosing;
        StateChanged += OnStateChanged;
        Closed += OnClosed;
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = _view == "overlay";
    }

    private async void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        try
        {
            var webViewData = Path.Combine(_application.DataDirectory, "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: webViewData);
            await _browser.EnsureCoreWebView2Async(environment);
            _browser.CoreWebView2.Settings.AreDevToolsEnabled = Debugger.IsAttached;
            _browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = Debugger.IsAttached;
            _browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _browser.CoreWebView2.NavigationCompleted += (_, eventArgs) =>
            {
                _loading.Visibility = eventArgs.IsSuccess ? Visibility.Collapsed : Visibility.Visible;
                _navigationReady.TrySetResult(eventArgs.IsSuccess);
                if (!eventArgs.IsSuccess)
                {
                    _loading.Text = NativeStrings.T("页面加载失败：") + eventArgs.WebErrorStatus;
                }
            };
            _browser.Source = _host.GetDashboardUri(_view);
        }
        catch (Exception exception)
        {
            _navigationReady.TrySetResult(false);
            _loading.Text = NativeStrings.T("WebView2 初始化失败：") + exception.Message;
        }
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        _application.HideWindowInsteadOfClosing(this, args);
    }

    private void OnStateChanged(object? sender, EventArgs args)
    {
        if (_view == "full"
            && WindowState == WindowState.Minimized
            && _settings.Current.MinimizeToTray)
        {
            Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        if (_browserReleased)
        {
            return;
        }

        _browserReleased = true;
        Loaded -= OnLoaded;
        Closing -= OnClosing;
        StateChanged -= OnStateChanged;
        Closed -= OnClosed;
        try
        {
            _browser.CoreWebView2?.Stop();
        }
        catch (Exception)
        {
        }
        finally
        {
            _browser.Dispose();
            Content = null;
        }
    }
}
