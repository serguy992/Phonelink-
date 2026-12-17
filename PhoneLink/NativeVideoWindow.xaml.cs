using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PhoneLink;

public partial class NativeVideoWindow : Window
{
    public NativeVideoWindow()
    {
        InitializeComponent();
    }

    public void PresentFrame(byte[] bgra, int width, int height)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => PresentFrame(bgra, width, height));
            return;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            bgra, width * 4);
        bitmap.Freeze();
        VideoImage.Source = bitmap;
        EmptyLabel.Visibility = Visibility.Collapsed;
    }

    protected override void OnClosed(EventArgs e)
    {
        VideoImage.Source = null;
        base.OnClosed(e);
    }
}
