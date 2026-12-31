using System.Runtime.InteropServices;

namespace SluPlayer.Core;

public sealed record GpuAdapter(string Name, uint VendorId, ulong DedicatedVideoMemory, bool IsSoftware);

/// <summary>
/// DXGI adapter enumeration. On hybrid systems (iGPU + dGPU) we pick the high-performance adapter for mpv's
/// d3d11 renderer so decoding/rendering run on the discrete GPU.
/// </summary>
public static unsafe class GpuInfo
{
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out nint factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, nint featureLevels,
        uint featureLevelCount, uint sdkVersion, out nint device, nint featureLevel, nint context);

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIFactory6 = new("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
    private static readonly Guid IID_IDXGIAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");

    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
    private const int DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    private static readonly Lazy<IReadOnlyList<GpuAdapter>> LazyAdapters = new(Enumerate);
    private static readonly Lazy<string?> LazyPreferred = new(FindPreferred);

    public static IReadOnlyList<GpuAdapter> Adapters => LazyAdapters.Value;

    /// <summary>Name to pass to mpv's d3d11-adapter, or null to let mpv use the default adapter.</summary>
    public static string? PreferredAdapterName => LazyPreferred.Value;

    public const uint VendorNvidia = 0x10DE;

    /// <summary>The adapter mpv renders with: the preferred one, else the default (first) adapter; null if unknown.</summary>
    public static GpuAdapter? RenderAdapter
    {
        get
        {
            var hw = Adapters.Where(a => !a.IsSoftware && a.VendorId != 0x1414).ToList();
            var name = PreferredAdapterName;
            return hw.FirstOrDefault(a => a.Name == name) ?? hw.FirstOrDefault();
        }
    }

    /// <summary>mpv renders on an NVIDIA RTX card.</summary>
    public static bool HasRtx => RenderAdapter is { VendorId: VendorNvidia } gpu && gpu.Name.Contains("RTX", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<GpuAdapter> Enumerate()
    {
        var list = new List<GpuAdapter>();
        nint factory = 0;
        try
        {
            if (CreateDXGIFactory1(IID_IDXGIFactory1, out factory) < 0 || factory == 0) return list;
            var vtbl = *(nint**)factory;
            // IDXGIFactory1::EnumAdapters1 is vtable slot 12.
            var enumAdapters1 = (delegate* unmanaged<nint, uint, nint*, int>)vtbl[12];
            for (uint i = 0; ; i++)
            {
                nint adapter = 0;
                int hr = enumAdapters1(factory, i, &adapter);
                if (hr == DXGI_ERROR_NOT_FOUND || hr < 0 || adapter == 0) break;
                try
                {
                    if (TryGetDesc(adapter, out var desc))
                        list.Add(new GpuAdapter(desc.Description.Trim(), desc.VendorId,
                            desc.DedicatedVideoMemory, (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0));
                }
                finally { Release(adapter); }
            }
        }
        catch { }
        finally { if (factory != 0) Release(factory); }
        return list;
    }

    private static string? FindPreferred()
    {
        try
        {
            var hw = Adapters.Where(a => !a.IsSoftware && a.VendorId != 0x1414).ToList();
            if (hw.Count < 2) return null; // single GPU: mpv's default is already right

            // Ask DXGI 1.6 for the high-performance adapter (honours Windows graphics settings).
            if (CreateDXGIFactory1(IID_IDXGIFactory1, out var f1) >= 0 && f1 != 0)
            {
                try
                {
                    nint f6 = 0;
                    var qi = (delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)f1)[0];
                    var iid6 = IID_IDXGIFactory6;
                    if (qi(f1, &iid6, &f6) >= 0 && f6 != 0)
                    {
                        try
                        {
                            // IDXGIFactory6::EnumAdapterByGpuPreference is vtable slot 29.
                            var byPref = (delegate* unmanaged<nint, uint, int, Guid*, nint*, int>)(*(nint**)f6)[29];
                            nint adapter = 0;
                            var iidA = IID_IDXGIAdapter1;
                            if (byPref(f6, 0, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, &iidA, &adapter) >= 0 && adapter != 0)
                            {
                                try
                                {
                                    if (TryGetDesc(adapter, out var d) && (d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0)
                                        return d.Description.Trim();
                                }
                                finally { Release(adapter); }
                            }
                        }
                        finally { Release(f6); }
                    }
                }
                finally { Release(f1); }
            }
            return hw.OrderByDescending(a => a.DedicatedVideoMemory).First().Name;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A Direct3D 11 device on the adapter mpv renders with (0 on failure); <see cref="Release"/> it.</summary>
    public static nint CreateDevice()
    {
        const int DriverTypeUnknown = 0, DriverTypeHardware = 1;
        const uint SdkVersion = 7, VideoSupport = 0x800;
        nint factory = 0, adapter = 0, device = 0;
        try
        {
            if (PreferredAdapterName is { } name && CreateDXGIFactory1(IID_IDXGIFactory1, out factory) >= 0)
            {
                var enumAdapters1 = (delegate* unmanaged<nint, uint, nint*, int>)(*(nint**)factory)[12];
                for (uint i = 0; ; i++)
                {
                    nint a = 0;
                    if (enumAdapters1(factory, i, &a) < 0 || a == 0) break;
                    if (TryGetDesc(a, out var d) && d.Description.Trim() == name) { adapter = a; break; }
                    Release(a);
                }
            }
            _ = D3D11CreateDevice(adapter, adapter != 0 ? DriverTypeUnknown : DriverTypeHardware, 0, VideoSupport, 0, 0, SdkVersion, out device, 0, 0);
            return device;
        }
        finally
        {
            if (adapter != 0) Release(adapter);
            if (factory != 0) Release(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VideoStream // D3D11_VIDEO_PROCESSOR_STREAM
    {
        public int Enable;
        public uint OutputIndex, InputFrame, PastFrames, FutureFrames;
        public nint Past, Input, Future, PastRight, InputRight, FutureRight;
    }

    /// <summary>
    /// Scales one empty picture with RTX Video Super Resolution, the way mpv's d3d11vpp filter does. The driver takes
    /// about 0.15 s to load it for the first device that uses it, and keeps it for the whole process while that device
    /// lives. Best effort: nothing happens when a step fails.
    /// </summary>
    /// <returns>Objects to <see cref="Release"/> before the device.</returns>
    public static List<nint> StartSuperResolution(nint device)
    {
        const uint Nv12 = 103, BindDecoder = 0x200, BindRenderTarget = 0x20, W = 1280, H = 720, OutW = 1920, OutH = 1080;
        var objects = new List<nint>();
        static nint Slot(nint obj, int index) => (*(nint**)obj)[index];
        nint Keep(int hr, nint obj)
        {
            if (hr < 0 || obj == 0) throw new COMException("super resolution warm-up", hr);
            objects.Add(obj);
            return obj;
        }
        nint Query(nint obj, Guid iid)
        {
            nint r = 0;
            return Keep(((delegate* unmanaged<nint, Guid*, nint*, int>)Slot(obj, 0))(obj, &iid, &r), r);
        }
        nint Texture(uint w, uint h, uint bind)
        {
            // Width, height, mip levels, array size, format, samples, quality, usage, bind flags, CPU access, misc
            uint* desc = stackalloc uint[] { w, h, 1, 1, Nv12, 1, 0, 0, bind, 0, 0 };
            nint r = 0;
            return Keep(((delegate* unmanaged<nint, uint*, void*, nint*, int>)Slot(device, 5))(device, desc, null, &r), r);
        }
        try
        {
            nint context = 0, processors = 0, processor = 0, input = 0, output = 0;
            ((delegate* unmanaged<nint, nint*, void>)Slot(device, 40))(device, &context);
            Keep(0, context);
            nint videoDevice = Query(device, new("10ec4d5b-975a-4689-b9e4-d0aac30fe333"));
            nint videoContext = Query(context, new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4"));
            nint source = Texture(W, H, BindDecoder), target = Texture(OutW, OutH, BindRenderTarget);
            // Progressive, 24 fps, input size, 24 fps, output size, normal playback
            uint* content = stackalloc uint[] { 0, 24, 1, W, H, 24, 1, OutW, OutH, 0 };
            Keep(((delegate* unmanaged<nint, uint*, nint*, int>)Slot(videoDevice, 10))(videoDevice, content, &processors), processors);
            Keep(((delegate* unmanaged<nint, nint, uint, nint*, int>)Slot(videoDevice, 4))(videoDevice, processors, 0, &processor), processor);
            uint* inputView = stackalloc uint[] { 0, 1, 0, 0 }, outputView = stackalloc uint[] { 1, 0, 0, 0 }; // 2D textures, first slice
            Keep(((delegate* unmanaged<nint, nint, nint, uint*, nint*, int>)Slot(videoDevice, 8))(videoDevice, source, processors, inputView, &input), input);
            Keep(((delegate* unmanaged<nint, nint, nint, uint*, nint*, int>)Slot(videoDevice, 9))(videoDevice, target, processors, outputView, &output), output);
            // NVIDIA_PPE_INTERFACE: version 1, method 2 (super resolution), on
            var nvidia = new Guid("d43ce1b3-1f4b-48ac-baee-c3c25375e6f7");
            uint* on = stackalloc uint[] { 1, 2, 1 };
            if (((delegate* unmanaged<nint, nint, uint, Guid*, uint, uint*, int>)Slot(videoContext, 39))(videoContext, processor, 0, &nvidia, 12, on) < 0) return objects;
            var stream = new VideoStream { Enable = 1, Input = input };
            _ = ((delegate* unmanaged<nint, nint, nint, uint, uint, VideoStream*, int>)Slot(videoContext, 53))(videoContext, processor, output, 0, 1, &stream);
            ((delegate* unmanaged<nint, void>)Slot(context, 111))(context); // Flush
        }
        catch (COMException) { }
        return objects;
    }

    private static bool TryGetDesc(nint adapter, out DXGI_ADAPTER_DESC1 desc)
    {
        desc = default;
        // IDXGIAdapter1::GetDesc1 is vtable slot 10.
        var getDesc1 = (delegate* unmanaged<nint, nint, int>)(*(nint**)adapter)[10];
        int size = Marshal.SizeOf<DXGI_ADAPTER_DESC1>();
        nint buf = Marshal.AllocHGlobal(size);
        try
        {
            if (getDesc1(adapter, buf) < 0) return false;
            desc = Marshal.PtrToStructure<DXGI_ADAPTER_DESC1>(buf);
            return true;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public static void Release(nint unk)
    {
        var release = (delegate* unmanaged<nint, uint>)(*(nint**)unk)[2];
        release(unk);
    }
}
