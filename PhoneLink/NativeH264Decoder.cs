using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen.Bindings.DynamicallyLoaded;

namespace PhoneLink.Video;

/// <summary>
/// In-process H.264 decoder. Encoded packets are passed directly to libavcodec;
/// no ffmpeg.exe process, redirected pipes, or raw-video stdout are used.
/// </summary>
public sealed unsafe class NativeH264Decoder : IDisposable
{
    private static readonly object LoaderGate = new();
    private static bool _bindingsInitialized;

    private readonly object _gate = new();
    private AVCodecContext* _codecContext;
    private AVPacket* _packet;
    private AVFrame* _frame;
    private SwsContext* _scaler;
    private readonly byte*[] _sourceData = new byte*[4];
    private readonly int[] _sourceLines = new int[4];
    private readonly byte*[] _destinationData = new byte*[4];
    private readonly int[] _destinationLines = new int[4];
    private bool _disposed;

    public event Action<byte[], int, int>? FrameReady;
    public event Action<string>? StatusChanged;

    public NativeH264Decoder(string librariesPath)
    {
        if (!Directory.Exists(librariesPath))
            throw new DirectoryNotFoundException("Не найдена папка с библиотеками H.264: " + librariesPath);

        lock (LoaderGate)
        {
            if (!_bindingsInitialized)
            {
                DynamicallyLoadedBindings.LibrariesPath = librariesPath;
                DynamicallyLoadedBindings.Initialize();
                _ = ffmpeg.avcodec_version();
                _bindingsInitialized = true;
            }
        }

        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_H264);
        if (codec == null)
            throw new InvalidOperationException("Встроенная библиотека FFmpeg не содержит H.264 декодер.");

        _codecContext = ffmpeg.avcodec_alloc_context3(codec);
        if (_codecContext == null)
            throw new InvalidOperationException("Не удалось выделить контекст H.264 декодера.");

        // Use both available CPU cores and allow FFmpeg to pipeline independent
        // frames as well as decode slices in parallel. This trades a small amount
        // of decoder buffering for better sustained throughput on dual-core PCs.
        _codecContext->thread_count = Math.Clamp(Environment.ProcessorCount, 1, 2);
        _codecContext->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;
        _codecContext->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        Check(ffmpeg.avcodec_open2(_codecContext, codec, null), "Не удалось открыть H.264 декодер.");

        _packet = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
        if (_packet == null || _frame == null)
            throw new OutOfMemoryException("Не удалось выделить буферы H.264 декодера.");
    }

    public void DecodePacket(byte[] encoded, int length, long presentationTimeUs)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (length <= 0 || length > encoded.Length) return;

            ffmpeg.av_packet_unref(_packet);
            Check(ffmpeg.av_new_packet(_packet, length), "Не удалось выделить H.264 пакет.");
            Marshal.Copy(encoded, 0, (IntPtr)_packet->data, length);
            _packet->pts = presentationTimeUs;
            _packet->dts = presentationTimeUs;

            var sendResult = ffmpeg.avcodec_send_packet(_codecContext, _packet);
            ffmpeg.av_packet_unref(_packet);
            if (sendResult < 0)
            {
                // Keep enough packet-level evidence to distinguish malformed NAL data
                // from an encoder/transport issue without dumping the entire frame.
                var prefixLength = Math.Min(length, 24);
                var prefix = Convert.ToHexString(encoded.AsSpan(0, prefixLength));
                StatusChanged?.Invoke($"H.264 пакет отклонён: код {sendResult}, длина {length} байт, PTS {presentationTimeUs}, начало {prefix}");
                return;
            }

            while (true)
            {
                var result = ffmpeg.avcodec_receive_frame(_codecContext, _frame);
                if (result < 0) break;
                try { PublishFrame(_frame); }
                finally { ffmpeg.av_frame_unref(_frame); }
            }
        }
    }

    private void PublishFrame(AVFrame* frame)
    {
        var width = frame->width;
        var height = frame->height;
        if (width is < 2 or > 8192 || height is < 2 or > 8192) return;

        _scaler = ffmpeg.sws_getCachedContext(
            _scaler,
            width,
            height,
            (AVPixelFormat)frame->format,
            width,
            height,
            AVPixelFormat.AV_PIX_FMT_BGRA,
            (int)SwsFlags.SWS_FAST_BILINEAR,
            null,
            null,
            null);

        if (_scaler == null)
            throw new InvalidOperationException("Не удалось создать конвертер кадра H.264 в BGRA.");

        var required = checked(width * height * 4);
        var buffer = ArrayPool<byte>.Shared.Rent(required);
        var transferred = false;
        try
        {
            for (uint plane = 0; plane < 4; plane++)
            {
                _sourceData[plane] = frame->data[plane];
                _sourceLines[plane] = frame->linesize[plane];
                _destinationData[plane] = null;
                _destinationLines[plane] = 0;
            }

            fixed (byte* destination = buffer)
            {
                _destinationData[0] = destination;
                _destinationLines[0] = width * 4;

                var rows = ffmpeg.sws_scale(
                    _scaler,
                    _sourceData,
                    _sourceLines,
                    0,
                    height,
                    _destinationData,
                    _destinationLines);

                if (rows != height)
                    throw new InvalidDataException($"H.264 декодер вернул неполный кадр: {rows}/{height} строк.");
            }

            var handler = FrameReady;
            if (handler != null)
            {
                // FrameReady subscribers take ownership and return the pooled buffer.
                transferred = true;
                handler.Invoke(buffer, width, height);
            }
        }
        finally
        {
            if (!transferred) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void Check(int result, string message)
    {
        if (result < 0) throw new InvalidOperationException($"{message} (код {result}).");
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NativeH264Decoder));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_scaler != null) ffmpeg.sws_freeContext(_scaler);
            if (_frame != null)
            {
                var frame = _frame;
                ffmpeg.av_frame_free(&frame);
                _frame = null;
            }
            if (_packet != null)
            {
                var packet = _packet;
                ffmpeg.av_packet_free(&packet);
                _packet = null;
            }
            if (_codecContext != null)
            {
                var codecContext = _codecContext;
                ffmpeg.avcodec_free_context(&codecContext);
                _codecContext = null;
            }
            _scaler = null;
            _frame = null;
            _packet = null;
            _codecContext = null;
        }
    }
}
