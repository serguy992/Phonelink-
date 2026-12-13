package ernest.ascrcpy.scrcpy

import ernest.ascrcpy.adb.AdbChannel
import java.nio.ByteBuffer
import java.nio.ByteOrder

class ControlMessageWriter(private val channel: AdbChannel) {
    suspend fun injectKey(action: Int, keyCode: Int, repeat: Int = 0, metaState: Int = 0) {
        val message = ByteBuffer.allocate(14).order(ByteOrder.BIG_ENDIAN)
            .put(0)
            .put(action.toByte())
            .putInt(keyCode)
            .putInt(repeat)
            .putInt(metaState)
            .array()
        channel.write(message)
    }
}
