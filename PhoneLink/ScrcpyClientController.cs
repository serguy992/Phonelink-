using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PhoneLink;

/// <summary>Runs and supervises the official Windows scrcpy client.</summary>
public sealed class ScrcpyClientController : IAsyncDisposable
{
    public const string Version = "5.2";
    private readonly string _clientPath;
    private Process? _process;
    private readonly object _gate = new();
    public event Action? Exited;

    public ScrcpyClientController(string baseDirectory)
    {
        _clientPath = Path.Combine(baseDirectory, "scrcpy", "scrcpy.exe");
    }

    public bool IsRunning
    {
        get { lock (_gate) return _process is { HasExited: false }; }
    }

    public void Start(string serial, int maxSize, int maxFps, int videoBitRate,
        bool stayAwake = true, bool alwaysOnTop = false,
        string windowTitle = "PhoneLink", bool lowLatency = false, bool audioEnabled = true, bool gamepadEnabled = false)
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
        Add("--serial", serial);
        Add("--max-size", maxSize.ToString());
        Add("--max-fps", maxFps.ToString());
        Add("--video-bit-rate", videoBitRate.ToString());
        // Keep decode and presentation on the GPU where the Windows driver supports it.
        // "auto" falls back safely to software decoding on older/unsupported adapters.
        Add("--hwdec", "auto");
        Add("--render-driver", "direct3d11");
        // scrcpy defaults to zero video buffering; pass it explicitly so later
        // profile changes cannot accidentally trade latency for stale frames.
        Add("--video-buffer", "0");
        Add("--window-title", windowTitle);
        if (!audioEnabled) info.ArgumentList.Add("--no-audio");
        if (gamepadEnabled) Add("--gamepad", "uhid");
        if (stayAwake) info.ArgumentList.Add("--stay-awake");

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) DiagnosticLog.Event("scrcpy_client_stdout", new { line = e.Data }); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) DiagnosticLog.Event("scrcpy_client_stderr", new { line = e.Data }); };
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
            alwaysOnTop, lowLatency, audioEnabled, gamepadEnabled,
            hardwareDecoder = "auto", renderDriver = "direct3d11", videoBufferMs = 0,
            processId = process.Id
        });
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
