using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen.Bindings.DynamicallyLoaded;

namespace PhoneLink.Video;

/// <summary>In-process H.264 decoder with D3D11VA acceleration and software fallback.</summary>
public sealed unsafe class NativeH264Decoder : IDisposable
{
    private static readonly object LoaderGate = new();
    private static bool _bindingsInitialized;
    private static AVPixelFormat _requestedHardwarePixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;
    private static readonly AVCodecContext_get_format HardwareFormatSelector = SelectHardwareFormat;

    private readonly object _gate = new();
    private AVCodecContext* _codecContext;
    private AVPacket* _packet;
    private AVFrame* _frame;
    private AVFrame* _transferFrame;
    private AVBufferRef* _hardwareDeviceContext;
    private SwsContext* _scaler;
    private readonly byte*[] _sourceData = new byte*[4];
    private readonly int[] _sourceLines = new int[4];
    private readonly byte*[] _destinationData = new byte*[4];
    private readonly int[] _destinationLines = new int[4];
    private AVPixelFormat _hardwarePixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;
    private bool _hardwareDecodeEnabled;
    private int _lastLoggedPixelFormat = int.MinValue;
    private long _hardwareFrames;
    private long _softwareFrames;
    private bool _softwareFallbackReported;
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

        _packet = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
        _transferFrame = ffmpeg.av_frame_alloc();
        if (_packet == null || _frame == null || _transferFrame == null)
            throw new OutOfMemoryException("Не удалось выделить буферы H.264 декодера.");

        OpenDecoder(codec, true);
    }

    private void OpenDecoder(AVCodec* codec, bool preferHardware)
    {
        _codecContext = ffmpeg.avcodec_alloc_context3(codec);
        if (_codecContext == null)
            throw new InvalidOperationException("Не удалось выделить контекст H.264 декодера.");

        if (preferHardware && TryConfigureDxva2(codec))
        {
            _codecContext->thread_count = 1;
            _codecContext->thread_type = 0;
        }
        else
        {
            ReleaseHardwareDevice();
            _hardwareDecodeEnabled = false;
            _hardwarePixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;
            _codecContext->thread_count = Math.Clamp(Environment.ProcessorCount, 1, 2);
            _codecContext->thread_type = ffmpeg.FF_THREAD_SLICE;
        }

        _codecContext->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
        var result = ffmpeg.avcodec_open2(_codecContext, codec, null);
        if (result >= 0)
        {
            StatusChanged?.Invoke(_hardwareDecodeEnabled
                ? "H.264: аппаратное декодирование D3D11VA настроено."
                : "H.264: используется программное декодирование FFmpeg.");
            return;
        }

        // Some legacy drivers expose D3D11VA but reject a particular H.264 profile.
        if (_hardwareDecodeEnabled)
        {
            FreeCodecContext();
            ReleaseHardwareDevice();
            _hardwareDecodeEnabled = false;
            _hardwarePixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;
            _codecContext = ffmpeg.avcodec_alloc_context3(codec);
            if (_codecContext == null)
                throw new InvalidOperationException("Не удалось создать резервный H.264 декодер.");

            _codecContext->thread_count = Math.Clamp(Environment.ProcessorCount, 1, 2);
            _codecContext->thread_type = ffmpeg.FF_THREAD_SLICE;
            _codecContext->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            result = ffmpeg.avcodec_open2(_codecContext, codec, null);
            if (result >= 0)
            {
                StatusChanged?.Invoke("D3D11VA не принял текущий видеопрофиль; включён программный декодер.");
                return;
            }
        }

        throw new InvalidOperationException($"Не удалось открыть H.264 декодер (код {result}).");
    }

    private bool TryConfigureDxva2(AVCodec* codec)
    {
        for (var index = 0; ; index++)
        {
            var config = ffmpeg.avcodec_get_hw_config(codec, index);
            if (config == null) break;
            if ((((AvCodecHwConfigMethod)config->methods & (AvCodecHwConfigMethod)1) == 0) ||
                config->device_type != AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA)
                continue;

            AVBufferRef* device = null;
            var result = ffmpeg.av_hwdevice_ctx_create(
                &device, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0);
            _hardwareDeviceContext = device;
            if (result < 0 || _hardwareDeviceContext == null)
            {
                ReleaseHardwareDevice();
                continue;
            }

            var deviceReference = ffmpeg.av_buffer_ref(_hardwareDeviceContext);
            if (deviceReference == null)
            {
                ReleaseHardwareDevice();
                continue;
            }

            _codecContext->hw_device_ctx = deviceReference;
            _hardwarePixelFormat = config->pix_fmt;
            _requestedHardwarePixelFormat = _hardwarePixelFormat;
            _codecContext->get_format = HardwareFormatSelector;
            _hardwareDecodeEnabled = true;
            return true;
        }
        return false;
    }

    private static AVPixelFormat SelectHardwareFormat(AVCodecContext* context, AVPixelFormat* formats)
    {
        for (var format = formats; *format != AVPixelFormat.AV_PIX_FMT_NONE; format++)
            if (*format == _requestedHardwarePixelFormat) return *format;

        // FFmpeg lists its preferred software format last; use it if D3D11VA is rejected.
        var selected = AVPixelFormat.AV_PIX_FMT_NONE;
        for (var format = formats; *format != AVPixelFormat.AV_PIX_FMT_NONE; format++)
            selected = *format;
        return selected;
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

            var sendStarted = Stopwatch.GetTimestamp();
            var sendResult = ffmpeg.avcodec_send_packet(_codecContext, _packet);

            // FFmpeg may return EAGAIN when output from an earlier packet still needs
            // draining. Keep the packet referenced until the retry has completed.
            if (sendResult == AvErrorAgain)
            {
                DrainAvailableFrames();
                sendResult = ffmpeg.avcodec_send_packet(_codecContext, _packet);
            }
            DiagnosticLog.Timing("h264_send_packet", Stopwatch.GetTimestamp() - sendStarted);
            ffmpeg.av_packet_unref(_packet);

            if (sendResult < 0)
            {
                var prefixLength = Math.Min(length, 24);
                var prefix = Convert.ToHexString(encoded.AsSpan(0, prefixLength));
                DiagnosticLog.Event("h264_packet_rejected", new
                {
                    errorCode = sendResult,
                    error = GetFfmpegError(sendResult),
                    length,
                    pts = presentationTimeUs,
                    prefix
                });
                StatusChanged?.Invoke($"H.264: пакет не принят ({sendResult}: {GetFfmpegError(sendResult)}).");
                return;
            }

            DrainAvailableFrames();
        }
    }

    private const int AvErrorAgain = -11;
    private const int AvErrorEof = -541478725;

    private static string GetFfmpegError(int errorCode)
    {
        byte* errorBuffer = stackalloc byte[256];
        var result = ffmpeg.av_strerror(errorCode, errorBuffer, 256);
        return result < 0 ? "FFmpeg error " + errorCode : Marshal.PtrToStringUTF8((IntPtr)errorBuffer) ?? ("FFmpeg error " + errorCode);
    }

    private void DrainAvailableFrames()
    {
        while (true)
        {
            var result = ffmpeg.avcodec_receive_frame(_codecContext, _frame);
            if (result == AvErrorAgain || result == AvErrorEof)
                return;
            if (result < 0)
            {
                DiagnosticLog.Event("h264_receive_error", new { errorCode = result, error = GetFfmpegError(result) });
                StatusChanged?.Invoke($"H.264: ошибка получения кадра ({result}: {GetFfmpegError(result)}).");
                return;
            }

            try
            {
                var actualFormat = _frame->format;
                if (actualFormat == (int)_hardwarePixelFormat && _hardwareDecodeEnabled)
                {
                    _hardwareFrames++;
                    if (_lastLoggedPixelFormat != actualFormat)
                    {
                        _lastLoggedPixelFormat = actualFormat;
                        DiagnosticLog.Event("h264_pixel_format", new
                        {
                            format = actualFormat,
                            hardwareFrame = true,
                            hardwareDecodeConfigured = _hardwareDecodeEnabled,
                            hardwareFrames = _hardwareFrames,
                            softwareFrames = _softwareFrames
                        });
                    }

                    ffmpeg.av_frame_unref(_transferFrame);
                    var readbackStarted = Stopwatch.GetTimestamp();
                    var transferResult = ffmpeg.av_hwframe_transfer_data(_transferFrame, _frame, 0);
                    DiagnosticLog.Timing("d3d11va_readback", Stopwatch.GetTimestamp() - readbackStarted);
                    if (transferResult < 0)
                    {
                        DiagnosticLog.Event("d3d11va_readback_error", new { errorCode = transferResult, error = GetFfmpegError(transferResult) });
                        StatusChanged?.Invoke($"D3D11VA: ошибка чтения кадра ({transferResult}: {GetFfmpegError(transferResult)}).");
                        continue;
                    }
                    PublishFrame(_transferFrame);
                }
                else
                {
                    _softwareFrames++;
                    if (_lastLoggedPixelFormat != actualFormat)
                    {
                        _lastLoggedPixelFormat = actualFormat;
                        DiagnosticLog.Event("h264_pixel_format", new
                        {
                            format = actualFormat,
                            hardwareFrame = false,
                            hardwareDecodeConfigured = _hardwareDecodeEnabled,
                            hardwareFrames = _hardwareFrames,
                            softwareFrames = _softwareFrames
                        });
                    }
                    if (_hardwareDecodeEnabled && !_softwareFallbackReported)
                    {
                        _softwareFallbackReported = true;
                        DiagnosticLog.Event("h264_hardware_format_fallback", new
                        {
                            requestedHardwarePixelFormat = (int)_hardwarePixelFormat,
                            actualPixelFormat = actualFormat
                        });
                        StatusChanged?.Invoke("H.264: драйвер вернул программный формат кадра; фактическое декодирование не D3D11VA.");
                    }
                    PublishFrame(_frame);
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(_frame);
                ffmpeg.av_frame_unref(_transferFrame);
            }
        }
    }

    private void PublishFrame(AVFrame* frame)
    {
        var width = frame->width;
        var height = frame->height;
        if (width is < 2 or > 8192 || height is < 2 or > 8192) return;

        _scaler = ffmpeg.sws_getCachedContext(
            _scaler, width, height, (AVPixelFormat)frame->format,
            width, height, AVPixelFormat.AV_PIX_FMT_BGRA,
            (int)SwsFlags.SWS_FAST_BILINEAR, null, null, null);
        if (_scaler == null)
            throw new InvalidOperationException("Не удалось создать конвертер кадра H.264 в BGRA.");

        // sws_scale writes directly into the pooled output buffer; no extra BGRA
        // staging array or per-frame managed copy is made here.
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
                var conversionStarted = Stopwatch.GetTimestamp();
                var rows = ffmpeg.sws_scale(_scaler, _sourceData, _sourceLines, 0, height,
                    _destinationData, _destinationLines);
                DiagnosticLog.Timing("pixel_conversion_bgra", Stopwatch.GetTimestamp() - conversionStarted);
                if (rows != height)
                    throw new InvalidDataException($"H.264 декодер вернул неполный кадр: {rows}/{height} строк.");
            }

            var handler = FrameReady;
            if (handler != null)
            {
                transferred = true;
                handler.Invoke(buffer, width, height);
            }
        }
        finally
        {
            if (!transferred) ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void FreeCodecContext()
    {
        if (_codecContext == null) return;
        var context = _codecContext;
        ffmpeg.avcodec_free_context(&context);
        _codecContext = null;
    }

    private void ReleaseHardwareDevice()
    {
        if (_hardwareDeviceContext == null) return;
        var device = _hardwareDeviceContext;
        ffmpeg.av_buffer_unref(&device);
        _hardwareDeviceContext = null;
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
            if (_transferFrame != null)
            {
                var frame = _transferFrame;
                ffmpeg.av_frame_free(&frame);
                _transferFrame = null;
            }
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
            FreeCodecContext();
            ReleaseHardwareDevice();
            _scaler = null;
            _frame = null;
            _transferFrame = null;
            _packet = null;
            _codecContext = null;
        }
    }
}
