using System.IO;
using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;

namespace PhoneLink;

/// <summary>Receives PhoneLink PLNK/H.264 packets and decodes them with FFmpeg, preferring D3D11VA hardware decode.</summary>
public sealed class NativeVideoReceiver : IAsyncDisposable
{
    private readonly string _ffmpegPath;
    private Process? _decoder;
    private TcpClient? _client;
    private CancellationTokenSource? _stop;
    private Task? _receiveTask;
    private Task? _decodeTask;
    private Task<string>? _decoderErrorTask;
    private int _width;
    private int _height;

    public event Action<byte[], int, int>? FrameReady;
    public event Action<string>? StatusChanged;

    public NativeVideoReceiver(string ffmpegPath) => _ffmpegPath = ffmpegPath;

    public async Task StartAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_ffmpegPath))
            throw new FileNotFoundException("Не найден встроенный декодер PhoneLink (ffmpeg.exe).", _ffmpegPath);

        await StopAsync();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1024 * 1024, SendBufferSize = 64 * 1024 };
        await _client.ConnectAsync(host, port, _stop.Token);
        var stream = _client.GetStream();

        using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        headerTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        var magic = new byte[4];
        try { await ReadExactlyAsync(stream, magic, headerTimeout.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Компьютер подключился к телефону, но телефон не прислал заголовок PLNK за 5 секунд. Проверьте запуск видеосервера на телефоне.");
        }
        if (magic[0] != 0x50 || magic[1] != 0x4c || magic[2] != 0x4e || magic[3] != 0x4b)
            throw new InvalidDataException("Телефон прислал неизвестный формат видеопотока (нет PLNK).");

        int version;
        try
        {
            version = await ReadInt32Async(stream, headerTimeout.Token);
            _width = await ReadInt32Async(stream, headerTimeout.Token);
            _height = await ReadInt32Async(stream, headerTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Телефон прислал неполный заголовок видеопотока (PLNK).");
        }
        if (version != 1 || _width is < 2 or > 8192 || _height is < 2 or > 8192)
            throw new InvalidDataException($"Некорректный заголовок видеопотока: версия {version}, {_width}x{_height}.");

        // Test the actual D3D11VA device before choosing the decoder path. Older GPUs
        // and drivers may expose Direct3D but not a usable D3D11 video device.
        bool useD3D11 = await IsD3D11AvailableAsync(_stop.Token);
        var start = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-fflags", "nobuffer", "-flags", "low_delay", "-flags2", "fast", "-probesize", "32", "-analyzeduration", "0", "-threads", "1" };
        if (useD3D11)
        {
            // D3D11VA performs H.264 decoding on the GPU. FFmpeg transfers decoded
            // frames to system memory for the existing WPF renderer; this is a
            // compatibility bridge, not yet a zero-copy D3D11 presentation path.
            args.AddRange(new[] { "-init_hw_device", "d3d11va=plnk", "-hwaccel", "d3d11va", "-hwaccel_device", "plnk" });
        }
        else
        {
            // Reliable software fallback for GPUs/drivers without D3D11 video support.
            args.AddRange(new[] { "-hwaccel", "none" });
        }
        args.AddRange(new[] { "-f", "h264", "-i", "pipe:0", "-an", "-sn", "-dn", "-f", "rawvideo", "-pix_fmt", "bgra", "-fps_mode", "passthrough", "pipe:1" });
        foreach (var arg in args) start.ArgumentList.Add(arg);

        _decoder = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить H.264 декодер.");
        _decoderErrorTask = _decoder.StandardError.ReadToEndAsync(); // Drain diagnostics so FFmpeg cannot block on a full stderr pipe.
        _decodeTask = ReadDecodedFramesAsync(_decoder, _stop.Token);
        _receiveTask = ReceivePacketsAsync(stream, _decoder, _stop.Token);
        StatusChanged?.Invoke(useD3D11
            ? $"Видеоприёмник подключён: {_width}×{_height}. Аппаратное декодирование Direct3D 11 включено."
            : $"Видеоприёмник подключён: {_width}×{_height}. Direct3D 11 недоступен — используется программный декодер.");
    }

    private async Task<bool> IsD3D11AvailableAsync(CancellationToken token)
    {
        using var probe = new Process();
        probe.StartInfo = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-init_hw_device", "d3d11va=plnk", "-f", "lavfi", "-i", "nullsrc=s=16x16:d=0.04", "-frames:v", "1", "-f", "null", "-" })
            probe.StartInfo.ArgumentList.Add(arg);

        try
        {
            if (!probe.Start()) return false;
            var stderrTask = probe.StandardError.ReadToEndAsync();
            var stdoutTask = probe.StandardOutput.ReadToEndAsync();
            await probe.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
            await Task.WhenAll(stderrTask, stdoutTask);
            return probe.ExitCode == 0;
        }
        catch (OperationCanceledException) { try { if (!probe.HasExited) probe.Kill(true); } catch { } throw; }
        catch
        {
            try { if (!probe.HasExited) probe.Kill(true); } catch { }
            return false;
        }
    }

    private async Task ReceivePacketsAsync(NetworkStream stream, Process decoder, CancellationToken token)
    {
        try
        {
            var header = new byte[16];
            while (!token.IsCancellationRequested)
            {
                try { await ReadExactlyAsync(stream, header, token); }
                catch (EndOfStreamException)
                {
                    StatusChanged?.Invoke("Телефон закрыл TCP-видеопоток.");
                    break;
                }
                var length = ReadInt32(header, 12);
                if (length <= 0 || length > 16 * 1024 * 1024)
                    throw new InvalidDataException($"Некорректный размер H.264 пакета: {length} байт.");
                var payload = new byte[length];
                await ReadExactlyAsync(stream, payload, token);
                try
                {
                    await decoder.StandardInput.BaseStream.WriteAsync(payload, token);
                }
                catch (IOException ex) when (!token.IsCancellationRequested)
                {
                    var details = await GetDecoderFailureDetailsAsync(decoder);
                    StatusChanged?.Invoke("Декодер FFmpeg закрыл входной канал. " + details + " Ошибка: " + ex.Message);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusChanged?.Invoke("Ошибка TCP-приёма видео: " + ex.Message); }
        finally { try { decoder.StandardInput.Close(); } catch { } }
    }

    private async Task<string> GetDecoderFailureDetailsAsync(Process decoder)
    {
        try
        {
            if (!decoder.HasExited)
                await decoder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            var stderr = _decoderErrorTask == null ? "" : await _decoderErrorTask.WaitAsync(TimeSpan.FromSeconds(2));
            return $"FFmpeg завершился с кодом {decoder.ExitCode}." +
                (string.IsNullOrWhiteSpace(stderr) ? "" : " Сообщение FFmpeg: " + stderr.Trim());
        }
        catch (Exception ex) { return "Не удалось получить журнал FFmpeg: " + ex.Message; }
    }

    private async Task ReadDecodedFramesAsync(Process decoder, CancellationToken token)
    {
        try
        {
            var frameSize = checked(_width * _height * 4);
            var output = decoder.StandardOutput.BaseStream;
            while (!token.IsCancellationRequested)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(frameSize);
                var transferred = false;
                try
                {
                    await ReadExactlyAsync(output, buffer, frameSize, token);
                    var handler = FrameReady;
                    if (handler is not null)
                    {
                        handler.Invoke(buffer, _width, _height);
                        transferred = true;
                    }
                }
                finally
                {
                    if (!transferred)
                        ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException) { if (!token.IsCancellationRequested) StatusChanged?.Invoke("Декодер завершил видеопоток."); }
        catch (Exception ex) { if (!token.IsCancellationRequested) StatusChanged?.Invoke("Ошибка декодирования H.264: " + ex.Message); }
    }

    private static Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken token) =>
        ReadExactlyAsync(stream, buffer, buffer.Length, token);

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, int length, CancellationToken token)
    {
        if (length < 0 || length > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(length));

        var offset = 0;
        while (offset < length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(offset, length - offset), token);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
    }

    private static async Task<int> ReadInt32Async(Stream stream, CancellationToken token)
    {
        var bytes = new byte[4];
        await ReadExactlyAsync(stream, bytes, token);
        return ReadInt32(bytes, 0);
    }

    private static int ReadInt32(byte[] bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];

    public async Task StopAsync()
    {
        var stop = _stop;
        _stop = null;
        if (stop != null) { stop.Cancel(); stop.Dispose(); }
        try { _client?.Close(); } catch { }
        _client = null;
        var decoder = _decoder;
        _decoder = null;
        if (decoder != null)
        {
            try { if (!decoder.HasExited) decoder.Kill(true); } catch { }
            decoder.Dispose();
        }
        if (_receiveTask != null) { try { await _receiveTask; } catch { } }
        if (_decodeTask != null) { try { await _decodeTask; } catch { } }
        _receiveTask = null;
        _decodeTask = null;
        _decoderErrorTask = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
