using System.Windows.Media;
using System.Windows.Threading;
using SluPlayer.Core;
using SluPlayer.Core.Mpv;
using SluPlayer.Core.Player;
using SluPlayer.Services;
using SluPlayer.Services.Settings;

namespace SluPlayer;

/// <summary>
/// The slow parts of a start that do not depend on each other, on their own threads while the UI thread builds the
/// window. Nothing here is required: whatever is not ready (or failed) is simply done when it is first needed.
/// </summary>
internal static class Warmup
{
    private static readonly ManualResetEventSlim RenderingReady = new();

    /// <param name="data">Loads the settings.</param>
    /// <param name="opensFile">A file is about to be played.</param>
    public static void Start(Task data, bool opensFile)
    {
        var rendering = new Thread(Rendering.Connect) { IsBackground = true, Name = "warmup-rendering" };
        rendering.SetApartmentState(ApartmentState.STA);
        rendering.Start();
        new Thread(() => LoadEngine(data, opensFile)) { IsBackground = true, Name = "warmup-engine" }.Start();
        if (opensFile) data.ContinueWith(_ => StartFrameGen(), TaskScheduler.Default);
    }

    /// <summary>The UI thread has its own connection to WPF's render thread now.</summary>
    public static void End() => Rendering.Disconnect();

    /// <summary>
    /// The first thread that uses WPF visuals waits until WPF's render thread has gone through the displays and loaded
    /// the graphics driver (0.1 s and more). This thread does that waiting. It keeps its connection until the UI thread
    /// has one: the render thread would shut down with the last.
    /// </summary>
    private static class Rendering // a class of its own: its field would load WPF on the thread that calls Start
    {
        private static volatile Dispatcher? s_dispatcher;

        public static void Connect()
        {
            try
            {
                s_dispatcher = Dispatcher.CurrentDispatcher;
                try { _ = RenderCapability.Tier; }
                finally { RenderingReady.Set(); }
                Dispatcher.Run();
            }
            catch (Exception ex) { Log.Warn("render warm-up failed: " + ex.Message); }
        }

        public static void Disconnect() => s_dispatcher?.BeginInvokeShutdown(DispatcherPriority.Normal);
    }

    /// <summary>Loads libmpv and the Direct3D 11 driver of the graphics card it is going to use, with its upscaler if that is on.</summary>
    private static void LoadEngine(Task data, bool opensFile)
    {
        try
        {
            _ = GpuInfo.PreferredAdapterName;
            _ = MpvClient.ApiVersion;
            // After WPF's render thread: drivers load one at a time, and the window comes first.
            RenderingReady.Wait(1000);
            nint device = GpuInfo.CreateDevice();
            if (device == 0) return;
            data.Wait();
            var objects = opensFile && SettingsService.Current.Upscale && GpuInfo.HasRtx ? GpuInfo.StartSuperResolution(device) : [];
            // Windows unloads the driver with its last device: hold this one until mpv has made its own.
            Thread.Sleep(5000);
            foreach (var o in objects) GpuInfo.Release(o);
            GpuInfo.Release(device);
        }
        catch (Exception ex) { Log.Warn("engine warm-up failed: " + ex.Message); }
    }

    /// <summary>With frame generation on, its runtime (Python) takes a quarter of a second to start.</summary>
    private static void StartFrameGen()
    {
        if (SettingsService.Current.FrameGen && FrameGenRuntime.IsAvailable) FrameGenRuntime.TryStart(out _);
    }
}
