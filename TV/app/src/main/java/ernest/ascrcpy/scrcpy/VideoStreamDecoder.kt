package ernest.ascrcpy.scrcpy

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import ernest.ascrcpy.adb.AdbChannel
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.isActive

internal class VideoStreamDecoder(
    private val channel: AdbChannel,
    private val surface: Surface,
    private val onVideoSize: (VideoSize) -> Unit,
) {
    private var decoder: MediaCodec? = null

    suspend fun run() {
        val codecId = ByteBuffer.wrap(channel.readExactly(4)).order(ByteOrder.BIG_ENDIAN).int
        check(codecId == CODEC_H264) { "Unsupported scrcpy codec: 0x${codecId.toString(16)}" }
        try {
            while (currentCoroutineContext().isActive) {
                val header = channel.readExactly(12)
                if ((header[0].toInt() and 0x80) != 0) {
                    val data = ByteBuffer.wrap(header).order(ByteOrder.BIG_ENDIAN)
                    data.int
                    val width = data.int
                    val height = data.int
                    require(width in 1..8192 && height in 1..8192) { "Invalid video dimensions" }
                    configure(width, height)
                    onVideoSize(VideoSize(width, height))
                    continue
                }
                val data = ByteBuffer.wrap(header).order(ByteOrder.BIG_ENDIAN)
                val ptsAndFlags = data.long
                val packetSize = data.int
                require(packetSize in 1..MAX_PACKET_SIZE) { "Invalid video packet size: $packetSize" }
                val packet = channel.readExactly(packetSize)
                queue(packet, ptsAndFlags)
                drain()
            }
        } finally {
            releaseDecoder()
        }
    }

    private fun configure(width: Int, height: Int) {
        releaseDecoder()
        decoder = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC).apply {
            val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height)
            if (Build.VERSION.SDK_INT >= 30) format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            configure(format, surface, null, 0)
            start()
        }
    }

    private fun queue(packet: ByteArray, ptsAndFlags: Long) {
        val codec = checkNotNull(decoder) { "Video data received before session metadata" }
        val index = codec.dequeueInputBuffer(INPUT_TIMEOUT_US)
        if (index < 0) return
        val input = checkNotNull(codec.getInputBuffer(index))
        input.clear()
        input.put(packet)
        val isConfig = ptsAndFlags and FLAG_CONFIG != 0L
        val pts = if (isConfig) 0L else ptsAndFlags and PTS_MASK
        codec.queueInputBuffer(index, 0, packet.size, pts,
            if (isConfig) MediaCodec.BUFFER_FLAG_CODEC_CONFIG else 0)
    }

    private fun drain() {
        val codec = decoder ?: return
        val info = MediaCodec.BufferInfo()
        while (true) {
            val index = codec.dequeueOutputBuffer(info, 0)
            if (index < 0) return
            codec.releaseOutputBuffer(index, true)
        }
    }

    private fun releaseDecoder() {
        decoder?.let { codec ->
            runCatching { codec.stop() }
            runCatching { codec.release() }
        }
        decoder = null
    }

    private companion object {
        const val CODEC_H264 = 0x68323634
        const val FLAG_CONFIG = 1L shl 62
        const val FLAG_KEY_FRAME = 1L shl 61
        const val PTS_MASK = FLAG_KEY_FRAME - 1
        const val INPUT_TIMEOUT_US = 10_000L
        const val MAX_PACKET_SIZE = 16 * 1024 * 1024
    }
}

private suspend fun AdbChannel.readExactly(length: Int): ByteArray {
    val result = ByteArray(length)
    var offset = 0
    while (offset < length) {
        val count = read(result, offset, length - offset)
        if (count < 0) error("Unexpected end of scrcpy video stream")
        offset += count
    }
    return result
}
