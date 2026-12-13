using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PhoneLink;

public partial class MainWindow : Window
{
    private readonly string _baseDir = AppContext.BaseDirectory;
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhoneLink", "settings.json");
    private Process? _streamProcess;
    private readonly DispatcherTimer _deviceTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _loadingSettings;
    private bool _dark = true;

    public MainWindow()
    {
        InitializeComponent();
        ProfileBox.ItemsSource = new[] { "Экономичный", "Сбалансированный", "Высокое качество", "Максимальная плавность", "Ручная настройка" };
        ProfileBox.SelectedIndex = 1;
        _deviceTimer.Tick += (_, _) => RefreshDevices();
        Loaded += (_, _) =>
        {
            LoadSettings();
            RefreshDevices();
            _deviceTimer.Start();
        };
        Closing += (_, _) => { _deviceTimer.Stop(); StopStream(); SaveSettings(); };
    }

    private string AdbPath => Path.Combine(_baseDir, "platform-tools", "adb.exe");
    private string ScrcpyPath => Path.Combine(_baseDir, "scrcpy", "scrcpy.exe");

    private void RefreshDevices()
    {
        if (!File.Exists(AdbPath))
        {
            DeviceStatus.Text = "Не найдены ADB-файлы. Переустановите Phone Link.";
            return;
        }

        try
        {
            var result = RunCapture(AdbPath, "devices");
            var devices = result.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Skip(1)
                .Select(x => x.Trim().Split('\t'))
                .Where(x => x.Length >= 2 && x[1] == "device")
                .Select(x => x[0])
                .ToArray();

            var previous = DeviceBox.SelectedItem as string;
            DeviceBox.ItemsSource = devices;
            if (previous != null && devices.Contains(previous)) DeviceBox.SelectedItem = previous;
            else if (devices.Length > 0) DeviceBox.SelectedIndex = 0;

            DeviceStatus.Text = devices.Length switch
            {
                0 => "Телефон не найден. Проверьте USB и отладку по USB.",
                1 => "Телефон подключён и готов.",
                _ => $"Найдено устройств: {devices.Length}. Выберите нужное."
            };
        }
        catch (Exception ex) { DeviceStatus.Text = "Ошибка ADB: " + ex.Message; }
    }

    private static string RunCapture(string exe, string args)
    {
        using var p = new Process();
        p.StartInfo = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        p.Start();
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit(5000);
        if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(output)) throw new InvalidOperationException(error);
        return output;
    }

    private void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MaxSizeBox == null || ProfileBox.SelectedIndex < 0) return;
        var values = ProfileBox.SelectedIndex switch
        {
            0 => (960, 20, "2M"),
            1 => (1280, 30, "4M"),
            2 => (1600, 30, "8M"),
            3 => (1280, 60, "12M"),
            _ => (1280, 30, "4M")
        };
        if (ProfileBox.SelectedIndex != 4)
        {
            MaxSizeBox.Text = values.Item1.ToString();
            FpsBox.Text = values.Item2.ToString();
            BitrateBox.Text = values.Item3;
        }
        SaveSettings();
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_streamProcess is { HasExited: false })
        {
            DeviceStatus.Text = "Трансляция уже запущена.";
            return;
        }
        if (!File.Exists(ScrcpyPath))
        {
            DeviceStatus.Text = "Не найдены файлы scrcpy. Переустановите программу.";
            return;
        }
        if (DeviceBox.SelectedItem is not string serial)
        {
            DeviceStatus.Text = "Сначала подключите телефон и нажмите «Обновить».";
            RefreshDevices();
            return;
        }
        if (!int.TryParse(MaxSizeBox.Text, out var maxSize) || maxSize < 480 || maxSize > 4096 ||
            !int.TryParse(FpsBox.Text, out var fps) || fps < 5 || fps > 120 ||
            string.IsNullOrWhiteSpace(BitrateBox.Text))
        {
            DeviceStatus.Text = "Проверьте параметры качества: разрешение, FPS и битрейт.";
            return;
        }

        var args = new List<string>
        {
            "-s", serial,
            "--max-size", maxSize.ToString(),
            "--max-fps", fps.ToString(),
            "--video-bit-rate", BitrateBox.Text.Trim()
        };
        if (AudioCheck.IsChecked != true) args.Add("--no-audio");
        if (ScreenOffCheck.IsChecked == true) args.Add("--turn-screen-off");

        try
        {
            _streamProcess = new Process
            {
                StartInfo = new ProcessStartInfo(ScrcpyPath)
                {
                    WorkingDirectory = Path.GetDirectoryName(ScrcpyPath)!,
                    UseShellExecute = false,
                    CreateNoWindow = false
                }
            };
            foreach (var arg in args) _streamProcess.StartInfo.ArgumentList.Add(arg);
            _streamProcess.EnableRaisingEvents = true;
            _streamProcess.Exited += (_, _) => Dispatcher.Invoke(() =>
            {
                DeviceStatus.Text = "Трансляция завершена.";
                _streamProcess?.Dispose();
                _streamProcess = null;
            });
            _streamProcess.Start();
            DeviceStatus.Text = "Трансляция запущена. Окно scrcpy появится отдельно.";
            SaveSettings();
        }
        catch (Exception ex) { DeviceStatus.Text = "Не удалось запустить трансляцию: " + ex.Message; }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopStream();

    private void StopStream()
    {
        try
        {
            if (_streamProcess is { HasExited: false }) _streamProcess.Kill(true);
            _streamProcess?.Dispose();
            _streamProcess = null;
        }
        catch { }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshDevices();

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        _dark = !_dark;
        ApplyTheme();
        SaveSettings();
    }

    private void ApplyTheme()
    {
        var bg = _dark ? Color.FromRgb(28, 31, 38) : Colors.WhiteSmoke;
        var fg = _dark ? Brushes.WhiteSmoke : Brushes.Black;
        Root.Background = new SolidColorBrush(bg);
        foreach (var element in FindVisualChildren<Control>(Root))
        {
            element.Foreground = fg;
            if (element is TextBox or ComboBox) element.Background = _dark ? new SolidColorBrush(Color.FromRgb(45, 49, 58)) : Brushes.White;
        }
        ThemeButton.Content = _dark ? "Тёмная тема" : "Светлая тема";
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) yield return t;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    private void ScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Root == null || ScaleValue == null) return;
        Root.LayoutTransform = new ScaleTransform(e.NewValue / 100.0, e.NewValue / 100.0);
        ScaleValue.Text = $"{e.NewValue:0}%";
        if (!_loadingSettings) SaveSettings();
    }

    private void LoadSettings()
    {
        _loadingSettings = true;
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath));
            if (s == null) return;
            ProfileBox.SelectedIndex = Math.Clamp(s.Profile, 0, 4);
            MaxSizeBox.Text = s.MaxSize;
            FpsBox.Text = s.Fps;
            BitrateBox.Text = s.Bitrate;
            AudioCheck.IsChecked = s.Audio;
            ScreenOffCheck.IsChecked = s.ScreenOff;
            ScaleSlider.Value = Math.Clamp(s.Scale, 80, 130);
            _dark = s.Dark;
            ApplyTheme();
        }
        catch { }
        finally { _loadingSettings = false; }
    }

    private void SaveSettings()
    {
        if (_loadingSettings || ProfileBox == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var s = new Settings(ProfileBox.SelectedIndex, MaxSizeBox.Text, FpsBox.Text,
                BitrateBox.Text, AudioCheck.IsChecked == true, ScreenOffCheck.IsChecked == true,
                ScaleSlider.Value, _dark);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(s));
        }
        catch { }
    }

    private sealed record Settings(int Profile, string MaxSize, string Fps, string Bitrate,
        bool Audio, bool ScreenOff, double Scale, bool Dark);
}
