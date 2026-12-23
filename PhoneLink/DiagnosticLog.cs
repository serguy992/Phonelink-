using System.IO;
using System.Text.Json;
using System.Text;

namespace PhoneLink;

/// <summary>
/// Low-overhead diagnostic logger. Stores the complete session in one readable TXT file.
/// </summary>
public static class DiagnosticLog
{
    private static readonly object Gate = new();
    private static string? _sessionDirectory;
    private static string? _logPath;
    private static long _startedUtcTicks;
    private const long MaxLogBytes = 20 * 1024 * 1024;
    private static readonly Dictionary<string, (long Count, long TotalTicks, long MaxTicks)> Timings = new();

    public static bool IsActive
    {
        get { lock (Gate) return _logPath != null; }
    }

    public static void Start(string connectionMode, object? settings = null)
    {
        lock (Gate)
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhoneLink", "Diagnostics");
            Directory.CreateDirectory(root);
            _sessionDirectory = Path.Combine(root, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(_sessionDirectory);
            _logPath = Path.Combine(_sessionDirectory, "PhoneLink-Diagnostics.txt");
            Timings.Clear();
            _startedUtcTicks = DateTime.UtcNow.Ticks;
            File.WriteAllText(_logPath, "PHONELINK DIAGNOSTICS\r\n" +
                "Session started UTC: " + DateTime.UtcNow.ToString("O") + "\r\n" +
                "Connection mode: " + connectionMode + "\r\n" +
                "App version: " + (typeof(DiagnosticLog).Assembly.GetName().Version?.ToString() ?? "unknown") + "\r\n" +
                "OS: " + Environment.OSVersion.VersionString + "\r\n" +
                "Runtime: " + Environment.Version + "\r\n" +
                "Architecture: " + (Environment.Is64BitProcess ? "x64" : "x86") + "\r\n" +
                "Processor count: " + Environment.ProcessorCount + "\r\n" +
                "Settings: " + JsonSerializer.Serialize(settings) + "\r\n\r\n" +
                "SYSTEM INFORMATION\r\n" +
                "Machine: " + Environment.MachineName + "\r\n" +
                "Working set bytes at start: " + Environment.WorkingSet + "\r\n\r\n" +
                "EVENT LOG\r\n");
            WriteLocked("session_start", new { connectionMode, settings });
        }
    }

    public static void Event(string name, object? data = null)
    {
        lock (Gate)
        {
            if (_logPath == null) return;
            try
            {
                var info = $"[{DateTime.UtcNow:O}] +{Math.Max(0, (DateTime.UtcNow.Ticks - _startedUtcTicks) / TimeSpan.TicksPerMillisecond)} ms | {name}";
                if (data != null) info += " | " + JsonSerializer.Serialize(data);
                info += Environment.NewLine;
                var file = new FileInfo(_logPath);
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(info) >= MaxLogBytes)
                {
                    WriteLocked("LOG_LIMIT_REACHED", new { limitBytes = MaxLogBytes, note = "Further events were omitted to keep diagnostics bounded." });
                    _logPath = null;
                    return;
                }
                File.AppendAllText(_logPath, info, Encoding.UTF8);
            }
            catch { /* Diagnostics must never interrupt the video pipeline. */ }
        }
    }

    public static void Timing(string stage, long elapsedTicks)
    {
        lock (Gate)
        {
            if (_logPath == null) return;
            Timings.TryGetValue(stage, out var current);
            Timings[stage] = (current.Count + 1, current.TotalTicks + Math.Max(0, elapsedTicks),
                Math.Max(current.MaxTicks, elapsedTicks));
        }
    }

    public static void FlushTimings()
    {
        lock (Gate)
        {
            if (_logPath == null || Timings.Count == 0) return;
            var frequency = System.Diagnostics.Stopwatch.Frequency;
            var snapshot = Timings.ToDictionary(item => item.Key, item => new
            {
                count = item.Value.Count,
                averageMs = item.Value.Count == 0 ? 0 : item.Value.TotalTicks * 1000.0 / frequency / item.Value.Count,
                maxMs = item.Value.MaxTicks * 1000.0 / frequency
            });
            Timings.Clear();
            WriteLocked("stage_timings", snapshot);
        }
    }

    public static string? Export(string destinationTxt)
    {
        lock (Gate)
        {
            if (_logPath == null || !File.Exists(_logPath)) return null;
            try
            {
                WriteLocked("diagnostics_exported", new { destination = Path.GetFileName(destinationTxt) });
                File.Copy(_logPath, destinationTxt, true);
                return destinationTxt;
            }
            catch (Exception ex)
            {
                Event("diagnostics_export_error", new { error = ex.ToString() });
                return null;
            }
        }
    }

    public static void Stop(string reason)
    {
        Event("session_stop", new { reason });
        lock (Gate) _logPath = null;
    }

    private static void WriteLocked(string name, object? data)
    {
        if (_logPath == null) return;
        var line = $"[{DateTime.UtcNow:O}] +{Math.Max(0, (DateTime.UtcNow.Ticks - _startedUtcTicks) / TimeSpan.TicksPerMillisecond)} ms | {name}";
        if (data != null) line += " | " + JsonSerializer.Serialize(data);
        File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8);
    }
}
