using System.Globalization;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using SluPlayer.Core.Interop;
using SluPlayer.Core.Mpv;
using SluPlayer.Services;
using SluPlayer.Services.Settings;

namespace SluPlayer.Core.Player;

public sealed class EndFileEventArgs(MpvEndFileReason reason, string? errorText, string? path) : EventArgs
{
    public MpvEndFileReason Reason { get; } = reason;
    public string? ErrorText { get; } = errorText;
    public string? Path { get; } = path;
}

/// <summary>
/// UI-thread facade over libmpv: observable playback state + playback commands.
/// All public members must be used from the UI thread; mpv callbacks are marshalled here.
/// </summary>
public sealed class PlayerEngine : ObservableObject
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly Dispatcher _ui;
    private readonly AppSettings _settings;
    private MpvClient? _mpv;
    private readonly DispatcherTimer _positionTimer;
    private double _latestTimePos;
    private int _timePosDirty;
    private string? _loadedPath;
    private string? _loadPath;  // event thread: the file being loaded
    private double _resumedAt;  // event thread: where it resumes; 0 = from the beginning, or the user went elsewhere before its first frame
    private bool _startsAtKeyframe; // event thread: exact seeking is off until its first frame (OnPreloadedHook)
    private const int HistorySeconds = 30;
    private DateTime _lastHistoryWrite;
    private string? _lastStreamError;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _entryPaths = new();

    public event EventHandler? FileStarted;
    public event EventHandler? FileLoaded;
    /// <summary>The first frame of a file is up: video size and tracks are final (auto-fit, etc.).</summary>
    public event EventHandler? MediaReady;
    /// <summary>An open request produced nothing to play (empty folder, ...); the argument is a user-facing message.</summary>
    public event EventHandler<string>? OpenRejected;
    public event EventHandler<EndFileEventArgs>? EndFile;
    public event EventHandler? MpvShutdown;

    public PlayerEngine(Dispatcher ui, AppSettings settings)
    {
        _ui = ui;
        _settings = settings;
        _positionTimer = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromMilliseconds(100) };
        _positionTimer.Tick += (_, _) => FlushPosition();
        // Shuffle is a mode: new playlists are shuffled while it is on, across restarts too.
        _isShuffled = settings.Shuffle;
        // What mpv is about to start with: its first reports are no changes then (a change is saved to disk).
        _volume = settings.Volume;
        _isMuted = settings.Muted;
        _loop = settings.LoopMode switch { "file" => LoopMode.File, "playlist" => LoopMode.Playlist, _ => LoopMode.None };
    }

    public MpvClient? Mpv => _mpv;
    public bool IsInitialized => _mpv?.IsInitialized == true;
    public AppSettings Settings => _settings;

    // =====================================================================
    // Observable state
    // =====================================================================

    private bool _isIdle = true;
    public bool IsIdle { get => _isIdle; private set { if (SetProperty(ref _isIdle, value)) { OnPropertyChanged(nameof(HasMedia)); UpdateDerived(); } } }
    public bool HasMedia => !_isIdle;

    private bool _isLoading;
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }

    private bool _isPaused;
    public bool IsPaused { get => _isPaused; private set { if (SetProperty(ref _isPaused, value)) OnPropertyChanged(nameof(IsPlaying)); } }
    public bool IsPlaying => HasMedia && !_isPaused;

    private bool _isBuffering;
    public bool IsBuffering { get => _isBuffering; private set => SetProperty(ref _isBuffering, value); }

    private int _bufferingPercent;
    public int BufferingPercent { get => _bufferingPercent; private set => SetProperty(ref _bufferingPercent, value); }

    private bool _eofReached;
    public bool EofReached { get => _eofReached; private set => SetProperty(ref _eofReached, value); }

    private double _position;
    public double Position { get => _position; private set => SetProperty(ref _position, value); }

    private double _duration;
    public double Duration { get => _duration; private set { if (SetProperty(ref _duration, value)) OnPropertyChanged(nameof(IsSeekable)); } }
    private bool _durationGrows; // the end is not known: Duration is only what mpv has read so far

    private bool _seekable = true;
    public bool IsSeekable => _seekable && _duration > 0;

    private double _volume = 100;
    public double Volume { get => _volume; private set => SetProperty(ref _volume, value); }

    private double _volumeMax = 150;
    public double VolumeMax { get => _volumeMax; private set => SetProperty(ref _volumeMax, value); }

    private bool _isMuted;
    public bool IsMuted { get => _isMuted; private set => SetProperty(ref _isMuted, value); }

    private double _speed = 1.0;
    public double Speed { get => _speed; private set => SetProperty(ref _speed, value); }

    private string? _mediaTitle;
    public string? MediaTitle { get => _mediaTitle; private set => SetProperty(ref _mediaTitle, value); }

    private string? _currentPath;
    public string? CurrentPath { get => _currentPath; private set { if (SetProperty(ref _currentPath, value)) OnPropertyChanged(nameof(IsNetworkStream)); } }
    public bool IsNetworkStream => _currentPath != null && MediaFormats.IsUrl(_currentPath);

    private int _videoWidth;
    public int VideoWidth { get => _videoWidth; private set => SetProperty(ref _videoWidth, value); }

    private int _videoHeight;
    public int VideoHeight { get => _videoHeight; private set => SetProperty(ref _videoHeight, value); }

    private int _sourceWidth, _sourceHeight; // SetSourceSize
    /// <summary>Display width of the decoded video (aspect + rotation applied).</summary>
    public int SourceWidth => _sourceWidth;
    public int SourceHeight => _sourceHeight;

    private bool _hasVideo;
    /// <summary>True when a real (non cover-art) video track is playing.</summary>
    public bool HasVideo { get => _hasVideo; private set { if (SetProperty(ref _hasVideo, value)) UpdateDerived(); } }

    private bool _hasAlbumArt;
    public bool HasAlbumArt { get => _hasAlbumArt; private set => SetProperty(ref _hasAlbumArt, value); }

    private bool _isAudioOnly;
    public bool IsAudioOnly { get => _isAudioOnly; private set => SetProperty(ref _isAudioOnly, value); }

    private string? _hwdecCurrent;
    public string? HwdecCurrent { get => _hwdecCurrent; private set => SetProperty(ref _hwdecCurrent, value); }

    private IReadOnlyList<MediaTrack> _videoTracks = [];
    public IReadOnlyList<MediaTrack> VideoTracks { get => _videoTracks; private set => SetProperty(ref _videoTracks, value); }

    private IReadOnlyList<MediaTrack> _audioTracks = [];
    public IReadOnlyList<MediaTrack> AudioTracks { get => _audioTracks; private set => SetProperty(ref _audioTracks, value); }

    private IReadOnlyList<MediaTrack> _subtitleTracks = [];
    public IReadOnlyList<MediaTrack> SubtitleTracks { get => _subtitleTracks; private set => SetProperty(ref _subtitleTracks, value); }

    private IReadOnlyList<ChapterInfo> _chapters = [];
    public IReadOnlyList<ChapterInfo> Chapters { get => _chapters; private set => SetProperty(ref _chapters, value); }

    private int _currentChapter = -1;
    public int CurrentChapter { get => _currentChapter; private set => SetProperty(ref _currentChapter, value); }

    private IReadOnlyList<PlaylistEntry> _playlist = [];
    public IReadOnlyList<PlaylistEntry> Playlist { get => _playlist; private set { if (SetProperty(ref _playlist, value)) OnPropertyChanged(nameof(PlaylistCount)); } }
    public int PlaylistCount => _playlist.Count;

    private int _playlistPos = -1;
    public int PlaylistPos { get => _playlistPos; private set => SetProperty(ref _playlistPos, value); }

    private LoopMode _loop;
    public LoopMode Loop { get => _loop; private set => SetProperty(ref _loop, value); }

    private bool _isShuffled;
    public bool IsShuffled { get => _isShuffled; private set => SetProperty(ref _isShuffled, value); }

    private double _subDelay;
    public double SubDelay { get => _subDelay; private set => SetProperty(ref _subDelay, value); }

    private bool _subVisible = true;
    public bool SubVisible { get => _subVisible; private set => SetProperty(ref _subVisible, value); }

    private int _videoRotate;
    public int VideoRotate { get => _videoRotate; private set => SetProperty(ref _videoRotate, value); }

    private string _aspectOverride = "no";
    public string AspectOverride { get => _aspectOverride; private set => SetProperty(ref _aspectOverride, value); }

    private IReadOnlyList<TimeRange> _bufferedRanges = [];
    public IReadOnlyList<TimeRange> BufferedRanges { get => _bufferedRanges; private set => SetProperty(ref _bufferedRanges, value); }

    private IReadOnlyDictionary<string, string> _metadata = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Metadata { get => _metadata; private set { if (SetProperty(ref _metadata, value)) OnPropertyChanged(nameof(Artist)); } }
    public string? Artist => Meta("artist") ?? Meta("album_artist") ?? Meta("uploader");

    private string? Meta(string key)
        => _metadata.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } v ? v : null;

    private void UpdateDerived()
    {
        IsAudioOnly = HasMedia && !IsLoading && !HasVideo;
        OnPropertyChanged(nameof(IsPlaying));
    }

    // =====================================================================
    // Initialization
    // =====================================================================

    /// <summary>Creates the mpv core rendering into <paramref name="wid"/> (a child HWND).</summary>
    public void Initialize(nint wid)
    {
        if (_mpv != null) return;
        _wid = wid;
        var mpv = new MpvClient("player");
        _mpv = mpv;

        foreach (var (name, value) in MpvOptionBuilder.Build(_settings, wid))
        {
            if (!mpv.TrySetOption(name, value))
                Log.Warn($"mpv option rejected: {name}={value}");
        }
        foreach (var (name, map) in MpvOptionBuilder.BuildMaps())
        {
            if (!mpv.TrySetOptionMap(name, map))
                Log.Warn($"mpv option map rejected: {name} ({string.Join(", ", map.Keys)})");
        }

        mpv.LogMessage += OnMpvLog;
        mpv.RequestLogMessages("info");

        // These run on mpv's event thread, and all synchronous reads belong there: a read waits until mpv's core is free,
        // and the core is busy for a tenth of a second and more when a file opens (audio device, decoder, video output).
        mpv.StartFile += _ =>
        {
            _firstRestart = true;
            if (!_mediaControls)
            {
                // Media keys and Windows' media flyout, which takes a while to set up: not before there is something to
                // play. Later than this would be too late, mpv would not tell it this file's title any more.
                _mediaControls = true;
                mpv.SetPropertyAsync("media-controls", true);
            }
            _ui.BeginInvoke(OnStartFile);
        };
        // Whichever comes first, both follow the shuffle that mpv's playback loop does when it starts.
        mpv.Idle += () => OnCoreStarted(mpv);
        mpv.StartFile += _ => OnCoreStarted(mpv);
        mpv.FileLoaded += () =>
        {
            var path = _loadPath;
            double resumedAt = _resumedAt;
            _ui.BeginInvoke(() => OnFileLoaded(path, resumedAt));
        };
        mpv.EndFile += info =>
        {
            // The entry id identifies the file even when it failed before 'path' was ever loaded.
            string? path = _entryPaths.TryGetValue(info.PlaylistEntryId, out var p) ? p : _loadedPath;
            double lastPos = Volatile.Read(ref _latestTimePos);
            if (lastPos == 0) lastPos = _resumedAt; // skipped before its first frame
            // Finished: already here, because with repeat on the same file is opened next (OnLoadHook).
            if (info.Reason == MpvEndFileReason.Eof && path != null) HistoryService.Touch(path, null, 0, 0);
            _ui.BeginInvoke(() => OnEndFile(info, path, lastPos));
        };
        mpv.PlaybackRestart += () =>
        {
            // Decided on the event thread, before audio has played for long (late video start: reopen the file).
            if (CheckVideoStartGap()) return; // the reopened file reports its start instead
            ReportRestart(mpv);
        };
        mpv.QueueOverflow += () => _ui.BeginInvoke(ResyncAfterOverflow);
        mpv.Shutdown += () => _ui.BeginInvoke(() => MpvShutdown?.Invoke(this, EventArgs.Empty));

        // Resume support: decide the start position right before each file is opened.
        mpv.AddHook("on_load", 50, OnLoadHook);
        mpv.AddHook("on_preloaded", 50, OnPreloadedHook);

        Observe(mpv);
        lock (_eqLock)
        {
            _eqWanted = _eqApplied = EqualizerFilter();
            _eqLive = EqualizerGains();
            if (!mpv.TrySetOption("af", _eqApplied)) Log.Warn("mpv option rejected: af=" + _eqApplied);
        }
        mpv.Initialize();
        Log.Info("mpv initialized");

        VolumeMax = AppSettings.MaxVolume;
        Task.Run(CleanTempPlaylists);
    }

    private void OnCoreStarted(MpvClient mpv)
    {
        if (!_coreStarted.TrySetResult()) return;
        Log.Info($"{mpv.GetPropertyString("mpv-version")} / ffmpeg {mpv.GetPropertyString("ffmpeg-version")} / api {MpvClient.ApiVersion >> 16}.{MpvClient.ApiVersion & 0xFFFF}");
    }

    private bool _firstRestart; // event thread: the next playback restart is the first one of its file
    private bool _mediaControls; // event thread: switched on

    /// <summary>Event thread: playback has (re)started. For the first frame of a file its video goes along.</summary>
    private void ReportRestart(MpvClient mpv)
    {
        bool first = _firstRestart;
        _firstRestart = false;
        if (!first)
        {
            _ui.BeginInvoke(OnPlaybackRestart);
            return;
        }
        // Property notifications trail the events: read the new file's video directly.
        var video = mpv.GetPropertyNode("video-params");
        var info = VideoInfo.Read(mpv, video);
        var tracks = ReadTracks(mpv.GetPropertyNode("track-list"));
        // Resumed at a keyframe far before the position (recordings with few of them): go there after all.
        double resumedAt = _resumedAt;
        bool tooEarly = resumedAt > 0 && mpv.GetPropertyDouble("time-pos") < resumedAt - 15;
        if (_startsAtKeyframe) mpv.SetPropertyAsync("file-local-options/hr-seek", "default"); // Windows' media controls seek too
        _startsAtKeyframe = false;
        _ui.BeginInvoke(() =>
        {
            OnFirstFrame(video, info, tracks);
            if (tooEarly && !SeekAsked()) SeekTo(resumedAt);
        });
    }

    /// <summary>A seek of the user's is on its way.</summary>
    private bool SeekAsked()
    {
        lock (_gapLock) return _seekTarget is < double.MaxValue;
    }

    private static List<MediaTrack> ReadTracks(object? trackList)
        => (trackList as List<object?> ?? []).Select(MediaTrack.FromNode).OfType<MediaTrack>().ToList();

    private void OnMpvLog(MpvLogLevel level, string prefix, string text)
    {
        var line = $"[mpv/{prefix}] {text}";
        if (level <= MpvLogLevel.Warn && prefix.EndsWith("d3d11vpp", StringComparison.Ordinal)
            && text.Contains("Failed to enable", StringComparison.Ordinal) && !_upscaleFailed)
        {
            // No super resolution here (not an RTX card, old driver, ...): the filter would only replace mpv's scaler.
            _upscaleFailed = true;
            _ui.BeginInvoke(() =>
            {
                if (_mpv is not { } m) return;
                UpdateFilters();
                ShowOsd(UpscaleName + " 미지원", 2500);
            });
        }
        // The script failed although the runtime had started: mpv has dropped this file's video with the filter.
        // (A frame without a duration is reported as an error too, but delivered.)
        if (level <= MpvLogLevel.Error && prefix.EndsWith("vapoursynth", StringComparison.Ordinal)
            && !text.StartsWith("No PTS after filter", StringComparison.Ordinal))
            FailFrameGen(text.Trim(), reload: true);
        if (level <= MpvLogLevel.Error) Log.Error(line);
        else if (level <= MpvLogLevel.Warn) Log.Warn(line);
        else Log.Info(line);
    }

    private void Observe(MpvClient mpv)
    {
        void On(string name, MpvFormat fmt, Action<object?> apply)
            => mpv.ObserveProperty(name, fmt, v => _ui.BeginInvoke(() => apply(v)));

        On("idle-active", MpvFormat.Flag, v => IsIdle = v is true);
        On("pause", MpvFormat.Flag, v => IsPaused = v is true);
        On("paused-for-cache", MpvFormat.Flag, v => IsBuffering = v is true);
        On("cache-buffering-state", MpvFormat.Int64, v => BufferingPercent = (int)(v as long? ?? 0));
        On("eof-reached", MpvFormat.Flag, v => EofReached = v is true);
        // Live streams and files without a stored length grow with every packet: half a second is news enough.
        On("duration", MpvFormat.Double, v =>
        {
            double d = v as double? ?? 0;
            if (Duration > 0 && d > Duration && d < Duration + 5 && !IsLoading) _durationGrows = true; // not another file's length
            if (d < Duration || Duration == 0 || d - Duration >= 0.5) Duration = d;
        });
        On("seekable", MpvFormat.Flag, v => { _seekable = v is not false; OnPropertyChanged(nameof(IsSeekable)); });
        On("volume", MpvFormat.Double, v => Volume = v as double? ?? Volume);
        On("volume-max", MpvFormat.Double, v => VolumeMax = v as double? ?? VolumeMax);
        On("mute", MpvFormat.Flag, v => IsMuted = v is true);
        On("speed", MpvFormat.Double, v => { Speed = v as double? ?? 1; UpdateFilters(); });
        On("media-title", MpvFormat.String, v => MediaTitle = v as string);
        On("path", MpvFormat.String, v => CurrentPath = v as string);
        On("dwidth", MpvFormat.Int64, v => VideoWidth = (int)(v as long? ?? 0));
        On("dheight", MpvFormat.Int64, v => VideoHeight = (int)(v as long? ?? 0));
        On("hwdec-current", MpvFormat.String, v => HwdecCurrent = v as string);
        On("chapter", MpvFormat.Int64, v => CurrentChapter = (int)(v as long? ?? -1));
        On("playlist-pos", MpvFormat.Int64, v => PlaylistPos = (int)(v as long? ?? -1));
        On("sub-delay", MpvFormat.Double, v => SubDelay = v as double? ?? 0);
        On("sub-visibility", MpvFormat.Flag, v => SubVisible = v is not false);
        On("video-rotate", MpvFormat.Int64, v => VideoRotate = (int)(v as long? ?? 0));
        // As a string mpv prints the number ("-2.000000"): read the number and map it to SetAspect's labels.
        On("video-aspect-override", MpvFormat.Double, v => AspectOverride = AspectLabel(v as double? ?? -2));
        On("loop-file", MpvFormat.Node, v => UpdateLoop(fileLoop: IsLoopOn(v), null));
        On("loop-playlist", MpvFormat.Node, v => UpdateLoop(null, playlistLoop: IsLoopOn(v)));
        On("metadata", MpvFormat.Node, v => Metadata = ToStringMap(v));
        // ytdl_hook publishes yt-dlp's result here; keep the error to explain failed online streams.
        mpv.ObserveProperty("user-data/mpv/ytdl/json-subprocess-result", MpvFormat.Node, v =>
        {
            if (v is not Dictionary<string, object?> m) return;
            long status = m.GetLong("status") ?? 0;
            var stderr = m.GetString("stderr");
            string? msg = status == 0 ? null : YtDlpErrors.Translate(stderr) ?? YtDlpErrors.Translate(m.GetString("error_string"));
            if (status != 0) Log.Warn($"yt-dlp (stream) failed: status={status} {YtDlpErrors.LastErrorLine(stderr) ?? m.GetString("error_string")}");
            Volatile.Write(ref _lastStreamError, msg);
        });

        // Heavy/structured properties: parse on the event thread, publish on the UI thread.
        mpv.ObserveProperty("time-pos", MpvFormat.Double, v =>
        {
            if (v is double d)
            {
                Volatile.Write(ref _latestTimePos, d);
                Interlocked.Exchange(ref _timePosDirty, 1);
            }
        });
        mpv.ObserveProperty("track-list", MpvFormat.Node, v =>
        {
            var tracks = ReadTracks(v);
            _ui.BeginInvoke(() => ApplyTracks(tracks));
        });
        // Dynamic HDR metadata (HDR10+, Dolby Vision) changes video-params up to once per frame: only what is used here counts.
        // (After the two above: changes arrive in this order, and reading the rest of the video's data can take a while.)
        string? lastVideo = "";
        mpv.ObserveProperty("video-params", MpvFormat.Node, v =>
        {
            var key = VideoInfo.Key(v);
            if (key == lastVideo) return;
            lastVideo = key;
            var info = VideoInfo.Read(mpv, v);
            _ui.BeginInvoke(() =>
            {
                SetSourceSize(v);
                _video = info;
                UpdateFilters();
            });
        });
        mpv.ObserveProperty("chapter-list", MpvFormat.Node, v =>
        {
            var list = new List<ChapterInfo>();
            if (v is List<object?> items)
            {
                for (int i = 0; i < items.Count; i++)
                    if (items[i] is Dictionary<string, object?> m)
                        list.Add(new ChapterInfo(i, m.GetDouble("time") ?? 0, m.GetString("title") ?? ""));
            }
            _ui.BeginInvoke(() => Chapters = list);
        });
        mpv.ObserveProperty("playlist", MpvFormat.Node, v =>
        {
            var list = new List<PlaylistEntry>();
            if (v is List<object?> items)
            {
                for (int i = 0; i < items.Count; i++)
                    if (items[i] is Dictionary<string, object?> m)
                    {
                        var entry = new PlaylistEntry(i, m.GetLong("id") ?? i, m.GetString("filename") ?? "",
                            m.GetString("title"), m.GetBool("current") || m.GetBool("playing"));
                        list.Add(entry);
                        _entryPaths[entry.Id] = entry.Filename;
                    }
            }
            // Ids are never reused: forget entries that left the playlist long ago so the map stays bounded.
            if (_entryPaths.Count > list.Count + 512)
            {
                var keep = list.Select(e => e.Id).ToHashSet();
                foreach (var id in _entryPaths.Keys)
                    if (!keep.Contains(id)) _entryPaths.TryRemove(id, out _);
            }
            _ui.BeginInvoke(() => Playlist = list);
        });
        mpv.ObserveProperty("demuxer-cache-state", MpvFormat.Node, v =>
        {
            var ranges = new List<TimeRange>();
            if (v is Dictionary<string, object?> m && m.TryGetValue("seekable-ranges", out var r) && r is List<object?> list)
            {
                foreach (var item in list)
                    if (item is Dictionary<string, object?> rm)
                        ranges.Add(new TimeRange(rm.GetDouble("start") ?? 0, rm.GetDouble("end") ?? 0));
            }
            _ui.BeginInvoke(() =>
            {
                if (!RangesEqual(_bufferedRanges, ranges)) BufferedRanges = ranges;
            });
        });
    }

    /// <summary>Source display size from video-params (aspect and rotation applied).</summary>
    private void SetSourceSize(object? videoParams)
    {
        int w = 0, h = 0;
        if (videoParams is Dictionary<string, object?> m)
        {
            w = (int)(m.GetLong("dw") ?? m.GetLong("w") ?? 0);
            h = (int)(m.GetLong("dh") ?? m.GetLong("h") ?? 0);
            if ((m.GetLong("rotate") ?? 0) % 180 != 0) (w, h) = (h, w);
        }
        if (w == _sourceWidth && h == _sourceHeight) return;
        // Both before the first event: a width with the previous height would fit the window twice.
        _sourceWidth = w;
        _sourceHeight = h;
        OnPropertyChanged(nameof(SourceWidth));
        OnPropertyChanged(nameof(SourceHeight));
    }

    private static bool RangesEqual(IReadOnlyList<TimeRange> a, IReadOnlyList<TimeRange> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (Math.Abs(a[i].Start - b[i].Start) > 0.5 || Math.Abs(a[i].End - b[i].End) > 0.5) return false;
        return true;
    }

    private static bool IsLoopOn(object? v) => v switch
    {
        bool b => b,
        string s => s is "inf" or "yes" or "force",
        long l => l > 0,
        double d => d > 0,
        _ => false,
    };

    private void UpdateLoop(bool? fileLoop, bool? playlistLoop)
    {
        if (fileLoop == true) Loop = LoopMode.File;
        else if (playlistLoop == true) Loop = LoopMode.Playlist;
        else if (fileLoop == false && Loop == LoopMode.File) Loop = LoopMode.None;
        else if (playlistLoop == false && Loop == LoopMode.Playlist) Loop = LoopMode.None;
    }

    private static IReadOnlyDictionary<string, string> ToStringMap(object? v)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (v is Dictionary<string, object?> m)
            foreach (var kv in m)
                if (kv.Value != null) map[kv.Key] = kv.Value.ToString() ?? "";
        return map;
    }

    private DispatcherTimer? _trackTimer;
    private List<MediaTrack> _pendingTracks = [];

    private void ApplyTracks(List<MediaTrack> tracks)
    {
        // Between two files mpv reports an empty list, and then the next file's before anything in it is selected: the
        // picture area would collapse (or the music view flash) at every change of file. The last picture stays instead,
        // unless the next file takes its time.
        _trackTimer?.Stop();
        if (HasMedia && (HasVideo || HasAlbumArt) && !tracks.Any(t => t.IsSelected) && tracks != _pendingTracks)
        {
            _pendingTracks = tracks;
            if (_trackTimer == null)
            {
                _trackTimer = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromMilliseconds(300) };
                _trackTimer.Tick += (_, _) => ApplyTracks(_pendingTracks);
            }
            _trackTimer.Start();
            return;
        }
        VideoTracks = tracks.Where(t => t.Type == TrackType.Video).ToList();
        AudioTracks = tracks.Where(t => t.Type == TrackType.Audio).ToList();
        SubtitleTracks = tracks.Where(t => t.Type == TrackType.Subtitle).ToList();
        var vid = VideoTracks.FirstOrDefault(t => t.IsSelected);
        HasAlbumArt = vid != null && (vid.IsAlbumArt || vid.IsImage);
        HasVideo = vid != null && !vid.IsAlbumArt && !vid.IsImage;
        OnPropertyChanged(nameof(SelectedSubtitleId));
    }

    public long? SelectedSubtitleId => _subtitleTracks.FirstOrDefault(t => t.IsSelected)?.Id;

    // =====================================================================
    // Lifecycle events
    // =====================================================================

    /// <summary>Runs on the mpv event thread before a file is opened: applies the resume position.</summary>
    private void OnLoadHook()
    {
        _resumedAt = 0;
        _startsAtKeyframe = false;
        var mpv = _mpv;
        var path = _loadPath = mpv?.GetPropertyString("path");
        if (mpv == null || string.IsNullOrEmpty(path)) return;
        SyncEqualizer(mpv);
        if (BeginGapLoad(mpv, path)) return; // reopened to fill a late video start: plays from the beginning
        if (!_settings.ResumePlayback) return;
        // Respect an explicit start position (e.g. "start=" from a playlist entry).
        var explicitStart = mpv.GetPropertyString("file-local-options/start");
        if (!string.IsNullOrEmpty(explicitStart) && explicitStart != "none") return;
        var entry = HistoryService.Find(path);
        if (entry == null || entry.Position < 10) return;
        if (entry.Duration > 0 && entry.Position > entry.Duration - 15) return;
        mpv.SetProperty("file-local-options/start", entry.Position.ToString("0.###", Inv));
        _resumedAt = entry.Position;
    }

    private void OnStartFile()
    {
        IsLoading = true;
        QuietFrameGenWatch();
        EofReached = false;
        Position = 0;
        Volatile.Write(ref _latestTimePos, 0);
        BufferedRanges = [];
        _video = null;
        _settleTimer?.Stop();
        _lastRelativeSeek = 0; // a key held down goes on from this file's own position
        _durationGrows = false;
        _positionTimer.Start();
        FileStarted?.Invoke(this, EventArgs.Empty);
    }

    private void OnFileLoaded(string? path, double resumedAt)
    {
        _loadedPath = path;
        if (_siblingsPendingFor != null)
        {
            var pending = _siblingsPendingFor;
            _siblingsPendingFor = null;
            if (_loadedPath != null && SamePath(_loadedPath, pending)) AddFolderSiblingsAsync(pending);
        }
        UpdateDerived();
        if (_loadedPath != null)
        {
            HistoryService.Touch(_loadedPath, null, 0, resumedAt);
            _lastHistoryWrite = DateTime.UtcNow.AddSeconds(1 - HistorySeconds); // title and length follow in a second
            _historyPos = resumedAt;
        }
        if (Volatile.Read(ref _latestTimePos) == 0)
        {
            // The place to continue at, even if this is closed before mpv gets there.
            Volatile.Write(ref _latestTimePos, resumedAt);
            Position = resumedAt;
        }
        if (resumedAt > 0)
            ShowOsd($"이어서 재생 {Formatters.Time(resumedAt)}", 3000);
        FileLoaded?.Invoke(this, EventArgs.Empty);
    }

    private void OnPlaybackRestart()
    {
        QuietFrameGenWatch();
        FlushPosition(force: true);
    }

    /// <summary>The first frame of a file is up; the parameters describe it.</summary>
    private void OnFirstFrame(object? videoParams, VideoInfo? video, List<MediaTrack> tracks)
    {
        QuietFrameGenWatch();
        IsLoading = false;
        SetSourceSize(videoParams);
        ApplyTracks(tracks);
        _video = video;
        UpdateFilters();
        UpdateDerived();
        FlushPosition(force: true);
        MediaReady?.Invoke(this, EventArgs.Empty);
    }

    private void OnEndFile(MpvEndFileInfo info, string? path, double lastPos)
    {
        IsLoading = false;
        bool wasLoaded = path != null && _loadedPath != null && SamePath(path, _loadedPath);
        if (wasLoaded && info.Reason is MpvEndFileReason.Eof or MpvEndFileReason.Stop or MpvEndFileReason.Quit)
        {
            // Finished files restart from the beginning next time (again: a late periodic write may have come between).
            double pos = info.Reason == MpvEndFileReason.Eof ? 0 : lastPos;
            HistoryService.Touch(path!, null, 0, pos);
        }
        string? error = null;
        if (info.Reason == MpvEndFileReason.Error)
        {
            error = info.ErrorText;
            var streamError = Volatile.Read(ref _lastStreamError);
            if (streamError != null && path != null && MediaFormats.IsUrl(path)) error = streamError;
            Log.Warn($"playback error for '{path}': {error}");
        }
        Volatile.Write(ref _lastStreamError, null);
        EndFile?.Invoke(this, new EndFileEventArgs(info.Reason, error, path));
        if (info.Reason != MpvEndFileReason.Redirect) _loadedPath = null;
    }

    /// <summary>
    /// Start/load/restart events may have been dropped (property notifications are not): re-derive the state that
    /// only those events maintain, so the UI never stays on "불러오는 중…".
    /// </summary>
    private void ResyncAfterOverflow()
    {
        var mpv = _mpv;
        if (mpv == null) return;
        var path = mpv.GetPropertyString("path");
        if (path != null && mpv.GetPropertyDouble("time-pos") != null)
        {
            IsLoading = false;
            _loadedPath ??= path;
            SetSourceSize(mpv.GetPropertyNode("video-params"));
        }
        UpdateDerived();
    }

    // =====================================================================
    // Late video start
    // =====================================================================
    //
    // Some recordings start their video after their audio (go2rtc dashcam clips wait up to ~1.5 s for a keyframe).
    // mpv starts playback at the first video frame and drops the audio before it; other players play that audio over
    // the held first frame. To do the same, such a file is reopened with a filter that fills the gap with copies of
    // the first frame (ffmpeg fps, start_time=0) until playback has passed it. Only an open keeps that audio: a seek
    // aligns the audio to the video keyframe, so a seek back into the gap (Home, replay, loop) reopens the file too.

    private const double MinVideoStartGap = 0.25;
    private const double GapLandSlack = 0.25;
    private const string GapFillLabel = "@slugap";
    private const string GapFillFilter = GapFillLabel + ":lavfi=[fps=fps=source_fps:start_time=0]";
    private readonly object _gapLock = new(); // this section's state and the filter list (event thread + UI thread)
    private string? _gapPath;     // the loaded file starts its video _gapStart seconds after its audio
    private double _gapStart;
    private bool _gapReopening;   // a reopen of _gapPath was requested
    private bool _gapFilling;     // the fill filter is on (this load)
    private bool _gapRestarted;   // this load has started playing
    private double? _seekTarget;  // the last seek this engine asked for, until playback restarts

    /// <summary>Event thread, on_load. Returns true when this load is the reopen of a late-video file (filter on).</summary>
    private bool BeginGapLoad(MpvClient mpv, string path)
    {
        lock (_gapLock)
        {
            bool reopen = _gapReopening && _gapPath != null && SamePath(path, _gapPath);
            _gapReopening = false;
            _gapRestarted = false;
            _seekTarget = null;
            _gapFilling = reopen;
            _upscale = 0;
            _frameGen = default;
            if (!reopen) _gapPath = null;
            // The engine's filters belong to one load: this one starts with the fill filter or none. Set under the lock:
            // a list the UI thread still sends for the previous video must come before it or count as this load's.
            mpv.SetProperty("vf", Filters());
            return reopen;
        }
    }

    /// <summary>
    /// Event thread, every playback restart. Returns true when it reopens the file: on the first start of a file whose
    /// video starts late, and on a later seek that landed in the gap.
    /// </summary>
    private bool CheckVideoStartGap()
    {
        var mpv = _mpv;
        if (mpv == null) return false;
        double pos = mpv.GetPropertyDouble("time-pos") ?? 0;
        bool first;
        double? target;
        lock (_gapLock)
        {
            first = !_gapRestarted;
            _gapRestarted = true;
            target = _seekTarget;
            _seekTarget = null;
            // The user went elsewhere before the first frame: neither a late start nor a place to resume at.
            bool asked = target is < double.MaxValue;
            if (asked) _resumedAt = 0;
            if (_gapReopening || first && (_gapFilling || asked)) return false;
            // A later restart is a seek. It went into the gap when this engine asked for a position before the first
            // frame; a seek of mpv's own (loop-file) when it landed on that frame (read a little after it started).
            if (!first && (_gapPath == null || (target is { } t ? t >= _gapStart : pos > _gapStart + GapLandSlack))) return false;
        }
        string? path = null;
        if (first)
        {
            path = mpv.GetPropertyString("path");
            if (path == null || !HasLateVideo(mpv, path, pos)) return false;
            Log.Info($"video starts {pos:0.###} s after audio: reopening with the gap filled");
        }
        lock (_gapLock)
        {
            if (path != null) { _gapPath = path; _gapStart = pos; }
            _gapReopening = true;
        }
        mpv.CommandAsync((err, _) =>
        {
            if (err >= 0) return;
            lock (_gapLock) _gapReopening = false;
            ReportRestart(mpv);
        }, "playlist-play-index", "current");
        return true;
    }

    /// <summary>First start of a local file with audio and real video that began <paramref name="pos"/> s in.</summary>
    private static bool HasLateVideo(MpvClient mpv, string path, double pos)
        => pos >= MinVideoStartGap && !MediaFormats.IsUrl(path)
            && mpv.GetPropertyString("start") is null or "none" // not a resume or an explicit start position
            && mpv.GetPropertyString("current-tracks/audio/id") != null
            && mpv.GetPropertyString("current-tracks/video/image") == "no"
            && mpv.GetPropertyString("current-tracks/video/albumart") == "no"
            && mpv.GetPropertyDouble("container-fps") > 0; // the filter repeats frames at this rate

    /// <summary>
    /// Before every seek this engine asks for. A seek to the gap's end or later drops the fill filter first:
    /// it would otherwise fill from 0 to the keyframe the seek lands on.
    /// </summary>
    private void NoteSeek(double target)
    {
        QuietFrameGenWatch();
        _settleTimer?.Stop();
        lock (_gapLock)
        {
            _seekTarget = target;
            if (!_gapFilling || target < _gapStart) return;
            _gapFilling = false;
            _mpv?.CommandAsync("vf", "set", Filters());
        }
    }

    /// <summary>
    /// UI thread (position timer): drops the fill filter once playing past the first real frame and the landing slack.
    /// A filter change can make mpv seek to the shown frame (paused, slow frame rates); that must not look like a seek
    /// into the gap.
    /// </summary>
    private void EndGapFillWhenPast()
    {
        if (IsPaused) return;
        lock (_gapLock)
            if (!_gapFilling || !_gapRestarted) return;
        // Read now: the stored position may still be the previous load's.
        if ((_mpv?.GetPropertyDouble("time-pos") ?? 0) < _gapStart + GapLandSlack + 0.05) return;
        lock (_gapLock)
        {
            if (!_gapFilling) return;
            _gapFilling = false;
            _mpv?.CommandAsync("vf", "set", Filters());
        }
    }

    /// <summary>The loaded file is <paramref name="file"/>, or it is being reopened (late video start).</summary>
    private bool IsLoadedOrReopening(string file)
    {
        if (_loadedPath != null) return SamePath(_loadedPath, file);
        lock (_gapLock) return (_gapReopening || _gapFilling) && _gapPath != null && SamePath(_gapPath, file);
    }

    // =====================================================================
    // Frame generation and upscaling
    // =====================================================================
    //
    // The engine owns mpv's filter list. A load has up to three filters, always in this order: the gap fill (above),
    // frame generation, upscaling. Every change sends the whole list, so the order never depends on what came first.
    // Both modes are remembered settings: they apply to every video they can help, and nothing is loaded while off.
    //
    // Frame generation: RIFE (an optical-flow network, on the GPU through Vulkan) generates the frames between two
    // source frames, in mpv's vapoursynth filter (Assets\FrameGen\framegen.vpy; runtime in <app>\framegen). The frame
    // rate is multiplied up to about 60 fps, never past the screen's refresh rate: 24 -> 72, 30 -> 60, 16 -> 64.
    // Videos of more than 31 fps, HDR and interlaced video are left alone (HDR: untested). The factor is lower when
    // the load (pixels generated per second) is more than a fast card manages, and it is lowered when frames get
    // dropped because the GPU does not keep up; that load is then not tried again until the mode is switched on again.
    //
    // Upscaling: NVIDIA RTX Video Super Resolution through mpv's d3d11vpp filter; the driver scales each frame to
    // about the screen size before mpv renders it. Only offered on RTX cards (others have no such scaler: the menu
    // item and the filter are left out), and dropped for good when the driver refuses it (old driver).
    // Measured with an RTX 4080 SUPER (2026-11): the driver leaves input below about 480x360 alone (the filter would
    // then only replace mpv's better scaler), and works on 8- and 10-bit SDR. HDR was not tested and is left alone.
    // Its network scales by up to 2; past that the driver stretches the result with a plain scaler that is worse than
    // mpv's (1080p film shrunk to 720x302 and brought back, VMAF against the original: 2.67x in the driver 66-77,
    // mpv alone 74-82, 2x in the driver + mpv for the rest 75-84). So the filter never scales by more than 2.
    // Intel's VSR uses the same filter (scaling-mode=intel) but was never tested, so it is not offered.

    public const string FrameGenName = "프레임 생성";
    public const string UpscaleName = "RTX 업스케일";
    private const string FrameGenLabel = "@slufg", UpscaleLabel = "@sluup";
    private const double MinFrameGenFps = 5, MaxFrameGenFps = 31, FrameGenTargetFps = 60;
    private const int MaxFrameGenFactor = 4;
    // Pixels generated per second that no card is asked for. Measured with playback and upscaling running on an
    // RTX 4080 SUPER (2026-11): 74 million kept up (1920x808 at 24 fps x3, 2560x1440 at 20 fps x2), 100 million did not
    // (1920x1080 at 24 fps x3).
    private const double FrameGenBudget = 90e6;
    private const long MinUpscalePixels = 480 * 360;
    private const double MinUpscale = 1.2, MaxUpscale = 2;
    private static readonly bool HasRtx = GpuInfo.HasRtx;
    private nint _wid;

    /// <summary>A frame generation filter: the frame rate factor, the size limit (the screen, as the unrotated video
    /// sees it) and the GPU load of one generated frame per source frame (pixels per second).</summary>
    private readonly record struct FrameGen(int Factor, int MaxWidth, int MaxHeight, double Load);

    private FrameGen _frameGen;           // this load's filter, Factor 0 = none (_gapLock)
    private double _upscale;              // scale of this load's filter, 0 = none (_gapLock)
    private volatile bool _frameGenFailed; // the runtime or RIFE cannot start on this PC
    private volatile bool _upscaleFailed;  // the driver refused
    private double _frameGenTooMuch = double.MaxValue; // generated pixels per second the GPU did not keep up with
    private readonly DateTime _frameGenSince = DateTime.UtcNow; // an error file written after this is this session's
    private long _fgQuietUntil;           // no watchdog samples before this (UTC ticks; set by seeks and filter changes)
    private long _fgSampleAt;             // next watchdog sample (UTC ticks)
    private long _fgDrops = -1;           // mpv's dropped-frame count at the last sample
    private double _fgPos;                // playback position at the last sample
    private int _fgLate;                  // samples in a row that dropped too many frames
    private bool _fgHoldsDevice;          // FrameGenRuntime.HoldDevice was asked for

    public bool CanFrameGen => FrameGenRuntime.IsAvailable && !_frameGenFailed;
    public bool IsFrameGenOn => _settings.FrameGen;
    public bool CanUpscale => HasRtx && !_upscaleFailed;
    public bool IsUpscaleOn => _settings.Upscale;

    public async void ToggleFrameGen()
    {
        var mpv = _mpv;
        if (mpv == null || !CanFrameGen) return;
        bool on = _settings.FrameGen = !_settings.FrameGen;
        Volatile.Write(ref _frameGenTooMuch, double.MaxValue); // a fresh try
        if (on)
        {
            // Half a second the first time: not on this thread.
            await Task.Run(() => FrameGenRuntime.TryStart(out _));
            if (_mpv != mpv || _settings.FrameGen != on) return;
        }
        else _ = ReleaseDevice();
        UpdateFilters();
        int factor;
        lock (_gapLock) factor = _frameGen.Factor;
        double fps = _video?.Fps ?? 0;
        ShowOsd(!_settings.FrameGen ? FrameGenName + " 끔"
            : factor > 0 ? string.Create(Inv, $"{FrameGenName} 켬 ({Math.Round(fps * factor)}fps)")
            : !HasVideo ? FrameGenName + " 켬"
            : FrameGenName + " 켬 (이 영상 해당 없음)", 2000);
    }

    private Task ReleaseDevice()
    {
        _fgHoldsDevice = false;
        return Task.Run(() => FrameGenRuntime.HoldDevice(_mpv != null && _settings.FrameGen && CanFrameGen)); // on again meanwhile?
    }

    public void ToggleUpscale()
    {
        if (_mpv == null || !CanUpscale) return;
        _settings.Upscale = !_settings.Upscale;
        UpdateFilters();
        bool applied;
        lock (_gapLock) applied = _upscale > 0;
        ShowOsd(!_settings.Upscale ? UpscaleName + " 끔"
            : applied || !HasVideo ? UpscaleName + " 켬"
            : UpscaleName + " 켬 (이 영상 해당 없음)", 2000);
    }

    /// <summary>
    /// Event thread, on_preloaded (tracks known, nothing decoded yet): where to begin, and the filters, which are in place
    /// before the first frame.
    /// With several video tracks they wait for the selected one to decode (<see cref="UpdateFilters"/>).
    /// </summary>
    private void OnPreloadedHook()
    {
        var mpv = _mpv;
        bool filters = _settings.FrameGen && CanFrameGen || _settings.Upscale && CanUpscale;
        if (mpv == null || !filters && _resumedAt == 0) return;
        if (mpv.GetPropertyNode("track-list") is not List<object?> tracks) return;
        // Resume at the keyframe before the position: the exact place would first decode (and filter) everything in between
        // unseen. Not with sound from a file of its own: that begins at the exact place, and is silent up to there.
        if (_resumedAt > 0 && !tracks.OfType<Dictionary<string, object?>>().Any(t => t.GetString("type") == "audio" && t.GetBool("external")))
        {
            _startsAtKeyframe = true;
            mpv.SetProperty("file-local-options/hr-seek", "no"); // the seeks this engine asks for name their precision themselves
        }
        if (!filters) return;
        var videos = tracks.OfType<Dictionary<string, object?>>()
            .Where(t => t.GetString("type") == "video" && !t.GetBool("image") && !t.GetBool("albumart")).ToList();
        if (videos.Count != 1) return;
        var v = videos[0];
        double w = v.GetLong("demux-w") ?? 0, h = v.GetLong("demux-h") ?? 0, par = v.GetDouble("demux-par") ?? 1;
        long rotate = v.GetLong("demux-rotation") ?? 0;
        // Display size the way mpv derives it: non-square pixels stretch the longer side.
        double dw = par > 1 ? w * par : w, dh = par > 0 && par < 1 ? h / par : h;
        SetFilters(mpv,
            FrameGenFor(v.GetDouble("demux-fps") ?? 0, mpv.GetPropertyDouble("speed") ?? 1, w, h, rotate, null, false),
            UpscaleFor(w, h, dw, dh, rotate, null, null), refreshSeek: false);
    }

    /// <summary>The playing video as it decodes; read on the event thread (<see cref="Read"/>).</summary>
    private sealed record VideoInfo(long W, long H, long Dw, long Dh, long Rotate, string Format, string? Gamma, bool IsImage, double Fps, bool Interlaced)
    {
        /// <summary>Everything the player uses of video-params, to tell a real change from new HDR metadata.</summary>
        public static string? Key(object? videoParams) => videoParams is not Dictionary<string, object?> p ? null
            : string.Join('|', new[] { "w", "h", "dw", "dh", "rotate", "pixelformat", "hw-pixelformat", "gamma" }.Select(k => p.GetValueOrDefault(k)));

        /// <summary>
        /// Null while nothing is decoded: before the first frame mpv only reports the container's w and h here.
        /// </summary>
        public static VideoInfo? Read(MpvClient mpv, object? videoParams)
        {
            if (videoParams is not Dictionary<string, object?> p || p.GetString("pixelformat") is not { } format) return null;
            return new VideoInfo(p.GetLong("w") ?? 0, p.GetLong("h") ?? 0, p.GetLong("dw") ?? 0, p.GetLong("dh") ?? 0,
                p.GetLong("rotate") ?? 0, p.GetString("hw-pixelformat") ?? format, p.GetString("gamma"),
                mpv.GetPropertyString("current-tracks/video/image") != "no", mpv.GetPropertyDouble("container-fps") ?? 0,
                mpv.GetPropertyString("video-frame-info/interlaced") == "yes");
        }
    }

    private VideoInfo? _video; // UI thread; null until the file's first frame

    /// <summary>UI thread: the filters for the video as it decodes (size, format and frame rate are final).</summary>
    private void UpdateFilters()
    {
        if (_mpv is not { } mpv || _video is not { } v) return;
        // Pictures and cover art stay as they are.
        SetFilters(mpv,
            v.IsImage ? default : FrameGenFor(v.Fps, Speed, v.W, v.H, v.Rotate, v.Gamma, v.Interlaced),
            v.IsImage ? 0 : UpscaleFor(v.W, v.H, v.Dw, v.Dh, v.Rotate, v.Format, v.Gamma),
            refreshSeek: IsPaused);
    }

    /// <summary>The frame generation filter for a video of <paramref name="fps"/> frames per second, none (default) when it should stay out.</summary>
    private FrameGen FrameGenFor(double fps, double speed, double w, double h, long rotate, string? gamma, bool interlaced)
    {
        if (!_settings.FrameGen || !CanFrameGen || w < 128 || h < 128 || gamma is "pq" or "hlg" || interlaced) return default;
        if (w % 2 != 0 || h % 2 != 0) return default; // mpv's filter refuses those
        double shown = fps * speed; // source frames per second on screen
        if (shown < MinFrameGenFps || shown > MaxFrameGenFps || ScreenSize() is not { } screen) return default;
        int hz = Win32.GetRefreshRate(_wid);
        int factor = Math.Min(MaxFrameGenFactor, (int)Math.Ceiling(FrameGenTargetFps / shown - 0.01));
        // No more frames than the screen shows.
        while (factor > 1 && shown * factor > (hz > 0 ? hz : 60) + 1) factor--;
        var (maxW, maxH) = rotate % 180 != 0 ? (screen.Height, screen.Width) : screen;
        // The script generates at screen size when the video is larger.
        double fit = Math.Min(1, Math.Min(maxW / w, maxH / h));
        double load = w * h * fit * fit * shown;
        double tooMuch = Math.Min(Volatile.Read(ref _frameGenTooMuch), FrameGenBudget);
        while (factor > 1 && load * (factor - 1) >= tooMuch) factor--;
        if (factor < 2) return default;
        // The runtime must be running before its filter goes in. The UI thread does not wait for that.
        if (_ui.CheckAccess() && !FrameGenRuntime.IsStarted)
        {
            _ = Task.Run(() =>
            {
                FrameGenRuntime.TryStart(out _);
                _ui.BeginInvoke(UpdateFilters);
            });
            return default;
        }
        if (!FrameGenRuntime.TryStart(out var error))
        {
            FailFrameGen(error!, reload: false);
            return default;
        }
        return new FrameGen(factor, maxW, maxH, load);
    }

    /// <summary>The scale that brings the video towards the screen's size (mpv does the rest), 0 when the filter should stay out.</summary>
    /// <param name="format">Pixel format once decoded (null before): 4:2:0 only, the formats the filter passes through.</param>
    private double UpscaleFor(double w, double h, double dw, double dh, long rotate, string? format, string? gamma)
    {
        if (!_settings.Upscale || !CanUpscale || w * h < MinUpscalePixels || dw <= 0 || dh <= 0) return 0;
        if (gamma is "pq" or "hlg" || format is not (null or "nv12" or "p010" or "yuv420p" or "yuv420p10")) return 0;
        if (ScreenSize() is not { } screen) return 0;
        if (rotate % 180 != 0) (dw, dh) = (dh, dw);
        double scale = Math.Min(Math.Min(screen.Width / dw, screen.Height / dh), MaxUpscale);
        return scale < MinUpscale ? 0 : scale;
    }

    /// <summary>Minimized, nobody sees generated frames or a sharper picture: the filters go away until the window is back.</summary>
    public void OnWindowMinimized(bool minimized)
    {
        // Paused, a filter change makes mpv decode the shown frame again: not worth it for going away.
        if (!minimized || !IsPaused) UpdateFilters();
    }

    /// <summary>
    /// The monitor the player is on, in physical pixels (mpv's display-width is not known before its first frame);
    /// null while the window is minimized.
    /// </summary>
    private (int Width, int Height)? ScreenSize()
    {
        if (Win32.IsIconic(Win32.GetParent(_wid))) return null;
        var info = new Win32.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFO>() };
        if (_wid == 0 || !Win32.GetMonitorInfo(Win32.MonitorFromWindow(_wid, Win32.MONITOR_DEFAULTTONEAREST), ref info)) return null;
        return info.rcMonitor.Width > 0 && info.rcMonitor.Height > 0 ? (info.rcMonitor.Width, info.rcMonitor.Height) : null;
    }

    /// <summary>The filter list of this load. Call with <see cref="_gapLock"/> held.</summary>
    private string Filters()
    {
        var list = new List<string>(3);
        if (_gapFilling) list.Add(GapFillFilter);
        if (_frameGen.Factor > 0)
            list.Add(FrameGenLabel + ":" + FrameGenRuntime.Filter(_frameGen.Factor, _frameGen.MaxWidth, _frameGen.MaxHeight));
        if (_upscale > 0)
            list.Add(string.Create(Inv, $"{UpscaleLabel}:d3d11vpp=scaling-mode=nvidia:scale={_upscale:0.###}"));
        return string.Join(',', list);
    }

    /// <param name="refreshSeek">
    /// Paused: mpv seeks to the shown frame to run it through the new filters; that is no seek to the beginning
    /// (see <see cref="CheckVideoStartGap"/>).
    /// </param>
    private void SetFilters(MpvClient mpv, FrameGen gen, double scale, bool refreshSeek)
    {
        lock (_gapLock)
        {
            // The sizes known before and after decoding differ by rounding: that is the same upscale filter.
            bool sameScale = scale == _upscale || scale > 0 && _upscale > 0 && Math.Abs(scale - _upscale) < 0.03;
            bool sameGen = gen.Factor == _frameGen.Factor && gen.MaxWidth == _frameGen.MaxWidth && gen.MaxHeight == _frameGen.MaxHeight;
            if (sameGen) _frameGen = gen; // the load may have changed with the playback speed
            if (sameScale && sameGen) return;
            if (!sameScale) _upscale = scale;
            _frameGen = gen;
            if (refreshSeek) _seekTarget = double.MaxValue;
            // Sent under the lock: the event and UI threads must reach mpv in the order they decided.
            mpv.CommandAsync("vf", "set", Filters());
        }
        QuietFrameGenWatch();
    }

    /// <summary>Frames dropped right after a seek or a filter change say nothing about the GPU (RIFE is still starting).</summary>
    private void QuietFrameGenWatch() => Interlocked.Exchange(ref _fgQuietUntil, DateTime.UtcNow.AddSeconds(1.5).Ticks);

    /// <summary>
    /// UI thread (position timer), about once a second while frames are generated: lowers the factor when mpv keeps
    /// dropping frames (the GPU is too slow or busy), and gives up when RIFE could not start.
    /// </summary>
    private void WatchFrameGen()
    {
        FrameGen gen;
        lock (_gapLock) gen = _frameGen;
        if (gen.Factor > 0 && !IsLoading && !_fgHoldsDevice)
        {
            // From the first frame on: before it, this would slow the opening down.
            _fgHoldsDevice = true;
            Task.Run(() => FrameGenRuntime.HoldDevice(_settings.FrameGen));
        }
        long now = DateTime.UtcNow.Ticks;
        if (gen.Factor == 0 || IsPaused || IsBuffering || IsLoading || EofReached || _mpv is not { } mpv
            || now < Interlocked.Read(ref _fgQuietUntil))
        {
            _fgDrops = -1;
            _fgLate = 0;
            return;
        }
        if (now < _fgSampleAt) return;
        _fgSampleAt = now + TimeSpan.TicksPerSecond;

        try
        {
            if (File.GetLastWriteTimeUtc(FrameGenRuntime.ErrorFile) > _frameGenSince)
            {
                FailFrameGen(File.ReadAllText(FrameGenRuntime.ErrorFile).Trim(), reload: false);
                return;
            }
        }
        catch (IOException) { }

        long drops = mpv.GetPropertyLong("frame-drop-count") ?? 0;
        double pos = Volatile.Read(ref _latestTimePos), played = pos - _fgPos;
        long before = _fgDrops;
        _fgDrops = drops;
        _fgPos = pos;
        // Only a second of steady playback counts: mpv also drops frames when a file ends or another one starts.
        if (before < 0 || drops < before || played < 0.5 * Speed || played > 1.5 * Speed) { _fgLate = 0; return; }
        double fps = _video?.Fps ?? 0;
        double shown = fps * Speed * gen.Factor;
        // A tenth of the frames two seconds in a row, or a third at once.
        if (drops - before < shown * 0.1) { _fgLate = 0; return; }
        if (++_fgLate < 2 && drops - before < shown / 3) return;
        _fgLate = 0;
        Volatile.Write(ref _frameGenTooMuch, Math.Min(Volatile.Read(ref _frameGenTooMuch), gen.Load * (gen.Factor - 1)));
        UpdateFilters();
        int factor;
        lock (_gapLock) factor = _frameGen.Factor;
        Log.Info($"frame generation: the GPU does not keep up at x{gen.Factor}; now x{factor}");
        ShowOsd(factor > 0 ? string.Create(Inv, $"{FrameGenName} {Math.Round(fps * factor)}fps") : FrameGenName + " 중단", 2500);
    }

    /// <summary>Any thread. The mode goes away for this session: the menu item too.</summary>
    /// <param name="reload">mpv dropped the video with the failed filter: open the file again without it.</param>
    private void FailFrameGen(string reason, bool reload)
    {
        if (_frameGenFailed) return;
        _frameGenFailed = true;
        Log.Warn("frame generation is not available: " + reason);
        _ui.BeginInvoke(() =>
        {
            if (_mpv is not { } mpv) return;
            lock (_gapLock)
            {
                if (_frameGen.Factor > 0)
                {
                    _frameGen = default;
                    mpv.CommandAsync("vf", "set", Filters());
                }
            }
            if (reload) mpv.CommandAsync("playlist-play-index", "current");
            _ = ReleaseDevice();
            ShowOsd(FrameGenName + " 미지원", 2500);
        });
    }

    // =====================================================================
    // Equalizer
    // =====================================================================
    //
    // Ten octave bands (ffmpeg equalizer, 31 Hz to 16 kHz, +-12 dB) in one lavfi entry of mpv's af list, followed by a
    // limiter that only acts above full scale, so boosted bands don't clip. Off = no entry. The engine owns the af list.
    // The chain resamples to 48 kHz first: a band above half the sample rate makes ffmpeg's equalizer output silence
    // (8, 22.05 and 32 kHz files have them), and an aformat list there failed to configure once the rate changed between
    // files. mpv converts to the device's rate anyway (48 kHz for most shared-mode devices).
    // A gain change while sound plays goes to the running filters (af-command): rebuilding the chain would interrupt the
    // sound. The list itself catches up when the next file loads, or right away when no audio chain is running.

    public static readonly int[] EqualizerBands = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public const double EqualizerMaxGain = 12;
    private const string EqualizerLabel = "slueq";
    private readonly object _eqLock = new();
    private string _eqWanted = "";  // af list for the settings
    private string _eqApplied = ""; // af list mpv has
    private double[] _eqLive = [];  // gains of the running filters (UI thread)

    /// <summary>The settings' gains: one per band, within range.</summary>
    private double[] EqualizerGains()
    {
        var g = _settings.EqualizerGains ?? [];
        return EqualizerBands.Select((_, i) => i < g.Length && double.IsFinite(g[i])
            ? Math.Clamp(Math.Round(g[i], 1), -EqualizerMaxGain, EqualizerMaxGain) : 0).ToArray();
    }

    private string EqualizerFilter()
    {
        if (!_settings.Equalizer) return "";
        var gains = EqualizerGains();
        var bands = EqualizerBands.Select((f, i) => string.Create(Inv, $"equalizer@b{i}=f={f}:t=o:w=1:g={gains[i]:0.#}"));
        return $"@{EqualizerLabel}:lavfi=[aresample=48000,{string.Join(',', bands)},alimiter=limit=1:level=false]";
    }

    /// <summary>UI thread: applies the settings' equalizer (on/off, gains).</summary>
    public void ApplyEqualizer()
    {
        var mpv = _mpv;
        if (mpv == null) return;
        var gains = EqualizerGains();
        var live = _eqLive;
        lock (_eqLock)
        {
            _eqWanted = EqualizerFilter();
            _eqLive = gains;
            // Switched on or off: the chain is rebuilt.
            if (_eqWanted.Length == 0 || _eqApplied.Length == 0 || live.Length != gains.Length)
            {
                SetEqualizerList(mpv);
                return;
            }
        }
        for (int i = 0; i < gains.Length; i++)
        {
            if (gains[i] == live[i]) continue;
            // Fails when no audio chain is running (nothing playing, no audio track): then the list is set at once.
            mpv.CommandAsync((err, _) => { if (err < 0) _ui.BeginInvoke(() => { lock (_eqLock) SetEqualizerList(mpv); }); },
                "af-command", EqualizerLabel, "g", gains[i].ToString("0.#", Inv), $"equalizer@b{i}");
        }
    }

    /// <summary>Event thread, on_load: the new file's chain is built from the settings' list.</summary>
    private void SyncEqualizer(MpvClient mpv)
    {
        lock (_eqLock)
        {
            if (_eqWanted == _eqApplied) return;
            if (mpv.SetProperty("af", _eqWanted) < 0) Log.Warn("equalizer: af rejected: " + _eqWanted);
            _eqApplied = _eqWanted;
        }
    }

    /// <summary>Call with <see cref="_eqLock"/> held.</summary>
    private void SetEqualizerList(MpvClient mpv)
    {
        if (_eqWanted == _eqApplied) return;
        mpv.CommandAsync("af", "set", _eqWanted);
        _eqApplied = _eqWanted;
    }

    private void FlushPosition(bool force = false)
    {
        if (_mpv == null) return;
        EndGapFillWhenPast();
        WatchFrameGen();
        // While a key is held for seeking, the target stays (mpv is at the keyframe before it).
        if (_settleTimer is not { IsEnabled: true } && (Interlocked.Exchange(ref _timePosDirty, 0) == 1 || force))
        {
            var p = Volatile.Read(ref _latestTimePos);
            if (Math.Abs(p - _position) >= 0.05 || force) Position = p;
        }
        // Only for a crash or a power cut: the end, another file, and the exit store the position themselves. Every time
        // the whole file is written and flushed to disk.
        if (_loadedPath != null && !IsPaused && (DateTime.UtcNow - _lastHistoryWrite).TotalSeconds > HistorySeconds)
        {
            _lastHistoryWrite = DateTime.UtcNow;
            HistoryService.Touch(_loadedPath, MediaTitle, Duration, Position);
            _historyPos = Position;
        }
        if (IsIdle && !IsLoading) _positionTimer.Stop();
    }

    // =====================================================================
    // Opening media
    // =====================================================================

    private const int MaxFolderSiblings = 5000;
    private int _openSeq;      // bumped when pending opens are superseded (replace, clear, stop)
    private int _playlistSeq;  // replacement/clear only: Stop must not interrupt a pending unshuffle
    private int _appendSeq;    // bumped by every request that appends to it
    private Task _openQueue = Task.CompletedTask;
    private CancellationTokenSource _openCts = new(); // scans and waits belonging to the current open sequence
    private string? _siblingsPendingFor;
    private int _openedCount;  // entries of the list opened last, with those mixed in since
    private double _historyPos; // the position this engine last stored for the loaded file
    private int _shuffleSeq;    // bumped by every shuffle toggle
    private readonly HashSet<long> _unplacedIds = new(); // entries added in their given order while shuffle was on (locked: filled on the event thread)

    /// <summary>
    /// mpv's playback loop shuffles the playlist once when it starts (with shuffle on), after its scripts have loaded:
    /// a list added before that would be shuffled a second time, and the entry already picked would then sit somewhere
    /// in the middle. Lists therefore wait for this (only right after startup).
    /// </summary>
    private readonly TaskCompletionSource _coreStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Opens one item (file, folder or URL). Local single files optionally pull in their folder siblings.</summary>
    public void Open(string pathOrUrl, bool append = false)
    {
        if (_mpv == null || string.IsNullOrWhiteSpace(pathOrUrl)) return;
        pathOrUrl = NormalizeInput(pathOrUrl);
        if (append || MightBeFolder(pathOrUrl))
        {
            OpenMany([pathOrUrl], append);
            return;
        }
        SupersedeOpens();
        ReleaseLoadedFile(pathOrUrl);
        _openedCount = 1;
        if (MediaFormats.IsUrl(pathOrUrl)) RefreshYtdlCookiesIfChanged();
        _mpv.CommandAsync("loadfile", pathOrUrl, "replace");
        // keep-open leaves the player paused at the end of the last file; a newly opened file should play.
        _mpv.SetPropertyAsync("pause", false);
        // Siblings are added only once this file actually loads: if it fails, mpv must not silently
        // continue with some other file from the folder.
        _siblingsPendingFor = !MediaFormats.IsUrl(pathOrUrl)
            && MediaFormats.Classify(pathOrUrl) is MediaKind.Video or MediaKind.Audio
            ? pathOrUrl : null;
    }

    /// <summary>
    /// Replaces (or appends to) the playlist with several items and plays the first. Folders are scanned off the
    /// UI thread; requests are applied in the order they were made.
    /// </summary>
    /// <param name="mix">With <paramref name="append"/>: they belong to the list just opened (with shuffle on its order is random).</param>
    public void OpenMany(IReadOnlyList<string> items, bool append = false, bool mix = false)
    {
        if (_mpv == null) return;
        var list = items.Where(i => !string.IsNullOrWhiteSpace(i)).Select(NormalizeInput).ToList();
        if (list.Count == 0) return;
        if (list.Count == 1 && !append && !MightBeFolder(list[0])) { Open(list[0]); return; }
        // An explicit selection (Explorer multi-select, drop, dialog) is the playlist: no folder siblings.
        _siblingsPendingFor = null;
        if (append) _appendSeq++;
        else SupersedeOpens();
        if (list.Any(MediaFormats.IsUrl)) RefreshYtdlCookiesIfChanged();
        _ = OpenManyAsync(list, append, mix, _openSeq, _openCts.Token);
    }

    /// <summary>
    /// Invalidates pending opens and cancels their scans/waits. New requests never wait for the old ones.
    /// Stop keeps the playlist, including the order needed to turn shuffle off later.
    /// </summary>
    private void SupersedeOpens(bool clearShuffleOrder = true)
    {
        _openSeq++;
        _openQueue = Task.CompletedTask;
        _openCts.Cancel();
        _openCts = new CancellationTokenSource();
        if (clearShuffleOrder)
        {
            _playlistSeq++;
            lock (_unplacedIds) _unplacedIds.Clear();
        }
    }

    /// <summary>
    /// Open() replaces the loaded file: its position is recorded now rather than at its end-file event. mpv reports that
    /// end only after the new open has started, and writing then would undo a history change made for this open
    /// ('처음부터 재생' resets the position of the file it reopens to 0): such a change is kept.
    /// </summary>
    private void ReleaseLoadedFile(string next)
    {
        if (_loadedPath == null) return;
        bool changedForThisOpen = SamePath(_loadedPath, next) && HistoryService.Find(_loadedPath)?.Position != _historyPos;
        if (!changedForThisOpen)
            HistoryService.Touch(_loadedPath, null, 0, EofReached ? 0 : Volatile.Read(ref _latestTimePos));
        _loadedPath = null;
    }

    private async Task OpenManyAsync(List<string> items, bool append, bool mix, int seq, CancellationToken cancel)
    {
        var previous = _openQueue;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _openQueue = done.Task;
        try
        {
            var entries = items.Any(MightBeFolder) ? await Task.Run(() => ExpandFolders(items, cancel), cancel) : items;
            // An append keeps its place behind the requests before it; a replace supersedes them, so it doesn't wait.
            if (append) await previous.WaitAsync(cancel);
            if (!_coreStarted.Task.IsCompleted)
            {
                try { await _coreStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), cancel); }
                catch (TimeoutException) { } // preserve the startup fallback if mpv did not report idle
            }
            cancel.ThrowIfCancellationRequested();
            if (_mpv == null || seq != _openSeq) return;
            if (entries.Count == 0)
            {
                OpenRejected?.Invoke(this, "재생할 파일 없음");
                return;
            }
            // With shuffle on, a list that is opened plays in random order; items added to the playlist keep their order.
            var loading = append && mix && IsShuffled
                ? LoadEntries(entries, "insert-at-play", Random.Shared.Next(1, Math.Max(1, _openedCount) + 1)) // anywhere behind its first entry, which plays
                : LoadEntries(entries, append ? "append-play" : "replace", shuffle: !append && IsShuffled);
            _openedCount = entries.Count + (append ? _openedCount : 0);
            if (!append) _mpv.SetPropertyAsync("pause", false);
            await loading.WaitAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            // Replaced, cleared or stopped while scanning, waiting, or sending a large list.
        }
        catch (Exception ex)
        {
            Log.Error("open failed", ex);
        }
        finally
        {
            done.SetResult();
        }
    }

    /// <summary>True when an item has no media extension and is not a URL, so it may be a folder to expand.</summary>
    private static bool MightBeFolder(string item)
        => !MediaFormats.IsUrl(item) && MediaFormats.Classify(item) == MediaKind.Unknown;

    /// <summary>Folders become their media files (recursive, natural order); everything else is kept as is. Thread pool.</summary>
    private static List<string> ExpandFolders(List<string> items, CancellationToken cancel)
    {
        var result = new List<string>();
        foreach (var item in items)
        {
            cancel.ThrowIfCancellationRequested();
            if (MightBeFolder(item) && Directory.Exists(item)) result.AddRange(MediaFormats.EnumerateFolder(item, recursive: true, cancel));
            else result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// Adds entries to mpv's playlist. <paramref name="mode"/>: replace | append | append-play | insert-at | insert-at-play.
    /// Longer lists go through one 'loadlist' of a temporary playlist file: one async 'loadfile' per entry would
    /// overflow mpv's 1000-slot event queue for big folders, and mpv then drops events. A list to play in random order
    /// (<paramref name="shuffle"/>, only while shuffle is on) goes that way too: mpv shuffles what 'loadlist' adds (its
    /// 'shuffle' option) before it picks the entry to play, and remembers the natural order for 'playlist-unshuffle'.
    /// So while shuffle is on, a list that keeps its given order never goes through 'loadlist'.
    /// Completes once every entry was sent to mpv.
    /// </summary>
    private Task LoadEntries(IReadOnlyList<string> entries, string mode, int insertAt = 0, bool shuffle = false)
    {
        var mpv = _mpv;
        if (mpv == null || entries.Count == 0) return Task.CompletedTask;
        bool keepOrder = IsShuffled && !shuffle;
        shuffle &= entries.Count > 1;
        bool insert = mode.StartsWith("insert-at", StringComparison.Ordinal);
        if ((entries.Count > 16 || shuffle) && !keepOrder && entries.All(FitsTempPlaylist) && WriteTempPlaylist(entries) is { } listFile)
        {
            void Delete(int err, object? _)
            {
                if (err < 0) Log.Warn($"loadlist failed: {MpvNative.ErrorString(err)}");
                try { File.Delete(listFile); } catch { }
            }
            if (insert) mpv.CommandAsync(Delete, "loadlist", listFile, mode, insertAt.ToString(Inv));
            else mpv.CommandAsync(Delete, "loadlist", listFile, mode);
            return Task.CompletedTask;
        }
        if (shuffle)
        {
            // Entries that can't go through a playlist file are shuffled here (unshuffling can't restore their order).
            var order = entries.ToArray();
            Random.Shared.Shuffle(order);
            entries = order;
        }
        // Otherwise one 'loadfile' per entry.
        var commands = new List<string[]>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
            commands.Add(insert
                ? ["loadfile", entries[i], mode, (insertAt + i).ToString(Inv)]
                : ["loadfile", entries[i], mode == "replace" && i > 0 ? "append" : mode]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int seq = _openSeq;
        SendInChunks(mpv, commands, 0, () => seq != _openSeq, keepOrder ? NoteUnplaced : null, () => sent.TrySetResult());
        return sent.Task;
    }

    /// <summary>Remembers an entry 'playlist-unshuffle' has no place for (loadfile reply, event thread).</summary>
    private void NoteUnplaced(int err, object? result)
    {
        if (err >= 0 && result is Dictionary<string, object?> r && r.GetLong("playlist_entry_id") is long id)
            lock (_unplacedIds) _unplacedIds.Add(id);
    }

    private const int LoadChunk = 200;

    /// <summary>
    /// Sends commands in order. Each one holds a slot of mpv's event queue until its reply is read, so at most
    /// <see cref="LoadChunk"/> are sent at a time: the next chunk follows the reply to the last command of this one.
    /// Sending stops once <paramref name="stale"/> returns true (a newer request made the rest pointless).
    /// <paramref name="reply"/> gets every reply (event thread); <paramref name="done"/> runs once everything was sent
    /// or sending stopped.
    /// </summary>
    private void SendInChunks(MpvClient mpv, IReadOnlyList<string[]> commands, int start, Func<bool> stale,
        Action<int, object?>? reply, Action done)
    {
        if (_mpv != mpv || !mpv.IsAlive || stale()) { done(); return; }
        int end = Math.Min(commands.Count, start + LoadChunk);
        for (int i = start; i < end; i++)
        {
            Action<int, object?>? callback = i < end - 1 || end == commands.Count ? reply : (err, result) =>
            {
                reply?.Invoke(err, result);
                _ui.BeginInvoke(() => SendInChunks(mpv, commands, end, stale, reply, done));
            };
            mpv.CommandAsync(callback, commands[i]);
        }
        if (end == commands.Count) done();
    }

    /// <summary>
    /// mpv opens local files and http(s) links listed in a playlist file; other schemes (udp, ytdl, ...) may be refused
    /// there by its stream-origin rules, so lists with those are added one entry at a time.
    /// </summary>
    private static bool FitsTempPlaylist(string entry)
        => !MediaFormats.IsUrl(entry)
           || entry.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || entry.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string TempPlaylistDir => Path.Combine(AppPaths.LocalDir, "tmp");

    private static string? WriteTempPlaylist(IReadOnlyList<string> entries)
    {
        try
        {
            Directory.CreateDirectory(TempPlaylistDir);
            var file = Path.Combine(TempPlaylistDir, $"open-{Guid.NewGuid():N}.m3u8");
            var sb = new System.Text.StringBuilder("#EXTM3U\n");
            foreach (var e in entries) sb.Append(MediaFormats.IsUrl(e) ? e : Path.GetFullPath(e)).Append('\n');
            File.WriteAllText(file, sb.ToString(), new System.Text.UTF8Encoding(false));
            return file;
        }
        catch (Exception ex)
        {
            Log.Warn("temp playlist: " + ex.Message);
            return null;
        }
    }

    /// <summary>Removes temporary playlists left behind by a crash (thread pool, at startup).</summary>
    private static void CleanTempPlaylists()
    {
        try
        {
            if (!Directory.Exists(TempPlaylistDir)) return;
            foreach (var f in Directory.EnumerateFiles(TempPlaylistDir, "open-*.m3u8"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddMinutes(-10)) File.Delete(f);
        }
        catch { }
    }

    /// <summary>Puts the other files of the folder around a file the user opened (folder scan off the UI thread).</summary>
    private async void AddFolderSiblingsAsync(string file)
    {
        int seq = _openSeq, appendSeq = _appendSeq;
        var cancel = _openCts.Token;
        var kind = MediaFormats.Classify(file);
        List<string> siblings;
        int idx;
        try
        {
            (siblings, idx) = await Task.Run(() =>
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(file));
                if (dir == null) return (new List<string>(), -1);
                var list = MediaFormats.EnumerateFolder(dir, recursive: false, cancel).Where(f => MediaFormats.Classify(f) == kind).ToList();
                return (list, list.FindIndex(f => SamePath(f, file)));
            }, cancel);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Warn("folder scan failed: " + ex.Message);
            return;
        }
        // Skip if the user opened or queued something else meanwhile.
        if (_mpv == null || seq != _openSeq || appendSeq != _appendSeq || !IsLoadedOrReopening(file)) return;
        if (idx < 0 || siblings.Count <= 1 || siblings.Count > MaxFolderSiblings) return;
        if (IsShuffled)
        {
            // The opened file plays first; the rest of the folder follows in random order (one batch, shuffled by mpv).
            siblings.RemoveAt(idx);
            _ = LoadEntries(siblings, "append", shuffle: true);
            return;
        }
        _ = LoadEntries(siblings.GetRange(0, idx), "insert-at", 0);
        _ = LoadEntries(siblings.GetRange(idx + 1, siblings.Count - idx - 1), "append");
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    private static string NormalizeInput(string s)
    {
        s = s.Trim().Trim('"');
        if (s.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            try { s = new Uri(s).LocalPath; } catch { }
        }
        return s;
    }

    public void AddSubtitle(string path) => _mpv?.CommandAsync("sub-add", path, "select");

    // =====================================================================
    // Transport
    // =====================================================================

    public void PlayPause()
    {
        if (_mpv == null) return;
        if (IsIdle)
        {
            if (_playlist.Count > 0)
            {
                _mpv.CommandAsync("playlist-play-index", (_playlistPos >= 0 ? _playlistPos : 0).ToString(Inv));
                _mpv.SetPropertyAsync("pause", false);
            }
            return;
        }
        if (EofReached && IsPaused)
        {
            // keep-open paused us on the last frame: restart from the beginning.
            Seek(0, 0, "absolute+exact");
            _mpv.SetPropertyAsync("pause", false);
            return;
        }
        _mpv.SetPropertyAsync("pause", !IsPaused);
    }

    public void Play() { if (IsPaused || IsIdle) PlayPause(); }
    public void Pause() => _mpv?.SetPropertyAsync("pause", true);

    public void Stop()
    {
        if (_mpv == null) return;
        SupersedeOpens(clearShuffleOrder: false);
        _siblingsPendingFor = null;
        _mpv.CommandAsync("stop", "keep-playlist");
    }

    /// <summary>mpv takes no seek before a file is loaded; the position to count from is not known then either.</summary>
    private bool CanSeek => _mpv != null && HasMedia && _loadedPath != null;

    /// <param name="exact">true = precise (decodes to the exact frame), false = nearest keyframe (fast, for drags).</param>
    public void SeekTo(double seconds, bool exact = true)
    {
        if (!CanSeek) return;
        if (Duration > 0) seconds = Math.Clamp(seconds, 0, _durationGrows ? double.MaxValue : Duration);
        Position = seconds;
        Volatile.Write(ref _latestTimePos, seconds);
        Seek(seconds, seconds, exact ? "absolute+exact" : "absolute+keyframes");
    }

    /// <param name="target">Where it leads, in seconds.</param>
    /// <param name="amount">What the command says, in the unit of its <paramref name="flags"/>.</param>
    private void Seek(double target, double amount, string flags)
    {
        NoteSeek(target);
        _mpv?.CommandAsync("seek", amount.ToString("0.###", Inv), flags);
    }

    private long _lastRelativeSeek;
    private double _relativeTarget; // of the last step
    private DispatcherTimer? _settleTimer;

    public void SeekRelative(double seconds)
    {
        if (!CanSeek) return;
        long now = Environment.TickCount64;
        bool held = now - _lastRelativeSeek < 120;
        bool settling = _settleTimer is { IsEnabled: true }; // mpv is not where the last step leads yet
        _lastRelativeSeek = now;
        var target = Math.Max(0, (held || settling ? _relativeTarget : _position) + seconds);
        if (Duration > 0 && !_durationGrows) target = Math.Min(target, Duration);
        _relativeTarget = target;
        if (held && Math.Abs(seconds) >= 5)
        {
            // A key held down or a turning wheel: exact seeks that take longer than the next step would never get to show
            // a picture. The keyframe before each step does, and the exact place follows when it stops.
            SeekTo(target, exact: false);
            if (_settleTimer == null)
            {
                _settleTimer = new DispatcherTimer(DispatcherPriority.Input, _ui) { Interval = TimeSpan.FromMilliseconds(150) };
                _settleTimer.Tick += (_, _) =>
                {
                    _settleTimer.Stop();
                    SeekTo(_relativeTarget);
                };
            }
            _settleTimer.Start();
        }
        else if (settling) SeekTo(target);
        else
        {
            Position = target; // the next press counts from here, not from where mpv still is
            Volatile.Write(ref _latestTimePos, target);
            Seek(target, seconds, "relative+exact");
        }
        ShowOsd($"{(seconds >= 0 ? "▶▶" : "◀◀")} {Math.Abs(seconds):0.#}초   {Formatters.Time(target)} / {Formatters.Time(Duration)}", 900);
    }

    public void SeekPercent(double percent)
    {
        if (!CanSeek) return;
        double target = Duration * percent / 100;
        if (Duration > 0)
        {
            Position = target;
            Volatile.Write(ref _latestTimePos, target);
        }
        Seek(target, percent, "absolute-percent+exact");
    }

    public void FrameStep() { if (HasMedia) _mpv?.CommandAsync("frame-step"); }

    public void FrameBackStep()
    {
        if (!HasMedia) return;
        NoteSeek(double.MaxValue); // a step, not a seek to the beginning: never reopens
        _mpv?.CommandAsync("frame-back-step");
    }

    public void Next()
    {
        if (_mpv == null) return;
        if (_playlistPos < _playlist.Count - 1 || Loop == LoopMode.Playlist)
        {
            _mpv.CommandAsync("playlist-next", "force");
            _mpv.SetPropertyAsync("pause", false);
        }
        else
            ShowOsd("마지막 항목", 1200);
    }

    public void Previous()
    {
        if (_mpv == null) return;
        // Like most players: restart the current item if we're more than 3 s in.
        if (_position > 3 && HasMedia) { SeekTo(0); return; }
        if (_playlistPos > 0 || Loop == LoopMode.Playlist)
        {
            _mpv.CommandAsync("playlist-prev", "force");
            _mpv.SetPropertyAsync("pause", false);
        }
        else
            SeekTo(0);
    }

    public void NextChapter()
    {
        if (_chapters.Count == 0) { ShowOsd("챕터 없음"); return; }
        if (_currentChapter >= _chapters.Count - 1) { ShowOsd("마지막 챕터"); return; }
        var ch = _chapters[_currentChapter + 1];
        SeekTo(ch.Time);
        ShowOsd($"챕터: {ch.DisplayName}");
    }

    public void PreviousChapter()
    {
        if (_chapters.Count == 0) { ShowOsd("챕터 없음"); return; }
        int target = _currentChapter;
        // Within the first 3 s of a chapter go to the previous one, otherwise restart this one.
        if (target >= 0 && _position - _chapters[target].Time < 3) target--;
        if (target < 0) { SeekTo(0); return; }
        var ch = _chapters[target];
        SeekTo(ch.Time);
        ShowOsd($"챕터: {ch.DisplayName}");
    }

    public void PlayIndex(int index)
    {
        if (_mpv == null) return;
        _mpv.CommandAsync("playlist-play-index", index.ToString(Inv));
        _mpv.SetPropertyAsync("pause", false);
    }
    public void RemoveAt(int index) => _mpv?.CommandAsync("playlist-remove", index.ToString(Inv));
    public void MoveItem(int from, int to) => _mpv?.CommandAsync("playlist-move", from.ToString(Inv), to.ToString(Inv));

    /// <summary>Removes everything except the current item (mpv semantics), or stops when idle.</summary>
    public void ClearPlaylist()
    {
        if (_mpv == null) return;
        // Pending opens (folder scans) and folder siblings must not refill the list the user just cleared.
        SupersedeOpens();
        _siblingsPendingFor = null;
        _mpv.CommandAsync("playlist-clear");
        if (IsIdle) _mpv.CommandAsync("stop");
    }

    /// <summary>
    /// Shuffle is a mode. mpv's own 'shuffle' option follows it, so every list opened from then on (folders, saved and
    /// opened playlist files) is shuffled before mpv picks the entry to play; items added to the playlist keep their
    /// order. Turning it off restores the natural order (<see cref="Unshuffle"/>).
    /// </summary>
    public void ToggleShuffle()
    {
        if (_mpv == null) return;
        IsShuffled = !IsShuffled;
        _settings.Shuffle = IsShuffled;
        _shuffleSeq++;
        _mpv.SetPropertyAsync("shuffle", IsShuffled);
        if (IsShuffled)
        {
            lock (_unplacedIds) _unplacedIds.Clear(); // playlist-shuffle gives every entry its place
            _mpv.CommandAsync((err, _) => { if (err >= 0) _ui.BeginInvoke(MoveCurrentToFront); }, "playlist-shuffle");
        }
        else Unshuffle(_mpv);
        ShowOsd(IsShuffled ? "무작위 재생 켜짐" : "무작위 재생 꺼짐");
    }

    /// <summary>
    /// 'playlist-unshuffle' puts every entry back where it was before mpv shuffled it. Entries added in their given order
    /// while shuffle was on never had such a place, and mpv's sort only copes with those at the front (elsewhere they
    /// scramble the rest): they wait there during the sort and then go to the end, in their order.
    /// </summary>
    private void Unshuffle(MpvClient mpv)
    {
        long[] ids;
        lock (_unplacedIds) { ids = [.. _unplacedIds]; _unplacedIds.Clear(); }
        int toggles = _shuffleSeq, seq = _playlistSeq;
        bool Stale() => toggles != _shuffleSeq || seq != _playlistSeq;
        SendInChunks(mpv, MoveCommands(mpv, ids, toFront: true), 0, Stale, null, () =>
        {
            if (Stale()) return;
            mpv.CommandAsync((err, _) =>
            {
                if (err >= 0 && ids.Length > 0)
                    _ui.BeginInvoke(() => SendInChunks(mpv, MoveCommands(mpv, ids, toFront: false), 0, Stale, null, () => { }));
            }, "playlist-unshuffle");
        });
    }

    /// <summary>'playlist-move' commands that take the given entries to the front or to the end, keeping their order.</summary>
    private static List<string[]> MoveCommands(MpvClient mpv, long[] ids, bool toFront)
    {
        var commands = new List<string[]>();
        if (ids.Length == 0 || mpv.GetPropertyNode("playlist") is not List<object?> list) return commands;
        var set = ids.ToHashSet();
        int moved = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is not Dictionary<string, object?> m || m.GetLong("id") is not long id || !set.Contains(id)) continue;
            // Moving earlier entries to the front leaves this one in place; moving them to the end shifts it left.
            if (toFront && i != moved) commands.Add(["playlist-move", i.ToString(Inv), moved.ToString(Inv)]);
            else if (!toFront) commands.Add(["playlist-move", (i - moved).ToString(Inv), list.Count.ToString(Inv)]);
            moved++;
        }
        return commands;
    }

    /// <summary>playlist-shuffle moves the playing entry too: put it first, so every other entry still plays after it.</summary>
    private void MoveCurrentToFront()
    {
        if (_mpv?.GetPropertyLong("playlist-pos") is long pos && pos > 0)
            _mpv.CommandAsync("playlist-move", pos.ToString(Inv), "0");
    }

    public void SetLoop(LoopMode mode)
    {
        if (_mpv == null) return;
        _mpv.SetPropertyAsync("loop-file", mode == LoopMode.File ? "inf" : "no");
        _mpv.SetPropertyAsync("loop-playlist", mode == LoopMode.Playlist ? "inf" : "no");
        Loop = mode;
        _settings.LoopMode = mode switch { LoopMode.File => "file", LoopMode.Playlist => "playlist", _ => "none" };
        ShowOsd(mode switch { LoopMode.File => "한 곡 반복", LoopMode.Playlist => "전체 반복", _ => "반복 안 함" });
    }

    public void CycleLoop() => SetLoop(Loop switch { LoopMode.None => LoopMode.Playlist, LoopMode.Playlist => LoopMode.File, _ => LoopMode.None });

    // =====================================================================
    // Audio
    // =====================================================================

    public void SetVolume(double volume, bool osd = true)
    {
        if (_mpv == null) return;
        volume = Math.Clamp(Math.Round(volume), 0, VolumeMax);
        Volume = volume;
        _settings.Volume = volume;
        _mpv.SetPropertyAsync("volume", volume);
        if (IsMuted && volume > 0) SetMute(false, osd: false);
        if (osd) ShowOsd($"볼륨 {volume:0}%");
    }

    public void ChangeVolume(double delta) => SetVolume(Volume + delta);

    public void SetMute(bool mute, bool osd = true)
    {
        if (_mpv == null) return;
        IsMuted = mute;
        _settings.Muted = mute;
        _mpv.SetPropertyAsync("mute", mute);
        if (osd) ShowOsd(mute ? "음소거" : $"볼륨 {Volume:0}%");
    }

    public void ToggleMute() => SetMute(!IsMuted);

    public void SetSpeed(double speed)
    {
        if (_mpv == null) return;
        speed = Math.Clamp(Math.Round(speed, 2), 0.1, 8);
        Speed = speed;
        _mpv.SetPropertyAsync("speed", speed);
        ShowOsd($"속도 {speed:0.##}x");
    }

    public void ChangeSpeed(double delta) => SetSpeed(Speed + delta);

    public void SetAudioTrack(long? id)
    {
        _mpv?.SetPropertyAsync("aid", id?.ToString(Inv) ?? "no");
        var t = _audioTracks.FirstOrDefault(x => x.Id == id);
        ShowOsd(t == null ? "오디오 끔" : "오디오: " + t.DisplayName);
    }

    public void CycleAudioTrack()
    {
        if (_audioTracks.Count < 2) { ShowOsd(_audioTracks.Count == 0 ? "오디오 트랙 없음" : "오디오 트랙 1개"); return; }
        var list = _audioTracks;
        int i = list.ToList().FindIndex(t => t.IsSelected);
        SetAudioTrack(list[(i + 1) % list.Count].Id);
    }

    // =====================================================================
    // Video
    // =====================================================================

    public void SetVideoTrack(long? id) => _mpv?.SetPropertyAsync("vid", id?.ToString(Inv) ?? "no");

    public void Rotate(int deltaDegrees)
    {
        var deg = ((VideoRotate + deltaDegrees) % 360 + 360) % 360;
        _mpv?.SetPropertyAsync("video-rotate", (long)deg);
        ShowOsd($"회전 {deg}°");
    }

    public void ResetRotate() { _mpv?.SetPropertyAsync("video-rotate", 0L); ShowOsd("회전 0°"); }

    /// <param name="aspect">"no" (auto), "16:9", "4:3", "2.35:1", "1:1", ...</param>
    public void SetAspect(string aspect)
    {
        _mpv?.SetPropertyAsync("video-aspect-override", aspect);
        ShowOsd(aspect == "no" ? "화면 비율: 자동" : $"화면 비율: {aspect}");
    }

    private static readonly (double Ratio, string Label)[] AspectLabels =
        [(16.0 / 9, "16:9"), (4.0 / 3, "4:3"), (2.35, "2.35:1"), (1.85, "1.85:1"), (1.0, "1:1"), (9.0 / 16, "9:16")];

    /// <summary>The <see cref="SetAspect"/> label for mpv's video-aspect-override value (-2 = no override).</summary>
    private static string AspectLabel(double aspect)
    {
        if (aspect < 0) return "no";
        foreach (var (ratio, label) in AspectLabels)
            if (Math.Abs(aspect - ratio) < 0.001) return label;
        return aspect.ToString("0.###", Inv);
    }

    /// <summary>Ctrl+H: hardware decoding on (auto-safe) / off.</summary>
    public void ToggleHwdec()
    {
        bool on = !string.IsNullOrEmpty(HwdecCurrent) && HwdecCurrent != "no" || _settings.Hwdec != "no";
        var next = on ? "no" : "auto-safe";
        SetHwdec(next);
        ShowOsd(next == "no" ? "하드웨어 가속 끔" : "하드웨어 가속 켬");
    }

    // =====================================================================
    // Subtitles
    // =====================================================================

    public void SetSubtitleTrack(long? id)
    {
        _mpv?.SetPropertyAsync("sid", id?.ToString(Inv) ?? "no");
        var t = _subtitleTracks.FirstOrDefault(x => x.Id == id);
        ShowOsd(t == null ? "자막 끔" : "자막: " + t.DisplayName);
    }

    public void CycleSubtitleTrack()
    {
        if (_subtitleTracks.Count == 0) { ShowOsd("자막 없음"); return; }
        var list = _subtitleTracks.ToList();
        int i = list.FindIndex(t => t.IsSelected);
        if (i == list.Count - 1) SetSubtitleTrack(null);
        else SetSubtitleTrack(list[i + 1].Id);
    }

    public void ToggleSubtitleVisibility()
    {
        _mpv?.SetPropertyAsync("sub-visibility", !SubVisible);
        ShowOsd(SubVisible ? "자막 숨김" : "자막 표시");
    }

    public void SetSubDelay(double seconds)
    {
        _mpv?.SetPropertyAsync("sub-delay", seconds);
        ShowOsd($"자막 싱크 {seconds * 1000:+0;-0;0} ms");
    }

    private long _subMarginY = -1;

    /// <summary>Lifts subtitles above the player controls while they are visible (mpv scaled px, 720p reference).</summary>
    public void SetSubtitleBottomMargin(long scaledPixels)
    {
        if (_mpv == null || scaledPixels == _subMarginY) return;
        _subMarginY = scaledPixels;
        _mpv.SetPropertyAsync("sub-margin-y", scaledPixels);
    }

    // =====================================================================
    // Misc
    // =====================================================================

    /// <summary>Saves the current frame with subtitles to the screenshot folder.</summary>
    public void Screenshot()
    {
        if (_mpv == null || !HasMedia) return;
        _mpv.CommandAsync((err, result) => // mpv creates the folder
        {
            _ui.BeginInvoke(() =>
            {
                if (err < 0) ShowOsd("스크린샷 실패: " + MpvNative.ErrorString(err), 2500);
                else
                {
                    var file = (result as Dictionary<string, object?>)?.GetString("filename");
                    ShowOsd("스크린샷 저장: " + (file != null ? Path.GetFileName(file) : _settings.ScreenshotDir), 2500);
                }
            });
        }, "screenshot", "subtitles");
    }

    public void ShowOsd(string text, int durationMs = 1500)
        => _mpv?.CommandAsync("show-text", text, durationMs.ToString(Inv));

    /// <summary>
    /// Re-applies the cookie source for online streaming at runtime (call after a YouTube or X sign-in/sign-out or a
    /// cookie setting change). change-list append needs no escaping for paths.
    /// </summary>
    public void RefreshYtdlCookies()
    {
        if (_mpv == null) return;
        _mpv.CommandAsync("change-list", "ytdl-raw-options", "remove", "cookies");
        if (YtDlpCookies.RawOption() is { } c)
            _mpv.CommandAsync("change-list", "ytdl-raw-options", "append", $"{c.Key}={c.Value}");
    }

    /// <summary>mpv streams with a copy of the cookie file: renew it when the file changed (e.g. exported again).</summary>
    private void RefreshYtdlCookiesIfChanged()
    {
        if (!YtDlpCookies.IsStreamCopyCurrent()) RefreshYtdlCookies();
    }

    /// <param name="value">The setting (auto-safe, d3d11va, nvdec, ...); mpv gets <see cref="MpvOptionBuilder.EffectiveHwdec"/>.</param>
    public void SetHwdec(string value)
    {
        _settings.Hwdec = value;
        _mpv?.SetPropertyAsync("hwdec", MpvOptionBuilder.EffectiveHwdec(value));
    }

    /// <summary>Sets an arbitrary mpv property (used by settings pages for live changes).</summary>
    public void SetRaw(string name, string value) => _mpv?.SetPropertyAsync(name, value);

    public string? GetRaw(string name) => _mpv?.GetPropertyString(name);

    // =====================================================================
    // Shutdown
    // =====================================================================

    /// <summary>Records the current position and writes the history file right away (Windows logoff/shutdown).</summary>
    public void SaveHistoryNow()
    {
        if (_loadedPath != null)
        {
            _historyPos = EofReached ? 0 : Position;
            HistoryService.Touch(_loadedPath, MediaTitle, Duration, _historyPos);
        }
        HistoryService.SaveNow();
    }

    public async Task ShutdownAsync()
    {
        var mpv = _mpv;
        if (mpv == null) return;
        _positionTimer.Stop();
        if (_loadedPath != null)
        {
            HistoryService.Touch(_loadedPath, MediaTitle, Duration, EofReached ? 0 : Position);
        }
        HistoryService.SaveNow();
        _mpv = null;
        await mpv.DisposeAsync();
        await ReleaseDevice();
        // mpv stopped its yt-dlp runs: the cookie copies made for them can go.
        YtDlpCookies.DeleteStreamCopies();
    }
}
