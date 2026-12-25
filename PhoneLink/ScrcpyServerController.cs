using System.Diagnostics;
using System.IO;

namespace PhoneLink;

/// <summary>Starts the official scrcpy Android server and exposes its video socket through ADB forward.</summary>
public sealed class ScrcpyServerController : IAsyncDisposable
{
    public const string Version = "5.2";
    private const string DeviceServerPath = "/data/local/tmp/scrcpy-server.jar";
    private readonly string _adbPath;
    private readonly string _serverPath;
    private Process? _serverProcess;
    private string? _serial;

    public ScrcpyServerController(string adbPath, string serverPath)
    {
        _adbPath = adbPath;
        _serverPath = serverPath;
    }

    public async Task StartAsync(string serial, int maxSize, int maxFps, int videoBitRate, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_adbPath)) throw new FileNotFoundException("Не найден adb.exe.", _adbPath);
        if (!File.Exists(_serverPath)) throw new FileNotFoundException("Не найден scrcpy-server.jar.", _serverPath);
        _serial = serial;

        await RunAdbAsync(cancellationToken, "push", _serverPath, DeviceServerPath);
        try { await RunAdbAsync(cancellationToken, "forward", "--remove", "tcp:27183"); } catch { }
        await RunAdbAsync(cancellationToken, "forward", "tcp:27183", "localabstract:scrcpy");

        var startInfo = new ProcessStartInfo(_adbPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[]
        {
            "-s", serial, "shell",
            "CLASSPATH=" + DeviceServerPath,
            "app_process", "/", "com.genymobile.scrcpy.Server", Version,
            "log_level=info", "video=true", "audio=false", "control=false",
            "video_codec=h264", "video_bit_rate=" + videoBitRate,
            "max_size=" + maxSize, "max_fps=" + maxFps,
            "send_dummy_byte=true", "send_device_meta=true",
            "send_stream_meta=true", "send_frame_meta=true", "tunnel_forward=false"
        })
            startInfo.ArgumentList.Add(arg);

        _serverProcess = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!_serverProcess.Start())
            throw new InvalidOperationException("Не удалось запустить процесс ADB для scrcpy.");
        _ = _serverProcess.StandardOutput.ReadToEndAsync();
        _ = _serverProcess.StandardError.ReadToEndAsync();
        DiagnosticLog.Event("scrcpy_server_started", new { serial, version = Version, maxSize, maxFps, videoBitRate });
    }

    private async Task<string> RunAdbAsync(CancellationToken cancellationToken, params string[] args)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(_adbPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        process.StartInfo.ArgumentList.Add("-s");
        process.StartInfo.ArgumentList.Add(_serial ?? args[0]);
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr.Result) ? stdout.Result : stderr.Result);
        return stdout.Result.Trim();
    }

    public async Task StopAsync()
    {
        var process = _serverProcess;
        _serverProcess = null;
        if (process != null)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }

        if (!string.IsNullOrWhiteSpace(_serial))
        {
            try { await RunAdbAsync(CancellationToken.None, "forward", "--remove", "tcp:27183"); } catch { }
            // Removing the forward closes the server socket; this command is a best-effort fallback.
            try { await RunAdbAsync(CancellationToken.None, "shell", "pkill", "-f", "com.genymobile.scrcpy.Server"); } catch { }
        }
        DiagnosticLog.Event("scrcpy_server_stopped");
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
