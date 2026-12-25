using System.Diagnostics;
using System.IO;

namespace PhoneLink;

/// <summary>
/// Owns the official Windows scrcpy client process. This is the client-side
/// counterpart to ScrcpyServerController and is used by the migration path.
/// </summary>
public sealed class ScrcpyClientController : IDisposable
{
    public const string Version = "5.2";
    private readonly string _clientPath;
    private Process? _process;

    public ScrcpyClientController(string baseDirectory)
    {
        _clientPath = Path.Combine(baseDirectory, "scrcpy", "scrcpy.exe");
    }

    public bool IsRunning => _process is { HasExited: false };

    public void Start(string serial, int maxSize, int maxFps, int videoBitRate,
        bool stayAwake = true, string windowTitle = "PhoneLink")
    {
        if (IsRunning)
            throw new InvalidOperationException("Клиент scrcpy уже запущен.");
        if (!File.Exists(_clientPath))
            throw new FileNotFoundException(
                "Не найден Windows-клиент scrcpy. Переустановите PhoneLink.", _clientPath);

        var startInfo = new ProcessStartInfo(_clientPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(_clientPath)!,
            CreateNoWindow = false
        };
        foreach (var arg in new[]
        {
            "--serial", serial,
            "--max-size", maxSize.ToString(),
            "--max-fps", maxFps.ToString(),
            "--video-bit-rate", videoBitRate.ToString(),
            "--window-title", windowTitle,
            "--no-audio" // Audio routing is enabled only after PhoneLink owns the client lifecycle.
        })
            startInfo.ArgumentList.Add(arg);
        if (stayAwake) startInfo.ArgumentList.Add("--stay-awake");

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!_process.Start())
        {
            _process.Dispose();
            _process = null;
            throw new InvalidOperationException("Не удалось запустить Windows-клиент scrcpy.");
        }
        DiagnosticLog.Event("scrcpy_client_started", new
        {
            version = Version, serial, maxSize, maxFps, videoBitRate,
            processId = _process.Id
        });
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
        }
        catch { }
        finally { process.Dispose(); }
        DiagnosticLog.Event("scrcpy_client_stopped");
    }

    public void Dispose() => Stop();
}
