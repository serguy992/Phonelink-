using System;
using System.Buffers;
using System.Windows;
using WpfImage = System.Windows.Controls.Image;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PhoneLink.Video;

/// <summary>
/// Owns the PhoneLink video surface. Decoders submit tightly packed BGRA32
/// frames through PresentFrame. A single latest-frame mailbox prevents the
/// WPF dispatcher queue from growing when decoding is faster than rendering.
/// </summary>
public sealed class VideoOutputWindow : Window
{
    private readonly System.Windows.Controls.Image _image;
    private readonly object _frameLock = new();
    private WriteableBitmap? _bitmap;
    private byte[]? _pendingFrame;
    private int _pendingWidth;
    private int _pendingHeight;
    private int _frameWidth;
    private int _frameHeight;
    private bool _renderQueued;
    private bool _disposed;

    public VideoOutputWindow()
    {
        Title = "PhoneLink — экран телефона";
        Width = 420;
        Height = 760;
        MinWidth = 240;
        MinHeight = 320;
        Background = System.Windows.Media.Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _image = new System.Windows.Controls.Image { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
        Content = _image;
        Closed += (_, _) => Dispose();
    }

    /// <summary>
    /// Copies and queues a BGRA32 frame. The producer may immediately reuse
    /// its input buffer after this method returns.
    /// </summary>
    public void PresentFrame(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
            throw new ArgumentOutOfRangeException(nameof(width), "Invalid video frame dimensions.");

        int length = checked(width * height * 4);
        if (bgra.Length != length)
            throw new ArgumentException("Frame dimensions do not match its BGRA32 buffer.", nameof(bgra));

        byte[] copy = ArrayPool<byte>.Shared.Rent(length);
        bgra.CopyTo(copy);

        bool schedule;
        lock (_frameLock)
        {
            if (_disposed)
            {
                ArrayPool<byte>.Shared.Return(copy);
                return;
            }

            if (_pendingFrame is not null)
                ArrayPool<byte>.Shared.Return(_pendingFrame);

            _pendingFrame = copy;
            _pendingWidth = width;
            _pendingHeight = height;
            schedule = !_renderQueued;
            _renderQueued = true;
        }

        if (schedule)
            Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(RenderLatestFrame));
    }

    private void RenderLatestFrame()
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
            _renderQueued = false;
        }

        if (frame is null)
            return;

        try
        {
            if (_disposed || !IsVisible && !IsLoaded)
                return;

            if (_bitmap is null || width != _frameWidth || height != _frameHeight)
            {
                _frameWidth = width;
                _frameHeight = height;
                _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                _image.Source = _bitmap;
            }

            _bitmap.WritePixels(new Int32Rect(0, 0, width, height), frame, width * 4, 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private void Dispose()
    {
        byte[]? pending;
        lock (_frameLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            pending = _pendingFrame;
            _pendingFrame = null;
        }

        if (pending is not null)
            ArrayPool<byte>.Shared.Return(pending);
    }
}
