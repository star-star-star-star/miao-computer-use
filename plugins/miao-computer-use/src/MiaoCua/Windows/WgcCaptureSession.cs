using System.Runtime.InteropServices;
using MiaoCua.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace MiaoCua.Windows;

internal readonly record struct WgcCaptureState(
    FrameSnapshot? Latest,
    double LastVisualChangeAtMs,
    long LatestFrameId);

internal static class WgcRuntime
{
    private const string CaptureItemInteropIid = "3628E81B-3CAC-4C60-B7F4-23CE0E0C3356";
    private const string CaptureItemDefaultIid = "79C3F95B-31F7-4EC2-A464-632EF5D30760";
    private const string DxgiInterfaceAccessIid = "A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1";

    private static readonly object Gate = new();
    private static readonly object ContextGate = new();
    private static ID3D11Device? _device;
    private static ID3D11DeviceContext? _context;
    private static IDirect3DDevice? _winrtDevice;
    private static IGraphicsCaptureItemInterop? _interop;
    private static ID3D11Texture2D? _stagingTexture;
    private static int _stagingWidth;
    private static int _stagingHeight;
    private static Format _stagingFormat;
    private static bool _initialized;

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [ComImport]
    [Guid(CaptureItemInteropIid)]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow([In] IntPtr window, [In] ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [Guid(DxgiInterfaceAccessIid)]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface([In] ref Guid iid, out IntPtr result);
    }

    public static void EnsureInitialized()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            if (!GraphicsCaptureSession.IsSupported())
            {
                throw new McpToolException(
                    "Windows.Graphics.Capture is not supported on this system.",
                    "wgc_unavailable");
            }

            _device = D3D11.D3D11CreateDevice(
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 });
            _context = _device.ImmediateContext;

            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            var hrDevice = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var inspectable);
            if (hrDevice < 0)
            {
                Marshal.ThrowExceptionForHR(hrDevice);
            }

            _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);

            var factoryGuid = Guid.Parse(CaptureItemInteropIid);
            var factoryRef = ActivationFactory.Get(
                "Windows.Graphics.Capture.GraphicsCaptureItem",
                factoryGuid);
            try
            {
                _interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryRef.ThisPtr);
            }
            finally
            {
                factoryRef.Dispose();
            }

            _initialized = true;
        }
    }

    public static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        EnsureInitialized();
        lock (Gate)
        {
            var interop = _interop ?? throw new InvalidOperationException("WGC interop is not initialized.");
            var itemIid = Guid.Parse(CaptureItemDefaultIid);
            var hr = interop.CreateForWindow(hwnd, ref itemIid, out var itemPtr);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            return GraphicsCaptureItem.FromAbi(itemPtr);
        }
    }

    public static IDirect3DDevice WinrtDevice
    {
        get
        {
            EnsureInitialized();
            return _winrtDevice!;
        }
    }

    public static ID3D11Texture2D GetTextureFromSurface(IDirect3DSurface surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        var textureIid = typeof(ID3D11Texture2D).GUID;
        var hr = access.GetInterface(ref textureIid, out var texturePtr);
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        return new ID3D11Texture2D(texturePtr);
    }

    public static byte[] CopyTextureToBgra(
        ID3D11Texture2D texture,
        out int width,
        out int height,
        out double readbackMs)
    {
        EnsureInitialized();
        var description = texture.Description;
        width = (int)description.Width;
        height = (int)description.Height;
        var format = description.Format;
        var copyStart = RuntimeClock.NowMs;

        lock (ContextGate)
        {
            if (_stagingTexture is null ||
                _stagingWidth != width ||
                _stagingHeight != height ||
                _stagingFormat != format)
            {
                _stagingTexture?.Dispose();
                var stagingDescription = description;
                stagingDescription.Usage = ResourceUsage.Staging;
                stagingDescription.BindFlags = BindFlags.None;
                stagingDescription.CPUAccessFlags = CpuAccessFlags.Read;
                stagingDescription.MiscFlags = ResourceOptionFlags.None;
                stagingDescription.MipLevels = 1;
                stagingDescription.ArraySize = 1;
                _stagingTexture = _device!.CreateTexture2D(stagingDescription);
                _stagingWidth = width;
                _stagingHeight = height;
                _stagingFormat = format;
            }

            _context!.CopyResource(_stagingTexture, texture);
            var mapped = _context.Map(
                _stagingTexture,
                0,
                Vortice.Direct3D11.MapMode.Read,
                Vortice.Direct3D11.MapFlags.None);
            byte[] pixels;
            try
            {
                pixels = new byte[width * height * 4];
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                {
                    var source = IntPtr.Add((IntPtr)mapped.DataPointer, (int)(y * mapped.RowPitch));
                    Marshal.Copy(source, pixels, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                _context.Unmap(_stagingTexture, 0);
            }

            FrameUtils.ForceOpaqueAlpha(pixels, width, height);
            readbackMs = Math.Round(RuntimeClock.ElapsedMs(copyStart), 3);
            return pixels;
        }
    }
}

internal sealed class WgcCaptureSession : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly object _stateGate = new();
    private readonly object _copyGate = new();
    private readonly SemaphoreSlim _frameSignal = new(0, 1);
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _framePool;
    private readonly GraphicsCaptureSession _captureSession;
    private WgcCaptureState _state = new(null, 0, 0);
    private bool _disposed;
    private bool _copying;

    public WgcCaptureSession(IntPtr hwnd)
    {
        if (Environment.GetEnvironmentVariable("MIAO_CUA_DISABLE_WGC") is "1" or "true" or "TRUE")
        {
            throw new McpToolException("WGC disabled by environment.", "wgc_disabled");
        }

        var start = RuntimeClock.NowMs;
        _hwnd = hwnd;
        WgcRuntime.EnsureInitialized();
        var initDone = RuntimeClock.NowMs;
        _item = WgcRuntime.CreateItemForWindow(hwnd);
        var itemDone = RuntimeClock.NowMs;
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            WgcRuntime.WinrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _item.Size);
        var poolDone = RuntimeClock.NowMs;
        _captureSession = _framePool.CreateCaptureSession(_item);
        _captureSession.IsCursorCaptureEnabled = false;
        _framePool.FrameArrived += OnFrameArrived;
        _captureSession.StartCapture();
        var startDone = RuntimeClock.NowMs;
        SetupMs = Math.Round(startDone - start, 3);
        SetupDetail =
            $"runtime_init={initDone - start:0.###}ms," +
            $"item={itemDone - initDone:0.###}ms," +
            $"pool={poolDone - itemDone:0.###}ms," +
            $"start_capture={startDone - poolDone:0.###}ms";
    }

    public double SetupMs { get; }
    public string SetupDetail { get; }

    public WgcCaptureState GetState()
    {
        lock (_stateGate)
        {
            return _state;
        }
    }

    public async Task<bool> WaitForFrameAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        if (timeoutMs <= 0 || _disposed)
        {
            return false;
        }

        try
        {
            return await _frameSignal.WaitAsync(timeoutMs, cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_disposed)
        {
            return;
        }

        lock (_copyGate)
        {
            if (_disposed || _copying)
            {
                return;
            }

            _copying = true;
        }

        var arrivalAt = RuntimeClock.NowMs;
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame is null)
            {
                return;
            }

            var size = frame.ContentSize;
            if (size.Width <= 0 || size.Height <= 0)
            {
                return;
            }

            using var texture = WgcRuntime.GetTextureFromSurface(frame.Surface);
            var pixels = WgcRuntime.CopyTextureToBgra(texture, out var width, out var height, out var readbackMs);
            var capturedAt = RuntimeClock.NowMs;
            var bounds = WindowManager.GetFrameBounds(_hwnd);
            var snapshot = new FrameSnapshot(
                pixels,
                FrameUtils.CreateThumbnail(pixels, width, height),
                width,
                height,
                bounds,
                FrameIds.Next(),
                capturedAt,
                "wgc",
                Math.Round(capturedAt - arrivalAt, 3),
                readbackMs);

            lock (_stateGate)
            {
                var previous = _state.Latest;
                var lastChange = _state.LastVisualChangeAtMs;
                if (previous is null ||
                    FrameUtils.IsMeaningfulChange(previous.Thumbnail, snapshot.Thumbnail))
                {
                    lastChange = snapshot.CapturedAtMs;
                }

                _state = new WgcCaptureState(snapshot, lastChange, snapshot.FrameId);
            }

            try
            {
                if (_frameSignal.CurrentCount == 0)
                {
                    _frameSignal.Release();
                }
            }
            catch (SemaphoreFullException)
            {
                // A wakeup is already pending.
            }
        }
        catch
        {
            // A transient frame error should not tear down the capture session.
        }
        finally
        {
            lock (_copyGate)
            {
                _copying = false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _framePool.FrameArrived -= OnFrameArrived;
        }
        catch
        {
            // Best effort.
        }

        try
        {
            _captureSession.Dispose();
        }
        catch
        {
            // Best effort.
        }

        try
        {
            _framePool.Dispose();
        }
        catch
        {
            // Best effort.
        }

        _frameSignal.Dispose();
    }
}
