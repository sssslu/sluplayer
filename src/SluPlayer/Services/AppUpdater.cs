using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SluPlayer.Services.Downloads;
using SluPlayer.Services.Settings;

namespace SluPlayer.Services;

/// <summary>
/// Keeps SluPlayer itself up to date from its GitHub releases, without a prompt, a helper program or a setup run:
///   1. a while after the start, one HEAD request to /releases/latest (no API, no rate limit) tells the newest version;
///   2. the release's files.txt (SHA-256, size and path of every file) is compared with the one of this installation, and
///      only the files that changed are read out of the release zip with HTTP range requests (usually SluPlayer.exe alone,
///      a fifth of the whole). An interrupted download continues at the next start;
///   3. when the app exits, the verified files take the places of the old ones (renames, a moment's work; Windows allows
///      them for running programs). The next start is the new version and deletes the old files.
/// Everything runs on the thread pool. Copies without a files.txt (development builds) are left alone.
/// </summary>
public static partial class AppUpdater
{
    private const string ListName = "files.txt";
    private const string AppExe = "SluPlayer.exe";
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(8); // the first video comes first

    private static string Repo { get; } = ReleaseSource();
    private static readonly string ProfileRoot = Path.Combine(AppPaths.LocalDir, "update");
    // Next to the app unless both are in the user's profile: a move is only instant on the same drive, and files keep
    // the access rights of the folder they were written to.
    private static readonly string Root = AppPaths.AppDir.StartsWith(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\", StringComparison.OrdinalIgnoreCase)
        ? ProfileRoot : Path.Combine(AppPaths.AppDir, "update.new");
    private static string ReadyFile => Path.Combine(Root, "ready.txt"); // version + the folder it is for
    private static string FailedFile => Path.Combine(Root, "failed.txt"); // a version whose files did not verify
    private static string OldDir => Path.Combine(AppPaths.AppDir, "update.old");

    public static string CurrentVersion { get; } = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>The version that is installed when the app exits, or null.</summary>
    public static string? ReadyVersion { get; private set; }

    /// <summary>Any thread: <see cref="ReadyVersion"/> was set.</summary>
    public static event Action? Ready;

    private static string ReleaseSource()
    {
#if DEBUG || UPDATE_TEST
        if (Environment.GetEnvironmentVariable("SLUPLAYER_UPDATE_TEST") is { Length: > 0 } test) return test; // local test server
#endif
        return "https://github.com/sssslu/sluplayer";
    }

    // =====================================================================
    // Check + download
    // =====================================================================

    /// <summary>Call once at startup; returns at once. <paramref name="updated"/> runs when this start is the first of a new version.</summary>
    /// <param name="atOnce">The app could not start: there is not much time.</param>
    public static void Start(bool enabled, Action updated, bool atOnce = false)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (Directory.Exists(OldDir))
                {
                    // The replaced files are in it (a version that was only tried leaves none). With a version still waiting,
                    // the install was interrupted half way: the next exit finishes it.
                    if (ReadReady() == null && Directory.EnumerateFiles(OldDir).Any())
                    {
                        Log.Info("updated to " + CurrentVersion);
                        updated();
                    }
                    await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false); // the previous process may still be closing
                    TryDeleteDir(OldDir);
                    // Where 1.5.0 put this update. Another copy of SluPlayer can have one of its own there.
                    if (Root != ProfileRoot && !File.Exists(Path.Combine(ProfileRoot, "ready.txt"))) TryDeleteDir(ProfileRoot);
                }
                if (!enabled) TryDeleteDir(Root);
                if (!enabled || !File.Exists(Path.Combine(AppPaths.AppDir, ListName))) return;
                if (!atOnce) await Task.Delay(StartDelay).ConfigureAwait(false);
                await CheckAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Offline, a release without files.txt, no room on the disk...: the next start tries again.
                Log.Warn("update check failed: " + ex.Message);
            }
        });
    }

    private sealed record ListedFile(string Path, long Size, string Sha256);

    private static async Task CheckAsync()
    {
        using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20) }) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SluPlayer/" + CurrentVersion);
        var latest = await LatestVersionAsync().ConfigureAwait(false);
        if (latest == null) return; // GitHub has trouble: a finished or half-finished download stays
        if (YtDlpUpdater.CompareVersions(latest, CurrentVersion) <= 0)
        {
            TryDeleteDir(Root);
            return;
        }
        var stage = Path.Combine(Root, latest);
        if (ReadReady() == latest)
        {
            SetReady(latest);
            return;
        }
        // Files that do not verify would be downloaded again at every start.
        if (File.Exists(FailedFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(FailedFile) < TimeSpan.FromDays(1)
            && File.ReadAllText(FailedFile) == latest) return;
        Log.Info($"update: {latest} is available (this is {CurrentVersion})");
        if (Directory.Exists(Root))
            foreach (var other in Directory.EnumerateDirectories(Root).Where(d => !string.Equals(d, stage, StringComparison.OrdinalIgnoreCase)))
                TryDeleteDir(other);

        var assets = $"{Repo}/releases/download/v{latest}/SluPlayer-{latest}-";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var listText = await http.GetStringAsync(assets + ListName, limit.Token).ConfigureAwait(false);
        var wanted = ParseList(listText);
        var installed = InstalledList().ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        // Changed, new, or damaged here. The installed list saves hashing half a gigabyte.
        bool IsNeeded(ListedFile f)
        {
            // The program always: an install that was interrupted may have listed it already, and two versions of it can
            // have the same size.
            if (IsApp(f.Path) || !installed.TryGetValue(f.Path, out var i)) return true;
            var here = new FileInfo(Path.Combine(AppPaths.AppDir, f.Path));
            // A tool that is gone was removed by an antivirus program or to save space: it would go again.
            if (!here.Exists) return ToolOf(f.Path) == null;
            return i.Sha256 != f.Sha256 || here.Length != f.Size;
        }
        var changed = wanted.Where(IsNeeded).ToList();

        var zip = assets + "win-x64.zip";
        var entries = await ReadDirectoryAsync(http, zip).ConfigureAwait(false);
        var fetch = changed.Select(f => (File: f, Entry: entries.GetValueOrDefault("SluPlayer/" + f.Path.Replace('\\', '/')),
            Target: Path.Combine(stage, "files", f.Path))).ToList();
        if (fetch.FirstOrDefault(x => x.Entry?.Size != x.File.Size) is { File: { } missing })
            throw new InvalidDataException("not in the release zip: " + missing.Path);
        Directory.CreateDirectory(stage);
        long space = fetch.Where(x => !File.Exists(x.Target)).Sum(x => x.Entry!.Space + x.File.Size);
        if (FreeSpace(stage) is { } free && free < space + MinFreeSpace)
        {
            Log.Info($"update: not enough free space ({free >> 20} MB)");
            TryDeleteDir(stage);
            return;
        }
        var sw = Stopwatch.StartNew();
        var blocked = new HashSet<string>();
        try
        {
            foreach (var (f, e, target) in fetch)
            {
                var tool = ToolOf(f.Path);
                if (tool != null && blocked.Contains(tool)) continue;
                try { await FetchAsync(http, zip, e!, f, target).ConfigureAwait(false); }
                // A tool this PC does not want must not keep the rest of the update away (InstallAtExit leaves it out).
                catch (Exception ex) when (tool != null && IsBlocked(ex))
                {
                    Log.Warn($"update: {f.Path} is blocked on this PC: {ex.Message}");
                    blocked.Add(tool);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException || IsBlocked(ex))
        {
            await File.WriteAllTextAsync(FailedFile, latest).ConfigureAwait(false);
            throw;
        }
        var removed = installed.Keys.Except(wanted.Select(f => f.Path), StringComparer.OrdinalIgnoreCase).ToList();
        static string Lines(IEnumerable<string> lines) => string.Concat(lines.Select(l => l + "\r\n"));
        SettingsService.WriteAtomic(Path.Combine(stage, "changed.txt"), Lines(changed.Select(f => f.Path)));
        SettingsService.WriteAtomic(Path.Combine(stage, "removed.txt"), Lines(removed));
        SettingsService.WriteAtomic(Path.Combine(stage, ListName), listText);
        SettingsService.WriteAtomic(ReadyFile, Lines([latest, AppPaths.AppDir]));
        Log.Info($"update: {latest} is ready ({changed.Count} file(s), {fetch.Sum(x => x.Entry!.Packed) / 1048576.0:0.0} MB in {sw.Elapsed.TotalSeconds:0} s); it goes in at exit");
        SetReady(latest);
    }

    private const long MinFreeSpace = 500L << 20; // stays free on the drive

    private static long? FreeSpace(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(dir)!).AvailableFreeSpace; }
        catch { return null; } // a network folder
    }

    private static bool IsApp(string path) => path.Equals(AppExe, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The folder of a bundled tool (yt-dlp, FFmpeg...; the frame generation runtime), null for the app's own files. An
    /// antivirus program may not like one of its files: a tool is updated as a whole or stays as it is.
    /// </summary>
    private static string? ToolOf(string path) => Tools.FirstOrDefault(t => path.StartsWith(t + "\\", StringComparison.OrdinalIgnoreCase));

    private static readonly string[] Tools = ["tools", "framegen"];

    /// <summary>An antivirus program took the file away, or does not let anyone near it.</summary>
    private static bool IsBlocked(Exception ex) => ex is FileNotFoundException or UnauthorizedAccessException
        || (ex.HResult & 0xFFFF) is 225 or 226; // ERROR_VIRUS_INFECTED, ERROR_VIRUS_DELETED

    private static void SetReady(string version)
    {
        ReadyVersion = version;
        Ready?.Invoke();
    }

    [GeneratedRegex(@"/releases/tag/v(\d+\.\d+\.\d+)$")]
    private static partial Regex TagRegex();

    private static async Task<string?> LatestVersionAsync()
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        var url = new Uri(Repo + "/releases/latest");
        for (int hops = 0; hops < 4; hops++) // one, unless the repository was renamed: then the first leads to its new name
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await http.SendAsync(request).ConfigureAwait(false);
            if (response.Headers.Location is not { } to) return null;
            if (TagRegex().Match(to.ToString()) is { Success: true } m) return m.Groups[1].Value;
            url = new Uri(url, to);
        }
        return null;
    }

    /// <summary>"sha256 size path" lines, as build\publish.ps1 writes them. Paths outside the folder are refused.</summary>
    private static List<ListedFile> ParseList(string text)
    {
        var list = new List<ListedFile>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split(' ', 3);
            if (p.Length != 3 || p[0].Length != 64 || !long.TryParse(p[1], out var size)) throw new InvalidDataException("bad line in " + ListName);
            var path = p[2].Replace('/', '\\');
            if (Path.IsPathRooted(path) || path.Contains(':') || path.Split('\\').Any(s => s is "" or "." or ".."))
                throw new InvalidDataException("bad path in " + ListName);
            list.Add(new ListedFile(path, size, p[0].ToLowerInvariant()));
        }
        if (!list.Any(f => f.Path.Equals(AppExe, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException(ListName + " is incomplete");
        return list;
    }

    /// <summary>What is installed here. Empty if the list is damaged: everything counts as changed then, which repairs it.</summary>
    private static List<ListedFile> InstalledList()
    {
        try { return ParseList(File.ReadAllText(Path.Combine(AppPaths.AppDir, ListName))); }
        catch (InvalidDataException ex)
        {
            Log.Warn("update: the list of installed files is damaged: " + ex.Message);
            return [];
        }
    }

    // ---- the release zip, read in pieces ---------------------------------------------------------

    /// <param name="Offset">Of the local header.</param>
    /// <param name="Space">From there to the next entry (header + data).</param>
    private sealed record ZipEntry(long Offset, long Space, long Packed, long Size, ushort Method);

    private static async Task<HttpResponseMessage> GetRangeAsync(HttpClient http, string url, RangeHeaderValue range, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = range;
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.PartialContent) return response;
        response.Dispose();
        throw new HttpRequestException($"range request answered with {(int)response.StatusCode}");
    }

    /// <summary>The zip's table of contents, which stands at its end.</summary>
    private static async Task<Dictionary<string, ZipEntry>> ReadDirectoryAsync(HttpClient http, string url)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        // The size first: not every server knows "the last n bytes".
        long total;
        using (var probe = await GetRangeAsync(http, url, new RangeHeaderValue(0, 0), limit.Token).ConfigureAwait(false))
            total = probe.Content.Headers.ContentRange?.Length ?? throw new InvalidDataException("no zip size");
        using var response = await GetRangeAsync(http, url, new RangeHeaderValue(Math.Max(0, total - 128 * 1024), total - 1), limit.Token).ConfigureAwait(false);
        var tail = await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
        long tailStart = total - tail.Length;

        static ushort U16(byte[] b, long at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan((int)at, 2));
        static uint U32(byte[] b, long at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan((int)at, 4));

        int end = tail.Length - 22;
        while (end >= 0 && U32(tail, end) != 0x06054b50) end--;
        if (end < 0) throw new InvalidDataException("no zip directory");
        long directory = U32(tail, end + 16);
        long at = directory - tailStart;
        if (at < 0) throw new InvalidDataException("zip directory too large");
        var raw = new List<(string Name, long Offset, long Packed, long Size, ushort Method)>();
        for (int n = U16(tail, end + 10); n > 0; n--)
        {
            if (U32(tail, at) != 0x02014b50) throw new InvalidDataException("bad zip directory");
            int name = U16(tail, at + 28);
            raw.Add((Encoding.UTF8.GetString(tail, (int)at + 46, name), U32(tail, at + 42), U32(tail, at + 20), U32(tail, at + 24), U16(tail, at + 10)));
            at += 46 + name + U16(tail, at + 30) + U16(tail, at + 32);
        }
        var result = new Dictionary<string, ZipEntry>(StringComparer.OrdinalIgnoreCase);
        var sorted = raw.OrderBy(e => e.Offset).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            var e = sorted[i];
            result[e.Name] = new ZipEntry(e.Offset, (i + 1 < sorted.Count ? sorted[i + 1].Offset : directory) - e.Offset, e.Packed, e.Size, e.Method);
        }
        return result;
    }

    /// <summary>Downloads one file (continuing an earlier try), unpacks and verifies it.</summary>
    private static async Task FetchAsync(HttpClient http, string url, ZipEntry e, ListedFile file, string target)
    {
        if (File.Exists(target)) return; // verified by an earlier run: files only get their name afterwards
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        await using (var dst = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, useAsync: true))
        {
            if (dst.Length > e.Space) dst.SetLength(0);
            if (dst.Length < e.Space)
            {
                dst.Position = dst.Length;
                using var response = await GetRangeAsync(http, url, new RangeHeaderValue(e.Offset + dst.Length, e.Offset + e.Space - 1), default).ConfigureAwait(false);
                await using var src = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var buffer = new byte[1 << 16];
                while (true)
                {
                    using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // a dead connection, not a slow one
                    int n = await src.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    await dst.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                }
                if (dst.Length != e.Space) throw new IOException("download ended early: " + file.Path);
            }

            try { await UnpackAsync(dst, e, file, target + ".new").ConfigureAwait(false); }
            catch (InvalidDataException)
            {
                dst.SetLength(0); // start over next time
                throw;
            }
            File.Move(target + ".new", target);
        }
        File.Delete(part);
    }

    private static async Task UnpackAsync(FileStream packed, ZipEntry e, ListedFile file, string to)
    {
        // Local header: 30 bytes, then the name and an extra field.
        var head = new byte[30];
        packed.Position = 0;
        await packed.ReadExactlyAsync(head).ConfigureAwait(false);
        packed.Position = 30 + BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(28));
        Stream data = e.Method switch
        {
            0 => packed,
            8 => new DeflateStream(packed, CompressionMode.Decompress, leaveOpen: true),
            _ => throw new InvalidDataException("zip method " + e.Method),
        };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var output = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            var buffer = new byte[1 << 16];
            long left = file.Size;
            int n;
            while (left > 0 && (n = await data.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left))).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, n);
                await output.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                left -= n;
            }
            output.Flush(flushToDisk: true); // before it gets its name: a power cut could leave it empty otherwise
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 mismatch: " + file.Path);
    }

    // =====================================================================
    // Install at exit
    // =====================================================================

    /// <summary>The staged version for this folder, or null.</summary>
    private static string? ReadReady()
    {
        try
        {
            var lines = File.ReadAllLines(ReadyFile);
            return lines.Length >= 2 && string.Equals(lines[1], AppPaths.AppDir, StringComparison.OrdinalIgnoreCase)
                   && File.Exists(Path.Combine(Root, lines[0], ListName)) ? lines[0] : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Last thing before the process ends: puts a downloaded version in place. When it did, the process is ended here
    /// instead of returning: .NET loads its parts from SluPlayer.exe by path, which is another file from now on.
    /// </summary>
    /// <param name="sessionEnding">Windows shuts down: it can end this process between two files.</param>
    /// <param name="beforeEnd">Runs right before that.</param>
    public static void InstallAtExit(Func<bool> sessionEnding, Action beforeEnd)
    {
        if (sessionEnding() || ReadReady() is not { } version || YtDlpUpdater.CompareVersions(version, CurrentVersion) <= 0 || !IsAlone()) return;
        var stage = Path.Combine(Root, version);
        var files = Path.Combine(stage, "files");
        List<ListedFile> list = [], changed = [];
        string[] removed = [];
        var undo = new Stack<Action>();
        int moved = 0;
        try
        {
            list = ParseList(File.ReadAllText(Path.Combine(stage, ListName)));
            var paths = File.ReadAllLines(Path.Combine(stage, "changed.txt")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            changed = list.Where(f => paths.Contains(f.Path)).ToList();
            removed = File.ReadAllLines(Path.Combine(stage, "removed.txt"));
            TryDeleteDir(OldDir);
            Directory.CreateDirectory(OldDir);
            if (!IsComplete(null))
            {
                GiveUp("is incomplete (antivirus?)");
                return;
            }
            bool runs = Runs(list, files);
            // That took a moment. (The end of the session also ends the trial, which then says nothing.)
            if (sessionEnding() || !IsAlone()) return;
            if (!runs)
            {
                GiveUp("does not start on this PC");
                return;
            }
            foreach (var tool in Tools)
            {
                int before = undo.Count;
                try
                {
                    if (!IsComplete(tool)) throw new FileNotFoundException("a file is missing (antivirus?)");
                    Swap(tool);
                }
                catch (Exception ex)
                {
                    Log.Warn($"update: {tool} stays as it is: {ex.Message}");
                    Undo(before);
                    list = [.. list.Where(f => ToolOf(f.Path) != tool), .. InstalledList().Where(f => ToolOf(f.Path) == tool)];
                }
            }
            Swap(null);
            UpdateInstallInfo(version, list, undo);
            // The program itself comes last: until then the old one still starts, and finishes the job at its next exit.
            Replace(AppExe);
            Log.Info($"update: {version} installed ({moved} file(s) replaced)");
        }
        catch (Exception ex)
        {
            Log.Warn("update: installing failed, undoing it: " + ex.Message);
            if (Undo(0)) TryDeleteDir(OldDir);
            return;
        }
        TryDeleteDir(Root); // left behind, it is ignored: its version is not newer any more
        Log.Flush();
        beforeEnd();
        TerminateProcess(Process.GetCurrentProcess().Handle, 0);

        // The changed files of a tool (null: the app) are staged, or already in place from an install that was
        // interrupted. Some time has passed since they were verified.
        bool IsComplete(string? tool)
        {
            bool complete = true;
            foreach (var f in changed.Where(f => ToolOf(f.Path) == tool)) complete &= IsThere(f);
            return complete;
        }

        bool IsThere(ListedFile f)
        {
            var staged = new FileInfo(Path.Combine(files, f.Path));
            if (staged.Exists && staged.Length == f.Size) return true;
            if (staged.Exists) staged.Delete(); // damaged: fetched again
            var here = new FileInfo(Path.Combine(AppPaths.AppDir, f.Path));
            if (!here.Exists || here.Length != f.Size) return false;
            using var data = here.OpenRead();
            return Convert.ToHexString(SHA256.HashData(data)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);
        }

        // Its changed files take their places, except the program itself.
        void Swap(string? tool)
        {
            foreach (var path in removed.Where(p => ToolOf(p) == tool)) SetAside(path);
            foreach (var path in changed.Select(f => f.Path).Where(p => ToolOf(p) == tool && !IsApp(p)))
                if (File.Exists(Path.Combine(files, path))) Replace(path); // else: in place
        }

        void Replace(string path)
        {
            SetAside(path);
            var from = Path.Combine(files, path);
            var to = Path.Combine(AppPaths.AppDir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Retry(() => File.Move(from, to));
            undo.Push(() => File.Move(to, from));
        }

        void SetAside(string relative)
        {
            var path = Path.Combine(AppPaths.AppDir, relative);
            if (!File.Exists(path)) return;
            var aside = Path.Combine(OldDir, (++moved).ToString());
            Retry(() => File.Move(path, aside)); // allowed for running programs and loaded DLLs, unlike deleting them
            undo.Push(() => File.Move(aside, path));
        }

        bool Undo(int downTo)
        {
            bool undone = true;
            while (undo.Count > downTo)
            {
                var step = undo.Pop();
                try { Retry(step); }
                catch (Exception ex)
                {
                    Log.Error("update: undo step failed", ex);
                    undone = false;
                }
            }
            return undone;
        }

        // What was downloaded stays: only what is missing is fetched again.
        void GiveUp(string why)
        {
            Log.Warn($"update: {version} {why}; not again before tomorrow");
            try { File.WriteAllText(FailedFile, version); } catch { }
            TryDelete(ReadyFile);
            TryDeleteDir(OldDir);
        }
    }

    /// <summary>A virus scanner or a backup can hold a file for a moment.</summary>
    private static void Retry(Action step)
    {
        for (int tries = 1; ; tries++)
        {
            try
            {
                step();
                return;
            }
            catch (Exception ex) when (tries < 20 && ex is IOException or UnauthorizedAccessException && ex is not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(100);
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    /// <summary>The new file list, and what the setup program and "installed apps" know about this installation.</summary>
    private static void UpdateInstallInfo(string version, List<ListedFile> list, Stack<Action> undo)
    {
        void Write(string path, string text)
        {
            var before = File.Exists(path) ? File.ReadAllText(path) : null;
            undo.Push(() => { if (before != null) SettingsService.WriteAtomic(path, before); else File.Delete(path); });
            SettingsService.WriteAtomic(path, text);
        }

        var installedList = Path.Combine(AppPaths.AppDir, ListName);
        var manifest = Path.Combine(AppPaths.AppDir, "install.manifest"); // see build\installer\Installer.cs
        if (File.Exists(manifest))
        {
            var old = InstalledList().Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lines = File.ReadAllLines(manifest)
                .Where(l => !l.StartsWith("file=", StringComparison.Ordinal) || !old.Contains(l[5..]))
                .Select(l => l.StartsWith("version=", StringComparison.Ordinal) ? "version=" + version : l)
                .Concat(list.Select(f => "file=" + f.Path));
            var key = File.ReadLines(manifest).FirstOrDefault(l => l.StartsWith("regkey=", StringComparison.Ordinal))?[7..];
            Write(manifest, string.Join("\r\n", lines) + "\r\n");
            if (key?.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase) == true)
            {
                using var reg = Registry.CurrentUser.OpenSubKey(key, writable: true);
                if (reg?.GetValue("InstallLocation") is string where && reg.GetValue("DisplayVersion") is string shown
                    && string.Equals(where.TrimEnd('\\'), AppPaths.AppDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    reg.SetValue("DisplayVersion", version);
                    undo.Push(() => { using var k = Registry.CurrentUser.OpenSubKey(key, writable: true); k?.SetValue("DisplayVersion", shown); });
                }
            }
        }
        Write(installedList, string.Concat(list.Select(f => $"{f.Sha256} {f.Size} {f.Path.Replace('\\', '/')}\n")));
    }

    /// <summary>
    /// No other process of this program. One that only hands its files over ends in a moment. A restart waits for this
    /// process instead and has loaded the old file, so the next exit installs.
    /// </summary>
    private static bool IsAlone()
    {
        for (int i = 0; OthersRunning(); i++)
        {
            if (i == 15)
            {
                Log.Info("update: another SluPlayer is running; installing at the next exit");
                return false;
            }
            Thread.Sleep(100);
        }
        return true;
    }

    /// <summary>Another process runs from this folder's SluPlayer.exe.</summary>
    private static bool OthersRunning()
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppExe)))
        {
            using (p)
            {
                if (p.Id == Environment.ProcessId) continue;
                try
                {
                    if (string.Equals(p.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { return true; } // can't tell
            }
        }
        return false;
    }

    /// <summary>The argument <see cref="Starts"/> uses: load everything a start needs, then exit with 0.</summary>
    public const string CheckArgument = "--check";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string link, string file, nint security);

    /// <summary>
    /// The new version runs on this PC (it may be blocked, or need a newer Windows). Nothing could repair that later: the
    /// old version is gone then. Tried in a folder of its own with links to the files it will have, so that the
    /// installation stays whole until then.
    /// </summary>
    private static bool Runs(List<ListedFile> list, string files)
    {
        var trial = Path.Combine(OldDir, "trial");
        foreach (var path in list.Select(f => f.Path).Where(p => ToolOf(p) == null && !p.StartsWith(@"licenses\", StringComparison.OrdinalIgnoreCase)))
        {
            var staged = Path.Combine(files, path);
            var link = Path.Combine(trial, path);
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            // Drives without links (USB sticks): it goes in untried.
            if (!CreateHardLink(link, File.Exists(staged) ? staged : Path.Combine(AppPaths.AppDir, path), 0)) return true;
        }
        bool runs = Starts(Path.Combine(trial, AppExe));
        TryDeleteDir(trial);
        return runs;
    }

    private static bool Starts(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe) { ArgumentList = { CheckArgument }, UseShellExecute = false, CreateNoWindow = true });
            if (p == null) return false;
            if (p.WaitForExit(30_000)) return p.ExitCode == 0;
            p.Kill();
        }
        catch (System.ComponentModel.Win32Exception ex) { Log.Warn("update: " + ex.Message); } // Windows refuses it
        return false;
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch { }
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) { Log.Debug($"update: could not delete {dir}: {ex.Message}"); }
    }
}
