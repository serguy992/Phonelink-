package ernest.ascrcpy.scrcpy

import ernest.ascrcpy.adb.AdbChannel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

internal suspend fun drainServerOutput(channel: AdbChannel) {
    val buffer = ByteArray(8192)
    while (true) {
        currentCoroutineContext().ensureActive()
        if (channel.read(buffer, 0, buffer.size) < 0) return
    }
}
