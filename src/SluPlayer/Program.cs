using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Interop;
using System.Windows.Media;
using SluPlayer.Core.Player;
using SluPlayer.Services;
using SluPlayer.Services.Settings;

namespace SluPlayer;

/// <summary>
/// Entry point. What needs no window comes before WPF is loaded: opening a file while SluPlayer runs starts a second
/// process that only passes the file on, and WPF would more than double the time that takes. The slow parts of a real
/// start then run side by side (<see cref="Warmup"/>, settings) while the UI thread builds the window.
/// </summary>
internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // An update tries the new version before it gives the old one up (AppUpdater).
        if (args is [AppUpdater.CheckArgument]) return CheckParts();

        AppPaths.EnsureCreated();
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            Log.Error("fatal unhandled exception", ex.ExceptionObject as Exception);
            Log.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            Log.Error("unobserved task exception", ex.Exception);
            ex.SetObserved();
        };

        // Setup runs "SluPlayer.exe --register-file-types" after installing: write the associations and exit (no window).
        if (args.Contains("--register-file-types", StringComparer.OrdinalIgnoreCase))
        {
            try { FileAssociations.ForCurrentUser().Register(); }
            catch (Exception ex)
            {
                Log.Error("file type registration failed", ex);
                Log.Flush();
                return 1;
            }
            return 0;
        }

        // Restart: wait for the previous process to release the single-instance mutex.
        var restartArg = args.FirstOrDefault(a => a.StartsWith("--restart-wait=", StringComparison.OrdinalIgnoreCase));
        if (restartArg != null && int.TryParse(restartArg["--restart-wait=".Length..], out var oldPid))
        {
            try { System.Diagnostics.Process.GetProcessById(oldPid).WaitForExit(15000); } catch { }
        }

        var single = new SingleInstance();
        bool first = single.TryAcquire();
        // The running instance has its own working directory: send absolute paths. Log and settings are not touched.
        if (!first && single.Forward(args.Select(AbsoluteArg).ToArray())) return 0;

        FrameGenRuntime.Register(); // before libmpv is loaded
        var data = Task.Run(() =>
        {
            SettingsService.Load();
            HistoryService.Load();
        });
        Warmup.Start(data, opensFile: args.Any(a => !a.StartsWith("--", StringComparison.Ordinal)));
        if (first)
        {
            single.StartServer();
        }
        else
        {
            single.Dispose();
            single = null;
        }
        Log.Info($"SluPlayer {typeof(Program).Assembly.GetName().Version} starting; args: {string.Join(" | ", args)}");
        return RunApp(single, data);
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // keeps WPF out of Main
    private static int RunApp(SingleInstance? single, Task data)
    {
        // The interface is small and mostly still, and mpv draws the video itself: WPF's software renderer is as smooth
        // here (measured up to a full 1440p window) and spares every start a Direct3D 9 device and its memory.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new App { Single = single, Data = data };
        app.InitializeComponent();
        return app.Run();
    }

    /// <summary>WPF and libmpv load on this PC.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CheckParts()
    {
        try
        {
            new App().InitializeComponent();
            _ = RenderCapability.Tier;
            return Core.Mpv.MpvClient.ApiVersion != 0 ? 0 : 1;
        }
        catch { return 2; }
    }

    private static string AbsoluteArg(string arg)
    {
        if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith("--", StringComparison.Ordinal))
            return arg;
        try
        {
            var trimmed = arg.Trim().Trim('"');
            if (Path.IsPathFullyQualified(trimmed)) return trimmed;
            // Any URI (http, file:///, ftp, dvd, …) is sent as is: the running instance and mpv resolve it, while
            // Path.GetFullPath would turn it into "<cwd>\file:\…". A path never has a scheme before "://".
            return UriScheme().IsMatch(trimmed) ? trimmed : Path.GetFullPath(trimmed);
        }
        catch { return arg; }
    }

    /// <summary>"scheme://" as mpv recognises URLs (RFC 3986 scheme; one letter would be a drive).</summary>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]+://")]
    private static partial Regex UriScheme();
}
