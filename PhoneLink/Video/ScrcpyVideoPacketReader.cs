using System.IO;
using System.Buffers.Binary;
using System.Buffers;

namespace PhoneLink.Video;

/// <summary>
/// Reads scrcpy's documented video socket framing. This is transport parsing
/// only: H.264 decoding and server startup are handled by the next layer.
/// </summary>
public sealed class ScrcpyVideoPacketReader
{
    private const ulong SessionFlag = 1UL << 63;
    private const ulong ConfigFlag = 1UL << 62;
    private const ulong KeyFrameFlag = 1UL << 61;
    private const int MaxPacketLength = 64 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly bool _hasStreamMetadata;
    private readonly bool _hasFrameMetadata;

    public ScrcpyVideoPacketReader(Stream stream, bool hasStreamMetadata = true, bool hasFrameMetadata = true)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (!stream.CanRead)
            throw new ArgumentException("Video stream must be readable.", nameof(stream));

        _hasStreamMetadata = hasStreamMetadata;
        _hasFrameMetadata = hasFrameMetadata;
    }

    /// <summary>Reads the fixed 64-byte UTF-8 device-name field, if enabled.</summary>
    public async ValueTask<string?> ReadDeviceMetadataAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasStreamMetadata)
            return null;

        byte[] field = new byte[64];
        await ReadExactlyAsync(field, cancellationToken).ConfigureAwait(false);
        int terminator = Array.IndexOf(field, (byte)0);
        int length = terminator < 0 ? field.Length : terminator;
        return System.Text.Encoding.UTF8.GetString(field, 0, length);
    }

    /// <summary>Reads the codec identifier sent at the beginning of the video stream.</summary>
    public async ValueTask<uint?> ReadCodecIdAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasStreamMetadata)
            return null;

        byte[] field = new byte[4];
        await ReadExactlyAsync(field, cancellationToken).ConfigureAwait(false);
        return BinaryPrimitives.ReadUInt32BigEndian(field);
    }

    /// <summary>
    /// Reads one session or encoded-frame packet. A null result means clean EOF.
    /// Packet payloads are bounded to prevent corrupt lengths from exhausting memory.
    /// </summary>
    public async ValueTask<ScrcpyVideoPacket?> ReadPacketAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasFrameMetadata)
            throw new NotSupportedException("Unframed video streams are not supported.");

        byte[] header = new byte[12];
        int first = await _stream.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        if (first == 0)
            return null;

        await ReadExactlyAsync(header.AsMemory(1), cancellationToken).ConfigureAwait(false);

        ulong ptsAndFlags = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(0, 8));
        uint payloadLength = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));

        if ((ptsAndFlags & SessionFlag) != 0)
        {
            // Session packets use the same 12-byte header: flags, width, height.
            uint width = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
            uint height = payloadLength;
            if (width is 0 or > 8192 || height is 0 or > 8192)
                throw new InvalidDataException($"Invalid video session size: {width}x{height}.");

            return ScrcpyVideoPacket.Session((int)width, (int)height);
        }

        if (payloadLength == 0 || payloadLength > MaxPacketLength)
            throw new InvalidDataException($"Invalid video packet length: {payloadLength}.");

        byte[] payload = ArrayPool<byte>.Shared.Rent(checked((int)payloadLength));
        try
        {
            await ReadExactlyAsync(payload.AsMemory(0, checked((int)payloadLength)), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(payload);
            throw;
        }

        bool isConfig = (ptsAndFlags & ConfigFlag) != 0;
        bool isKeyFrame = (ptsAndFlags & KeyFrameFlag) != 0;
        long ptsUs = isConfig ? -1 : (long)(ptsAndFlags & ~(SessionFlag | ConfigFlag | KeyFrameFlag));

        return ScrcpyVideoPacket.Frame(payload, checked((int)payloadLength), ptsUs, isConfig, isKeyFrame);
    }

    private async ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await _stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("The video stream ended in the middle of a packet.");
            offset += read;
        }
    }
}

public sealed record ScrcpyVideoPacket(
    bool IsSession,
    int Width,
    int Height,
    byte[]? Data,
    int PayloadLength,
    long PresentationTimeUs,
    bool IsCodecConfig,
    bool IsKeyFrame)
{
    public static ScrcpyVideoPacket Session(int width, int height) =>
        new(true, width, height, null, 0, 0, false, false);

    /// <summary>The caller owns the pooled payload and must return it after enqueue/processing.</summary>
    public static ScrcpyVideoPacket Frame(byte[] data, int payloadLength, long ptsUs, bool isConfig, bool isKeyFrame) =>
        new(false, 0, 0, data, payloadLength, ptsUs, isConfig, isKeyFrame);
}
