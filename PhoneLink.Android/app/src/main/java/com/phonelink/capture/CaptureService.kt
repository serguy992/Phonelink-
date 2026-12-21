package com.phonelink.capture

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.content.pm.PackageManager
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.os.Handler
import android.os.Looper
import android.util.Log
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
 * Video TCP stream: PLNK, version, width, height, then H.264 packets.
 * Audio uses a separate local TCP stream on port 27184: PLNA, version,
 * sample rate, channels, bits per sample, then length-prefixed PCM16 packets.
 */
class CaptureService : Service() {
    companion object {
        const val EXTRA_RESULT_CODE = "resultCode"
        const val EXTRA_RESULT_DATA = "resultData"
        const val EXTRA_MAX_SIZE = "maxSize"
        const val EXTRA_FPS = "fps"
        const val EXTRA_BITRATE = "bitrate"
        private const val PORT = 27183
        private const val AUDIO_PORT = 27184
        private const val CHANNEL = "phonelink_capture"
        const val ACTION_STATUS = "com.phonelink.capture.STATUS"
        const val EXTRA_STATUS = "status"
        private const val TAG = "PhoneLinkCapture"
        private const val MAX_QUEUED_FRAMES = 2
        private const val MAX_PACKET_AGE_NS = 100_000_000L
        private const val AUDIO_RATE = 48000
        private const val AUDIO_CHANNELS = 2
        private const val AUDIO_BITS = 16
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
    @Volatile private var audioServer: ServerSocket? = null
    @Volatile private var activeAudioClient: Socket? = null
    @Volatile private var audioRecord: AudioRecord? = null
    private var audioWorker: Thread? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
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
            sendStatus("Захват активен: ${maxSize}px, ${fps} FPS. Видео: ${PORT}, звук: ${AUDIO_PORT}.")
        } catch (e: Exception) {
            Log.e(TAG, "Не удалось запустить захват экрана", e)
            sendStatus("ОШИБКА запуска захвата: ${e.javaClass.simpleName}: ${e.message ?: "без описания"}")
            updateNotification("Ошибка запуска: ${e.message ?: e.javaClass.simpleName}")
            stopCaptureResources()
        }
        return START_NOT_STICKY
    }

    private fun startCapture(resultCode: Int, data: Intent, maxSize: Int, fps: Int, bitrate: Int) {
        val manager = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        projection = manager.getMediaProjection(resultCode, data)
        projectionCallback = object : MediaProjection.Callback() {
            override fun onStop() {
                running.set(false)
                stopSelf()
            }
        }
        projection!!.registerCallback(projectionCallback!!, Handler(Looper.getMainLooper()))
        val metrics = resources.displayMetrics
        val scale = minOf(1f, maxSize.toFloat() / maxOf(metrics.widthPixels, metrics.heightPixels))
        val width = ((metrics.widthPixels * scale).toInt() / 2) * 2
        val height = ((metrics.heightPixels * scale).toInt() / 2) * 2
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
            if (Build.VERSION.SDK_INT >= 30) setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        }
        encoder = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC).apply {
            configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        }
        val surface = encoder!!.createInputSurface()
        encoder!!.start()
        display = projection!!.createVirtualDisplay(
            "PhoneLink", width, height, metrics.densityDpi,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, surface, null, null
        )
        synchronized(queueLock) {
            packetQueue.clear()
            codecConfig.clear()
            waitingForKeyFrame = true
        }
        running.set(true)
        encoderWorker = Thread({ drainEncoder() }, "PhoneLink-EncoderDrain").also { it.start() }
        worker = Thread({ acceptAndStream(width, height) }, "PhoneLink-TcpServer").also { it.start() }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q &&
            checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            audioWorker = Thread({ acceptAudioAndStream() }, "PhoneLink-AudioServer").also { it.start() }
        } else {
            sendStatus("Видео активно. Для системного звука нужны Android 10+ и разрешение на запись звука.")
        }
    }

    private fun drainEncoder() {
        val codec = encoder ?: return
        val info = MediaCodec.BufferInfo()
        while (running.get() && !Thread.currentThread().isInterrupted) {
            try {
                val index = codec.dequeueOutputBuffer(info, 10_000)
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
                    Log.e(TAG, "Ошибка чтения MediaCodec", e)
                    sendStatus("Ошибка чтения видеокодера: ${e.message}")
                }
                break
            } catch (e: Exception) {
                if (running.get()) Log.e(TAG, "Ошибка потока кодека", e)
                break
            }
        }
    }

    private fun enqueueFrame(packet: VideoPacket) {
        var requestKeyFrame = false
        synchronized(queueLock) {
            val isKeyFrame = (packet.flags and 2) != 0
            if (waitingForKeyFrame) {
                if (!isKeyFrame) return
                waitingForKeyFrame = false
            }
            if (packetQueue.size >= MAX_QUEUED_FRAMES) {
                packetQueue.clear()
                waitingForKeyFrame = true
                requestKeyFrame = true
            } else {
                packetQueue.addLast(packet)
                queueLock.notifyAll()
            }
        }
        if (requestKeyFrame) requestSyncFrame()
    }

    private fun requestSyncFrame() {
        try {
            val params = Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }
            encoder?.setParameters(params)
        } catch (e: Exception) {
            Log.w(TAG, "Не удалось запросить ключевой кадр", e)
        }
    }

    private fun copyBuffer(source: ByteBuffer, offset: Int = source.position(), size: Int = source.remaining()): ByteArray {
        val duplicate = source.duplicate()
        duplicate.position(offset)
        duplicate.limit(offset + size)
        return ByteArray(size).also { duplicate.get(it) }
    }

    private fun acceptAndStream(width: Int, height: Int) {
        try {
            val listener = ServerSocket(PORT, 1, InetAddress.getByName("127.0.0.1"))
            server = listener
            while (running.get()) {
                val client = listener.accept()
                activeClient = client
                try {
                    client.tcpNoDelay = true
                    client.sendBufferSize = 64 * 1024
                    client.use { streamTo(it, width, height) }
                } catch (e: Exception) {
                    if (running.get()) {
                        Log.e(TAG, "Ошибка передачи видеопотока клиенту", e)
                        sendStatus("Ошибка передачи: ${e.message ?: e.javaClass.simpleName}")
                    }
                } finally {
                    activeClient = null
                }
            }
        } catch (e: Exception) {
            if (running.get()) {
                Log.e(TAG, "Не удалось открыть TCP-сервер на порту $PORT", e)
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
        synchronized(queueLock) {
            packetQueue.clear()
            waitingForKeyFrame = true
            codecConfig.forEach { writePacket(output, 1, 0L, it) }
        }
        requestSyncFrame()
        output.flush()

        while (running.get() && !socket.isClosed) {
            val packet = synchronized(queueLock) {
                while (packetQueue.isEmpty() && running.get() && !socket.isClosed) {
                    try { queueLock.wait(250) } catch (_: InterruptedException) {
                        Thread.currentThread().interrupt()
                        return
                    }
                }
                if (packetQueue.isEmpty()) null else packetQueue.removeFirst()
            } ?: continue

            if (System.nanoTime() - packet.queuedAtNs > MAX_PACKET_AGE_NS) {
                synchronized(queueLock) {
                    packetQueue.clear()
                    waitingForKeyFrame = true
                }
                requestSyncFrame()
                continue
            }
            writePacket(output, packet.flags, packet.pts, packet.bytes)
            output.flush()
        }
    }

    private fun writePacket(out: DataOutputStream, flags: Int, pts: Long, bytes: ByteArray) {
        out.writeInt(flags)
        out.writeLong(pts)
        out.writeInt(bytes.size)
        out.write(bytes)
    }

    private fun acceptAudioAndStream() {
        try {
            val listener = ServerSocket(AUDIO_PORT, 1, InetAddress.getByName("127.0.0.1"))
            audioServer = listener
            while (running.get()) {
                val client = listener.accept()
                activeAudioClient = client
                try {
                    client.tcpNoDelay = true
                    client.sendBufferSize = 32 * 1024
                    client.use { streamAudio(it) }
                } catch (e: Exception) {
                    if (running.get()) {
                        Log.e(TAG, "Ошибка передачи звука", e)
                        sendStatus("Звук: ${e.message ?: e.javaClass.simpleName}")
                    }
                } finally {
                    activeAudioClient = null
                }
            }
        } catch (e: Exception) {
            if (running.get()) {
                Log.e(TAG, "Не удалось открыть аудиосервер", e)
                sendStatus("Не удалось запустить аудиосервер: ${e.message ?: e.javaClass.simpleName}")
            }
        }
    }

    private fun streamAudio(socket: Socket) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return
        val mediaProjection = projection ?: return
        val captureConfig = AudioPlaybackCaptureConfiguration.Builder(mediaProjection)
            .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
            .addMatchingUsage(AudioAttributes.USAGE_GAME)
            .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
            .build()
        val format = AudioFormat.Builder()
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .setSampleRate(AUDIO_RATE)
            .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
            .build()
        val minBuffer = AudioRecord.getMinBufferSize(
            AUDIO_RATE, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT
        )
        if (minBuffer <= 0) throw IllegalStateException("Android не поддерживает выбранный аудиоформат: $minBuffer")
        val recorder = AudioRecord.Builder()
            .setAudioFormat(format)
            .setBufferSizeInBytes(maxOf(minBuffer * 2, 8192))
            .setAudioPlaybackCaptureConfig(captureConfig)
            .build()
        audioRecord = recorder
        try {
            recorder.startRecording()
            val output = DataOutputStream(BufferedOutputStream(socket.getOutputStream(), 8192))
            output.write(byteArrayOf(0x50, 0x4c, 0x4e, 0x41))
            output.writeInt(1)
            output.writeInt(AUDIO_RATE)
            output.writeInt(AUDIO_CHANNELS)
            output.writeInt(AUDIO_BITS)
            output.flush()

            val chunk = ByteArray(3840) // 20 ms at 48 kHz, stereo, PCM16.
            while (running.get() && !socket.isClosed) {
                val count = recorder.read(chunk, 0, chunk.size, AudioRecord.READ_BLOCKING)
                if (count > 0) {
                    output.writeInt(count)
                    output.write(chunk, 0, count)
                    output.flush()
                } else if (count < 0) {
                    throw IllegalStateException("AudioRecord.read вернул код $count")
                }
            }
        } finally {
            try { recorder.stop() } catch (_: Exception) { }
            try { recorder.release() } catch (_: Exception) { }
            if (audioRecord === recorder) audioRecord = null
        }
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
        running.set(false)
        synchronized(queueLock) { queueLock.notifyAll() }
        try { activeClient?.close() } catch (_: Exception) { }
        try { server?.close() } catch (_: Exception) { }
        try { activeAudioClient?.close() } catch (_: Exception) { }
        try { audioServer?.close() } catch (_: Exception) { }
        try { audioRecord?.stop() } catch (_: Exception) { }
        try { encoderWorker?.interrupt(); encoderWorker?.join(1000) } catch (_: Exception) { }
        try { worker?.interrupt(); worker?.join(1000) } catch (_: Exception) { }
        try { audioWorker?.interrupt(); audioWorker?.join(1000) } catch (_: Exception) { }
        try { display?.release() } catch (_: Exception) { }
        try { projectionCallback?.let { projection?.unregisterCallback(it) } } catch (_: Exception) { }
        try { projection?.stop() } catch (_: Exception) { }
        try { encoder?.stop(); encoder?.release() } catch (_: Exception) { }
        encoderWorker = null
        worker = null
        audioWorker = null
        display = null
        projection = null
        encoder = null
        audioRecord = null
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
