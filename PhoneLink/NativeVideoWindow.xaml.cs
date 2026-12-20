using System.Threading;
using System.Buffers;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;
using PhoneLink.Video;

namespace PhoneLink;

public partial class NativeVideoWindow : Window
{
    private readonly object _frameLock = new();
    private byte[]? _pendingFrame;
    private int _pendingWidth;
    private int _pendingHeight;
    private int _updateQueued;
    private WriteableBitmap? _bitmap;
    private Point? _gestureStart;
    private int _saturationPercent = 100;
    private bool _closed;
    public event Action<int, int, int, int, int>? ScreenGesture;

    public int SaturationPercent
    {
        get => Volatile.Read(ref _saturationPercent);
        set => Volatile.Write(ref _saturationPercent, Math.Clamp(value, 0, 200));
    }

    public NativeVideoWindow()
    {
        InitializeComponent();
    }

    // Keep only the newest frame. If rendering falls behind, stale frames are dropped
    // instead of building an ever-growing Dispatcher queue.
    public void PresentFrame(byte[] bgra, int width, int height)
    {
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

    private void VideoImage_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _gestureStart = e.GetPosition(VideoImage);
        VideoImage.CaptureMouse();
        e.Handled = true;
    }

    private void VideoImage_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_gestureStart is not Point start) return;
        var end = e.GetPosition(VideoImage);
        _gestureStart = null;
        VideoImage.ReleaseMouseCapture();
        if (_bitmap == null) return;
        if (!TryMapToScreen(start, out var x1, out var y1) ||
            !TryMapToScreen(end, out var x2, out var y2)) return;
        var distance = Math.Abs(x2 - x1) + Math.Abs(y2 - y1);
        ScreenGesture?.Invoke(x1, y1, x2, y2, distance < 12 ? 0 : 250);
        e.Handled = true;
    }

    private bool TryMapToScreen(Point point, out int x, out int y)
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
        VideoImage.Source = null;
        _bitmap = null;
        base.OnClosed(e);
    }
}
