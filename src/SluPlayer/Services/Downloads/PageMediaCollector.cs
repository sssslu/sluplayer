using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace SluPlayer.Services.Downloads;

/// <summary>
/// Where a video found in a web page came from: what its server expects to see with the request. The cookies are only
/// kept in memory (downloads.json never gets them).
/// </summary>
/// <param name="Title">The page's title, or null when yt-dlp knows the video's own (players of other sites).</param>
public sealed record PageSource(string PageUrl, string? Title, string? Referer, string? Origin, string? UserAgent)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<CookieRecord> Cookies { get; init; } = [];
}

/// <summary>A video a page loads. <see cref="IsEmbed"/>: another site's player page, which yt-dlp knows itself.</summary>
public sealed record PageMedia(string Url, bool IsEmbed, PageSource Source);

/// <summary>
/// Watches what a page in a WebView2 requests and keeps the videos: HLS and DASH manifests, files a media element plays,
/// and players of other sites in frames. Only looks at requests the page makes anyway. Use on the UI thread.
/// </summary>
public sealed partial class PageMediaCollector
{
    private sealed record Found(string Url, Kind Kind, string? Referer, string? Origin, long Size, int Order, DateTime Utc);

    private enum Kind { Embed, Manifest, Video, Audio }

    /// <summary>What a video element said about a file it plays (see <see cref="WatchScript"/>).</summary>
    private sealed record Playing(double Duration, bool Loop, DateTime SeenUtc, DateTime? EndedUtc)
    {
        public bool IsShort => Duration <= MaxAdSeconds && !Loop;
    }

    private const int MaxFound = 200;
    private const double MaxAdSeconds = 62;

    /// <summary>For every frame: reports length and end of the files its video elements play, through the top frame.</summary>
    public const string WatchScript = """
        (() => {
          if (window.__sluWatch) return; window.__sluWatch = 1;
          const send = (v, ended) => {
            if (/^https?:/.test(v.currentSrc) && isFinite(v.duration))
              try { top.postMessage({ __slu: { src: v.currentSrc, duration: v.duration, loop: v.loop, ended } }, '*'); } catch {}
          };
          for (const n of ['loadedmetadata', 'playing', 'ended'])
            document.addEventListener(n, e => { if (e.target instanceof HTMLVideoElement) send(e.target, n === 'ended'); }, true);
          if (top === window) addEventListener('message', e => { if (e.data && e.data.__slu) chrome.webview.postMessage(e.data.__slu); });
        })();
        """;

    private readonly CoreWebView2 _core;
    private readonly Dictionary<string, Found> _found = new(StringComparer.Ordinal);
    // Variants, audio tracks, subtitles and segments a manifest lists (without their query): not videos of their own.
    private readonly HashSet<string> _parts = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Playing> _playing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _redirects = new(StringComparer.Ordinal); // target → the address asked for
    private (string Url, string Title)? _page; // the page the search started from, when it moved on to its player

    /// <summary>A video was added.</summary>
    public event Action? Changed;

    /// <summary>Scripts run on the page's own thread: a page that hangs must not hold the search.</summary>
    public static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(5);

    /// <summary>UTC time of the last addition.</summary>
    public DateTime LastFoundUtc { get; private set; } = DateTime.MaxValue;

    public PageMediaCollector(CoreWebView2 core)
    {
        _core = core;
        core.WebResourceResponseReceived += OnResponse;
        core.WebMessageReceived += OnMessage;
        core.FrameNavigationStarting += (_, e) =>
        {
            if (EmbedRegex().IsMatch(e.Uri)) Add(e.Uri, Kind.Embed, core.Source, null, 0);
        };
    }

    public int Count => Best().Count;

    /// <summary>Forgets everything (the user went to another page).</summary>
    public void Clear()
    {
        _found.Clear();
        _parts.Clear();
        _playing.Clear();
        _redirects.Clear();
        LastFoundUtc = DateTime.MaxValue;
        Changed?.Invoke();
    }

    /// <summary>
    /// A short clip is playing or has just ended, and so far there is nothing longer: probably the advertisement before
    /// the video, which loads when that is over. (One from an ad server counts here, although it is never listed.)
    /// </summary>
    public bool MayBeAdvertisement
    {
        get
        {
            var now = DateTime.UtcNow;
            // A clip that never reports its end is waited for as long as it would take.
            return _playing.Values.Any(p => p.IsShort && now < (p.EndedUtc ?? p.SeenUtc.AddSeconds(p.Duration)).AddSeconds(6))
                   && Best().All(f => f.Kind == Kind.Video && StateOf(f.Url) is { IsShort: true });
        }
    }

    private Playing? StateOf(string url)
    {
        for (int hops = 0; hops < 6; hops++)
        {
            if (_playing.TryGetValue(url, out var p)) return p;
            if (!_redirects.TryGetValue(url, out url!)) return null;
        }
        return null;
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            var m = doc.RootElement;
            var src = m.GetProperty("src").GetString();
            if (src == null || _playing.Count >= MaxFound) return;
            bool ended = m.GetProperty("ended").GetBoolean();
            var before = _playing.GetValueOrDefault(src);
            _playing[src] = new Playing(m.GetProperty("duration").GetDouble(), m.GetProperty("loop").GetBoolean(),
                before?.SeenUtc ?? DateTime.UtcNow, before?.EndedUtc ?? (ended ? DateTime.UtcNow : null));
        }
        catch (Exception ex) { Log.Debug("page message ignored: " + ex.Message); } // pages can send anything
    }

    // yt-dlp has an extractor for these players; their own requests are no plain manifests or files (YouTube), or
    // yt-dlp simply gets more out of them.
    [GeneratedRegex(@"^https?://(?:www\.youtube(?:-nocookie)?\.com/embed/[\w-]{11}|player\.vimeo\.com/video/\d+|(?:www|geo)\.dailymotion\.com/(?:embed/|player)|tv\.naver\.com/embed/\d+|(?:play-)?tv\.kakao\.com/embed/|www\.facebook\.com/plugins/video|streamable\.com/[eo]/|ok\.ru/videoembed/|rutube\.ru/play/embed/|player\.bilibili\.com/player|fast\.wistia\.(?:net|com)/embed/iframe/|players\.brightcove\.net/|player\.twitch\.tv/)", RegexOptions.IgnoreCase)]
    private static partial Regex EmbedRegex();

    // Ad and measurement servers: their clips are not what the user came for.
    [GeneratedRegex(@"(?:^|\.)(?:doubleclick\.net|googlesyndication\.com|2mdn\.net|imasdk\.googleapis\.com|adnxs\.com|adsrvr\.org|teads\.tv|taboola\.com|outbrain\.com|criteo\.(?:com|net)|dable\.io|adfit\.kakao\.com|moatads\.com|exoclick\.com|exosrv\.com|trafficjunky\.net|tsyndicate\.com|dawin\.tv)$", RegexOptions.IgnoreCase)]
    private static partial Regex AdHostRegex();

    [GeneratedRegex(@"URI=""([^""]+)""")]
    private static partial Regex HlsUriRegex();

    private async void OnResponse(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            var url = e.Request.Uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
            var response = e.Response;
            if (response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (Header(response.Headers, "Location") is { } to && Uri.TryCreate(u, to, out var target) && _redirects.Count < 1000)
                    _redirects[target.AbsoluteUri] = url;
                return;
            }
            if (response.StatusCode is not (200 or 206) || AdHostRegex().IsMatch(u.Host)) return;

            var type = (Header(response.Headers, "Content-Type") ?? "").Split(';')[0].Trim().ToLowerInvariant();
            var path = u.AbsolutePath.ToLowerInvariant();
            var referer = Header(e.Request.Headers, "Referer");
            var origin = Header(e.Request.Headers, "Origin");

            bool hls = type.Contains("mpegurl", StringComparison.Ordinal) || path.EndsWith(".m3u8", StringComparison.Ordinal);
            bool dash = type == "application/dash+xml" || path.EndsWith(".mpd", StringComparison.Ordinal);
            // Manifests behind neutral types and names ("/playlist?format=m3u8"): the first line tells.
            bool maybe = !hls && !dash && type is "" or "text/plain" or "application/octet-stream" or "binary/octet-stream"
                         && ManifestHintRegex().IsMatch(url);
            if (hls || dash || maybe)
            {
                var body = await ReadTextAsync(response);
                if (maybe)
                {
                    hls = body.StartsWith("#EXTM3U", StringComparison.Ordinal);
                    dash = !hls && body.Contains("<MPD", StringComparison.Ordinal);
                    if (!hls && !dash) return;
                }
                // Subtitle lists and I-frame lists are manifests too.
                if (hls && body.Length > 0 && !NoteHlsParts(u, body)) return;
                Add(url, Kind.Manifest, referer, origin, 0);
                return;
            }

            // A file: only when a media element plays it. Segments that a player script fetches have another destination.
            var dest = Header(e.Request.Headers, "Sec-Fetch-Dest");
            if (dest is not ("video" or "audio")) return;
            bool video = type.StartsWith("video/", StringComparison.Ordinal) || VideoFileRegex().IsMatch(path);
            bool audio = !video && (type.StartsWith("audio/", StringComparison.Ordinal) || AudioFileRegex().IsMatch(path));
            if (!video && !audio || type is "video/mp2t" || path.EndsWith(".ts", StringComparison.Ordinal)) return;
            Add(url, video ? Kind.Video : Kind.Audio, referer, origin, TotalSize(response.Headers));
        }
        catch (Exception ex)
        {
            // The page may navigate away while a response is being read.
            Log.Debug("page response skipped: " + ex.Message);
        }
    }

    [GeneratedRegex(@"m3u8|\.mpd|[/=]mpd|manifest|playlist|master", RegexOptions.IgnoreCase)]
    private static partial Regex ManifestHintRegex();

    [GeneratedRegex(@"\.(?:mp4|m4v|webm|mov|mkv|ogv|flv|avi)$")]
    private static partial Regex VideoFileRegex();

    [GeneratedRegex(@"\.(?:mp3|m4a|aac|ogg|oga|opus|flac|wav)$")]
    private static partial Regex AudioFileRegex();

    /// <summary>Notes what the playlist refers to. False when it is no video or audio (subtitles).</summary>
    private bool NoteHlsParts(Uri manifest, string body)
    {
        bool media = false, subtitles = false;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            string? part = null;
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)) media = true;
            else if (line.StartsWith("#EXT-X-MEDIA", StringComparison.Ordinal) || line.StartsWith("#EXT-X-I-FRAME-STREAM-INF", StringComparison.Ordinal)
                     || line.StartsWith("#EXT-X-MAP", StringComparison.Ordinal))
                part = HlsUriRegex().Match(line) is { Success: true } m ? m.Groups[1].Value : null;
            else if (line.Length > 0 && line[0] != '#')
                part = line;
            if (part == null || !Uri.TryCreate(manifest, part, out var u)) continue;
            var p = u.AbsolutePath;
            if (p.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".webvtt", StringComparison.OrdinalIgnoreCase)) subtitles = true;
            else if (line[0] != '#') media = true;
            _parts.Add(PartKey(u));
        }
        return media || !subtitles;
    }

    private static string PartKey(Uri u) => u.GetLeftPart(UriPartial.Path);

    private void Add(string url, Kind kind, string? referer, string? origin, long size)
    {
        if (_found.TryGetValue(url, out var old))
        {
            if (size > old.Size) _found[url] = old with { Size = size };
            return;
        }
        if (_found.Count >= MaxFound) return;
        _found[url] = new Found(url, kind, referer, origin is "null" ? null : origin, size, _found.Count, DateTime.UtcNow);
        LastFoundUtc = DateTime.UtcNow;
        Changed?.Invoke();
    }

    /// <summary>
    /// The page's videos, likely ones first: players of other sites, then manifests, then files by size. Parts of a
    /// manifest and what an embedded player loads itself are left out, sound only counts when there is no video.
    /// </summary>
    private List<Found> Best()
    {
        var embedHosts = _found.Values.Where(f => f.Kind == Kind.Embed).Select(f => new Uri(f.Url).Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = _found.Values.Where(f => f.Kind == Kind.Embed
                || !_parts.Contains(PartKey(new Uri(f.Url)))
                && !(Uri.TryCreate(f.Referer, UriKind.Absolute, out var r) && embedHosts.Contains(r.Host)))
            .OrderBy(f => f.Kind).ThenByDescending(f => f.Size).ThenBy(f => f.Order)
            // Players re-request the same file with other tokens.
            .DistinctBy(f => f.Kind == Kind.Embed || ManifestHintRegex().IsMatch(new Uri(f.Url).Query) ? f.Url : PartKey(new Uri(f.Url)))
            .ToList();
        if (list.Any(f => f.Kind != Kind.Audio)) list.RemoveAll(f => f.Kind == Kind.Audio);
        // A short clip that had played to its end when another video turned up was the advertisement in front of it.
        var newest = list.Count == 0 ? default : list.Max(f => f.Utc);
        list.RemoveAll(f => f.Kind == Kind.Video && StateOf(f.Url) is { IsShort: true } p && p.EndedUtc < newest);
        return list;
    }

    /// <summary>Videos found from now on belong to the page shown now.</summary>
    public async Task KeepPageAsync(CancellationToken ct) => _page = (_core.Source, await PageTitleAsync(ct));

    /// <summary>Adds <paramref name="url"/> when it is a player yt-dlp knows.</summary>
    public bool AddPlayer(string url)
    {
        if (!EmbedRegex().IsMatch(url)) return false;
        Add(url, Kind.Embed, _core.Source, null, 0);
        return true;
    }

    /// <summary>The videos with everything a download needs (page title, referer, browser name, cookies).</summary>
    public async Task<IReadOnlyList<PageMedia>> CollectAsync(CancellationToken ct = default)
    {
        var best = Best();
        if (best.Count == 0) return [];
        var (page, title) = _page ?? (_core.Source, await PageTitleAsync(ct));
        var agent = _core.Settings.UserAgent;
        var result = new List<PageMedia>();
        int n = 0;
        foreach (var f in best)
        {
            var cookies = await WebViewCookieExport.CollectAsync(_core.CookieManager, [f.Url]);
            bool embed = f.Kind == Kind.Embed;
            var name = embed ? null : best.Count(b => b.Kind != Kind.Embed) > 1 ? $"{title} ({++n})" : title;
            result.Add(new PageMedia(f.Url, embed,
                new PageSource(page, name, string.IsNullOrEmpty(f.Referer) ? _core.Source : f.Referer, f.Origin, agent) { Cookies = cookies }));
        }
        return result;
    }

    private async Task<string> PageTitleAsync(CancellationToken ct)
    {
        try
        {
            var json = await _core.ExecuteScriptAsync(
                "(document.querySelector('meta[property=\"og:title\"]')?.content || document.title || '').trim()").WaitAsync(ScriptTimeout, ct);
            if (System.Text.Json.JsonSerializer.Deserialize<string>(json) is { Length: > 0 } t) return t;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log.Debug("page title: " + ex.Message); }
        return Uri.TryCreate(_core.Source, UriKind.Absolute, out var u) ? u.Host : "영상";
    }

    private static string? Header(CoreWebView2HttpRequestHeaders h, string name) => h.Contains(name) ? h.GetHeader(name) : null;

    private static string? Header(CoreWebView2HttpResponseHeaders h, string name) => h.Contains(name) ? h.GetHeader(name) : null;

    private static long TotalSize(CoreWebView2HttpResponseHeaders h)
    {
        // "bytes 0-1023/146515" for the ranges a media element asks for.
        var s = Header(h, "Content-Range") is { } r && r.LastIndexOf('/') is var i and >= 0 ? r[(i + 1)..] : Header(h, "Content-Length");
        return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    /// <summary>The start of a text response (manifests of long videos can be megabytes; that much is still fine).</summary>
    private static async Task<string> ReadTextAsync(CoreWebView2WebResourceResponseView response)
    {
        try
        {
            using var stream = await response.GetContentAsync();
            if (stream == null) return "";
            using var reader = new System.IO.StreamReader(stream);
            var buffer = new char[4 * 1024 * 1024];
            int n = await reader.ReadBlockAsync(buffer);
            return new string(buffer, 0, n);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return ""; // no body kept (cached, or the page is gone)
        }
    }
}
