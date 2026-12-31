using System.IO;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace SluPlayer.Services.Downloads;

/// <summary>
/// Finds the videos of a page yt-dlp can't read (players built by JavaScript): opens the page in an invisible WebView2,
/// starts its player muted and collects what it loads (<see cref="PageMediaCollector"/>). The browser only exists for
/// the search, uses the WebView2 runtime Windows ships and leaves no cookies or history behind (InPrivate).
/// </summary>
public static class PageVideoFinder
{
    private static readonly TimeSpan MaxTotal = TimeSpan.FromSeconds(40);   // from the start, whatever the page does
    private static readonly TimeSpan MaxWithAds = TimeSpan.FromSeconds(100); // while an advertisement runs before the video
    // Without a video: from when the page's text is there (its pictures and advertisements can take forever), and from
    // when everything has loaded.
    private static readonly TimeSpan MaxReady = TimeSpan.FromSeconds(15), MaxLoaded = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxGone = TimeSpan.FromSeconds(3);     // the page does not exist (some sites show their app all the same)
    private static readonly TimeSpan HintAfter = TimeSpan.FromSeconds(6);   // then the player address the page declares
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2.5);     // after the last video turned up

    // Runs in every frame: starts videos muted, and presses the big play button of the usual players when nothing plays.
    // Only buttons that say "play" are pressed, then once the middle of the player area; never links. Short clips (an
    // advertisement in front of the video, see PageMediaCollector.MayBeAdvertisement) run at top speed.
    private const string PlayScript = """
        (() => {
          if (window.__sluPlay) return; window.__sluPlay = 1;
          const buttons = '.vjs-big-play-button,.jw-icon-display,.plyr__control--overlaid,.mejs__overlay-play,.fp-play,' +
            '.shaka-play-button,.bmpui-ui-hugeplaybacktogglebutton,.dplayer-play-icon,.art-control-playAndPause,.pzp-pc__playback-switch';
          const label = /^\s*(play|play video|재생|동영상 재생|영상 재생|비디오 재생)\s*$/i;
          const pressed = new WeakSet();
          let runs = 0;
          const tick = () => {
            const videos = [...document.querySelectorAll('video')];
            for (const v of videos) {
              v.muted = true;
              if (v.duration <= 62 && !v.loop) v.playbackRate = 16;
              if (v.paused && !v.ended) { const p = v.play(); if (p) p.catch(() => {}); }
            }
            if (runs > 2 && !videos.some(v => v.ended || !v.paused && v.readyState > 1)) {
              const b = [...document.querySelectorAll(buttons + ',button[aria-label],button[title],[role=button][aria-label]')]
                .find(e => !pressed.has(e) && !e.closest('a[href]') && e.offsetWidth > 0 &&
                  (e.matches(buttons) || label.test(e.getAttribute('aria-label') || e.title || '')));
              if (b) { pressed.add(b); b.click(); }
              else if (runs === 5) {
                const area = [...document.querySelectorAll('[itemprop=video],[class*=player i],[id*=player i]')]
                  .map(e => e.getBoundingClientRect()).filter(r => r.width >= 300 && r.height >= 150).sort((x, y) => y.width * y.height - x.width * x.height)[0];
                if (area) {
                  scrollBy(0, area.top + area.height / 2 - innerHeight / 2);
                  setTimeout(() => {
                    const e = document.elementFromPoint(area.left + area.width / 2, innerHeight / 2);
                    if (e && !e.closest('a[href]')) e.click();
                  }, 100);
                }
              }
            }
            if (++runs < 30) setTimeout(tick, 700);
          };
          if (document.readyState === 'loading') addEventListener('DOMContentLoaded', tick); else tick();
        })();
        """;

    // Where the page says its video or player is, for search engines and link previews (schema.org VideoObject, Open Graph).
    private const string HintScript = """
        (() => {
          const get = (s, a) => document.querySelector(s)?.getAttribute(a);
          let url = '';
          const walk = o => {
            if (!o || typeof o !== 'object' || url) return;
            if (String(o['@type']).includes('VideoObject')) url = o.contentUrl || o.embedUrl || '';
            for (const v of Object.values(o)) walk(v);
          };
          for (const s of document.querySelectorAll('script[type="application/ld+json"]')) { try { walk(JSON.parse(s.textContent)); } catch {} }
          url = url || get('[itemprop=contentUrl]', 'content') || get('[itemprop=contentUrl]', 'href') || get('[itemprop=embedUrl]', 'content')
            || get('[itemprop=embedUrl]', 'href') || get('meta[property="og:video:secure_url"]', 'content') || get('meta[property="og:video:url"]', 'content')
            || get('meta[property="og:video"]', 'content') || get('meta[name="twitter:player"]', 'content');
          try { return url ? new URL(url, location.href).href : ''; } catch { return ''; }
        })()
        """;

    /// <summary>
    /// The page browser's settings: it may start videos by itself, and keeps running players in a window Windows
    /// considers covered. Shared by the hidden search and the window (one user data folder takes one set of options).
    /// </summary>
    public static Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        Directory.CreateDirectory(AppPaths.PageWebView2DataDir);
        return CoreWebView2Environment.CreateAsync(null, AppPaths.PageWebView2DataDir, new CoreWebView2EnvironmentOptions
        {
            Language = "ko-KR",
            AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required --disable-features=CalculateNativeWinOcclusion",
        });
    }

    /// <summary>What no page may do here: save files, ask for permissions, start other programs.</summary>
    public static void Restrict(CoreWebView2 core)
    {
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
    }

    /// <summary>UI thread. Empty when the page shows no video by itself or WebView2 is missing.</summary>
    /// <param name="waiting">Runs once when only an advertisement is playing so far (it is waited for).</param>
    public static async Task<IReadOnlyList<PageMedia>> FindAsync(string url, CancellationToken ct, Action waiting)
    {
        HwndSource? host = null;
        CoreWebView2Controller? controller = null;
        var started = DateTime.UtcNow;
        try
        {
            var env = await CreateEnvironmentAsync();
            ct.ThrowIfCancellationRequested();
            host = new HwndSource(new HwndSourceParameters("SluPlayerPageSearch")
            {
                Width = 1280,
                Height = 720,
                WindowStyle = unchecked((int)0x80000000),      // WS_POPUP without WS_VISIBLE: never shown
                ExtendedWindowStyle = 0x08000000 | 0x00000080, // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            });
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            controller = await env.CreateCoreWebView2ControllerAsync(host.Handle, options);
            ct.ThrowIfCancellationRequested();
            // "Visible" to the page (players wait for that) inside a window that is not.
            controller.Bounds = new System.Drawing.Rectangle(0, 0, 1280, 720);
            controller.IsVisible = true;

            var core = controller.CoreWebView2;
            Restrict(core);
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, e) => e.Handled = true; // pop-ups (ads) are dropped
            var collector = new PageMediaCollector(core);
            DateTime? ready = null, loaded = null;
            bool failed = false, gone = false, hinted = false, followed = false;
            bool errorPage = true; // also while there is no page yet
            // Pages can go on to others by themselves (and this search does, see below). The next one has as long to appear
            // as a video in a page that is there.
            core.NavigationStarting += (_, _) =>
            {
                if (ready != null) ready = DateTime.UtcNow;
                loaded = null;
                gone = false;
            };
            core.ContentLoading += (_, e) =>
            {
                ready = loaded = null;
                errorPage = e.IsErrorPage;
                if (!followed) hinted = false; // its own hint counts
            };
            core.DOMContentLoaded += (_, _) => ready = DateTime.UtcNow;
            core.NavigationCompleted += (_, e) =>
            {
                if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return; // the next one has taken over
                loaded = DateTime.UtcNow;
                gone = e.HttpStatusCode is 404 or 410;
                // A page that answers with an error status can still show something; a dead host does not. (Links that
                // would start a program end up here too: then the page stays.)
                if (!e.IsSuccess && e.HttpStatusCode == 0 && errorPage) failed = true;
            };
            core.ProcessFailed += (_, e) =>
            {
                Log.Warn($"page search: browser process failed ({e.ProcessFailedKind})");
                // The others (graphics, one frame...) are restarted or not needed.
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited) failed = true;
            };
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PageMediaCollector.WatchScript);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PlayScript);
            core.Navigate(url);

            bool told = false;
            while (!failed)
            {
                await Task.Delay(200, ct);
                var now = DateTime.UtcNow;
                bool ad = collector.MayBeAdvertisement;
                // Advertisements alone (an ad server's are not listed) can go on forever.
                if (now - started > (ad && collector.Count > 0 ? MaxWithAds : MaxTotal)) break;
                if (ad)
                {
                    if (!told && (collector.Count == 0 || now - collector.LastFoundUtc > Quiet))
                    {
                        told = true;
                        waiting();
                    }
                    // An ad server's clips alone must not keep the page's own video address (below) from being looked at.
                    if (collector.Count > 0 || hinted || ready is not { } shown || now - shown < MaxReady) continue;
                }
                if (collector.LastFoundUtc != DateTime.MaxValue && now - collector.LastFoundUtc > Quiet) break;
                if (collector.Count > 0) continue;
                if (gone && now - loaded > MaxGone) break;
                if ((ready ?? loaded) is not { } r) continue; // loaded but never ready: there was no page (a download)
                if (hinted && (now - r > MaxReady || now - loaded > MaxLoaded)) break;
                if (hinted || now - r < HintAfter) continue;
                hinted = true;
                string? hint = null;
                try { hint = System.Text.Json.JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(HintScript).WaitAsync(PageMediaCollector.ScriptTimeout, ct)); }
                catch (TimeoutException) { } // the page is busy with itself
                if (!UrlTools.IsHttpUrl(hint) || hint == core.Source) continue;
                Log.Info("page search: following the page's own video address: " + hint);
                if (collector.AddPlayer(hint!)) continue;
                await collector.KeepPageAsync(ct); // the video keeps this page's title
                followed = errorPage = true;
                core.Navigate(hint);
            }
            var media = await collector.CollectAsync(ct);
            Log.Info($"page search: {media.Count} video(s) in {(DateTime.UtcNow - started).TotalSeconds:0.0} s: {url}");
            return media;
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            Log.Warn("page search: WebView2 runtime missing: " + ex.Message);
            return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("page search failed: " + ex.Message);
            return [];
        }
        finally
        {
            try { controller?.Close(); } catch { }
            host?.Dispose();
        }
    }
}
