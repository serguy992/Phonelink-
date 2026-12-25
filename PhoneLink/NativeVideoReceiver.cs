using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
    private readonly object _decodeQueueLock = new();
    private readonly Queue<EncodedPacket> _decodeQueue = new();
    private readonly SemaphoreSlim _decodeSignal = new(0, 1);
    private readonly SemaphoreSlim _controlWriteLock = new(1, 1);
    private Task? _decodeTask;
    // MediaCodec exposes AVC codec configuration as separate CSD buffers (normally SPS and PPS).
    // Keep every distinct part and submit them together before an IDR; a single byte[] loses one of them.
    private readonly List<byte[]> _codecConfigParts = new();
    private bool _awaitingKeyFrame = true;
    private bool _flushDecoderBeforeNextPacket = true;
    private bool _scrcpyMode;
    // Absorb short TCP/worker scheduling bursts. A queue is only considered
    // stale when its oldest access unit has actually waited, not merely because
    // several packets arrived in one socket-read burst.
    private const int MaxQueuedPackets = 24;
    private const int HardMaxQueuedPackets = 48;
    private const double MaxQueueAgeBeforeRecoveryMs = 180;
    private long _queueResets, _discardedPackets;
    private int _queueHighWater;
    private long _decodedFramesTotal;
    private long _decodeFpsWindowStart;
    private long _decodeFramesInWindow;

    private sealed record EncodedPacket(int Flags, long Pts, byte[] Buffer, int Length, long EnqueuedAt, bool FlushBeforeDecode);

    public event Action<byte[], int, int>? FrameReady;
    public event Action<IntPtr, int, int, int, bool, bool>? GpuFrameReady;
    public event Action<string>? StatusChanged;

    public async Task StartScrcpyAsync(string host, int port, IntPtr sharedD3dDevice, CancellationToken cancellationToken = default)
    {
        await StopAsync();
        _scrcpyMode = true;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _client = new TcpClient { NoDelay = true, ReceiveBufferSize = 512 * 1024 };
            await _client.ConnectAsync(host, port, _stop.Token);
            var stream = _client.GetStream();
            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            headerTimeout.CancelAfter(TimeSpan.FromSeconds(8));

            // scrcpy sends a zero dummy byte first, then device metadata, codec id and session metadata.
            var dummy = new byte[1];
            await ReadExactlyAsync(stream, dummy, headerTimeout.Token);
            if (dummy[0] != 0)
                throw new InvalidDataException($"Неожиданный стартовый байт scrcpy: 0x{dummy[0]:X2}.");

            var reader = new ScrcpyVideoPacketReader(stream);
            var deviceName = await reader.ReadDeviceMetadataAsync(headerTimeout.Token);
            var codecId = await reader.ReadCodecIdAsync(headerTimeout.Token);
            if (codecId != 0x68323634)
                throw new InvalidDataException($"scrcpy передал неподдерживаемый видеокодек: 0x{codecId.GetValueOrDefault():X8}; ожидается H.264.");

            var session = await reader.ReadPacketAsync(headerTimeout.Token);
            if (session == null || !session.IsSession)
                throw new InvalidDataException("scrcpy не передал метаданные видеосессии.");
            _width = session.Width;
            _height = session.Height;

            _decoder = new NativeH264Decoder(AppContext.BaseDirectory, sharedD3dDevice);
            _decoder.FrameReady += ForwardFrame;
            _decoder.GpuFrameReady += ForwardGpuFrame;
            _decoder.StatusChanged += message => StatusChanged?.Invoke(message);
            lock (_decodeQueueLock)
            {
                ClearDecodeQueue();
                _queueResets = 0;
                _discardedPackets = 0;
                _queueHighWater = 0;
                _codecConfigParts.Clear();
                _awaitingKeyFrame = true;
                _flushDecoderBeforeNextPacket = true;
            }

            _decodeTask = Task.Run(() => DecodeQueuedPacketsAsync(_decoder, _stop.Token));
            _receiveTask = ReceiveScrcpyPacketsAsync(reader, _stop.Token);
            DiagnosticLog.Event("scrcpy_receiver_connected", new
            {
                deviceName, codecId = $"0x{codecId.GetValueOrDefault():X8}",
                width = _width, height = _height, tcpNoDelay = true
            });
            StatusChanged?.Invoke($"scrcpy подключён: {deviceName}, {_width}×{_height}, H.264.");
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private async Task ReceiveScrcpyPacketsAsync(ScrcpyVideoPacketReader reader, CancellationToken token)
    {
        try
        {
            var packet = await reader.ReadPacketAsync(token);
            while (!token.IsCancellationRequested && packet != null)
            {
                if (packet.IsSession)
                {
                    _width = packet.Width;
                    _height = packet.Height;
                    int queuedBeforeResize;
                    lock (_decodeQueueLock)
                    {
                        queuedBeforeResize = _decodeQueue.Count;
                        if (queuedBeforeResize > 0)
                        {
                            _queueResets++;
                            _discardedPackets += queuedBeforeResize;
                        }
                        ClearDecodeQueue();
                        _codecConfigParts.Clear();
                        _awaitingKeyFrame = true;
                        _flushDecoderBeforeNextPacket = true;
                    }
                    DiagnosticLog.Event("scrcpy_video_session_changed", new
                    {
                        width = _width, height = _height,
                        queuedPacketsDiscarded = queuedBeforeResize,
                        decoderFlushPending = true,
                        waitingForKeyFrame = true
                    });
                    StatusChanged?.Invoke($"scrcpy: смена ориентации/размера {_width}×{_height}, ожидание нового ключевого кадра.");
                }
                else if (packet.Data is { Length: > 0 } data)
                {
                    int flags = (packet.IsCodecConfig ? 1 : 0) | (packet.IsKeyFrame ? 2 : 0);
                    // ScrcpyVideoPacketReader already rents this payload. Transfer
                    // ownership directly to the decoder queue instead of copying it again.
                    EnqueueEncodedPacket(flags, packet.PresentationTimeUs, data, packet.PayloadLength);
                }
                packet = await reader.ReadPacketAsync(token);
            }
            if (!token.IsCancellationRequested)
                StatusChanged?.Invoke("Поток scrcpy завершился.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Event("scrcpy_transport_error", new { error = ex.ToString() });
            if (!token.IsCancellationRequested)
                StatusChanged?.Invoke("Ошибка приёма scrcpy: " + ex.Message);
        }
    }

    public async Task StartAsync(string host, int port, IntPtr sharedD3dDevice, CancellationToken cancellationToken = default)
    {
        await StopAsync();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            _client = new TcpClient { NoDelay = true, ReceiveBufferSize = 128 * 1024 };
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

            // Opt in to Android source telemetry. Older Android builds simply ignore this command.
            await stream.WriteAsync(new byte[] { 0x50, 0x4c, 0x54, 0x4d }, _stop.Token);

            // Native libavcodec is loaded into this process. No ffmpeg.exe process or
            // redirected stdin/stdout pipes are created.
            _decoder = new NativeH264Decoder(AppContext.BaseDirectory, sharedD3dDevice);
            _decoder.FrameReady += ForwardFrame;
            _decoder.GpuFrameReady += ForwardGpuFrame;
            _decoder.StatusChanged += message => StatusChanged?.Invoke(message);
            lock (_decodeQueueLock)
            {
                ClearDecodeQueue();
                _queueResets = 0;
                _discardedPackets = 0;
                _queueHighWater = 0;
                _codecConfigParts.Clear();
                _awaitingKeyFrame = true;
                _flushDecoderBeforeNextPacket = true;
            }
            _decodeTask = Task.Run(() => DecodeQueuedPacketsAsync(_decoder, _stop.Token));
            _receiveTask = ReceivePacketsAsync(stream, _stop.Token);
            DiagnosticLog.Event("video_receiver_connected", new { width = _width, height = _height, tcpNoDelay = true, receiveBufferBytes = _client.ReceiveBufferSize, requestedReceiveBufferBytes = 128 * 1024 });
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
        RecordDecodedFrame(width, height);
        var handler = FrameReady;
        if (handler == null)
        {
            ArrayPool<byte>.Shared.Return(frame);
            return;
        }
        handler.Invoke(frame, width, height);
    }

    private void ForwardGpuFrame(IntPtr texture, int slice, int width, int height, bool fullRange, bool bt601)
    {
        RecordDecodedFrame(width, height);
        GpuFrameReady?.Invoke(texture, slice, width, height, fullRange, bt601);
    }

    private void RecordDecodedFrame(int width, int height)
    {
        var now = Environment.TickCount64;
        if (Interlocked.Read(ref _decodeFpsWindowStart) == 0) Interlocked.CompareExchange(ref _decodeFpsWindowStart, now, 0);
        Interlocked.Increment(ref _decodedFramesTotal);
        Interlocked.Increment(ref _decodeFramesInWindow);
        var elapsed = now - Interlocked.Read(ref _decodeFpsWindowStart);
        if (elapsed >= 5000)
        {
            var frames = Interlocked.Exchange(ref _decodeFramesInWindow, 0);
            var started = Interlocked.Exchange(ref _decodeFpsWindowStart, now);
            var duration = Math.Max(1, now - started);
            DiagnosticLog.Event("decoded_fps_window", new { durationMs = duration, decodedFrames = frames, decodedFps = frames * 1000.0 / duration, decodedFramesTotal = Interlocked.Read(ref _decodedFramesTotal), width, height });
        }
    }

    // Network reading is deliberately independent from H.264 decoding. A slow
    // CPU decoder must never stop draining TCP and turn socket buffers into seconds
    // of stale video. The bounded queue drops whole GOPs and resumes at an IDR.
    private async Task ReceivePacketsAsync(NetworkStream stream, CancellationToken token)
    {
        try
        {
            var header = new byte[16];
            long windowStart = Environment.TickCount64, receivedPackets = 0, receivedBytes = 0;
            long lastPacketAt = 0, maxInterPacketMs = 0;
            long firstPtsUs = -1, lastPtsUs = -1, sourceFramesWithPts = 0, maxPtsGapUs = 0;
            while (!token.IsCancellationRequested)
            {
                try { await ReadExactlyAsync(stream, header, token); }
                catch (EndOfStreamException)
                {
                    StatusChanged?.Invoke("Телефон закрыл TCP-видеопоток.");
                    break;
                }

                var flags = ReadInt32(header, 0);
                var pts = ReadInt64(header, 4);
                var length = ReadInt32(header, 12);
                if (length <= 0 || length > 16 * 1024 * 1024)
                {
                    DiagnosticLog.Event("invalid_packet_length", new { length, pts, flags });
                    throw new InvalidDataException($"Некорректный размер H.264 пакета: {length} байт.");
                }

                var payload = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    await ReadExactlyAsync(stream, payload, length, token);
                    var receivedAt = Environment.TickCount64;
                    if ((flags & 4) != 0)
                    {
                        DiagnosticLog.Event("android_source_telemetry", new
                        {
                            receivedAtMs = receivedAt,
                            metrics = Encoding.UTF8.GetString(payload, 0, length)
                        });
                        ArrayPool<byte>.Shared.Return(payload);
                        payload = null!;
                        continue;
                    }
                    if (lastPacketAt != 0) maxInterPacketMs = Math.Max(maxInterPacketMs, receivedAt - lastPacketAt);
                    lastPacketAt = receivedAt;
                    receivedPackets++;
                    receivedBytes += length;
                    if ((flags & 1) == 0 && pts >= 0)
                    {
                        if (firstPtsUs < 0) firstPtsUs = pts;
                        if (lastPtsUs >= 0 && pts > lastPtsUs) maxPtsGapUs = Math.Max(maxPtsGapUs, pts - lastPtsUs);
                        if (pts > lastPtsUs) sourceFramesWithPts++;
                        lastPtsUs = Math.Max(lastPtsUs, pts);
                    }
                    if (receivedAt - windowStart >= 5000)
                    {
                        var ptsSpanUs = firstPtsUs >= 0 && lastPtsUs > firstPtsUs ? lastPtsUs - firstPtsUs : 0;
                        var sourceFps = ptsSpanUs > 0 ? Math.Max(0, sourceFramesWithPts - 1) * 1_000_000.0 / ptsSpanUs : 0;
                        DiagnosticLog.Event("transport_window", new { durationMs = receivedAt - windowStart, packets = receivedPackets, payloadBytes = receivedBytes, averageMbps = receivedBytes * 8.0 / Math.Max(1, receivedAt - windowStart) / 1000.0, maxInterPacketGapMs = maxInterPacketMs });
                        DiagnosticLog.Event("source_fps_window", new { durationMs = receivedAt - windowStart, encodedFramesWithPts = sourceFramesWithPts, ptsSpanMs = ptsSpanUs / 1000.0, sourceFps, maxPtsGapMs = maxPtsGapUs / 1000.0, note = "FPS calculated from encoded H.264 presentation timestamps received from Android; excludes codec-config packets." });
                        windowStart = receivedAt; receivedPackets = 0; receivedBytes = 0; maxInterPacketMs = 0;
                        firstPtsUs = -1; lastPtsUs = -1; sourceFramesWithPts = 0; maxPtsGapUs = 0;
                    }
                    EnqueueEncodedPacket(flags, pts, payload, length);
                    payload = null!;
                }
                finally
                {
                    if (payload != null) ArrayPool<byte>.Shared.Return(payload);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Event("transport_error", new { error = ex.ToString() });
            if (!token.IsCancellationRequested)
                StatusChanged?.Invoke("Ошибка приёма видеопотока: " + ex.Message);
        }
    }

    private void EnqueueEncodedPacket(int flags, long pts, byte[] payload, int length)
    {
        const int CodecConfigFlag = 1;
        const int KeyFrameFlag = 2;
        var requestKeyFrame = false;
        var discardPacket = false;
        var signalDecoder = false;
        var flushBeforeDecode = false;

        lock (_decodeQueueLock)
        {
            if ((flags & CodecConfigFlag) != 0)
            {
                var duplicate = _codecConfigParts.Any(part =>
                    part.Length == length && part.AsSpan().SequenceEqual(payload.AsSpan(0, length)));
                if (!duplicate)
                {
                    if (_codecConfigParts.Count >= 8)
                        _codecConfigParts.Clear();
                    var copy = new byte[length];
                    Buffer.BlockCopy(payload, 0, copy, 0, length);
                    _codecConfigParts.Add(copy);
                }
                ArrayPool<byte>.Shared.Return(payload);
                return;
            }

            var isKeyFrame = (flags & KeyFrameFlag) != 0;
            if (_decodeQueue.Count >= MaxQueuedPackets)
            {
                var oldestAgeMs = _decodeQueue.Count == 0 ? 0 :
                    (System.Diagnostics.Stopwatch.GetTimestamp() - _decodeQueue.Peek().EnqueuedAt) * 1000.0 /
                    System.Diagnostics.Stopwatch.Frequency;

                // Packet count alone is not evidence of latency: TCP may deliver a
                // short burst while the decode worker is being scheduled. Keep
                // draining that burst, but impose both a hard count and an age bound.
                if (oldestAgeMs >= MaxQueueAgeBeforeRecoveryMs ||
                    _decodeQueue.Count >= HardMaxQueuedPackets)
                {
                    var queuedBeforeReset = _decodeQueue.Count;
                    _queueResets++;
                    _discardedPackets += queuedBeforeReset;
                    DiagnosticLog.Event("decode_queue_reset", new
                    {
                        queuedPackets = queuedBeforeReset,
                        discardedTotal = _discardedPackets,
                        incomingIsKeyFrame = isKeyFrame,
                        oldestQueuedAgeMs = oldestAgeMs,
                        reason = oldestAgeMs >= MaxQueueAgeBeforeRecoveryMs ? "queue_age_limit" : "hard_packet_limit"
                    });
                    ClearDecodeQueue();
                    _awaitingKeyFrame = true;
                    _flushDecoderBeforeNextPacket = true;
                    requestKeyFrame = !isKeyFrame;
                }
                else if (_decodeQueue.Count == MaxQueuedPackets)
                {
                    DiagnosticLog.Event("decode_queue_burst_tolerated", new
                    {
                        queuedPackets = _decodeQueue.Count,
                        oldestQueuedAgeMs = oldestAgeMs,
                        hardLimit = HardMaxQueuedPackets
                    });
                }
            }

            if (_awaitingKeyFrame && !isKeyFrame)
            {
                _discardedPackets++;
                if (_discardedPackets <= 20 || _discardedPackets % 100 == 0)
                    DiagnosticLog.Event("packet_discarded_waiting_for_keyframe", new { pts, flags, length, discardedTotal = _discardedPackets });
                discardPacket = true;
            }
            else
            {
                if (_awaitingKeyFrame)
                {
                    // Prefix cached SPS/PPS to the IDR access unit so recovery does not
                    // depend on the decoder retaining parameter sets from a discarded GOP.
                    if (_codecConfigParts.Count > 0)
                    {
                        var configLength = _codecConfigParts.Sum(part => part.Length);
                        var combinedLength = checked(configLength + length);
                        var combinedBuffer = ArrayPool<byte>.Shared.Rent(combinedLength);
                        var offset = 0;
                        foreach (var part in _codecConfigParts)
                        {
                            Buffer.BlockCopy(part, 0, combinedBuffer, offset, part.Length);
                            offset += part.Length;
                        }
                        Buffer.BlockCopy(payload, 0, combinedBuffer, offset, length);
                        ArrayPool<byte>.Shared.Return(payload);
                        payload = combinedBuffer;
                        length = combinedLength;
                    }
                    _awaitingKeyFrame = false;
                    flushBeforeDecode = _flushDecoderBeforeNextPacket;
                    _flushDecoderBeforeNextPacket = false;
                    DiagnosticLog.Event("keyframe_recovery", new { pts, length, decoderFlushBeforeDecode = flushBeforeDecode });
                }

                signalDecoder = _decodeQueue.Count == 0;
                _decodeQueue.Enqueue(new EncodedPacket(flags, pts, payload, length, System.Diagnostics.Stopwatch.GetTimestamp(), flushBeforeDecode));
                _queueHighWater = Math.Max(_queueHighWater, _decodeQueue.Count);
            }
        }

        if (discardPacket)
            ArrayPool<byte>.Shared.Return(payload);
        if (requestKeyFrame)
            _ = RequestKeyFrameAsync();
        if (signalDecoder)
            SignalDecoder();
    }

    private async Task RequestKeyFrameAsync()
    {
        // The legacy PLNR command belongs to the PhoneLink companion protocol; scrcpy uses its own control channel.
        if (_scrcpyMode) return;
        await _controlWriteLock.WaitAsync();
        try
        {
            var stream = _client?.GetStream();
            if (stream == null || !stream.CanWrite)
                return;
            await stream.WriteAsync(new byte[] { 0x50, 0x4c, 0x4e, 0x52 });
            DiagnosticLog.Event("keyframe_request_sent", new { reason = "decode_queue_overflow" });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Event("keyframe_request_error", new { error = ex.Message });
        }
        finally
        {
            _controlWriteLock.Release();
        }
    }

    private void SignalDecoder()
    {
        try { _decodeSignal.Release(); }
        catch (SemaphoreFullException) { /* A wake-up is already pending. */ }
    }

    private async Task DecodeQueuedPacketsAsync(NativeH264Decoder decoder, CancellationToken token)
    {
        long lastReport = Environment.TickCount64;
        long decodeTicks = 0, decodedPackets = 0, queueWaitTicks = 0, maxQueueWaitTicks = 0, maxDecodeTicks = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _decodeSignal.WaitAsync(token);
                while (!token.IsCancellationRequested)
                {
                    EncodedPacket? packet = null;
                    lock (_decodeQueueLock)
                    {
                        if (_decodeQueue.Count > 0)
                            packet = _decodeQueue.Dequeue();
                    }
                    if (packet == null) break;
                    try
                    {
                        var dequeuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                        var queueWait = Math.Max(0, dequeuedAt - packet.EnqueuedAt);
                        queueWaitTicks += queueWait;
                        maxQueueWaitTicks = Math.Max(maxQueueWaitTicks, queueWait);
                        var started = dequeuedAt;
                        if (packet.FlushBeforeDecode)
                        {
                            decoder.FlushBuffers();
                            DiagnosticLog.Event("h264_decoder_flushed_for_recovery", new
                            {
                                pts = packet.Pts,
                                packetLength = packet.Length
                            });
                        }
                        decoder.DecodePacket(packet.Buffer, packet.Length, packet.Pts);
                        var decodeDuration = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                        decodeTicks += decodeDuration;
                        maxDecodeTicks = Math.Max(maxDecodeTicks, decodeDuration);
                        decodedPackets++;
                    }
                    finally { ArrayPool<byte>.Shared.Return(packet.Buffer); }
                    var now = Environment.TickCount64;
                    if (now - lastReport >= 5000)
                    {
                        long resets, discarded;
                        int queued, highWater;
                        lock (_decodeQueueLock)
                        {
                            resets = _queueResets;
                            discarded = _discardedPackets;
                            queued = _decodeQueue.Count;
                            highWater = _queueHighWater;
                        }
                        var ms = decodedPackets == 0 ? 0 : decodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / decodedPackets;
                        var queueMs = decodedPackets == 0 ? 0 : queueWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / decodedPackets;
                        DiagnosticLog.Event("decode_window", new { packetsDecoded = decodedPackets, queueDepth = queued, queueHighWater = highWater, queueResets = resets, discardedPackets = discarded, averageDecodeMs = ms, maxDecodeMs = maxDecodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency, averageQueueWaitMs = queueMs, maxQueueWaitMs = maxQueueWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency });
                        DiagnosticLog.FlushTimings();
                        StatusChanged?.Invoke($"Видео: очередь {queued}, сбросов {resets}, пропущено пакетов {discarded}, ожидание {queueMs:F1} мс, декодирование {ms:F1} мс/пакет.");
                        lastReport = now;
                        decodeTicks = 0;
                        decodedPackets = 0;
                        queueWaitTicks = 0;
                        maxQueueWaitTicks = 0;
                        maxDecodeTicks = 0;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Event("decoder_worker_error", new { error = ex.ToString() });
            if (!token.IsCancellationRequested)
                StatusChanged?.Invoke("Ошибка H.264-декодера: " + ex.Message);
        }
        finally
        {
            lock (_decodeQueueLock) ClearDecodeQueue();
        }
    }

    private void ClearDecodeQueue()
    {
        while (_decodeQueue.Count > 0)
            ArrayPool<byte>.Shared.Return(_decodeQueue.Dequeue().Buffer);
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
        _scrcpyMode = false;
        stop?.Cancel();

        try { _client?.Close(); } catch { }
        _client = null;

        if (_receiveTask != null)
        {
            try { await _receiveTask; } catch { }
            _receiveTask = null;
        }

        try { _decodeSignal.Release(); } catch { }
        if (_decodeTask != null)
        {
            try { await _decodeTask; } catch { }
            _decodeTask = null;
        }

        _decoder?.Dispose();
        _decoder = null;
        stop?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
