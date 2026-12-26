using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PhoneLink;

/// <summary>Runs and supervises the official Windows scrcpy client.</summary>
public sealed class ScrcpyClientController : IAsyncDisposable
{
    public const string Version = "5.2";
    private readonly string _clientPath;
    private readonly string _saturationPath;
    private Process? _process;
    private readonly object _gate = new();
    public event Action? Exited;
    public event Action<int, int>? VideoSizeChanged;

    public ScrcpyClientController(string baseDirectory)
    {
        _clientPath = Path.Combine(baseDirectory, "scrcpy", "scrcpy.exe");
        _saturationPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhoneLink", "saturation.cfg");
        SetSaturation(100);
    }

    public bool IsRunning
    {
        get { lock (_gate) return _process is { HasExited: false }; }
    }

    public void Start(string serial, int maxSize, int maxFps, int videoBitRate,
        bool stayAwake = true, bool alwaysOnTop = false,
        string windowTitle = "PhoneLink", bool lowLatency = false, bool audioEnabled = true, bool gamepadEnabled = false, int saturationPercent = 100)
    {
        if (IsRunning) throw new InvalidOperationException("Клиент scrcpy уже запущен.");
        if (!File.Exists(_clientPath))
            throw new FileNotFoundException("Не найден Windows-клиент scrcpy. Переустановите PhoneLink.", _clientPath);

        var info = new ProcessStartInfo(_clientPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(_clientPath)!,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        void Add(string name, string value) { info.ArgumentList.Add(name); info.ArgumentList.Add(value); }
        SetSaturation(saturationPercent);
        info.Environment["PHONELINK_SATURATION_FILE"] = _saturationPath;
        // Saturation is applied to decoded YUV frames in scrcpy before SDL uploads them.
        // Use the software frame path so the chroma planes are writable and deterministic.
        Add("--hwdec", "disabled");
        Add("--serial", serial);
        Add("--max-size", maxSize.ToString());
        Add("--max-fps", maxFps.ToString());
        Add("--video-bit-rate", videoBitRate.ToString());
        Add("--window-title", windowTitle);
        if (!audioEnabled) info.ArgumentList.Add("--no-audio");
        if (gamepadEnabled) Add("--gamepad", "uhid");
        if (stayAwake) info.ArgumentList.Add("--stay-awake");
        if (lowLatency) Add("--video-buffer", "0");

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        void HandleOutput(string? line, string stream)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            DiagnosticLog.Event(stream, new { line });
            // scrcpy reports decoded video dimensions whenever the phone rotates.
            var match = Regex.Match(line, @"texture(?:\s*\([^)]*\))?:\s*(?:size=)?\s*(\d{2,5})\s*x\s*(\d{2,5})",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success) return;
            if (!int.TryParse(match.Groups[1].Value, out var width) ||
                !int.TryParse(match.Groups[2].Value, out var height) ||
                width <= 0 || height <= 0) return;
            DiagnosticLog.Event("scrcpy_video_dimensions", new { width, height });
            VideoSizeChanged?.Invoke(width, height);
        }
        process.OutputDataReceived += (_, e) => HandleOutput(e.Data, "scrcpy_client_stdout");
        process.ErrorDataReceived += (_, e) => HandleOutput(e.Data, "scrcpy_client_stderr");
        process.Exited += (_, _) => { DiagnosticLog.Event("scrcpy_client_exited", new { exitCode = SafeExitCode(process) }); Exited?.Invoke(); };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Не удалось запустить Windows-клиент scrcpy.");
        }
        lock (_gate) _process = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        DiagnosticLog.Event("scrcpy_client_started", new
        {
            version = Version, serial, maxSize, maxFps, videoBitRate,
            alwaysOnTop, lowLatency, audioEnabled, gamepadEnabled, processId = process.Id
        });
    }

    public void SetSaturation(int percent)
    {
        var clamped = Math.Clamp(percent, 0, 200);
        try
        {
            var directory = Path.GetDirectoryName(_saturationPath)!;
            Directory.CreateDirectory(directory);
            var temporary = _saturationPath + ".tmp";
            File.WriteAllText(temporary, clamped.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(temporary, _saturationPath, overwrite: true);
            DiagnosticLog.Event("scrcpy_saturation_changed", new { percent = clamped });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Event("scrcpy_saturation_write_error", new { error = ex.Message });
        }
    }

    public async Task<IntPtr> WaitForWindowAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        while (started.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Process? process;
            lock (_gate) process = _process;
            if (process == null || process.HasExited)
                throw new InvalidOperationException("Процесс scrcpy завершился до появления окна.");
            var hwnd = FindVisibleWindow(process.Id);
            if (hwnd != IntPtr.Zero) return hwnd;
            await Task.Delay(100, cancellationToken);
        }
        return IntPtr.Zero;
    }

    private static IntPtr FindVisibleWindow(int processId)
    {
        var found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var ownerPid);
            if (ownerPid == (uint)processId && IsWindowVisible(hwnd) && GetWindow(hwnd, 4) == IntPtr.Zero)
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static int? SafeExitCode(Process process) { try { return process.ExitCode; } catch { return null; } }

    public Task StopAsync()
    {
        Process? process;
        lock (_gate) { process = _process; _process = null; }
        if (process == null) return Task.CompletedTask;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
        }
        catch { }
        finally { process.Dispose(); }
        DiagnosticLog.Event("scrcpy_client_stopped");
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}
