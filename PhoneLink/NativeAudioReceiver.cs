using System.Buffers;
using System.IO;
using System.Net.Sockets;
using NAudio.Wave;

namespace PhoneLink;

/// <summary>Receives low-latency PCM audio from the Android companion over its own ADB-forwarded socket.</summary>
internal sealed class NativeAudioReceiver : IAsyncDisposable
{
    private TcpClient? _client;
    private CancellationTokenSource? _stop;
    private Task? _receiveTask;
    private WaveOutEvent? _output;
    private BufferedWaveProvider? _buffer;

    public event Action<string>? StatusChanged;

    public async Task StartAsync(string host, int port, CancellationToken token)
    {
        await StopAsync();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _stop.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            _client = new TcpClient { NoDelay = true, ReceiveBufferSize = 32 * 1024 };
            await _client.ConnectAsync(host, port, _stop.Token);
            var stream = _client.GetStream();
            var header = new byte[20];
            await ReadExactlyAsync(stream, header, _stop.Token);
            if (header[0] != (byte)'P' || header[1] != (byte)'L' ||
                header[2] != (byte)'N' || header[3] != (byte)'A')
                throw new InvalidDataException("Телефон прислал неизвестный формат аудиопотока.");

            var version = ReadInt32(header, 4);
            var sampleRate = ReadInt32(header, 8);
            var channels = ReadInt32(header, 12);
            var bits = ReadInt32(header, 16);
            if (version != 1 || sampleRate is < 8000 or > 96000 ||
                channels is < 1 or > 2 || bits != 16)
                throw new InvalidDataException("Некорректный заголовок аудиопотока.");

            _buffer = new BufferedWaveProvider(new WaveFormat(sampleRate, bits, channels))
            {
                BufferDuration = TimeSpan.FromMilliseconds(250),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };
            _output = new WaveOutEvent { DesiredLatency = 60, NumberOfBuffers = 3 };
            _output.Init(_buffer);
            _output.Play();
            _stop.CancelAfter(Timeout.InfiniteTimeSpan);
            _receiveTask = ReceiveLoopAsync(stream, _buffer, _stop.Token);
            StatusChanged?.Invoke($"Звук подключён: {sampleRate} Гц, {channels} канала.");
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, BufferedWaveProvider buffer, CancellationToken token)
    {
        var lengthBytes = new byte[4];
        try
        {
            while (!token.IsCancellationRequested)
            {
                await ReadExactlyAsync(stream, lengthBytes, token);
                var length = ReadInt32(lengthBytes, 0);
                if (length is <= 0 or > 32 * 1024)
                    throw new InvalidDataException($"Некорректный размер аудиопакета: {length}.");

                var packet = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    await ReadExactlyAsync(stream, packet, length, token);
                    // Bound end-to-end audio delay: discard accumulated old samples rather
                    // than letting a slow device/network produce seconds of delayed sound.
                    if (buffer.BufferedBytes > buffer.WaveFormat.AverageBytesPerSecond / 5)
                        buffer.ClearBuffer();
                    buffer.AddSamples(packet, 0, length);
                }
                finally { ArrayPool<byte>.Shared.Return(packet); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                StatusChanged?.Invoke("Аудиопоток остановлен: " + ex.Message);
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] bytes, CancellationToken token)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(offset), token);
            if (count == 0) throw new EndOfStreamException("Телефон закрыл аудиопоток.");
            offset += count;
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] bytes, int length, CancellationToken token)
    {
        var offset = 0;
        while (offset < length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(offset, length - offset), token);
            if (count == 0) throw new EndOfStreamException("Телефон закрыл аудиопоток.");
            offset += count;
        }
    }

    private static int ReadInt32(byte[] bytes, int offset) =>
        (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];

    public async Task StopAsync()
    {
        var stop = _stop;
        _stop = null;
        try { stop?.Cancel(); } catch { }
        try { _client?.Close(); } catch { }
        _client = null;
        if (_receiveTask != null)
        {
            try { await _receiveTask; } catch { }
            _receiveTask = null;
        }
        try { _output?.Stop(); } catch { }
        _output?.Dispose();
        _output = null;
        _buffer = null;
        stop?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
