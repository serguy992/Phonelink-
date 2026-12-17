using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PhoneLink.Video;

/// <summary>
/// Owns the PhoneLink video surface. Decoders submit tightly packed BGRA32
/// frames through PresentFrame; UI updates are marshalled to the WPF thread.
/// </summary>
public sealed class VideoOutputWindow : Window
{
    private readonly Image _image;
    private WriteableBitmap? _bitmap;
    private int _frameWidth;
    private int _frameHeight;

    public VideoOutputWindow()
    {
        Title = "PhoneLink — экран телефона";
        Width = 420;
        Height = 760;
        MinWidth = 240;
        MinHeight = 320;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _image = new Image { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
        Content = _image;
    }

    /// <summary>
    /// Presents one BGRA32 frame. The caller retains ownership of its array.
    /// Frames with invalid dimensions or payload sizes are rejected.
    /// </summary>
    public void PresentFrame(byte[] bgra, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        if (width <= 0 || height <= 0 || (long)width * height * 4 != bgra.LongLength)
            throw new ArgumentException("Frame dimensions do not match its BGRA32 buffer.", nameof(bgra));

        byte[] snapshot = (byte[])bgra.Clone();
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            if (_bitmap is null || width != _frameWidth || height != _frameHeight)
            {
                _frameWidth = width;
                _frameHeight = height;
                _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                _image.Source = _bitmap;
            }

            _bitmap.WritePixels(new Int32Rect(0, 0, width, height), snapshot, width * 4, 0);
        }));
    }
}
