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
import android.media.MediaFormat
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.IBinder
import android.os.Handler
import android.os.Looper
import android.util.Log
import android.os.ParcelFileDescriptor
import java.io.DataOutputStream
import java.net.ServerSocket
import java.net.InetAddress
import java.net.Socket
import java.nio.ByteBuffer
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
        private const val PORT = 27183
        private const val CHANNEL = "phonelink_capture"
        const val ACTION_STATUS = "com.phonelink.capture.STATUS"
        const val EXTRA_STATUS = "status"
        private const val TAG = "PhoneLinkCapture"
    }

    private val running = AtomicBoolean(false)
    private var projection: MediaProjection? = null
    private var projectionCallback: MediaProjection.Callback? = null
    private var display: VirtualDisplay? = null
    private var encoder: MediaCodec? = null
    @Volatile private var server: ServerSocket? = null
    @Volatile private var activeClient: Socket? = null
    private var worker: Thread? = null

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
        try {
            sendStatus("Разрешение получено. Запускаем видеокодер…")
            startCapture(resultCode, data)
            sendStatus("Захват активен. Ожидаю подключение компьютера на порту 27183.")
        } catch (e: Exception) {
            Log.e(TAG, "Не удалось запустить захват экрана", e)
            sendStatus("ОШИБКА запуска захвата: ${e.javaClass.simpleName}: ${e.message ?: "без описания"}")
            updateNotification("Ошибка запуска: ${e.message ?: e.javaClass.simpleName}")
            stopCaptureResources()
        }
        return START_NOT_STICKY
    }

    private fun startCapture(resultCode: Int, data: Intent) {
        val manager = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        projection = manager.getMediaProjection(resultCode, data)
        // Android 14+ requires a callback to be registered before creating the virtual display.
        projectionCallback = object : MediaProjection.Callback() {
            override fun onStop() {
                running.set(false)
                stopSelf()
            }
        }
        projection!!.registerCallback(projectionCallback!!, Handler(Looper.getMainLooper()))
        val metrics = resources.displayMetrics
        val scale = minOf(1f, 960f / maxOf(metrics.widthPixels, metrics.heightPixels))
        val width = ((metrics.widthPixels * scale).toInt() / 2) * 2
        val height = ((metrics.heightPixels * scale).toInt() / 2) * 2
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, 3_500_000)
            setInteger(MediaFormat.KEY_FRAME_RATE, 24)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1)
            if (Build.VERSION.SDK_INT >= 29) setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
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
        running.set(true)
        worker = Thread({ acceptAndStream(width, height) }, "PhoneLink-H264").also { it.start() }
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
                    client.receiveBufferSize = 64 * 1024
                    client.use { streamTo(it, width, height) }
                } catch (e: Exception) {
                    Log.e(TAG, "Ошибка передачи видеопотока клиенту", e)
                    sendStatus("Ошибка передачи: ${e.message ?: e.javaClass.simpleName}")
                    // A disconnected PC client must not permanently kill the capture listener.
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
        val output = DataOutputStream(socket.getOutputStream())
        output.write(byteArrayOf(0x50, 0x4c, 0x4e, 0x4b))
        output.writeInt(1)
        output.writeInt(width)
        output.writeInt(height)
        val codec = encoder ?: return
        val info = MediaCodec.BufferInfo()
        while (running.get() && !socket.isClosed) {
            val index = codec.dequeueOutputBuffer(info, 10_000)
            when {
                index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                    val csd = codec.outputFormat.getByteBuffer("csd-0")
                    if (csd != null) writePacket(output, 1, 0L, csd)
                    val csd1 = codec.outputFormat.getByteBuffer("csd-1")
                    if (csd1 != null) writePacket(output, 1, 0L, csd1)
                }
                index >= 0 -> {
                    val buffer = codec.getOutputBuffer(index)
                    if (buffer != null && info.size > 0) {
                        val frame = buffer.duplicate()
                        frame.position(info.offset)
                        frame.limit(info.offset + info.size)
                        val flags = (if ((info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) 1 else 0) or
                            (if ((info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0) 2 else 0)
                        writePacket(output, flags, info.presentationTimeUs, frame.slice())
                    }
                    codec.releaseOutputBuffer(index, false)
                    output.flush()
                }
            }
        }
    }

    private fun writePacket(out: DataOutputStream, flags: Int, pts: Long, data: ByteBuffer) {
        val size = data.remaining()
        out.writeInt(flags)
        out.writeLong(pts)
        out.writeInt(size)
        val bytes = ByteArray(size)
        data.get(bytes)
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
        running.set(false)
        try { activeClient?.close() } catch (_: Exception) { }
        try { server?.close() } catch (_: Exception) { }
        try { display?.release() } catch (_: Exception) { }
        try { projectionCallback?.let { projection?.unregisterCallback(it) } } catch (_: Exception) { }
        try { projection?.stop() } catch (_: Exception) { }
        try { encoder?.stop(); encoder?.release() } catch (_: Exception) { }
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
        running.set(false)
        try { activeClient?.close() } catch (_: Exception) { }
        activeClient = null
        try { server?.close() } catch (_: Exception) { }
        server = null
        try { worker?.interrupt(); worker?.join(1000) } catch (_: Exception) { }
        worker = null
        try { display?.release() } catch (_: Exception) { }
        try { projectionCallback?.let { projection?.unregisterCallback(it) } } catch (_: Exception) { }
        try { projection?.stop() } catch (_: Exception) { }
        try { encoder?.stop(); encoder?.release() } catch (_: Exception) { }
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null
}
