using System.Diagnostics;
using System.IO;
using System.Net;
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
    private NativeVideoReceiver? _nativeReceiver;
    private NativeVideoWindow? _videoWindow;
    private CancellationTokenSource? _nativeConnectCts;
    private readonly DispatcherTimer _deviceTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly SemaphoreSlim _stopLock = new(1, 1);
    private bool _loadingSettings;
    private bool _dark = true;
    private bool _allowClose;
    private bool _gameModeChangeGuard;
public MainWindow()
    {
        InitializeComponent();
        ProfileBox.ItemsSource = new[] { "Экономичный", "Сбалансированный", "Высокое качество", "Максимальная плавность", "Ручная настройка" };
        ProfileBox.SelectedIndex = 1;
        _deviceTimer.Tick += async (_, _) => await RefreshDevicesAsync();
        Loaded += async (_, _) =>
        {
            LoadSettings();
            await RefreshDevicesAsync();
            _deviceTimer.Start();
        };
        Closing += async (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            _deviceTimer.Stop();
            DeviceStatus.Text = "Завершение Phone Link…";
            await StopStreamAsync();
            SaveSettings();
            _allowClose = true;
            Close();
        };
    }

    private string AdbPath => Path.Combine(_baseDir, "platform-tools", "adb.exe");
    private string FfmpegPath => Path.Combine(_baseDir, "ffmpeg.exe");
    private string CaptureApkPath => Path.Combine(_baseDir, "PhoneLink.Capture.apk");

    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private async Task RefreshDevicesAsync()
    {
        // Avoid polling ADB while the native video receiver is active.
        if (_nativeReceiver != null) return;
        if (!await _refreshLock.WaitAsync(0)) return;
        try
        {
            if (!File.Exists(AdbPath))
            {
                DeviceStatus.Text = "Не найдены ADB-файлы. Переустановите Phone Link.";
                return;
            }

            var result = await RunCaptureAsync(AdbPath, "devices");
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
                0 => "Телефон не найден. Проверьте USB или беспроводную отладку.",
                1 => "Телефон подключён и готов.",
                _ => $"Найдено устройств: {devices.Length}. Выберите нужное."
            };
        }
        catch (Exception ex) { DeviceStatus.Text = "Ошибка ADB: " + ex.Message; }
        finally { _refreshLock.Release(); }
    }

    private static async Task<string> RunCaptureAsync(string exe, string args)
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
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        try
        {
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("ADB не ответил за 5 секунд. Попробуйте обновить список устройств.");
        }
        var output = await stdout;
        var error = await stderr;
        if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException(error);
        return output;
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
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(5000))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("ADB не ответил за 5 секунд. Попробуйте обновить список устройств.");
        }
        Task.WaitAll(stdout, stderr);
        if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout.Result))
            throw new InvalidOperationException(stderr.Result);
        return stdout.Result;
    }


    private static string RunCapture(string exe, IReadOnlyList<string> args)
    {
        using var p = new Process();
        p.StartInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) p.StartInfo.ArgumentList.Add(arg);
        p.Start();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10000))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("ADB не ответил за 10 секунд.");
        }
        Task.WaitAll(stdout, stderr);
        if (p.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout.Result))
            throw new InvalidOperationException(stderr.Result);
        return stdout.Result;
    }

    private void ConnectionMode_Changed(object sender, RoutedEventArgs e)
    {
        if (UsbConnectionPanel == null || WifiConnectionPanel == null) return;
        var useWifi = WifiModeRadio.IsChecked == true;
        UsbConnectionPanel.Visibility = useWifi ? Visibility.Collapsed : Visibility.Visible;
        WifiConnectionPanel.Visibility = useWifi ? Visibility.Visible : Visibility.Collapsed;
        if (useWifi)
            WifiStatus.Text = "Включите беспроводную отладку на телефоне и выполните сопряжение.";
        else
            DeviceStatus.Text = "Подключите телефон кабелем USB и нажмите «Обновить».";
    }

    private static bool TryParseWifiEndpoint(string value, out string endpoint)
    {
        endpoint = string.Empty;
        var text = value.Trim();
        var separator = text.LastIndexOf(':');
        if (separator <= 0 || separator == text.Length - 1) return false;

        var host = text[..separator].Trim();
        var portText = text[(separator + 1)..].Trim();
        if (host.StartsWith("[") && host.EndsWith("]"))
            host = host[1..^1];

        if (!IPAddress.TryParse(host, out _) ||
            !int.TryParse(portText, out var port) || port is < 1 or > 65535)
            return false;

        endpoint = text;
        return true;
    }

    private async Task<string> RunAdbControlAsync(params string[] args)
    {
        if (!File.Exists(AdbPath))
            throw new FileNotFoundException("Не найден adb.exe. Переустановите Phone Link.", AdbPath);

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(AdbPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("ADB не получил ответ за 60 секунд. Проверьте, что телефон и ПК в одной Wi-Fi-сети, беспроводная отладка включена, IP и порт введены с соответствующего экрана Android, а VPN или гостевая сеть не блокируют связь.");
        }

        await Task.WhenAll(stdoutTask, stderrTask);
        var output = stdoutTask.Result.Trim();
        var error = stderrTask.Result.Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? output : error);

        return string.Join(Environment.NewLine, new[] { output, error }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private async void WifiPair_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseWifiEndpoint(WifiPairEndpointBox.Text, out var endpoint))
        {
            WifiStatus.Text = "Введите IP-адрес и порт сопряжения, например 192.168.1.25:37123.";
            return;
        }

        var code = WifiPairCodeBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(code) || code.Any(ch => !char.IsDigit(ch)))
        {
            WifiStatus.Text = "Введите цифровой код сопряжения, показанный на телефоне.";
            return;
        }

        WifiStatus.Text = "Выполняется сопряжение… Это может занять до 60 секунд. Проверьте, что введены адрес и порт именно из окна сопряжения.";
        try
        {
            var output = await RunAdbControlAsync("pair", endpoint, code);
            WifiStatus.Text = string.IsNullOrWhiteSpace(output)
                ? "Сопряжение выполнено. Теперь введите основной IP-адрес и порт беспроводной отладки ниже."
                : "Сопряжение выполнено: " + output;
        }
        catch (Exception ex)
        {
            WifiStatus.Text = "Не удалось выполнить сопряжение: " + ex.Message;
        }
    }

    private async void WifiDiscover_Click(object sender, RoutedEventArgs e)
    {
        WifiStatus.Text = "Ищем Android-устройства в локальной Wi-Fi-сети…";
        try
        {
            // ADB mDNS обнаруживает сервисы беспроводной отладки Android.
            var output = await RunAdbControlAsync("mdns", "services");
            var discovered = new List<WifiDiscoveredDevice>();
            foreach (var line in output.Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase))
                    continue;

                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var endpoint = parts.LastOrDefault(part => TryParseWifiEndpoint(part, out _));
                if (endpoint == null) continue;

                var name = parts.FirstOrDefault(part => part.StartsWith("adb-", StringComparison.OrdinalIgnoreCase))
                    ?? "Android";
                if (discovered.All(item => !string.Equals(item.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase)))
                    discovered.Add(new WifiDiscoveredDevice(name, endpoint));
            }

            WifiDiscoveredBox.ItemsSource = discovered;
            if (discovered.Count > 0)
            {
                WifiDiscoveredBox.SelectedIndex = 0;
                WifiStatus.Text = $"Найдено устройств: {discovered.Count}. Выберите телефон и нажмите «Подключить найденное устройство».";
            }
            else
            {
                WifiStatus.Text = "Устройства не найдены. Убедитесь, что телефон и ПК в одной Wi-Fi-сети, включена «Беспроводная отладка» и телефон уже сопряжён с этим ПК. Для первого подключения выполните сопряжение по коду ниже.";
            }
        }
        catch (Exception ex)
        {
            WifiStatus.Text = "Не удалось выполнить поиск Wi-Fi-устройств: " + ex.Message;
        }
    }

    private async void WifiConnectDiscovered_Click(object sender, RoutedEventArgs e)
    {
        if (WifiDiscoveredBox.SelectedItem is not WifiDiscoveredDevice device)
        {
            WifiStatus.Text = "Сначала нажмите «Найти устройства» и выберите найденный телефон.";
            return;
        }

        WifiStatus.Text = $"Подключаемся к {device.Endpoint}…";
        try
        {
            var output = await RunAdbControlAsync("connect", device.Endpoint);
            if (output.Contains("unable to connect", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("failed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(output);

            WifiStatus.Text = "Wi-Fi подключён: " + (string.IsNullOrWhiteSpace(output) ? device.Endpoint : output);
            await RefreshDevicesAsync();
            if (DeviceBox.Items.Contains(device.Endpoint))
                DeviceBox.SelectedItem = device.Endpoint;
        }
        catch (Exception ex)
        {
            WifiStatus.Text = "Не удалось подключиться к найденному устройству: " + ex.Message;
        }
    }

    private sealed record WifiDiscoveredDevice(string Name, string Endpoint)
    {
        public override string ToString() => $"{Name} — {Endpoint}";
    }

    private async void WifiConnect_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseWifiEndpoint(WifiConnectEndpointBox.Text, out var endpoint))
        {
            WifiStatus.Text = "Введите основной IP-адрес и порт беспроводной отладки, например 192.168.1.25:42117.";
            return;
        }

        WifiStatus.Text = "Подключаемся по Wi-Fi… Это может занять до 60 секунд. Используйте основной порт беспроводной отладки, а не порт сопряжения.";
        try
        {
            var output = await RunAdbControlAsync("connect", endpoint);
            if (output.Contains("unable to connect", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("failed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(output);

            WifiStatus.Text = "Wi-Fi подключён: " + (string.IsNullOrWhiteSpace(output) ? endpoint : output);
            await RefreshDevicesAsync();
            var wirelessSerial = endpoint;
            if (DeviceBox.Items.Contains(wirelessSerial))
                DeviceBox.SelectedItem = wirelessSerial;
        }
        catch (Exception ex)
        {
            WifiStatus.Text = "Не удалось подключиться по Wi-Fi: " + ex.Message;
        }
    }

    private void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MaxSizeBox == null || ProfileBox.SelectedIndex < 0) return;
        var values = ProfileBox.SelectedIndex switch
        {
            0 => (960, 20, "2M"),
            1 => (1280, 30, "4M"),
            2 => (1600, 30, "8M"),
            3 => (1280, 60, "8M"),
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

    private void SetConnectionStatus(string message)
    {
        if (ConnectionStatus != null) ConnectionStatus.Text = message;
        if (DeviceStatus != null) DeviceStatus.Text = message;
        if (WifiStatus != null) WifiStatus.Text = message;
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_nativeReceiver != null)
        {
            SetConnectionStatus( "Собственный видеоприёмник уже запущен.");
            return;
        }
        if (DeviceBox.SelectedItem is not string serial)
        {
            SetConnectionStatus( "Сначала подключите телефон и нажмите «Обновить».");
            _ = RefreshDevicesAsync();
            return;
        }
        if (!File.Exists(CaptureApkPath))
        {
            SetConnectionStatus( "Не найден PhoneLink.Capture.apk. Нужна сборка установщика с Android-компаньоном.");
            return;
        }
        if (!File.Exists(FfmpegPath))
        {
            SetConnectionStatus( "Не найден встроенный H.264-декодер ffmpeg.exe. Переустановите Phone Link.");
            return;
        }

        try
        {
            SetConnectionStatus( "Подготавливаем собственное подключение PhoneLink…");
            try { await RunAdbControlAsync("-s", serial, "forward", "--remove", "tcp:27183"); } catch { }
            await RunAdbControlAsync("-s", serial, "forward", "tcp:27183", "tcp:27183");
            string install;
            try
            {
                install = await RunAdbControlAsync("-s", serial, "install", "-r", CaptureApkPath);
            }
            catch (Exception ex) when (ex.Message.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase))
            {
                SetConnectionStatus("Обнаружена старая версия PhoneLink Capture с другой подписью. Удаляем конфликтующую версию…");
                // Android cannot update an APK signed with a different certificate.
                // The companion app has no user-created content; reinstall it cleanly.
                await RunAdbControlAsync("-s", serial, "uninstall", "com.phonelink.capture");
                SetConnectionStatus("Старая версия удалена. Устанавливаем новый PhoneLink Capture…");
                install = await RunAdbControlAsync("-s", serial, "install", CaptureApkPath);
            }
            if (install.Contains("Failure", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(install);

            await RunAdbControlAsync("-s", serial, "shell", "am", "start", "-n",
                "com.phonelink.capture/.MainActivity");

            _videoWindow = new NativeVideoWindow
            {
                Topmost = AlwaysOnTopCheck.IsChecked == true,
                SaturationPercent = (int)Math.Round(SaturationSlider.Value)
            };
            _videoWindow.ScreenGesture += (x1, y1, x2, y2, duration) => _ = SendScreenGestureAsync(serial, x1, y1, x2, y2, duration);
            _videoWindow.Closed += (_, _) => { if (_nativeReceiver != null) _ = StopStreamAsync(); };
            _videoWindow.Show();

            var receiver = new NativeVideoReceiver(FfmpegPath);
            _nativeReceiver = receiver;
            _nativeConnectCts = new CancellationTokenSource();
            var connectToken = _nativeConnectCts.Token;
            receiver.FrameReady += (frame, width, height) =>
                _videoWindow?.PresentFrame(frame, width, height);
            receiver.StatusChanged += message => Dispatcher.BeginInvoke(() => SetConnectionStatus( message));

            SetConnectionStatus( "На телефоне нажмите «Разрешить передачу экрана» и подтвердите системный запрос Android.");
            var deadline = DateTime.UtcNow.AddSeconds(90);
            Exception? lastError = null;
            var attempt = 0;
            while (DateTime.UtcNow < deadline && !connectToken.IsCancellationRequested)
            {
                attempt++;
                try
                {
                    SetConnectionStatus( $"Подключаемся к видеосерверу телефона… попытка {attempt}.");
                    await receiver.StartAsync("127.0.0.1", 27183, connectToken);
                    SetConnectionStatus( "Собственный видеоприёмник PhoneLink подключён.");
                    SaveSettings();
                    return;
                }
                catch (OperationCanceledException) when (connectToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    lastError = ex;
                    SetConnectionStatus( $"Нет видеопотока (попытка {attempt}): {ex.Message}");
                    await Task.Delay(1000, connectToken);
                }
            }

            if (connectToken.IsCancellationRequested) return;
            throw new TimeoutException("Не удалось получить видеопоток за 90 секунд. Убедитесь, что на телефоне разрешён захват экрана. " + lastError?.Message);
        }
        catch (OperationCanceledException)
        {
            SetConnectionStatus( "Трансляция остановлена.");
        }
        catch (Exception ex)
        {
            await StopStreamAsync();
            SetConnectionStatus( "Не удалось запустить собственный видеоприёмник: " + ex.Message);
        }
    }

    private async Task SendScreenGestureAsync(string serial, int x1, int y1, int x2, int y2, int duration)
    {
        try
        {
            if (duration == 0)
                await RunAdbControlAsync("-s", serial, "shell", "input", "tap", x1.ToString(), y1.ToString());
            else
                await RunAdbControlAsync("-s", serial, "shell", "input", "swipe",
                    x1.ToString(), y1.ToString(), x2.ToString(), y2.ToString(), duration.ToString());
        }
        catch (Exception ex)
        {
            Dispatcher.BeginInvoke(() => SetConnectionStatus("Не удалось передать касание на телефон: " + ex.Message));
        }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        DeviceStatus.Text = "Останавливаем трансляцию…";
        await StopStreamAsync();
        DeviceStatus.Text = "Трансляция остановлена.";
    }

    private async Task StopStreamAsync()
    {
        await _stopLock.WaitAsync();
        try
        {
            var connectCts = _nativeConnectCts;
            _nativeConnectCts = null;
            try { connectCts?.Cancel(); } catch { }
            var receiver = _nativeReceiver;
            _nativeReceiver = null;
            if (receiver != null)
            {
                await receiver.StopAsync();
                await receiver.DisposeAsync();
            }
            connectCts?.Dispose();

            var window = _videoWindow;
            _videoWindow = null;
            if (window != null && window.IsVisible)
                await Dispatcher.InvokeAsync(() => window.Close());

        }
        finally
        {
            _stopLock.Release();
        }
    }


    private void GameModeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || _gameModeChangeGuard) return;
        _gameModeChangeGuard = true;
        try { SaveSettings(); }
        finally { _gameModeChangeGuard = false; }
    }

    private string? _downloadFolder;
    private string _currentPhoneFolder = "/sdcard";

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private async Task<string> RunAdbAsync(params string[] args)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(AdbPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? output : error);
        return output;
    }

    private async Task LoadPhoneFolderAsync(string path)
    {
        if (DeviceBox.SelectedItem is not string serial)
        {
            FilesStatus.Text = "Сначала подключите телефон по USB или Wi-Fi.";
            return;
        }
        if (!Directory.Exists(Path.GetDirectoryName(AdbPath)) || !File.Exists(AdbPath))
        {
            FilesStatus.Text = "Не найден ADB. Переустановите Phone Link.";
            return;
        }

        path = string.IsNullOrWhiteSpace(path) ? "/sdcard" : path.Trim();
        if (!path.StartsWith('/')) path = "/sdcard/" + path;
        path = path.TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        FilesStatus.Text = "Читаем содержимое папки телефона…";
        try
        {
            var output = await RunAdbAsync("-s", serial, "shell", "ls -1Ap " + ShellQuote(path));
            var entries = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd())
                .Where(line => line.Length > 0 && line != "./" && line != "../")
                .Select(line =>
                {
                    bool isDirectory = line.EndsWith('/');
                    string name = isDirectory ? line[..^1] : line;
                    return new PhoneFileEntry(name, name + (isDirectory ? "/" : ""), isDirectory,
                        path == "/" ? "/" + name : path + "/" + name);
                })
                .OrderByDescending(entry => entry.IsDirectory)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            _currentPhoneFolder = path;
            PhonePathBox.Text = path;
            PhoneFilesList.ItemsSource = entries;
            FilesStatus.Text = $"Папка открыта. Элементов: {entries.Count}. Двойной щелчок — открыть папку.";
        }
        catch (Exception ex)
        {
            FilesStatus.Text = "Не удалось прочитать папку: " + ex.Message;
        }
    }

    private async void RefreshFiles_Click(object sender, RoutedEventArgs e) =>
        await LoadPhoneFolderAsync(_currentPhoneFolder);

    private async void GoToFolder_Click(object sender, RoutedEventArgs e) =>
        await LoadPhoneFolderAsync(PhonePathBox.Text);

    private async void UpFolder_Click(object sender, RoutedEventArgs e)
    {
        var parent = _currentPhoneFolder.TrimEnd('/');
        int slash = parent.LastIndexOf('/');
        await LoadPhoneFolderAsync(slash <= 0 ? "/" : parent[..slash]);
    }

    private async void PhoneFilesList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (PhoneFilesList.SelectedItem is PhoneFileEntry entry && entry.IsDirectory)
            await LoadPhoneFolderAsync(entry.RemotePath);
    }

    private void ChooseDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Выберите папку для файлов с телефона",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            _downloadFolder = dialog.FolderName;
            DownloadFolderStatus.Text = _downloadFolder;
        }
    }

    private async void DownloadFiles_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceBox.SelectedItem is not string serial)
        {
            FilesStatus.Text = "Сначала подключите телефон по USB или Wi-Fi.";
            return;
        }
        if (string.IsNullOrWhiteSpace(_downloadFolder))
        {
            FilesStatus.Text = "Сначала выберите папку на компьютере.";
            return;
        }
        var selected = PhoneFilesList.SelectedItems.Cast<PhoneFileEntry>().ToList();
        if (selected.Count == 0)
        {
            FilesStatus.Text = "Выберите файлы или папки для копирования.";
            return;
        }

        int completed = 0;
        try
        {
            foreach (var entry in selected)
            {
                FilesStatus.Text = $"Копирование {completed + 1} из {selected.Count}: {entry.Name}";
                await RunAdbAsync("-s", serial, "pull", entry.RemotePath, _downloadFolder);
                completed++;
            }
            FilesStatus.Text = $"Готово. Скопировано элементов: {completed}. Оригиналы на телефоне сохранены.";
        }
        catch (Exception ex)
        {
            FilesStatus.Text = $"Скопировано {completed} из {selected.Count}. Ошибка: {ex.Message}";
        }
    }


    private string[] _uploadFiles = Array.Empty<string>();

    private void ChooseUploadFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите файлы для отправки на телефон",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
        {
            _uploadFiles = dialog.FileNames;
            UploadFilesStatus.Text = $"Выбрано файлов: {_uploadFiles.Length}";
        }
    }

    private async void UploadFiles_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceBox.SelectedItem is not string serial)
        {
            FilesStatus.Text = "Сначала подключите телефон по USB или Wi-Fi.";
            return;
        }
        if (_uploadFiles.Length == 0)
        {
            FilesStatus.Text = "Сначала выберите файлы на компьютере.";
            return;
        }

        var destination = string.IsNullOrWhiteSpace(_currentPhoneFolder) ? "/sdcard" : _currentPhoneFolder;
        int completed = 0;
        try
        {
            foreach (var file in _uploadFiles)
            {
                FilesStatus.Text = $"Отправка на телефон {completed + 1} из {_uploadFiles.Length}: {Path.GetFileName(file)}";
                await RunAdbAsync("-s", serial, "push", file, destination);
                completed++;
            }
            FilesStatus.Text = $"Готово. На телефон скопировано файлов: {completed}. Исходники на ПК сохранены.";
            UploadFilesStatus.Text = "Передача завершена.";
            await LoadPhoneFolderAsync(destination);
        }
        catch (Exception ex)
        {
            FilesStatus.Text = $"Отправлено {completed} из {_uploadFiles.Length}. Ошибка: {ex.Message}";
        }
    }

    private sealed record PhoneFileEntry(string Name, string DisplayName, bool IsDirectory, string RemotePath);


    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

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
            AlwaysOnTopCheck.IsChecked = s.AlwaysOnTop;
            GamepadCheck.IsChecked = s.Gamepad;
            GameModeCheck.IsChecked = s.GameMode;
            ScaleSlider.Value = Math.Clamp(s.Scale, 80, 130);
            SaturationSlider.Value = Math.Clamp(s.Saturation, 0, 200);
            SaturationValue.Text = $"{SaturationSlider.Value:0}%";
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
                GamepadCheck.IsChecked == true, GameModeCheck.IsChecked == true, ScaleSlider.Value, _dark,
                AlwaysOnTopCheck.IsChecked == true, SaturationSlider.Value);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(s));
        }
        catch { }
    }

    private void SaturationSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SaturationValue != null) SaturationValue.Text = $"{e.NewValue:0}%";
        if (_videoWindow != null) _videoWindow.SaturationPercent = (int)Math.Round(e.NewValue);
        if (!_loadingSettings) SaveSettings();
    }

    private void WindowOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_videoWindow != null) _videoWindow.Topmost = AlwaysOnTopCheck.IsChecked == true;
        if (!_loadingSettings) SaveSettings();
    }

    private sealed record Settings(int Profile, string MaxSize, string Fps, string Bitrate,
        bool Audio, bool ScreenOff, bool Gamepad, bool GameMode, double Scale, bool Dark,
        bool AlwaysOnTop = false, double Saturation = 100);
}
