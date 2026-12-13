package ernest.ascrcpy.scrcpy

import android.view.Surface
import ernest.ascrcpy.adb.AdbChannel
import ernest.ascrcpy.adb.AdbClient
import java.io.Closeable
import java.io.InputStream
import kotlin.random.Random
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class ScrcpyClient(private val adb: AdbClient) : Closeable {
    private val mutableState = MutableStateFlow<ScrcpyState>(ScrcpyState.Idle)
    val state: StateFlow<ScrcpyState> = mutableState.asStateFlow()
    private var scope: CoroutineScope? = null
    private var videoChannel: AdbChannel? = null
    private var controlChannel: AdbChannel? = null
    private var videoJob: Job? = null
    private var serverJob: Job? = null
    @Volatile private var serverChannel: AdbChannel? = null
    private var controller: ControlMessageWriter? = null
    @Volatile private var generation = 0L

    suspend fun start(server: InputStream, surface: Surface, config: ScrcpyConfig = ScrcpyConfig()) {
        stop()
        val session = ++generation
        try {
            mutableState.value = ScrcpyState.InstallingServer
            adb.push(server, SERVER_PATH, 0x1A4)
            val scid = Random.nextInt(1, Int.MAX_VALUE).toString(16).padStart(8, '0')
            mutableState.value = ScrcpyState.StartingServer
            val command = "CLASSPATH=$SERVER_PATH app_process / com.genymobile.scrcpy.Server $SERVER_VERSION " +
                "scid=$scid tunnel_forward=true audio=false video_codec=h264 max_size=${config.maxSize} " +
                "video_bit_rate=${config.videoBitRate} max_fps=${config.maxFps} " +
                "send_device_meta=false send_dummy_byte=false cleanup=false"
            scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
            serverJob = scope!!.launch {
                var channel: AdbChannel? = null
                try {
                    channel = adb.open("shell:$command")
                    if (session != generation) return@launch
                    serverChannel = channel
                    drainServerOutput(channel)
                    if (session == generation && currentCoroutineContext().isActive) {
                        mutableState.value = ScrcpyState.Failed(IllegalStateException("scrcpy server exited"))
                    }
                } catch (error: CancellationException) {
                    throw error
                } catch (error: Exception) {
                    if (session == generation) mutableState.value = ScrcpyState.Failed(error)
                } finally {
                    channel?.close()
                    if (serverChannel === channel) serverChannel = null
                }
            }
            mutableState.value = ScrcpyState.ConnectingStreams
            val socket = "scrcpy_$scid"
            videoChannel = openWithRetry("localabstract:$socket")
            controlChannel = openWithRetry("localabstract:$socket")
            controller = ControlMessageWriter(checkNotNull(controlChannel))
            videoJob = scope!!.launch {
                try {
                    VideoStreamDecoder(checkNotNull(videoChannel), surface) { videoSize ->
                        if (session == generation) mutableState.value = ScrcpyState.Streaming(videoSize)
                    }.run()
                } catch (error: CancellationException) {
                    throw error
                } catch (error: Exception) {
                    if (session == generation) mutableState.value = ScrcpyState.Failed(error)
                }
            }
        } catch (error: Throwable) {
            if (session == generation) {
                stopChannels()
                if (error !is CancellationException) mutableState.value = ScrcpyState.Failed(error)
            }
            throw error
        }
    }

    suspend fun injectKey(action: Int, keyCode: Int) {
        controller?.injectKey(action, keyCode)
    }

    fun stop() {
        generation++
        stopChannels()
        mutableState.value = ScrcpyState.Idle
    }

    private fun stopChannels() {
        videoJob?.cancel()
        videoJob = null
        serverJob?.cancel()
        serverJob = null
        serverChannel?.close()
        serverChannel = null
        scope?.cancel()
        scope = null
        videoChannel?.close()
        videoChannel = null
        controlChannel?.close()
        controlChannel = null
        controller = null
    }

    private suspend fun openWithRetry(service: String): AdbChannel {
        var lastError: Throwable? = null
        repeat(40) {
            try {
                return adb.open(service)
            } catch (error: Throwable) {
                if (error is CancellationException) throw error
                lastError = error
                delay(100)
            }
        }
        throw IllegalStateException("Timed out opening $service", lastError)
    }

    override fun close() = stop()

    private companion object {
        const val SERVER_VERSION = "4.0"
        const val SERVER_PATH = "/data/local/tmp/phonelink-scrcpy-server.jar"
    }
}
