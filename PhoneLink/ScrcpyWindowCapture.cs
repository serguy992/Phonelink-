using System.Runtime.InteropServices;
using System.Diagnostics;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace PhoneLink.Video;

/// <summary>
/// Captures only the scrcpy window with Windows Graphics Capture. Frames stay as
/// D3D11 textures; no CPU readback or bitmap conversion is performed.
/// </summary>
public sealed class ScrcpyWindowCapture : IDisposable
{
    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Texture2DIid = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly IDirect3DDevice _device;
    private readonly GraphicsCaptureItem _item;
    private readonly Action<IntPtr, int, int> _present;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private int _processing;
    private readonly TaskCompletionSource<bool> _firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _width;
    private int _height;
    private bool _disposed;

    public bool HasReceivedFrame => _firstFrame.Task.IsCompletedSuccessfully && _firstFrame.Task.Result;

    public async Task<bool> WaitForFirstFrameAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try { return await _firstFrame.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { return false; }
    }

    public ScrcpyWindowCapture(IntPtr hwnd, IDirect3DDevice device, Action<IntPtr, int, int> present)
    {
        if (hwnd == IntPtr.Zero) throw new ArgumentException("Окно scrcpy не найдено.", nameof(hwnd));
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _present = present ?? throw new ArgumentNullException(nameof(present));
        _item = CreateItemForWindow(hwnd);
        _item.Closed += Item_Closed;
        var size = _item.Size;
        _width = Math.Max(1, size.Width);
        _height = Math.Max(1, size.Height);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2,
            new SizeInt32 { Width = _width, Height = _height });
        _pool.FrameArrived += Pool_FrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        try { _session.IsCursorCaptureEnabled = true; } catch { }
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                _session.IsBorderRequired = false;
        }
        catch { }
        _session.StartCapture();
    }

    private void Pool_FrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_disposed || Interlocked.Exchange(ref _processing, 1) != 0) return;
        try
        {
            Direct3D11CaptureFrame? frame = sender.TryGetNextFrame();
            if (frame == null) return;

            // If the GPU was briefly busy, discard stale capture frames and render
            // the newest one so the filter does not build an extra latency queue.
            while (true)
            {
                var newer = sender.TryGetNextFrame();
                if (newer == null) break;
                frame.Dispose();
                frame = newer;
            }

            using (frame)
            {
                var size = frame.ContentSize;
                if (size.Width <= 0 || size.Height <= 0) return;
                using var surface = frame.Surface;
                var access = surface.As<IDirect3DDxgiInterfaceAccess>();
                var iid = Texture2DIid;
                var texture = access.GetInterface(ref iid);
                var presentStarted = Stopwatch.GetTimestamp();
                try
                {
                    _present(texture, size.Width, size.Height);
                    _firstFrame.TrySetResult(true);
                }
                finally
                {
                    Marshal.Release(texture);
                    DiagnosticLog.Timing("scrcpy_wgc_gpu_filter", Stopwatch.GetTimestamp() - presentStarted);
                }

                if (size.Width != _width || size.Height != _height)
                {
                    _width = size.Width;
                    _height = size.Height;
                    sender.Recreate(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { DiagnosticLog.Event("scrcpy_capture_frame_error", new { error = ex.Message }); }
        finally { Volatile.Write(ref _processing, 0); }
    }

    private void Item_Closed(GraphicsCaptureItem sender, object args) =>
        DiagnosticLog.Event("scrcpy_capture_window_closed");

    private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();
        var iid = GraphicsCaptureItemIid;
        var abi = interop.CreateForWindow(hwnd, ref iid);
        if (abi == IntPtr.Zero) throw new InvalidOperationException("Windows Graphics Capture не создал объект окна scrcpy.");
        try { return GraphicsCaptureItem.FromAbi(abi); }
        finally { Marshal.Release(abi); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _firstFrame.TrySetResult(false);
        try { if (_pool != null) _pool.FrameArrived -= Pool_FrameArrived; } catch { }
        try { _session?.Dispose(); } catch { }
        try { _pool?.Dispose(); } catch { }
        try { _item.Closed -= Item_Closed; } catch { }
        try { (_item as IDisposable)?.Dispose(); } catch { }
        try { (_device as IDisposable)?.Dispose(); } catch { }
        _session = null;
        _pool = null;
    }

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
        IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }
}
