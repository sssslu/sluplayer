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
    private static string Root => Path.Combine(AppPaths.LocalDir, "update");
    private static string ReadyFile => Path.Combine(Root, "ready.txt"); // version + the folder it is for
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
    public static void Start(bool enabled, Action updated)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (Directory.Exists(OldDir))
                {
                    if (ReadReady() == null) // else: interrupted half way, the next exit finishes it
                    {
                        Log.Info("updated to " + CurrentVersion);
                        updated();
                    }
                    await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false); // the previous process may still be closing
                    TryDeleteDir(OldDir);
                }
                if (!enabled || !File.Exists(Path.Combine(AppPaths.AppDir, ListName))) return;
                await Task.Delay(StartDelay).ConfigureAwait(false);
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
        if (latest == null || YtDlpUpdater.CompareVersions(latest, CurrentVersion) <= 0)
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
        Log.Info($"update: {latest} is available (this is {CurrentVersion})");
        if (Directory.Exists(Root))
            foreach (var other in Directory.EnumerateDirectories(Root).Where(d => !string.Equals(d, stage, StringComparison.OrdinalIgnoreCase)))
                TryDeleteDir(other);

        var assets = $"{Repo}/releases/download/v{latest}/SluPlayer-{latest}-";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var listText = await http.GetStringAsync(assets + ListName, limit.Token).ConfigureAwait(false);
        var wanted = ParseList(listText);
        var installed = ParseList(await File.ReadAllTextAsync(Path.Combine(AppPaths.AppDir, ListName)).ConfigureAwait(false))
            .ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        // Changed, new, or damaged here. The installed list saves hashing half a gigabyte.
        var changed = wanted.Where(f => !installed.TryGetValue(f.Path, out var i) || i.Sha256 != f.Sha256
                                        || new FileInfo(Path.Combine(AppPaths.AppDir, f.Path)) is not { Exists: true } d || d.Length != f.Size).ToList();

        var zip = assets + "win-x64.zip";
        var entries = await ReadDirectoryAsync(http, zip).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        foreach (var f in changed)
        {
            if (!entries.TryGetValue("SluPlayer/" + f.Path.Replace('\\', '/'), out var e) || e.Size != f.Size)
                throw new InvalidDataException("not in the release zip: " + f.Path);
            await FetchAsync(http, zip, e, f, Path.Combine(stage, "files", f.Path)).ConfigureAwait(false);
        }
        var removed = installed.Keys.Except(wanted.Select(f => f.Path), StringComparer.OrdinalIgnoreCase).ToList();
        Directory.CreateDirectory(stage);
        await File.WriteAllLinesAsync(Path.Combine(stage, "removed.txt"), removed).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(stage, ListName), listText).ConfigureAwait(false);
        await File.WriteAllLinesAsync(ReadyFile, [latest, AppPaths.AppDir]).ConfigureAwait(false);
        Log.Info($"update: {latest} is ready ({changed.Count} file(s), {changed.Sum(f => entries["SluPlayer/" + f.Path.Replace('\\', '/')].Packed) / 1048576.0:0.0} MB in {sw.Elapsed.TotalSeconds:0} s); it goes in at exit");
        SetReady(latest);
    }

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
        using var request = new HttpRequestMessage(HttpMethod.Head, Repo + "/releases/latest");
        using var response = await http.SendAsync(request).ConfigureAwait(false);
        return response.Headers.Location is { } to && TagRegex().Match(to.ToString()) is { Success: true } m ? m.Groups[1].Value : null;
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

            // Local header: 30 bytes, then the name and an extra field.
            var head = new byte[30];
            dst.Position = 0;
            await dst.ReadExactlyAsync(head).ConfigureAwait(false);
            dst.Position = 30 + BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(28));
            await using Stream data = e.Method switch
            {
                0 => dst,
                8 => new DeflateStream(dst, CompressionMode.Decompress, leaveOpen: true),
                _ => throw new InvalidDataException("zip method " + e.Method),
            };
            var ready = target + ".new";
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(ready, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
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
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                dst.SetLength(0); // start over next time
                File.Delete(ready);
                throw new InvalidDataException("SHA-256 mismatch: " + file.Path);
            }
            File.Move(ready, target);
        }
        File.Delete(part);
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
    public static void InstallAtExit()
    {
        if (ReadReady() is not { } version || YtDlpUpdater.CompareVersions(version, CurrentVersion) <= 0) return;
        // Another process of this program: one that only handed its files over ends in a moment. A restart waits for this
        // process instead and has loaded the old file, so the next exit installs.
        for (int i = 0; OthersRunning(); i++)
        {
            if (i == 15)
            {
                Log.Info("update: another SluPlayer is running; installing at the next exit");
                return;
            }
            Thread.Sleep(100);
        }
        var stage = Path.Combine(Root, version);
        var files = Path.Combine(stage, "files");
        var undo = new Stack<Action>();
        int moved = 0;
        try
        {
            TryDeleteDir(OldDir);
            Directory.CreateDirectory(OldDir);
            var removed = File.ReadAllLines(Path.Combine(stage, "removed.txt"));
            var staged = Directory.Exists(files) ? Directory.GetFiles(files, "*", SearchOption.AllDirectories) : [];
            // The program itself comes last: until then the old one still starts, and finishes the job at its next exit.
            var plan = staged.Select(f => Path.GetRelativePath(files, f)).Where(r => !r.EndsWith(".part", StringComparison.Ordinal) && !r.EndsWith(".new", StringComparison.Ordinal))
                .OrderBy(r => r.Equals(AppExe, StringComparison.OrdinalIgnoreCase)).ToList();
            UpdateInstallInfo(version, File.ReadAllText(Path.Combine(stage, ListName)), undo);
            foreach (var r in removed) SetAside(r);
            foreach (var r in plan)
            {
                SetAside(r);
                var from = Path.Combine(files, r);
                var to = Path.Combine(AppPaths.AppDir, r);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
                undo.Push(() => File.Move(to, from));
            }
            Log.Info($"update: {version} installed ({plan.Count} file(s))");
            File.Delete(ReadyFile);
        }
        catch (Exception ex)
        {
            Log.Warn("update: installing failed, undoing it: " + ex.Message);
            while (undo.TryPop(out var step))
            {
                try { step(); } catch (Exception e) { Log.Error("update: undo step failed", e); }
            }
            TryDeleteDir(OldDir);
            return;
        }
        Log.Flush();
        TerminateProcess(Process.GetCurrentProcess().Handle, 0);

        void SetAside(string relative)
        {
            var path = Path.Combine(AppPaths.AppDir, relative);
            if (!File.Exists(path)) return;
            var aside = Path.Combine(OldDir, (++moved).ToString());
            File.Move(path, aside); // allowed for running programs and loaded DLLs, unlike deleting them
            undo.Push(() => File.Move(aside, path));
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    /// <summary>The new file list, and what the setup program and "installed apps" know about this installation.</summary>
    private static void UpdateInstallInfo(string version, string list, Stack<Action> undo)
    {
        void Write(string path, string text)
        {
            var before = File.Exists(path) ? File.ReadAllText(path) : null;
            File.WriteAllText(path, text, new UTF8Encoding(false));
            undo.Push(() => { if (before != null) File.WriteAllText(path, before, new UTF8Encoding(false)); else File.Delete(path); });
        }

        var installedList = Path.Combine(AppPaths.AppDir, ListName);
        var manifest = Path.Combine(AppPaths.AppDir, "install.manifest"); // see build\installer\Installer.cs
        if (File.Exists(manifest))
        {
            var old = ParseList(File.ReadAllText(installedList)).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lines = File.ReadAllLines(manifest)
                .Where(l => !l.StartsWith("file=", StringComparison.Ordinal) || !old.Contains(l[5..]))
                .Select(l => l.StartsWith("version=", StringComparison.Ordinal) ? "version=" + version : l)
                .Concat(ParseList(list).Select(f => "file=" + f.Path));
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
        Write(installedList, list);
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

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) { Log.Debug($"update: could not delete {dir}: {ex.Message}"); }
    }
}
