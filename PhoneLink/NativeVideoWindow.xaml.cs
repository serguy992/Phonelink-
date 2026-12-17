using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PhoneLink;

public partial class NativeVideoWindow : Window
{
    private readonly object _frameLock = new();
    private byte[]? _pendingFrame;
    private int _pendingWidth;
    private int _pendingHeight;
    private int _updateQueued;
    private WriteableBitmap? _bitmap;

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
            _pendingFrame = bgra;
            _pendingWidth = width;
            _pendingHeight = height;
        }

        if (Interlocked.Exchange(ref _updateQueued, 1) == 0)
            Dispatcher.BeginInvoke(new Action(ApplyPendingFrame));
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

        if (frame != null && width > 0 && height > 0)
        {
            if (_bitmap == null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
            {
                _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                VideoImage.Source = _bitmap;
            }

            _bitmap.WritePixels(new Int32Rect(0, 0, width, height), frame, width * 4, 0);
            EmptyLabel.Visibility = Visibility.Collapsed;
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

    protected override void OnClosed(EventArgs e)
    {
        lock (_frameLock) _pendingFrame = null;
        VideoImage.Source = null;
        _bitmap = null;
        base.OnClosed(e);
    }
}
