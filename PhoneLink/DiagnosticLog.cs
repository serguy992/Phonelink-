using System.IO.Compression;
using System.Text.Json;

namespace PhoneLink;

/// <summary>
/// Low-overhead, bounded session diagnostics. Writes compact JSONL events and
/// exports the current session together with a system summary as a ZIP archive.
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
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhoneLink", "Diagnostics");
            Directory.CreateDirectory(root);
            _sessionDirectory = Path.Combine(root, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(_sessionDirectory);
            _logPath = Path.Combine(_sessionDirectory, "session.jsonl");
            Timings.Clear();
            _startedUtcTicks = DateTime.UtcNow.Ticks;
            WriteLocked("session_start", new
            {
                connectionMode,
                appVersion = typeof(DiagnosticLog).Assembly.GetName().Version?.ToString(),
                os = Environment.OSVersion.VersionString,
                framework = Environment.Version.ToString(),
                processArchitecture = Environment.Is64BitProcess ? "x64" : "x86",
                processorCount = Environment.ProcessorCount,
                settings
            });
            WriteSystemInfoLocked();
        }
    }

    public static void Event(string name, object? data = null)
    {
        lock (Gate)
        {
            if (_logPath == null) return;
            try
            {
                var info = new Dictionary<string, object?>
                {
                    ["event"] = name,
                    ["utc"] = DateTime.UtcNow,
                    ["elapsedMs"] = Math.Max(0, (DateTime.UtcNow.Ticks - _startedUtcTicks) / TimeSpan.TicksPerMillisecond),
                    ["data"] = data
                };
                var line = JsonSerializer.Serialize(info);
                var file = new FileInfo(_logPath);
                if (file.Exists && file.Length >= MaxLogBytes)
                {
                    var rotated = Path.Combine(_sessionDirectory!, "session-continued.jsonl");
                    if (string.Equals(_logPath, Path.Combine(_sessionDirectory!, "session.jsonl"), StringComparison.OrdinalIgnoreCase))
                        _logPath = rotated;
                    else
                        return; // Hard cap: diagnostics must never grow without bound.
                }
                File.AppendAllText(_logPath, line + Environment.NewLine);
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
            var snapshot = Timings.ToDictionary(
                item => item.Key,
                item => new
                {
                    count = item.Value.Count,
                    averageMs = item.Value.Count == 0 ? 0 : item.Value.TotalTicks * 1000.0 / frequency / item.Value.Count,
                    maxMs = item.Value.MaxTicks * 1000.0 / frequency
                });
            Timings.Clear();
            WriteLocked("stage_timings", snapshot);
        }
    }

    public static string? Export(string destinationZip)
    {
        lock (Gate)
        {
            if (_sessionDirectory == null || !Directory.Exists(_sessionDirectory))
                return null;
            try
            {
                Event("diagnostics_exported", new { destination = Path.GetFileName(destinationZip) });
                if (File.Exists(destinationZip)) File.Delete(destinationZip);
                ZipFile.CreateFromDirectory(_sessionDirectory, destinationZip, CompressionLevel.Optimal, false);
                return destinationZip;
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
        var line = JsonSerializer.Serialize(new
        {
            @event = name,
            utc = DateTime.UtcNow,
            elapsedMs = 0,
            data
        });
        File.AppendAllText(_logPath!, line + Environment.NewLine);
    }

    private static void WriteSystemInfoLocked()
    {
        try
        {
            var info = new
            {
                machineName = Environment.MachineName,
                os = Environment.OSVersion.VersionString,
                framework = Environment.Version.ToString(),
                processorCount = Environment.ProcessorCount,
                processArchitecture = Environment.Is64BitProcess ? "x64" : "x86",
                processWorkingSetBytes = Environment.WorkingSet
            };
            File.WriteAllText(Path.Combine(_sessionDirectory!, "system-info.json"),
                JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
