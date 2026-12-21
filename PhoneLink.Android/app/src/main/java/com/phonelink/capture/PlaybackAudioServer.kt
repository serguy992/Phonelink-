package com.phonelink.capture

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.util.Log
import io.github.jaredmdobson.concentus.OpusApplication
import io.github.jaredmdobson.concentus.OpusEncoder
import java.io.BufferedOutputStream
import java.io.DataOutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.atomic.AtomicBoolean

class PlaybackAudioServer(private val projection: MediaProjection, private val onStatus: (String) -> Unit) {
    companion object { private const val TAG = "PhoneLinkAudio"; private const val PORT = 27184 }
    private val running = AtomicBoolean(false)
    @Volatile private var listener: ServerSocket? = null
    @Volatile private var client: Socket? = null
    @Volatile private var recorder: AudioRecord? = null
    private var worker: Thread? = null

    fun start() {
        if (!running.compareAndSet(false, true)) return
        worker = Thread({ runServer() }, "PhoneLink-AudioCapture").also { it.start() }
    }

    private fun runServer() {
        try {
            val server = ServerSocket(PORT, 1, InetAddress.getByName("127.0.0.1"))
            listener = server
            onStatus("Аудиоканал готов; ожидаю компьютер.")
            val socket = server.accept()
            client = socket
            socket.tcpNoDelay = true
            socket.sendBufferSize = 16384
            val capture = AudioPlaybackCaptureConfiguration.Builder(projection)
                .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                .addMatchingUsage(AudioAttributes.USAGE_GAME).build()
            val format = AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                .setSampleRate(48000).setChannelMask(AudioFormat.CHANNEL_IN_STEREO).build()
            val minBuffer = AudioRecord.getMinBufferSize(48000, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT)
            val record = AudioRecord.Builder().setAudioFormat(format)
                .setBufferSizeInBytes(maxOf(minBuffer, 19200))
                .setAudioPlaybackCaptureConfig(capture).build()
            recorder = record
            record.startRecording()
            onStatus("Звук подключён отдельным каналом (48 кГц).")
            val encoder = OpusEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_AUDIO)
            encoder.setBitrate(96000)
            val pcm = ShortArray(1920) // 20 ms, 960 samples per channel, stereo.
            val packet = ByteArray(1275)
            val output = DataOutputStream(BufferedOutputStream(socket.getOutputStream(), 8192))
            while (running.get() && !socket.isClosed) {
                var samplesRead = 0
                while (samplesRead < pcm.size && running.get()) {
                    val count = record.read(pcm, samplesRead, pcm.size - samplesRead, AudioRecord.READ_BLOCKING)
                    if (count < 0) throw IllegalStateException("AudioRecord.read returned $count")
                    if (count == 0) break
                    samplesRead += count
                }
                if (samplesRead == pcm.size) {
                    val encoded = encoder.encode(pcm, 0, 960, packet, 0, packet.size)
                    if (encoded > 0) {
                        output.writeInt(encoded)
                        output.write(packet, 0, encoded)
                        output.flush()
                    }
                }
            }
        } catch (error: Exception) {
            if (running.get()) { Log.w(TAG, "Audio channel stopped independently", error); onStatus("Звук недоступен. Видео продолжает работать.") }
        } finally {
            try { recorder?.stop() } catch (_: Exception) { }
            try { recorder?.release() } catch (_: Exception) { }
            recorder = null
            try { client?.close() } catch (_: Exception) { }
            try { listener?.close() } catch (_: Exception) { }
            client = null; listener = null
        }
    }

    fun stop() {
        running.set(false)
        try { recorder?.stop() } catch (_: Exception) { }
        try { client?.close() } catch (_: Exception) { }
        try { listener?.close() } catch (_: Exception) { }
        try { worker?.interrupt(); worker?.join(500) } catch (_: Exception) { }
        worker = null
    }
}