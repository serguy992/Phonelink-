package com.phonelink.capture

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import android.os.PowerManager
import android.util.DisplayMetrics
import android.view.Display
import android.view.WindowManager
import android.util.Log
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataOutputStream
import java.net.ServerSocket
import java.net.InetAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.util.ArrayDeque
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Native PhoneLink capture protocol v1.
 * TCP stream: magic "PLNK", version(int), width(int), height(int), then repeated
 * packets: flags(int), presentationTimeUs(long), payloadLength(int), H.264 bytes.
 * flags bit 0 = codec configuration (SPS/PPS), bit 1 = key frame.
 */
class CaptureService : Service() {
    companion object {
        const val EXTRA_RESULT_CODE = "resultCode"
        const val EXTRA_RESULT_DATA = "resultData"
        const val EXTRA_MAX_SIZE = "maxSize"
        const val EXTRA_FPS = "fps"
        const val EXTRA_BITRATE = "bitrate"
        private const val PORT = 27183
        private const val CHANNEL = "phonelink_capture"
        const val ACTION_STATUS = "com.phonelink.capture.STATUS"
        const val EXTRA_STATUS = "status"
        private const val TAG = "PhoneLinkCapture"
        private const val MAX_QUEUED_FRAMES = 6
        // Do not let a slow receiver display video that is already noticeably stale.
        private const val MAX_PACKET_AGE_NS = 250_000_000L
    }

    private data class VideoPacket(val flags: Int, val pts: Long, val bytes: ByteArray, val queuedAtNs: Long = System.nanoTime())

    private val running = AtomicBoolean(false)
    private val queueLock = Object()
    private val packetQueue = ArrayDeque<VideoPacket>()
    private val codecConfig = ArrayList<ByteArray>()
    @Volatile private var waitingForKeyFrame = true
    private var projection: MediaProjection? = null
    private var projectionCallback: MediaProjection.Callback? = null
    private var display: VirtualDisplay? = null
    private var encoder: MediaCodec? = null
    @Volatile private var server: ServerSocket? = null
    @Volatile private var activeClient: Socket? = null
    private var worker: Thread? = null
    private var encoderWorker: Thread? = null
    private val encoderLock = Object()
    private var captureMaxSize = 1280
    private var captureFps = 30
    private var captureBitrate = 4_000_000
    @Volatile private var captureWidth = 0
    @Volatile private var captureHeight = 0
    private var displayManager: DisplayManager? = null
    private var displayListener: DisplayManager.DisplayListener? = null
    private var displayThread: HandlerThread? = null
    private var codecConfigVersion = 0

    // Optional source-side telemetry is enabled only by a receiver that understands it.
    @Volatile private var telemetryEnabled = false
    @Volatile private var telemetrySourceFps = 0.0
    @Volatile private var telemetryMaxPtsGapMs = 0.0
    @Volatile private var telemetryQueueDepth = 0
    @Volatile private var telemetryQueueHighWater = 0
    @Volatile private var telemetryQueueDrops = 0L
    @Volatile private var telemetryAvgWriteMs = 0.0
    @Volatile private var telemetryMaxWriteMs = 0.0
    @Volatile private var telemetryWriteSamples = 0L
    @Volatile private var telemetryCodecName = "unknown"
    @Volatile private var telemetryCodecHardware = false
    @Volatile private var telemetryDequeueTimeouts = 0L
    @Volatile private var telemetryMaxDequeueWaitMs = 0.0
    @Volatile private var telemetryMaxOutputWallGapMs = 0.0
    @Volatile private var telemetryLastOutputAtNs = 0L
    @Volatile private var telemetryVirtualDisplayState = "starting"
    @Volatile private var telemetryVirtualDisplayId = -1
    @Volatile private var telemetryVirtualDisplayRefreshRate = 0.0
    @Volatile private var telemetryThermalStatus = -1
    @Volatile private var telemetryInteractive = true

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        AndroidFileLog.initialize(this)
        AndroidFileLog.i(TAG, "Capture service start requested; startId=$startId")
        createNotificationChannel()
        val notification = Notification.Builder(this, CHANNEL)
            .setContentTitle("PhoneLink")
            .setContentText("Захват экрана активен")
            .setSmallIcon(android.R.drawable.presence_video_online)
            .build()
        startForeground(1, notification)
        val resultCode = intent?.getIntExtra(EXTRA_RESULT_CODE, 0) ?: 0
        @Suppress("DEPRECATION")
        val data = if (Build.VERSION.SDK_INT >= 33)
            intent?.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
        else intent?.getParcelableExtra(EXTRA_RESULT_DATA) as? Intent
        if (data == null || resultCode == 0) { stopSelf(); return START_NOT_STICKY }
        val maxSize = (intent?.getIntExtra(EXTRA_MAX_SIZE, 1280) ?: 1280).coerceIn(480, 2400)
        val fps = (intent?.getIntExtra(EXTRA_FPS, 30) ?: 30).coerceIn(15, 60)
        val bitrate = (intent?.getIntExtra(EXTRA_BITRATE, 4_000_000) ?: 4_000_000).coerceIn(1_000_000, 20_000_000)
        try {
            sendStatus("Разрешение получено. Запускаем видеокодер: ${maxSize}px, ${fps} FPS…")
            startCapture(resultCode, data, maxSize, fps, bitrate)
            sendStatus("Захват активен: ${maxSize}px, ${fps} FPS. Ожидаю подключение компьютера на порту 27183.")
        } catch (e: Exception) {
            AndroidFileLog.e(TAG, "Не удалось запустить захват экрана", e)
            sendStatus("ОШИБКА запуска захвата: ${e.javaClass.simpleName}: ${e.message ?: "без описания"}")
            updateNotification("Ошибка запуска: ${e.message ?: e.javaClass.simpleName}")
            stopCaptureResources()
        }
        return START_NOT_STICKY
    }

    private fun readCurrentDisplayMetrics(): DisplayMetrics {
        val metrics = DisplayMetrics()
        @Suppress("DEPRECATION")
        (getSystemService(WINDOW_SERVICE) as WindowManager).defaultDisplay.getRealMetrics(metrics)
        return metrics
    }

    private fun scaledCaptureSize(metrics: DisplayMetrics): Pair<Int, Int> {
        val scale = minOf(1f, captureMaxSize.toFloat() / maxOf(metrics.widthPixels, metrics.heightPixels))
        val width = (((metrics.widthPixels * scale).toInt() / 2) * 2).coerceAtLeast(2)
        val height = (((metrics.heightPixels * scale).toInt() / 2) * 2).coerceAtLeast(2)
        return width to height
    }

    private fun createEncoder(width: Int, height: Int): MediaCodec {
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, captureBitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, captureFps)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q)
                setFloat(MediaFormat.KEY_MAX_FPS_TO_ENCODER, captureFps.toFloat())
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
            if (Build.VERSION.SDK_INT >= 30) setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        }

        // Prefer a hardware AVC encoder; the generic API may choose software encoding.
        val candidates = try {
            MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
                .filter { info ->
                    info.isEncoder && info.supportedTypes.any { it.equals(MediaFormat.MIMETYPE_VIDEO_AVC, true) } &&
                        try {
                            info.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC)
                                .videoCapabilities.areSizeAndRateSupported(width, height, captureFps.toDouble())
                        } catch (_: Exception) { false }
                }
                .sortedByDescending { Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && it.isHardwareAccelerated }
        } catch (_: Exception) { emptyList() }

        for (info in candidates) {
            var candidate: MediaCodec? = null
            try {
                candidate = MediaCodec.createByCodecName(info.name)
                candidate.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                telemetryCodecName = info.name
                telemetryCodecHardware = Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && info.isHardwareAccelerated
                AndroidFileLog.i(TAG, "Selected AVC encoder: " + info.name + ", hardware=" + telemetryCodecHardware)
                return candidate
            } catch (e: Exception) {
                AndroidFileLog.w(TAG, "Encoder " + info.name + " rejected; trying next", e)
                try { candidate?.release() } catch (_: Exception) { }
            }
        }

        return MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC).apply {
            configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            telemetryCodecName = name
            telemetryCodecHardware = Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q &&
                MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
                    .firstOrNull { it.name == name }?.isHardwareAccelerated == true
            AndroidFileLog.w(TAG, "Fallback AVC encoder: " + name + ", hardware=" + telemetryCodecHardware)
        }
    }
    private fun startCapture(resultCode: Int, data: Intent, maxSize: Int, fps: Int, bitrate: Int) {
        AndroidFileLog.i(TAG, "Starting capture: maxSize=$maxSize fps=$fps bitrate=$bitrate")
        captureMaxSize = maxSize
        captureFps = fps
        captureBitrate = bitrate
        val manager = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        projection = manager.getMediaProjection(resultCode, data)
        projectionCallback = object : MediaProjection.Callback() {
            override fun onStop() {
                running.set(false)
                stopSelf()
            }
        }
        projection!!.registerCallback(projectionCallback!!, Handler(Looper.getMainLooper()))
        val metrics = readCurrentDisplayMetrics()
        val (width, height) = scaledCaptureSize(metrics)
        captureWidth = width
        captureHeight = height
        val initialEncoder = createEncoder(width, height)
        val surface = initialEncoder.createInputSurface()
        initialEncoder.start()
        encoder = initialEncoder
        display = projection!!.createVirtualDisplay(
            "PhoneLink", width, height, metrics.densityDpi,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, surface,
            object : VirtualDisplay.Callback() {
                override fun onPaused() {
                    telemetryVirtualDisplayState = "paused"
                    AndroidFileLog.w(TAG, "VirtualDisplay onPaused")
                }
                override fun onResumed() {
                    telemetryVirtualDisplayState = "active"
                    AndroidFileLog.i(TAG, "VirtualDisplay onResumed")
                }
                override fun onStopped() {
                    telemetryVirtualDisplayState = "stopped"
                    AndroidFileLog.e(TAG, "VirtualDisplay onStopped")
                }
            },
            Handler(Looper.getMainLooper())
        )
        telemetryVirtualDisplayState = "active"
        telemetryVirtualDisplayId = display?.display?.displayId ?: -1
        telemetryVirtualDisplayRefreshRate = display?.display?.refreshRate?.toDouble() ?: 0.0
        AndroidFileLog.i(TAG, "VirtualDisplay id=" + telemetryVirtualDisplayId +
            ", refreshRate=" + telemetryVirtualDisplayRefreshRate +
            ", size=" + width + "x" + height)
        synchronized(queueLock) {
            packetQueue.clear()
            codecConfig.clear()
            codecConfigVersion = 0
            waitingForKeyFrame = true
        }
        running.set(true)
        encoderWorker = Thread({ drainEncoder(initialEncoder) }, "PhoneLink-EncoderDrain").also { it.start() }
        worker = Thread({ acceptAndStream() }, "PhoneLink-TcpServer").also { it.start() }
        registerDisplayRotationListener()
    }

    private fun registerDisplayRotationListener() {
        val thread = HandlerThread("PhoneLink-DisplayConfig").also { it.start() }
        displayThread = thread
        val handler = Handler(thread.looper)
        val manager = getSystemService(DISPLAY_SERVICE) as DisplayManager
        val listener = object : DisplayManager.DisplayListener {
            override fun onDisplayAdded(displayId: Int) = Unit
            override fun onDisplayRemoved(displayId: Int) = Unit
            override fun onDisplayChanged(displayId: Int) {
                if (displayId == Display.DEFAULT_DISPLAY && running.get()) {
                    handler.postDelayed({ reconfigureForCurrentOrientation() }, 180)
                }
            }
        }
        displayManager = manager
        displayListener = listener
        manager.registerDisplayListener(listener, handler)
    }

    // Recreate the encoder surface when Android changes the physical display aspect
    // ratio. Keeping portrait encoder dimensions for a landscape game shrinks the image.
    private fun reconfigureForCurrentOrientation() {
        val metrics = readCurrentDisplayMetrics()
        val (width, height) = scaledCaptureSize(metrics)
        if (width == captureWidth && height == captureHeight) return

        synchronized(encoderLock) {
            if (!running.get() || (width == captureWidth && height == captureHeight)) return
            sendStatus("Поворот экрана: перестраиваю видеокодер ${width}×${height}…")
            val oldWorker = encoderWorker
            oldWorker?.interrupt()
            try { oldWorker?.join(700) } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
                return
            }

            val oldEncoder = encoder
            try { display?.setSurface(null) } catch (_: Exception) { }
            try { oldEncoder?.stop() } catch (_: Exception) { }
            try { oldEncoder?.release() } catch (_: Exception) { }

            try {
                val nextEncoder = createEncoder(width, height)
                val nextSurface = nextEncoder.createInputSurface()
                nextEncoder.start()
                display?.resize(width, height, metrics.densityDpi)
                display?.setSurface(nextSurface)
                encoder = nextEncoder
                captureWidth = width
                captureHeight = height
                synchronized(queueLock) {
                    packetQueue.clear()
                    codecConfig.clear()
                    waitingForKeyFrame = true
                    queueLock.notifyAll()
                }
                encoderWorker = Thread({ drainEncoder(nextEncoder) }, "PhoneLink-EncoderDrain").also { it.start() }
                requestSyncFrame(nextEncoder)
                sendStatus("Видеокодер перестроен: ${width}×${height}.")
            } catch (e: Exception) {
                AndroidFileLog.e(TAG, "Не удалось перестроить видеокодер после поворота", e)
                sendStatus("Ошибка смены ориентации видео: ${e.message ?: e.javaClass.simpleName}")
            }
        }
    }

    /** Always drain MediaCodec independently of the network so a slow PC cannot stall capture. */
    private fun drainEncoder(codec: MediaCodec) {
        val info = MediaCodec.BufferInfo()
        var fpsWindowStartNs = System.nanoTime()
        var fpsWindowFrames = 0L
        var lastOutputPtsUs = -1L
        var maxPtsGapUs = 0L
        var lastOutputAtNs = 0L
        var maxOutputWallGapMs = 0.0
        var dequeueTimeouts = 0L
        var maxDequeueWaitMs = 0.0
        while (running.get() && !Thread.currentThread().isInterrupted) {
            try {
                val dequeueStartedNs = System.nanoTime()
                val index = codec.dequeueOutputBuffer(info, 10_000)
                val dequeueWaitMs = (System.nanoTime() - dequeueStartedNs) / 1_000_000.0
                maxDequeueWaitMs = maxOf(maxDequeueWaitMs, dequeueWaitMs)
                if (index == MediaCodec.INFO_TRY_AGAIN_LATER) dequeueTimeouts++
                when {
                    index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        val fmt = codec.outputFormat
                        val configs = ArrayList<ByteArray>()
                        for (key in arrayOf("csd-0", "csd-1")) {
                            val csd = fmt.getByteBuffer(key)
                            if (csd != null) configs.add(copyBuffer(csd))
                        }
                        synchronized(queueLock) {
                            codecConfig.clear()
                            codecConfig.addAll(configs)
                            codecConfigVersion++
                            queueLock.notifyAll()
                        }
                    }
                    index >= 0 -> {
                        try {
                            val buffer = codec.getOutputBuffer(index)
                            if (buffer != null && info.size > 0) {
                                val flags = (if ((info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) 1 else 0) or
                                    (if ((info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0) 2 else 0)
                                val packet = VideoPacket(flags, info.presentationTimeUs, copyBuffer(buffer, info.offset, info.size))
                                if ((flags and 1) != 0) {
                                    synchronized(queueLock) {
                                        if (codecConfig.isEmpty()) codecConfig.add(packet.bytes)
                                    }
                                } else {
                                    fpsWindowFrames++
                                    if (lastOutputPtsUs >= 0 && info.presentationTimeUs > lastOutputPtsUs)
                                        maxPtsGapUs = maxOf(maxPtsGapUs, info.presentationTimeUs - lastOutputPtsUs)
                                    lastOutputPtsUs = maxOf(lastOutputPtsUs, info.presentationTimeUs)
                                    val nowNs = System.nanoTime()
                                    if (lastOutputAtNs != 0L)
                                        maxOutputWallGapMs = maxOf(maxOutputWallGapMs, (nowNs - lastOutputAtNs) / 1_000_000.0)
                                    lastOutputAtNs = nowNs
                                    telemetryLastOutputAtNs = nowNs
                                    if (nowNs - fpsWindowStartNs >= 5_000_000_000L) {
                                        telemetrySourceFps = fpsWindowFrames * 1_000_000_000.0 / (nowNs - fpsWindowStartNs)
                                        telemetryMaxPtsGapMs = maxPtsGapUs / 1000.0
                                        telemetryDequeueTimeouts = dequeueTimeouts
                                        telemetryMaxDequeueWaitMs = maxDequeueWaitMs
                                        telemetryMaxOutputWallGapMs = maxOutputWallGapMs
                                        AndroidFileLog.i(TAG, "Encoder window: fps=" + telemetrySourceFps +
                                            ", ptsGapMs=" + telemetryMaxPtsGapMs +
                                            ", wallGapMs=" + telemetryMaxOutputWallGapMs +
                                            ", dequeueTimeouts=" + dequeueTimeouts +
                                            ", maxWaitMs=" + maxDequeueWaitMs)
                                        fpsWindowStartNs = nowNs
                                        fpsWindowFrames = 0
                                        maxPtsGapUs = 0
                                        maxOutputWallGapMs = 0.0
                                        dequeueTimeouts = 0
                                        maxDequeueWaitMs = 0.0
                                    }
                                    enqueueFrame(packet)
                                }
                            }
                        } finally {
                            codec.releaseOutputBuffer(index, false)
                        }
                    }
                }
            } catch (e: IllegalStateException) {
                if (running.get()) {
                    AndroidFileLog.e(TAG, "Ошибка чтения MediaCodec", e)
                    sendStatus("Ошибка чтения видеокодера: ${e.message}")
                }
                break
            } catch (e: Exception) {
                if (running.get()) AndroidFileLog.e(TAG, "Ошибка потока кодека", e)
                break
            }
        }
    }

    private fun enqueueFrame(packet: VideoPacket) {
        var requestKeyFrame = false
        synchronized(queueLock) {
            val isKeyFrame = (packet.flags and 2) != 0
            if (waitingForKeyFrame && !isKeyFrame) {
                telemetryQueueDrops++
                return
            }

            if (packetQueue.size >= MAX_QUEUED_FRAMES) {
                telemetryQueueDrops += packetQueue.size.toLong()
                packetQueue.clear()
                // If the packet that triggered the reset is itself an IDR, keep it.
                // Dropping that keyframe and waiting for another one needlessly extends recovery.
                if (isKeyFrame) {
                    waitingForKeyFrame = false
                    packetQueue.addLast(packet)
                    queueLock.notifyAll()
                } else {
                    waitingForKeyFrame = true
                    telemetryQueueDrops++
                    requestKeyFrame = true
                }
            } else {
                if (isKeyFrame) waitingForKeyFrame = false
                packetQueue.addLast(packet)
                queueLock.notifyAll()
            }
            telemetryQueueDepth = packetQueue.size
            telemetryQueueHighWater = maxOf(telemetryQueueHighWater, packetQueue.size)
        }
        if (requestKeyFrame) requestSyncFrame()
    }

    private fun requestSyncFrame(codec: MediaCodec? = encoder) {
        try {
            val params = Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }
            codec?.setParameters(params)
        } catch (e: Exception) {
            AndroidFileLog.w(TAG, "Не удалось запросить ключевой кадр", e)
        }
    }

    private fun copyBuffer(source: ByteBuffer, offset: Int = source.position(), size: Int = source.remaining()): ByteArray {
        val duplicate = source.duplicate()
        duplicate.position(offset)
        duplicate.limit(offset + size)
        return ByteArray(size).also { duplicate.get(it) }
    }

    private fun acceptAndStream() {
        try {
            val listener = ServerSocket(PORT, 1, InetAddress.getByName("127.0.0.1"))
            server = listener
            while (running.get()) {
                val client = listener.accept()
                activeClient = client
                try {
                    client.tcpNoDelay = true
                    client.sendBufferSize = 128 * 1024
                    client.use { streamTo(it, captureWidth, captureHeight) }
                } catch (e: Exception) {
                    if (running.get()) {
                        AndroidFileLog.e(TAG, "Ошибка передачи видеопотока клиенту", e)
                        sendStatus("Ошибка передачи: ${e.message ?: e.javaClass.simpleName}")
                    }
                } finally {
                    activeClient = null
                }
            }
        } catch (e: Exception) {
            if (running.get()) {
                AndroidFileLog.e(TAG, "Не удалось открыть TCP-сервер на порту $PORT", e)
                sendStatus("ОШИБКА TCP-сервера: ${e.message ?: e.javaClass.simpleName}")
                updateNotification("Ошибка TCP-сервера")
            }
        }
    }

    private fun streamTo(socket: Socket, width: Int, height: Int) {
        val output = DataOutputStream(BufferedOutputStream(socket.getOutputStream(), 64 * 1024))
        output.write(byteArrayOf(0x50, 0x4c, 0x4e, 0x4b))
        output.writeInt(1)
        output.writeInt(width)
        output.writeInt(height)
        var sentConfigVersion = -1
        val initialConfig = synchronized(queueLock) {
            sentConfigVersion = codecConfigVersion
            codecConfig.toList()
        }
        initialConfig.forEach { writePacket(output, 1, 0L, it) }
        requestSyncFrame()
        output.flush()
        var nextTelemetryNs = System.nanoTime() + 5_000_000_000L
        var writeTotalMs = 0.0
        var writeMaxMs = 0.0
        var writeSamples = 0L

        // The PC receiver can request an immediate IDR over the reverse TCP direction.
        // This avoids waiting up to the configured one-second GOP interval after a
        // receiver-side queue reset.
        val controlThread = Thread({
            try {
                val input = BufferedInputStream(socket.getInputStream())
                val command = ByteArray(4)
                while (running.get() && !socket.isClosed) {
                    var offset = 0
                    while (offset < command.size) {
                        val count = input.read(command, offset, command.size - offset)
                        if (count < 0) return@Thread
                        offset += count
                    }
                    if (command[0] == 0x50.toByte() && command[1] == 0x4c.toByte() &&
                        command[2] == 0x4e.toByte() && command[3] == 0x52.toByte()) {
                        AndroidFileLog.i(TAG, "Получен запрос ключевого кадра от ПК")
                        requestSyncFrame()
                    } else if (command[0] == 0x50.toByte() && command[1] == 0x4c.toByte() &&
                        command[2] == 0x54.toByte() && command[3] == 0x4d.toByte()) {
                        telemetryEnabled = true
                        AndroidFileLog.i(TAG, "Диагностика источника включена по запросу ПК")
                    }
                }
            } catch (e: Exception) {
                if (running.get() && !socket.isClosed)
                    AndroidFileLog.w(TAG, "Канал команд видеоприёмника закрыт", e)
            }
        }, "PhoneLink-VideoControl").apply { isDaemon = true; start() }

        while (running.get() && !socket.isClosed) {
            var packet: VideoPacket? = null
            var changedConfig: List<ByteArray> = emptyList()
            synchronized(queueLock) {
                while (packetQueue.isEmpty() && running.get() && !socket.isClosed) {
                    try { queueLock.wait(250) } catch (_: InterruptedException) {
                        Thread.currentThread().interrupt()
                        return
                    }
                }
                if (packetQueue.isNotEmpty()) {
                    packet = packetQueue.removeFirst()
                    if ((packet!!.flags and 2) != 0 && codecConfigVersion != sentConfigVersion) {
                        changedConfig = codecConfig.toList()
                        sentConfigVersion = codecConfigVersion
                    }
                }
            }
            val next = packet
            if (next == null) {
                val nowNs = System.nanoTime()
                if (telemetryEnabled && nowNs >= nextTelemetryNs) {
                    sendSourceTelemetry(output, writeTotalMs, writeMaxMs, writeSamples)
                    writeTotalMs = 0.0
                    writeMaxMs = 0.0
                    writeSamples = 0
                    nextTelemetryNs = nowNs + 5_000_000_000L
                }
                continue
            }

            if (System.nanoTime() - next.queuedAtNs > MAX_PACKET_AGE_NS) {
                synchronized(queueLock) {
                    telemetryQueueDrops += packetQueue.size.toLong() + 1L
                    packetQueue.clear()
                    telemetryQueueDepth = 0
                    waitingForKeyFrame = true
                }
                requestSyncFrame()
                continue
            }

            val writeStartedNs = System.nanoTime()
            changedConfig.forEach { writePacket(output, 1, 0L, it) }
            writePacket(output, next.flags, next.pts, next.bytes)
            output.flush()
            val writeMs = (System.nanoTime() - writeStartedNs) / 1_000_000.0
            writeTotalMs += writeMs
            writeMaxMs = maxOf(writeMaxMs, writeMs)
            writeSamples++
            telemetryAvgWriteMs = writeTotalMs / writeSamples
            telemetryMaxWriteMs = writeMaxMs

            val nowNs = System.nanoTime()
            if (telemetryEnabled && nowNs >= nextTelemetryNs) {
                sendSourceTelemetry(output, writeTotalMs, writeMaxMs, writeSamples)
                writeTotalMs = 0.0
                writeMaxMs = 0.0
                writeSamples = 0
                nextTelemetryNs = nowNs + 5_000_000_000L
            }
        }
    }

    private fun sendSourceTelemetry(output: DataOutputStream, writeTotalMs: Double, writeMaxMs: Double, writeSamples: Long) {
        val queueDepth: Int
        synchronized(queueLock) { queueDepth = packetQueue.size }
        val power = getSystemService(POWER_SERVICE) as PowerManager
        telemetryInteractive = power.isInteractive
        telemetryThermalStatus = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) power.currentThermalStatus else -1
        val refreshRate = (getSystemService(DISPLAY_SERVICE) as DisplayManager)
            .getDisplay(Display.DEFAULT_DISPLAY)?.refreshRate?.toDouble() ?: 0.0
        val lastOutputAgeMs = if (telemetryLastOutputAtNs > 0L)
            (System.nanoTime() - telemetryLastOutputAtNs) / 1_000_000.0 else -1.0
        val payload = org.json.JSONObject()
            .put("targetFps", captureFps)
            .put("sourceFps", telemetrySourceFps)
            .put("maxPtsGapMs", telemetryMaxPtsGapMs)
            .put("codecName", telemetryCodecName)
            .put("codecHardware", telemetryCodecHardware)
            .put("dequeueTryAgainCount", telemetryDequeueTimeouts)
            .put("maxDequeueWaitMs", telemetryMaxDequeueWaitMs)
            .put("maxOutputWallGapMs", telemetryMaxOutputWallGapMs)
            .put("lastOutputAgeMs", lastOutputAgeMs)
            .put("displayRefreshRate", refreshRate)
            .put("virtualDisplayId", telemetryVirtualDisplayId)
            .put("virtualDisplayRefreshRate", telemetryVirtualDisplayRefreshRate)
            .put("virtualDisplayState", telemetryVirtualDisplayState)
            .put("deviceInteractive", telemetryInteractive)
            .put("thermalStatus", telemetryThermalStatus)
            .put("sendQueueDepth", queueDepth)
            .put("sendQueueHighWater", telemetryQueueHighWater)
            .put("sendQueueDropsTotal", telemetryQueueDrops)
            .put("socketWriteAvgMs", if (writeSamples > 0) writeTotalMs / writeSamples else 0.0)
            .put("socketWriteMaxMs", writeMaxMs)
            .put("socketWriteSamples", writeSamples)
            .toString().toByteArray(Charsets.UTF_8)
        writePacket(output, 4, 0L, payload)
        output.flush()
        telemetryQueueDepth = queueDepth
        telemetryQueueHighWater = queueDepth
        telemetryAvgWriteMs = if (writeSamples > 0) writeTotalMs / writeSamples else 0.0
        telemetryMaxWriteMs = writeMaxMs
        telemetryWriteSamples = writeSamples
    }

    private fun writePacket(out: DataOutputStream, flags: Int, pts: Long, bytes: ByteArray) {
        out.writeInt(flags)
        out.writeLong(pts)
        out.writeInt(bytes.size)
        out.write(bytes)
    }

    private fun sendStatus(message: String) {
        sendBroadcast(Intent(ACTION_STATUS).setPackage(packageName).putExtra(EXTRA_STATUS, message))
    }

    private fun updateNotification(message: String) {
        val notification = Notification.Builder(this, CHANNEL)
            .setContentTitle("PhoneLink")
            .setContentText(message)
            .setSmallIcon(android.R.drawable.presence_video_online)
            .build()
        getSystemService(NotificationManager::class.java).notify(1, notification)
    }

    private fun stopCaptureResources() {
        AndroidFileLog.i(TAG, "Stopping capture resources")
        running.set(false)
        try { displayListener?.let { displayManager?.unregisterDisplayListener(it) } } catch (_: Exception) { }
        displayListener = null
        displayManager = null
        try { displayThread?.quitSafely() } catch (_: Exception) { }
        displayThread = null
        synchronized(queueLock) { queueLock.notifyAll() }
        try { activeClient?.close() } catch (_: Exception) { }
        try { server?.close() } catch (_: Exception) { }
        try { encoderWorker?.interrupt(); encoderWorker?.join(1000) } catch (_: Exception) { }
        try { worker?.interrupt(); worker?.join(1000) } catch (_: Exception) { }
        try { display?.release() } catch (_: Exception) { }
        try { projectionCallback?.let { projection?.unregisterCallback(it) } } catch (_: Exception) { }
        try { projection?.stop() } catch (_: Exception) { }
        try { encoder?.stop(); encoder?.release() } catch (_: Exception) { }
        encoderWorker = null
        worker = null
        display = null
        projection = null
        encoder = null
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= 26) {
            val manager = getSystemService(NotificationManager::class.java)
            manager.createNotificationChannel(NotificationChannel(CHANNEL, "PhoneLink capture", NotificationManager.IMPORTANCE_LOW))
        }
    }

    override fun onDestroy() {
        stopCaptureResources()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null
}
