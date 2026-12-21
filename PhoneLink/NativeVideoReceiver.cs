using System.Buffers;
using System.Net.Sockets;
using PhoneLink.Video;

namespace PhoneLink;

/// <summary>Receives PhoneLink PLNK/H.264 packets and decodes them in-process.</summary>
public sealed class NativeVideoReceiver : IAsyncDisposable
{
    private TcpClient? _client;
    private CancellationTokenSource? _stop;
    private Task? _receiveTask;
    private NativeH264Decoder? _decoder;
    private int _width;
    private int _height;

    public event Action<byte[], int, int>? FrameReady;
    public event Action<string>? StatusChanged;

    public async Task StartAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        await StopAsync();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1024 * 1024 };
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

            var version = await ReadInt32Async(stream, headerTimeout.Token);
            _width = await ReadInt32Async(stream, headerTimeout.Token);
            _height = await ReadInt32Async(stream, headerTimeout.Token);
            if (version != 1 || _width is < 2 or > 8192 || _height is < 2 or > 8192)
                throw new InvalidDataException($"Некорректный заголовок видеопотока: версия {version}, {_width}x{_height}.");

            // Native libavcodec is loaded into this process. No ffmpeg.exe process or
            // redirected stdin/stdout pipes are created.
            _decoder = new NativeH264Decoder(AppContext.BaseDirectory);
            _decoder.FrameReady += ForwardFrame;
            _decoder.StatusChanged += message => StatusChanged?.Invoke(message);
            _receiveTask = ReceivePacketsAsync(stream, _decoder, _stop.Token);
            StatusChanged?.Invoke($"Собственный видеоприёмник подключён: {_width}×{_height}. H.264 декодируется внутри PhoneLink.");
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private void ForwardFrame(byte[] frame, int width, int height)
    {
        var handler = FrameReady;
        if (handler == null)
        {
            ArrayPool<byte>.Shared.Return(frame);
            return;
        }
        handler.Invoke(frame, width, height);
    }

    private async Task ReceivePacketsAsync(NetworkStream stream, NativeH264Decoder decoder, CancellationToken token)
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

                var pts = ReadInt64(header, 4);
                var length = ReadInt32(header, 12);
                if (length <= 0 || length > 16 * 1024 * 1024)
                    throw new InvalidDataException($"Некорректный размер H.264 пакета: {length} байт.");

                var payload = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    await ReadExactlyAsync(stream, payload, length, token);
                    decoder.DecodePacket(payload.AsSpan(0, length).ToArray(), pts);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(payload);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                StatusChanged?.Invoke("Ошибка приёма/декодирования видео: " + ex.Message);
        }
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

    private static long ReadInt64(byte[] bytes, int offset) =>
        ((long)ReadInt32(bytes, offset) << 32) | (uint)ReadInt32(bytes, offset + 4);

    public async Task StopAsync()
    {
        var stop = _stop;
        _stop = null;
        stop?.Cancel();

        try { _client?.Close(); } catch { }
        _client = null;

        if (_receiveTask != null)
        {
            try { await _receiveTask; } catch { }
            _receiveTask = null;
        }

        _decoder?.Dispose();
        _decoder = null;
        stop?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
