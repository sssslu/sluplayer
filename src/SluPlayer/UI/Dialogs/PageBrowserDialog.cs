using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using SluPlayer.Services;
using SluPlayer.Services.Downloads;

namespace SluPlayer.UI.Dialogs;

/// <summary>
/// The visible counterpart of <see cref="PageVideoFinder"/>, for pages that show their video only after a click, a
/// sign-in or a check: the user opens the video here, and what the page loads is offered for download. InPrivate:
/// nothing of it stays on disk.
/// </summary>
public sealed class PageBrowserDialog : DialogWindow
{
    private readonly string _url;
    private readonly WebView2 _web;
    private readonly TextBlock _status;
    private readonly Button _take;
    private readonly TaskCompletionSource<IReadOnlyList<PageMedia>> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PageMediaCollector? _collector;
    private bool _closed;

    private PageBrowserDialog(string url)
    {
        _url = url;
        Title = "브라우저에서 찾기";
        DialogIcon = (string)FindResource("Icon.Link");
        SizeToContent = SizeToContent.Manual;
        ResizeMode = ResizeMode.CanResize;
        Width = 1100;
        Height = 760;
        MinWidth = 620;
        MinHeight = 460;
        Padding = new Thickness(0);
        AutomationProperties.SetAutomationId(this, "PageBrowserDialog");

        Brush B(string key) => (Brush)FindResource(key);
        _take = new Button
        {
            Content = "받기",
            Style = (Style)FindResource("Btn.Primary"),
            MinHeight = 30,
            MinWidth = 76,
            Padding = new Thickness(14, 4, 14, 4),
            Margin = new Thickness(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false,
        };
        _take.Click += async (_, _) => await TakeAsync();
        _status = new TextBlock
        {
            Text = "불러오는 중…",
            Foreground = B("Brush.TextSecondary"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var dock = new DockPanel();
        DockPanel.SetDock(_take, Dock.Right);
        dock.Children.Add(_take);
        dock.Children.Add(_status);
        var bar = new Border
        {
            Background = B("Brush.Surface1"),
            BorderBrush = B("Brush.Border"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 8, 14, 8),
            Child = dock,
        };
        _web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 14, 16, 20) };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(_web);
        Content = root;

        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _closed = true;
            _result.TrySetResult([]);
            try { _web.Dispose(); } catch { }
        };
    }

    /// <summary>Opens the page; completes with the videos the user took (empty when the window was closed).</summary>
    public static Task<IReadOnlyList<PageMedia>> ShowAsync(string url, Window owner)
    {
        // Scripts/tests start the app with --noactivate: never take the focus then.
        bool noActivate = Environment.GetCommandLineArgs().Any(a => a.Equals("--noactivate", StringComparison.OrdinalIgnoreCase));
        var dlg = new PageBrowserDialog(url) { Owner = owner, ShowActivated = !noActivate };
        dlg.Show();
        return dlg._result.Task;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var env = await PageVideoFinder.CreateEnvironmentAsync();
            if (_closed) return;
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await _web.EnsureCoreWebView2Async(env, options);
            if (_closed) return;
            var core = _web.CoreWebView2;
            PageVideoFinder.Restrict(core);
            core.IsMuted = true; // videos start by themselves here
            _collector = new PageMediaCollector(core);
            _collector.Changed += ShowCount;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PageMediaCollector.WatchScript);
            if (_closed) return;
            core.NavigationStarting += (_, a) =>
            {
                if (!a.IsRedirected) _collector.Clear(); // another page: its own videos
            };
            core.NavigationCompleted += (_, _) => ShowCount();
            core.NewWindowRequested += (_, a) =>
            {
                // Links of the site itself open here; other pop-ups are mostly ads behind the play button.
                a.Handled = true;
                if (a.IsUserInitiated && SameSite(a.Uri, core.Source)) core.Navigate(a.Uri);
            };
            core.Navigate(_url);
        }
        catch (Exception ex)
        {
            Log.Warn("page browser failed: " + ex.Message);
            _status.Text = ex is WebView2RuntimeNotFoundException ? "WebView2 런타임 필요" : "브라우저 열기 실패";
        }
    }

    private static bool SameSite(string a, string b)
        => Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
           && x.Scheme is "http" or "https"
           && (x.Host == y.Host || x.Host.EndsWith("." + y.Host, StringComparison.OrdinalIgnoreCase)
               || y.Host.EndsWith("." + x.Host, StringComparison.OrdinalIgnoreCase));

    private void ShowCount()
    {
        if (_closed || _collector == null) return;
        int n = _collector.Count;
        _take.IsEnabled = n > 0;
        _status.Text = n > 0 ? $"영상 {n}개 찾음" : "영상을 재생하면 찾음";
    }

    internal async Task TakeAsync()
    {
        if (_collector == null) return;
        _take.IsEnabled = false;
        try
        {
            var media = await _collector.CollectAsync();
            if (media.Count == 0) { ShowCount(); return; }
            _result.TrySetResult(media);
            Close();
        }
        catch (Exception ex)
        {
            Log.Warn("page browser: collecting failed: " + ex.Message);
            if (!_closed) ShowCount();
        }
    }
}
