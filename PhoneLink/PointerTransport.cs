using System.Diagnostics;
using System.IO;

namespace PhoneLink;

// Android's input motionevent command is available on recent Android versions.
// Only button-held moves are sent. Consecutive moves are coalesced under load.
internal sealed class PointerTransport : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly LinkedList<(string action, int x, int y)> queue = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly CancellationTokenSource stop = new();
    private readonly string adb, serial;
    private readonly Action<string> error;
    private readonly Task worker;
    private bool closed;
    public PointerTransport(string adb, string serial, Action<string> error)
    {
        this.adb = adb; this.serial = serial; this.error = error;
        worker = Task.Run(RunAsync);
    }

    public void Send(string action, int x, int y)
    {
        lock (gate)
        {
            if (closed) return;
            if (action == "MOVE" && queue.Last?.Value.action == "MOVE")
            {
                queue.Last.Value = (action, x, y);
                return;
            }
            queue.AddLast((action, x, y));
            signal.Release();
        }
    }

    private async Task RunAsync()
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(adb)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-s", serial, "shell", "-T" }) process.StartInfo.ArgumentList.Add(arg);
        bool down = false;
        int lastX = 0, lastY = 0;
        try
        {
            process.Start();
            _ = process.StandardError.ReadToEndAsync();
            while (true)
            {
                await signal.WaitAsync(stop.Token);
                (string action, int x, int y) item;
                lock (gate)
                {
                    if (queue.First == null) continue;
                    item = queue.First.Value;
                    queue.RemoveFirst();
                }
                // Wait for acknowledgement before sending the next command. This
                // bounds backlog even on slow devices and preserves down/up order.
                await process.StandardInput.WriteLineAsync($"input motionevent {item.action} {item.x} {item.y} >/dev/null 2>&1; echo PLINK_ACK_$?");
                await process.StandardInput.FlushAsync();
                string? ack = await process.StandardOutput.ReadLineAsync(stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
                if (ack != "PLINK_ACK_0") throw new IOException("Android не принял input motionevent: " + (ack ?? "нет ответа"));
                down = item.action != "UP";
                lastX = item.x; lastY = item.y;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { error("Ошибка управления: " + ex.Message); }
        finally
        {
            if (down)
            {
                try
                {
                    await process.StandardInput.WriteLineAsync($"input motionevent UP {lastX} {lastY}");
                    await process.StandardInput.FlushAsync();
                    await Task.Delay(150);
                } catch { }
            }
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate) { if (closed) return; closed = true; }
        stop.Cancel();
        await worker;
        stop.Dispose();
        signal.Dispose();
    }
}
