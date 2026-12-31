using System.Windows;
using System.Windows.Controls;
using SluPlayer.UI.Dialogs;
using SluPlayer.ViewModels;

namespace SluPlayer.UI.Views;

/// <summary>
/// The download view (link → analysis → download list), hosted by the download window. Creating it restores the
/// download list; the engine housekeeping/update check runs when it is first shown. See <see cref="OnlineViewModel"/>.
/// </summary>
public partial class OnlineView : UserControl, IPage, IDisposable
{
    private readonly OnlineViewModel _vm;

    public OnlineView(IShell shell)
    {
        InitializeComponent();
        _vm = new OnlineViewModel(shell);
        DataContext = _vm;
        Loaded += (_, _) => _vm.OnShown();
    }

    /// <summary>Analyses a link handed over by another part of the app ("다운로드" in the player).</summary>
    public void Analyze(string url)
    {
        _vm.UrlText = url;
        _ = _vm.AnalyzeAsync(url, null);
    }

    /// <summary>Tests: downloads everything the last analysis found.</summary>
    public void TakeResult()
    {
        if (Application.Current.Windows.OfType<PageBrowserDialog>().FirstOrDefault() is { } browser)
        {
            _ = browser.TakeAsync();
            return;
        }
        _vm.Video?.DownloadCommand.Execute(null);
        _vm.Playlist?.DownloadAllCommand.Execute(null);
    }

    /// <summary>Tests: the button beside a failed analysis.</summary>
    public void Browse() => _vm.BrowseCommand.Execute(null);

    /// <summary>Tests: what the window shows (--dump-state).</summary>
    public object DumpState() => new
    {
        analyzing = _vm.IsAnalyzing ? _vm.AnalyzingText : null,
        message = _vm.Message,
        canBrowse = _vm.CanBrowse,
        video = _vm.Video is { } v ? new { v.Title, v.MetaText, url = v.Info.WebpageUrl, qualities = v.Qualities.Select(q => q.Label) } : null,
        entries = _vm.Playlist?.Entries.Select(e => new { e.Title, e.DurationText, e.Url }),
        downloads = _vm.Downloads.Take(5).Select(d => new { d.Title, state = d.State.ToString(), d.Error, d.FilePath }),
    };

    /// <summary>Called each time the hosting window is shown.</summary>
    public void OnNavigatedTo() => _vm.OnShown();

    public void Dispose() => _vm.Dispose();
}
