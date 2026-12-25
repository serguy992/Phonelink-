using System.Threading;
using System.Runtime.InteropServices;
using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;
using WinFormsPanel = System.Windows.Forms.Panel;
using WinFormsDockStyle = System.Windows.Forms.DockStyle;
using WinFormsMouseEventArgs = System.Windows.Forms.MouseEventArgs;
using WinFormsMouseButtons = System.Windows.Forms.MouseButtons;
using PhoneLink.Video;
using WpfPoint = System.Windows.Point;

namespace PhoneLink;

public partial class NativeVideoWindow : Window
{
    private readonly object _frameLock = new();
    private readonly D3D11VideoRenderer _d3dRenderer = new();
    private readonly TaskCompletionSource<IntPtr> _sharedDecodeDeviceReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WinFormsPanel _d3dPanel = new() { Dock = WinFormsDockStyle.Fill, BackColor = System.Drawing.Color.Black };
    private volatile bool _d3dReady;
    private readonly object _renderLock = new();
    private byte[]? _renderFrame;
    private int _renderWidth, _renderHeight;
    private bool _renderRunning;
    private WpfPoint? _d3dGestureStart;
    private long _gestureStartedAt;
    private int _lastFrameWidth;
    private int _lastFrameHeight;
    private byte[]? _pendingFrame;
    private int _pendingWidth;
    private int _pendingHeight;
    private int _updateQueued;
    private WriteableBitmap? _bitmap;
    private WpfPoint? _gestureStart;
    private int _saturationPercent = 100;
    private bool _closed;
    private readonly bool _externalClientMode;
    private IntPtr _externalClientHwnd;
    private WinFormsPanel? _captureOverlayPanel;
    private ScrcpyWindowCapture? _scrcpyCapture;
    private int _orientationState = -1;
    private bool _autoFullscreen;
    private double _restoreWidth = 900;
    private double _restoreHeight = 650;
    public event Action<string, int, int>? ScreenPointer;
    public event Action<string>? ScreenKey;
    public bool SaturationCaptureStarting => _scrcpyCapture != null && _d3dReady;
    public bool SaturationFilterActive => _scrcpyCapture?.HasReceivedFrame == true && _d3dReady;

    public Task<bool> WaitForSaturationFrameAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _scrcpyCapture?.WaitForFirstFrameAsync(timeout, cancellationToken) ?? Task.FromResult(false);

    public void DisableSaturationOverlay()
    {
        _scrcpyCapture?.Dispose();
        _scrcpyCapture = null;
        _captureOverlayPanel?.Dispose();
        _captureOverlayPanel = null;
        _d3dRenderer.Dispose();
        _d3dReady = false;
        if (_externalClientHwnd != IntPtr.Zero) ShowWindow(_externalClientHwnd, 5);
        DiagnosticLog.Event("scrcpy_gpu_capture_fallback_to_direct_window");
    }

    public Task<IntPtr> WaitForSharedDecodeDeviceAsync(CancellationToken cancellationToken) =>
        _sharedDecodeDeviceReady.Task.WaitAsync(cancellationToken);

    public int SaturationPercent
    {
        get => Volatile.Read(ref _saturationPercent);
        set
        {
            var clamped = Math.Clamp(value, 0, 200);
            Volatile.Write(ref _saturationPercent, clamped);
            _d3dRenderer.SetSaturation(clamped);
        }
    }

    public NativeVideoWindow(bool externalClientMode = false)
    {
        _externalClientMode = externalClientMode;
        InitializeComponent();
        VideoHost.Child = _d3dPanel;
        if (_externalClientMode) { VideoImage.Visibility = Visibility.Collapsed; EmptyLabel.Visibility = Visibility.Collapsed; }
        VideoHost.Loaded += (_, _) => { if (!_externalClientMode) InitializeD3D11(); };
        _d3dPanel.HandleCreated += (_, _) => { if (!_externalClientMode) InitializeD3D11(); };
        _d3dPanel.Resize += (_, _) =>
        {
            if (_externalClientMode)
            {
                ResizeExternalWindow();
                if (_captureOverlayPanel != null)
                {
                    _captureOverlayPanel.Bounds = _d3dPanel.ClientRectangle;
                    if (_d3dReady) _d3dRenderer.Resize(_captureOverlayPanel.ClientSize.Width, _captureOverlayPanel.ClientSize.Height);
                }
            }
            else if (_d3dReady) _d3dRenderer.Resize(_d3dPanel.ClientSize.Width, _d3dPanel.ClientSize.Height);
        };
        _d3dPanel.TabStop = true;
        _d3dPanel.KeyDown += D3DPanel_KeyDown;
        PreviewKeyDown += NativeVideoWindow_PreviewKeyDown;
        _d3dPanel.MouseDown += D3DPanel_MouseDown;
        _d3dPanel.MouseUp += D3DPanel_MouseUp;
        _d3dPanel.MouseMove += D3DPanel_MouseMove;
        _d3dPanel.MouseCaptureChanged += (_, _) =>
        {
            if (!_d3dPanel.Capture && _d3dGestureStart is WpfPoint start)
            {
                _d3dGestureStart = null;
                if (TryMapD3DPoint(start, out var x, out var y)) ScreenPointer?.Invoke("UP", x, y);
            }
        };
    }

    public async Task<bool> AttachExternalWindowAsync(IntPtr hwnd, CancellationToken cancellationToken)
    {
        if (!_externalClientMode || hwnd == IntPtr.Zero) return false;
        try
        {
            if (!_d3dPanel.IsHandleCreated) _ = _d3dPanel.Handle;
            _externalClientHwnd = hwnd;
            ShowWindow(hwnd, 5);

            // Create the WGC capture item while scrcpy is still a top-level window.
            // Windows Graphics Capture is more reliable with a top-level HWND.
            // The original scrcpy child remains responsible for USB/Wi-Fi, decoding,
            // audio and Android control. WGC samples its composed BGRA surface and a
            // sibling D3D11 swap-chain window applies the saturation shader.
            try
            {
                _captureOverlayPanel = new WinFormsPanel
                {
                    Dock = WinFormsDockStyle.Fill,
                    BackColor = System.Drawing.Color.Black,
                    TabStop = false
                };
                _d3dPanel.Controls.Add(_captureOverlayPanel);
                _captureOverlayPanel.BringToFront();
                _captureOverlayPanel.HandleCreated += (_, _) => { };
                _captureOverlayPanel.Resize += (_, _) =>
                {
                    if (_d3dReady)
                        _d3dRenderer.Resize(Math.Max(1, _captureOverlayPanel.ClientSize.Width), Math.Max(1, _captureOverlayPanel.ClientSize.Height));
                };
                _captureOverlayPanel.MouseDown += CaptureOverlay_MouseDown;
                _captureOverlayPanel.MouseUp += CaptureOverlay_MouseUp;
                _captureOverlayPanel.MouseMove += CaptureOverlay_MouseMove;
                _captureOverlayPanel.MouseWheel += CaptureOverlay_MouseWheel;
                _ = _captureOverlayPanel.Handle;
    
                _d3dRenderer.Initialize(_captureOverlayPanel.Handle,
                    Math.Max(1, _captureOverlayPanel.ClientSize.Width),
                    Math.Max(1, _captureOverlayPanel.ClientSize.Height));
                _d3dRenderer.SetSaturation(SaturationPercent);
                _d3dReady = true;
                var captureDevice = _d3dRenderer.CreateWinRtCaptureDevice();
                _scrcpyCapture = new ScrcpyWindowCapture(hwnd, captureDevice,
                    (texture, width, height) => _d3dRenderer.PresentCapturedBgraTexture(texture, width, height));

                // Confirm WGC has produced a real filtered frame before the HWND is
                // reparented. This avoids hiding scrcpy behind a blank overlay if
                // capture initialization is rejected by Windows or the GPU driver.
                if (!await _scrcpyCapture.WaitForFirstFrameAsync(TimeSpan.FromSeconds(3), cancellationToken))
                    throw new TimeoutException("Windows Graphics Capture не выдал первый кадр за 3 секунды.");
    
                DiagnosticLog.Event("scrcpy_window_attached", new
                {
                    hwnd = hwnd.ToInt64(), panel = _d3dPanel.Handle.ToInt64(),
                    saturationCapture = true, captureWidth = _captureOverlayPanel.ClientSize.Width,
                    captureHeight = _captureOverlayPanel.ClientSize.Height
                });
    
            }
            catch (OperationCanceledException)
            {
                _scrcpyCapture?.Dispose();
                _scrcpyCapture = null;
                _captureOverlayPanel?.Dispose();
                _captureOverlayPanel = null;
                _d3dRenderer.Dispose();
                _d3dReady = false;
                throw;
            }
            catch (Exception captureError)
            {
                DiagnosticLog.Event("scrcpy_gpu_capture_unavailable", new { error = captureError.ToString() });
                try { _scrcpyCapture?.Dispose(); } catch { }
                _scrcpyCapture = null;
                try { _captureOverlayPanel?.Dispose(); } catch { }
                _captureOverlayPanel = null;
                try { _d3dRenderer.Dispose(); } catch { }
                _d3dReady = false;
                // Keep the original scrcpy child visible and controllable if WGC/GPU
                // capture is unavailable on this Windows/driver combination.
            }
            SetParent(hwnd, _d3dPanel.Handle);
            var style = GetWindowLongPtr(hwnd, -16).ToInt64();
            style = (style & ~0x80000000L & ~0x00C00000L & ~0x00040000L) | 0x40000000L | 0x10000000L;
            SetWindowLongPtr(hwnd, -16, new IntPtr(style));
            ResizeExternalWindow();
            ShowWindow(hwnd, 5);

            // scrcpy owns a native child HWND. WinForms BringToFront alone does not
            // reliably place a managed sibling panel above that native window on all
            // Windows versions. If scrcpy stays above the overlay, users see the
            // unfiltered image even though WGC and the saturation shader are running.
            // Put scrcpy at the bottom of the child Z-order, then raise the D3D overlay.
            if (_captureOverlayPanel != null)
            {
                SetWindowPos(hwnd, new IntPtr(1), 0, 0, 0, 0,
                    0x0001 | 0x0002 | 0x0010); // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
                _captureOverlayPanel.BringToFront();
                DiagnosticLog.Event("scrcpy_saturation_overlay_zorder_applied", new
                {
                    scrcpyHwnd = hwnd.ToInt64(),
                    overlayHwnd = _captureOverlayPanel.Handle.ToInt64()
                });
            }
            DiagnosticLog.Event("scrcpy_window_reparented", new { hwnd = hwnd.ToInt64(), panel = _d3dPanel.Handle.ToInt64() });
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Event("scrcpy_window_attach_error", new { error = ex.ToString() });
            return false;
        }
    }

    private void ResizeExternalWindow()
    {
        if (_externalClientHwnd == IntPtr.Zero || !_d3dPanel.IsHandleCreated) return;
        SetWindowPos(_externalClientHwnd, IntPtr.Zero, 0, 0,
            Math.Max(1, _d3dPanel.ClientSize.Width), Math.Max(1, _d3dPanel.ClientSize.Height),
            0x0004 | 0x0010 | 0x0020 | 0x0040);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref NativePoint point, uint count);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachState);
    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    private void FocusScrcpyWindow()
    {
        if (_externalClientHwnd == IntPtr.Zero) return;
        var targetThread = GetWindowThreadProcessId(_externalClientHwnd, out _);
        var currentThread = GetCurrentThreadId();
        var attached = targetThread != 0 && targetThread != currentThread &&
            AttachThreadInput(currentThread, targetThread, true);
        try { SetFocus(_externalClientHwnd); }
        finally { if (attached) AttachThreadInput(currentThread, targetThread, false); }
    }

    private void ForwardOverlayMouse(uint message, int x, int y, IntPtr wParam)
    {
        if (_captureOverlayPanel == null || _externalClientHwnd == IntPtr.Zero) return;
        var point = new NativePoint { X = x, Y = y };
        MapWindowPoints(_captureOverlayPanel.Handle, _externalClientHwnd, ref point, 1);
        var packed = (IntPtr)(((point.Y & 0xFFFF) << 16) | (point.X & 0xFFFF));
        PostMessage(_externalClientHwnd, message, wParam, packed);
    }

    private void CaptureOverlay_MouseDown(object? sender, WinFormsMouseEventArgs e)
    {
        FocusScrcpyWindow();
        _captureOverlayPanel!.Capture = true;
        var message = e.Button switch
        {
            WinFormsMouseButtons.Left => 0x0201u,
            WinFormsMouseButtons.Right => 0x0204u,
            WinFormsMouseButtons.Middle => 0x0207u,
            _ => 0u
        };
        var flags = e.Button switch
        {
            WinFormsMouseButtons.Left => 0x0001,
            WinFormsMouseButtons.Right => 0x0002,
            WinFormsMouseButtons.Middle => 0x0010,
            _ => 0
        };
        if (message != 0) ForwardOverlayMouse(message, e.X, e.Y, (IntPtr)flags);
    }

    private void CaptureOverlay_MouseUp(object? sender, WinFormsMouseEventArgs e)
    {
        var message = e.Button switch
        {
            WinFormsMouseButtons.Left => 0x0202u,
            WinFormsMouseButtons.Right => 0x0205u,
            WinFormsMouseButtons.Middle => 0x0208u,
            _ => 0u
        };
        if (message != 0) ForwardOverlayMouse(message, e.X, e.Y, IntPtr.Zero);
        _captureOverlayPanel!.Capture = false;
    }

    private void CaptureOverlay_MouseMove(object? sender, WinFormsMouseEventArgs e)
    {
        var flags = e.Button switch
        {
            WinFormsMouseButtons.Left => 0x0001,
            WinFormsMouseButtons.Right => 0x0002,
            WinFormsMouseButtons.Middle => 0x0010,
            _ => 0
        };
        ForwardOverlayMouse(0x0200, e.X, e.Y, (IntPtr)flags);
    }

    private void CaptureOverlay_MouseWheel(object? sender, WinFormsMouseEventArgs e)
    {
        if (_captureOverlayPanel == null || _externalClientHwnd == IntPtr.Zero) return;
        var screen = _captureOverlayPanel.PointToScreen(new System.Drawing.Point(e.X, e.Y));
        var packed = (IntPtr)(((screen.Y & 0xFFFF) << 16) | (screen.X & 0xFFFF));
        PostMessage(_externalClientHwnd, 0x020A, (IntPtr)((e.Delta & 0xFFFF) << 16), packed);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    private void InitializeD3D11()
    {
        if (_d3dReady || !_d3dPanel.IsHandleCreated || _closed) return;
        try
        {
            _d3dRenderer.Initialize(_d3dPanel.Handle, _d3dPanel.ClientSize.Width, _d3dPanel.ClientSize.Height);
            _d3dRenderer.SetSaturation(SaturationPercent);
            _d3dReady = true;
            _sharedDecodeDeviceReady.TrySetResult(_d3dRenderer.SharedDecodeDevicePointer);
            VideoImage.Visibility = Visibility.Collapsed;
            EmptyLabel.Visibility = Visibility.Collapsed;
            VideoHost.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _d3dReady = false;
            _sharedDecodeDeviceReady.TrySetResult(IntPtr.Zero);
            VideoHost.Visibility = Visibility.Collapsed;
            VideoImage.Visibility = Visibility.Visible;
            EmptyLabel.Visibility = Visibility.Visible;
            EmptyLabel.Text = "Direct3D 11 недоступен. Используется совместимый вывод: " + ex.Message;
        }
    }

    // The D3D device is created on the window thread before the receiver starts.
    // The decoder receives this pointer and creates its FFmpeg D3D11VA context on
    // the same device, enabling direct NV12 texture presentation.
    public void PresentGpuFrame(IntPtr texture, int slice, int width, int height, bool fullRange, bool bt601)
    {
        if (!_d3dReady || _closed) return;
        _d3dRenderer.PresentNv12(texture, slice, width, height, fullRange, bt601);
    }

    // Landscape capture is treated as the phone's immersive/game layout.
    // Maximize without stretching the image; restore the normal window in portrait.
    private void ApplyPhoneOrientation(bool landscape)
    {
        if (_closed) return;
        if (landscape)
        {
            if (!_autoFullscreen)
            {
                _restoreWidth = ActualWidth > 0 ? ActualWidth : Width;
                _restoreHeight = ActualHeight > 0 ? ActualHeight : Height;
                _autoFullscreen = true;
            }
            WindowStyle = System.Windows.WindowStyle.None;
            WindowState = WindowState.Maximized;
            RefreshVideoViewportAfterWindowChange();
        }
        else if (_autoFullscreen)
        {
            WindowState = WindowState.Normal;
            WindowStyle = System.Windows.WindowStyle.SingleBorderWindow;
            Width = _restoreWidth;
            Height = _restoreHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _autoFullscreen = false;
            RefreshVideoViewportAfterWindowChange();
        }
    }

    private void RefreshVideoViewportAfterWindowChange()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed) return;
            UpdateLayout();
            if (_d3dReady)
                _d3dRenderer.Resize(_d3dPanel.ClientSize.Width, _d3dPanel.ClientSize.Height);
        }));
    }

    // Keep only the newest frame. If rendering falls behind, stale frames are dropped
    // instead of building an ever-growing Dispatcher queue.
    public void PresentFrame(byte[] bgra, int width, int height)
    {
        var orientation = width > height ? 1 : 0;
        if (Interlocked.Exchange(ref _orientationState, orientation) != orientation)
            Dispatcher.BeginInvoke(new Action(() => ApplyPhoneOrientation(orientation == 1)));
        if (_d3dReady)
        {
            lock (_renderLock)
            {
                if (_closed) { ArrayPool<byte>.Shared.Return(bgra); return; }
                if (_renderFrame != null) ArrayPool<byte>.Shared.Return(_renderFrame);
                _renderFrame = bgra;
                _renderWidth = width;
                _renderHeight = height;
                if (!_renderRunning)
                {
                    _renderRunning = true;
                    _ = Task.Run(RenderLatestFrames);
                }
            }
            return;
        }

        lock (_frameLock)
        {
            if (_closed)
            {
                ArrayPool<byte>.Shared.Return(bgra);
                return;
            }

            // The receiver transfers ownership of this pooled buffer to the window.
            // If rendering is behind, return the stale frame immediately.
            if (_pendingFrame is not null)
                ArrayPool<byte>.Shared.Return(_pendingFrame);

            _pendingFrame = bgra;
            _pendingWidth = width;
            _pendingHeight = height;
        }

        if (Interlocked.Exchange(ref _updateQueued, 1) == 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(ApplyPendingFrame));
    }

    // One render worker, one replaceable pending frame. Rendering never blocks
    // the decoder on GPU presentation, and old decoded frames cannot accumulate.
    private void RenderLatestFrames()
    {
        while (true)
        {
            byte[]? frame;
            int width, height;
            lock (_renderLock)
            {
                frame = _renderFrame;
                if (frame == null || _closed)
                {
                    if (frame != null) ArrayPool<byte>.Shared.Return(frame);
                    _renderFrame = null;
                    _renderRunning = false;
                    return;
                }
                width = _renderWidth;
                height = _renderHeight;
                _renderFrame = null;
            }
            try
            {
                _lastFrameWidth = width;
                _lastFrameHeight = height;
                _d3dRenderer.Present(frame, width, height);
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(() => EmptyLabel.Text = "Ошибка вывода видео: " + ex.Message));
            }
            finally { ArrayPool<byte>.Shared.Return(frame); }
        }
    }

    private void ApplyPendingFrame()
    {
        byte[]? frame;
        int width;
        int height;
        lock (_frameLock)
        {
            frame = _pendingFrame;
            width = _pendingWidth;
            height = _pendingHeight;
            _pendingFrame = null;
        }

        if (frame != null)
        {
            try
            {
                if (width > 0 && height > 0 && !_closed)
                {
                    if (_bitmap == null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
                    {
                        _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                        VideoImage.Source = _bitmap;
                    }

                    // Saturation is bypassed entirely at the original 100% setting.
                    var saturation = SaturationPercent;
                    if (saturation != 100)
                        VideoFrameProcessor.ApplySaturation(frame.AsSpan(0, checked(width * height * 4)), saturation);
                    _bitmap.WritePixels(new Int32Rect(0, 0, width, height), frame, width * 4, 0);
                    EmptyLabel.Visibility = Visibility.Collapsed;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }
        }

        lock (_frameLock)
        {
            if (_pendingFrame == null)
            {
                Interlocked.Exchange(ref _updateQueued, 0);
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(ApplyPendingFrame));
            }
        }
    }

    private void D3DPanel_KeyDown(object? sender, System.Windows.Forms.KeyEventArgs e)
    {
        var keyCode = MapVirtualKeyToAndroid((int)e.KeyCode);
        if (keyCode == null) return;
        ScreenKey?.Invoke(keyCode);
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    private void NativeVideoWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var keyCode = MapVirtualKeyToAndroid(System.Windows.Input.KeyInterop.VirtualKeyFromKey(e.Key));
        if (keyCode == null) return;
        ScreenKey?.Invoke(keyCode);
        e.Handled = true;
    }

    private static string? MapVirtualKeyToAndroid(int key)
    {
        if (key >= 0x41 && key <= 0x5A) return "KEYCODE_" + (char)key;
        if (key >= 0x30 && key <= 0x39) return "KEYCODE_" + (char)key;
        if (key >= 0x70 && key <= 0x7B) return "KEYCODE_F" + (key - 0x70 + 1);
        return key switch
        {
            0x08 => "KEYCODE_DEL", 0x09 => "KEYCODE_TAB", 0x0D => "KEYCODE_ENTER",
            0x10 => "KEYCODE_SHIFT_LEFT", 0x11 => "KEYCODE_CTRL_LEFT", 0x12 => "KEYCODE_ALT_LEFT",
            0x1B => "KEYCODE_BACK", 0x20 => "KEYCODE_SPACE", 0x21 => "KEYCODE_PAGE_UP",
            0x22 => "KEYCODE_PAGE_DOWN", 0x23 => "KEYCODE_MOVE_END", 0x24 => "KEYCODE_MOVE_HOME",
            0x25 => "KEYCODE_DPAD_LEFT", 0x26 => "KEYCODE_DPAD_UP", 0x27 => "KEYCODE_DPAD_RIGHT",
            0x28 => "KEYCODE_DPAD_DOWN", 0x2D => "KEYCODE_INSERT", 0x2E => "KEYCODE_FORWARD_DEL",
            0x5B => "KEYCODE_META_LEFT", 0x5C => "KEYCODE_META_RIGHT", 0xAE => "KEYCODE_VOLUME_DOWN",
            0xAF => "KEYCODE_VOLUME_UP", 0xAD => "KEYCODE_VOLUME_MUTE", _ => null
        };
    }

    private void D3DPanel_MouseDown(object? sender, WinFormsMouseEventArgs e)
    {
        _d3dPanel.Focus();
        if (e.Button != WinFormsMouseButtons.Left || _d3dGestureStart != null) return;
        var start = new WpfPoint(e.X, e.Y);
        if (!TryMapD3DPoint(start, out _, out _)) return;
        _gestureStartedAt = Environment.TickCount64;
        _d3dGestureStart = start;
        _d3dPanel.Capture = true;
        if (TryMapD3DPoint(start, out var x, out var y)) ScreenPointer?.Invoke("DOWN", x, y);
    }

    private void D3DPanel_MouseUp(object? sender, WinFormsMouseEventArgs e)
    {
        if (e.Button != WinFormsMouseButtons.Left || _d3dGestureStart is not WpfPoint start) return;
        _d3dGestureStart = null;
        _d3dPanel.Capture = false;
        var end = new WpfPoint(e.X, e.Y);
        if (!TryMapD3DPoint(end, out var x2, out var y2) &&
            !TryMapD3DPoint(start, out x2, out y2)) return;
        ScreenPointer?.Invoke("UP", x2, y2);
    }

    private void D3DPanel_MouseMove(object? sender, WinFormsMouseEventArgs e)
    {
        if (_d3dGestureStart == null || e.Button != WinFormsMouseButtons.Left) return;
        if (TryMapD3DPoint(new WpfPoint(e.X, e.Y), out var x, out var y))
            ScreenPointer?.Invoke("MOVE", x, y);
    }

    private bool TryMapD3DPoint(WpfPoint point, out int x, out int y)
    {
        x = y = 0;
        var width = _lastFrameWidth;
        var height = _lastFrameHeight;
        var clientWidth = _d3dPanel.ClientSize.Width;
        var clientHeight = _d3dPanel.ClientSize.Height;
        if (width <= 0 || height <= 0 || clientWidth <= 0 || clientHeight <= 0) return false;
        var scale = Math.Min(clientWidth / (double)width, clientHeight / (double)height);
        var shownWidth = width * scale;
        var shownHeight = height * scale;
        var left = (clientWidth - shownWidth) / 2;
        var top = (clientHeight - shownHeight) / 2;
        var px = (point.X - left) / scale;
        var py = (point.Y - top) / scale;
        if (px < 0 || py < 0 || px >= width || py >= height) return false;
        x = (int)px;
        y = (int)py;
        return true;
    }

    private void VideoImage_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_gestureStart != null && e.LeftButton == MouseButtonState.Pressed &&
            TryMapToScreen(e.GetPosition(VideoImage), out var x, out var y))
            ScreenPointer?.Invoke("MOVE", x, y);
    }

    private void VideoImage_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_gestureStart is WpfPoint start)
        {
            _gestureStart = null;
            if (TryMapToScreen(start, out var x, out var y)) ScreenPointer?.Invoke("UP", x, y);
        }
    }

    private void VideoImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.Focus(this);
        _gestureStartedAt = Environment.TickCount64;
        _gestureStart = e.GetPosition(VideoImage);
        if (TryMapToScreen(_gestureStart.Value, out var x, out var y)) ScreenPointer?.Invoke("DOWN", x, y);
        VideoImage.CaptureMouse();
        e.Handled = true;
    }

    private void VideoImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_gestureStart is not WpfPoint start) return;
        var elapsed = (int)Math.Clamp(Environment.TickCount64 - _gestureStartedAt, 100L, 3000L);
        var end = e.GetPosition(VideoImage);
        _gestureStart = null;
        VideoImage.ReleaseMouseCapture();
        if (!TryMapToScreen(end, out var x2, out var y2) &&
            !TryMapToScreen(start, out x2, out y2)) return;
        ScreenPointer?.Invoke("UP", x2, y2);
        e.Handled = true;
    }

    private bool TryMapToScreen(WpfPoint point, out int x, out int y)
    {
        x = y = 0;
        if (_bitmap == null || VideoImage.ActualWidth <= 0 || VideoImage.ActualHeight <= 0) return false;
        var scale = Math.Min(VideoImage.ActualWidth / _bitmap.PixelWidth, VideoImage.ActualHeight / _bitmap.PixelHeight);
        var shownWidth = _bitmap.PixelWidth * scale;
        var shownHeight = _bitmap.PixelHeight * scale;
        var left = (VideoImage.ActualWidth - shownWidth) / 2;
        var top = (VideoImage.ActualHeight - shownHeight) / 2;
        var px = (point.X - left) / scale;
        var py = (point.Y - top) / scale;
        if (px < 0 || py < 0 || px >= _bitmap.PixelWidth || py >= _bitmap.PixelHeight) return false;
        x = (int)px;
        y = (int)py;
        return true;
    }

    protected override void OnClosed(EventArgs e)
    {
        lock (_frameLock)
        {
            _closed = true;
            if (_pendingFrame is not null)
            {
                ArrayPool<byte>.Shared.Return(_pendingFrame);
                _pendingFrame = null;
            }
        }
        lock (_renderLock)
        {
            if (_renderFrame != null) ArrayPool<byte>.Shared.Return(_renderFrame);
            _renderFrame = null;
        }
        VideoImage.Source = null;
        _bitmap = null;
        _d3dReady = false;
        _sharedDecodeDeviceReady.TrySetResult(IntPtr.Zero);
        _scrcpyCapture?.Dispose();
        _scrcpyCapture = null;
        _captureOverlayPanel?.Dispose();
        _captureOverlayPanel = null;
        _d3dRenderer.Dispose();
        VideoHost.Child = null;
        base.OnClosed(e);
    }
}
