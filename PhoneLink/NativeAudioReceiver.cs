using System.Buffers.Binary;
using System.Net.Sockets;
using NAudio.Wave;

namespace PhoneLink;

public sealed class NativeAudioReceiver : IAsyncDisposable
{
    private readonly TcpClient _client = new();
    private readonly CancellationTokenSource _stop = new();
    private WaveOutEvent? _output;
    private BufferedWaveProvider? _buffer;
    private Task? _worker;

    public async Task StartAsync(string host, int port, CancellationToken cancellationToken)
    {
        _client.NoDelay = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        await _client.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
        _buffer = new BufferedWaveProvider(new WaveFormat(48000, 16, 2))
        {
            BufferDuration = TimeSpan.FromMilliseconds(120),
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };
        _output = new WaveOutEvent { DesiredLatency = 60, NumberOfBuffers = 2 };
        _output.Init(_buffer);
        _output.Play();
        _worker = Task.Run(() => ReceiveLoopAsync(linked.Token), CancellationToken.None);
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        var stream = _client.GetStream();
        var header = new byte[4];
        var payload = new byte[8192];
        while (!token.IsCancellationRequested)
        {
            await ReadExactlyAsync(stream, header, token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length <= 0 || length > payload.Length || (length & 3) != 0)
                throw new InvalidDataException("Invalid audio packet size: " + length);
            await ReadExactlyAsync(stream, payload.AsMemory(0, length), token).ConfigureAwait(false);
            _buffer?.AddSamples(payload, 0, length);
        }
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[offset..], token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("Phone audio stream closed.");
            offset += count;
        }
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        try { _client.Close(); } catch { }
        if (_worker != null) { try { await _worker.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { } }
        try { _output?.Stop(); } catch { }
        _output?.Dispose();
        _output = null;
        _buffer = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _client.Dispose();
        _stop.Dispose();
    }
}