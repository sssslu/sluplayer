using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SluPlayer.Services;

namespace SluPlayer.Core.Player;

/// <summary>
/// The frame generation runtime in &lt;app&gt;\framegen: VapourSynth with its own Python (mpv's vapoursynth filter runs
/// framegen.vpy in it) and the RIFE plugin with one model. None of it is loaded until a video uses it.
/// </summary>
public static class FrameGenRuntime
{
    private static string Dir => Path.Combine(AppPaths.AppDir, "framegen");
    // VSScript looks for its Python (python.exe, python3.dll) four folders up: the layout is Python's own.
    private static string VsScript => Path.Combine(Dir, "Lib", "site-packages", "vapoursynth", "vsscript.dll");
    private static string Script => Path.Combine(Dir, "framegen.vpy");
    private static string Plugin => Path.Combine(Dir, "rife", "librife.dll");
    // The plugin reads the model's version from this folder's name.
    private static string Model => Path.Combine(Dir, "rife", "rife-v4.15_lite_ensembleFalse");
    private static string EmptyModel => Path.Combine(Dir, "rife", "rife-v4-empty"); // a network without layers (HoldDevice)

    /// <summary>framegen.vpy writes the reason here when RIFE cannot start (no Vulkan GPU, too little memory...).</summary>
    public static string ErrorFile => Path.Combine(AppPaths.LocalDir, "framegen-error.txt");

    public static bool IsAvailable { get; } = new[]
    {
        VsScript, Script, Plugin, Path.Combine(Model, "flownet.bin"), Path.Combine(Model, "flownet.param"),
        Path.Combine(Dir, "python.exe"), Path.Combine(Dir, "python3.dll"),
    }.All(File.Exists);

    /// <summary>
    /// Points mpv at this VSScript (and away from a VapourSynth the user installed). Call before mpv is created: mpv
    /// reads the variable when it builds its first vapoursynth filter, from an environment it may have copied by then.
    /// </summary>
    public static void Register()
    {
        if (!IsAvailable) return;
        const string name = "VSSCRIPT_PATH";
        Environment.SetEnvironmentVariable(name, VsScript);
        // The C runtime libmpv uses (UCRT) keeps its own copy of the environment once something has read it.
        try { UcrtPutEnv(name, VsScript); } catch (Exception ex) { Log.Debug("_wputenv_s: " + ex.Message); }
    }

    [DllImport("ucrtbase.dll", EntryPoint = "_wputenv_s", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    private static extern int UcrtPutEnv(string name, string value);

    private static readonly Lazy<string?> StartError = new(Start);

    /// <summary>
    /// Starts VSScript (Python with the VapourSynth module) the way mpv's filter is about to, once per process and
    /// about half a second the first time. False with the reason when it cannot start: a filter added then would
    /// make mpv drop the video.
    /// </summary>
    public static bool TryStart(out string? error) => (error = StartError.Value) == null;

    /// <summary><see cref="TryStart"/> answers at once.</summary>
    public static bool IsStarted => StartError.IsValueCreated;

    private static unsafe string? Start()
    {
        try
        {
            nint lib = NativeLibrary.Load(VsScript);
            var api = (delegate* unmanaged<int, nint>)NativeLibrary.GetExport(lib, "getVSScriptAPI");
            s_api = (nint*)api(4 << 16); // VSScript API 4.0
            if (s_api != null) return null;
            var lastError = (delegate* unmanaged<nint>)NativeLibrary.GetExport(lib, "getVSScriptAPILastError");
            return Marshal.PtrToStringUTF8(lastError()) ?? "VSScript did not start";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // RIFE closes the graphics device with its last filter and opens it again for the next, and mpv rebuilds the script on
    // every seek: a seek takes 0.2 s instead of 0.06 then, and RIFE 0.6 s instead of 0.2 to start again. A filter of our
    // own with an empty model, never asked for a frame, keeps the device open while the mode is on. It is made in the
    // background, because no other script can start or end while this one is being evaluated.
    private static unsafe nint* s_api; // VSSCRIPTAPI (VSScript4.h)
    private static nint s_holder;
    private static readonly object HoldLock = new();

    /// <summary>Any worker thread. Must be let go before the process exits.</summary>
    public static unsafe void HoldDevice(bool hold)
    {
        lock (HoldLock)
        {
            if (s_api == null || hold == (s_holder != 0)) return;
            var freeScript = (delegate* unmanaged<nint, void>)s_api[13];
            if (!hold)
            {
                freeScript(s_holder);
                s_holder = 0;
                return;
            }
            static string Py(string path) => "r'" + path.Replace("'", "'\"'\"r'") + "'";
            var text = $"""
                def main():
                    import threading
                    import vapoursynth as vs
                    core = vs.core
                    core.num_threads = 1
                    held = []
                    def hold(env):
                        with env.use():
                            try:
                                core.std.LoadPlugin({Py(Plugin)})
                                held.append(core.rife.RIFE(core.std.BlankClip(format=vs.RGBS, width=64, height=64, length=2), model_path={Py(EmptyModel)}, factor_num=2, factor_den=1, gpu_thread=1))
                            except Exception:
                                pass  # the mode's own script runs into the same and reports it (ErrorFile)
                    holder = threading.Thread(target=hold, args=(vs.get_current_environment(),), daemon=True)
                    def finish():
                        holder.join()
                        held.clear()
                    vs.register_on_destroy(finish)
                    holder.start()
                main()
                """;
            nint script = ((delegate* unmanaged<nint, nint>)s_api[2])(0); // createScript
            if (script == 0) return;
            nint buffer = Marshal.StringToCoTaskMemUTF8(text);
            int result = ((delegate* unmanaged<nint, nint, nint, int>)s_api[4])(script, buffer, 0); // evaluateBuffer
            Marshal.FreeCoTaskMem(buffer);
            if (result == 0)
            {
                s_holder = script;
                return;
            }
            Log.Warn("frame generation: " + Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)s_api[6])(script))); // getError
            freeScript(script);
        }
    }

    // Frames mpv asks for at a time and frames RIFE generates at a time. Measured (RTX 4080 SUPER): 4 and 2 leave the
    // GPU a quarter idle on 1080p and 1440p video and drop frames there; 8 and 4 need a gigabyte more video memory.
    private const int GpuThreads = 3, ConcurrentFrames = 6, BufferedFrames = 2;

    /// <summary>The mpv filter that multiplies the frame rate by <paramref name="factor"/>.</summary>
    /// <param name="maxWidth">Videos larger than this (the screen) are generated at this size.</param>
    public static string Filter(int factor, int maxWidth, int maxHeight)
    {
        var data = string.Join('|', Plugin, Model, factor.ToString(CultureInfo.InvariantCulture),
            GpuThreads.ToString(CultureInfo.InvariantCulture), maxWidth.ToString(CultureInfo.InvariantCulture),
            maxHeight.ToString(CultureInfo.InvariantCulture), ErrorFile);
        return string.Create(CultureInfo.InvariantCulture,
            $"vapoursynth=file={Quote(Script)}:concurrent-frames={ConcurrentFrames}:buffered-frames={BufferedFrames}:user-data={Quote(data)}");
    }

    /// <summary>mpv's length-prefixed quoting (%n%text, n in bytes): the text needs no escaping.</summary>
    private static string Quote(string text) => $"%{Encoding.UTF8.GetByteCount(text)}%{text}";
}
