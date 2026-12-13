package ru.phonelink.tv

import android.app.Activity
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbManager
import android.os.Build
import android.os.Bundle
import android.view.Gravity
import android.view.KeyEvent
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.view.WindowManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import ernest.ascrcpy.adb.AdbClient
import ernest.ascrcpy.adb.DefaultAdbClient
import ernest.ascrcpy.adb.transport.UsbAdbTransport
import ernest.ascrcpy.scrcpy.ScrcpyClient
import ernest.ascrcpy.scrcpy.ScrcpyConfig
import ernest.ascrcpy.scrcpy.ScrcpyState
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class MainActivity : Activity(), SurfaceHolder.Callback {
    private lateinit var status: TextView
    private lateinit var surfaceView: SurfaceView
    private lateinit var usbManager: UsbManager
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val connecting = AtomicBoolean(false)
    private var adbClient: AdbClient? = null
    private var scrcpyClient: ScrcpyClient? = null
    private var stateJob: Job? = null
    private var connectedDevice: UsbDevice? = null
    private val permissionAction by lazy { "$packageName.USB_PERMISSION" }

    private val permissionReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            if (intent.action != permissionAction) return
            val device = if (Build.VERSION.SDK_INT >= 33) {
                intent.getParcelableExtra(UsbManager.EXTRA_DEVICE, UsbDevice::class.java)
            } else {
                @Suppress("DEPRECATION")
                intent.getParcelableExtra(UsbManager.EXTRA_DEVICE)
            }
            if (device == null) {
                showStatus("USB-устройство не определено")
            } else if (intent.getBooleanExtra(UsbManager.EXTRA_PERMISSION_GRANTED, false)) {
                connectAndMirror(device)
            } else {
                showStatus("Нет разрешения на USB-доступ. Разреши доступ и повтори подключение.")
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        usbManager = getSystemService(Context.USB_SERVICE) as UsbManager
        buildScreen()
        val filter = IntentFilter(permissionAction)
        if (Build.VERSION.SDK_INT >= 33) {
            registerReceiver(permissionReceiver, filter, Context.RECEIVER_NOT_EXPORTED)
        } else {
            @Suppress("DEPRECATION")
            registerReceiver(permissionReceiver, filter)
        }
        showStatus("Подключи Realme C63 по USB и нажми «Подключить»")
    }

    override fun surfaceCreated(holder: SurfaceHolder) {
        showStatus("Экран готов. Можно подключать телефон.")
    }

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) = Unit

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        stopMirroring()
    }

    override fun onDestroy() {
        try { unregisterReceiver(permissionReceiver) } catch (_: IllegalArgumentException) { }
        stopMirroring()
        scope.cancel()
        super.onDestroy()
    }

    private fun buildScreen() {
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(20, 12, 20, 12)
            setBackgroundColor(0xFF101827.toInt())
        }
        val title = TextView(this).apply {
            text = "PhoneLink TV"
            textSize = 25f
            gravity = Gravity.CENTER
            setTextColor(0xFFFFFFFF.toInt())
        }
        status = TextView(this).apply {
            textSize = 15f
            gravity = Gravity.CENTER
            setTextColor(0xFF8EE6B1.toInt())
            setPadding(8, 8, 8, 8)
        }
        surfaceView = SurfaceView(this).apply {
            setBackgroundColor(0xFF000000.toInt())
            holder.addCallback(this@MainActivity)
            isFocusable = false
        }
        val top = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            addView(title, LinearLayout.LayoutParams(0, -2, 1f))
            addView(makeButton("Подключить") { findAndConnect() })
            addView(makeButton("Остановить") { stopMirroring(); showStatus("Трансляция остановлена") })
        }
        val remote = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER
            addView(makeButton("◀") { sendKey(KeyEvent.KEYCODE_DPAD_LEFT) })
            addView(makeButton("▲") { sendKey(KeyEvent.KEYCODE_DPAD_UP) })
            addView(makeButton("▼") { sendKey(KeyEvent.KEYCODE_DPAD_DOWN) })
            addView(makeButton("▶") { sendKey(KeyEvent.KEYCODE_DPAD_RIGHT) })
            addView(makeButton("OK") { sendKey(KeyEvent.KEYCODE_DPAD_CENTER) })
            addView(makeButton("Назад") { sendKey(KeyEvent.KEYCODE_BACK) })
            addView(makeButton("Домой") { sendKey(KeyEvent.KEYCODE_HOME) })
        }
        root.addView(top)
        root.addView(status)
        root.addView(surfaceView, LinearLayout.LayoutParams(-1, 0, 1f))
        root.addView(remote)
        setContentView(root)
    }

    private fun makeButton(label: String, action: () -> Unit): Button =
        Button(this).apply {
            text = label
            isFocusable = true
            setOnClickListener { action() }
        }

    private fun findAndConnect() {
        if (!surfaceView.holder.surface.isValid) {
            showStatus("Подготавливаю экран. Подожди секунду и нажми ещё раз.")
            return
        }
        val device = UsbAdbTransport.discover(usbManager).firstOrNull()
        if (device == null) {
            showStatus("ADB-устройство не найдено. Проверь USB-отладку на телефоне и кабель.")
            return
        }
        connectedDevice = device
        if (!usbManager.hasPermission(device)) {
            showStatus("Запрашиваю разрешение Android на USB-доступ…")
            val flags = PendingIntent.FLAG_UPDATE_CURRENT or
                (if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0)
            val pending = PendingIntent.getBroadcast(
                this, 0, Intent(permissionAction).setPackage(packageName), flags
            )
            usbManager.requestPermission(device, pending)
        } else {
            connectAndMirror(device)
        }
    }

    private fun connectAndMirror(device: UsbDevice) {
        if (!connecting.compareAndSet(false, true)) return
        scope.launch {
            try {
                showStatus("Подключаю ADB. Разреши RSA-отладку на телефоне, если появится запрос…")
                val client = withContext(Dispatchers.IO) {
                    DefaultAdbClient.factory(applicationContext).create()
                }
                adbClient = client
                withContext(Dispatchers.IO) { client.connectUsb(device) }
                showStatus("ADB подключён. Загружаю scrcpy-server…")
                val mirror = ScrcpyClient(client)
                scrcpyClient = mirror
                stateJob?.cancel()
                stateJob = scope.launch {
                    mirror.state.collect { state ->
                        when (state) {
                            ScrcpyState.Idle -> Unit
                            ScrcpyState.InstallingServer -> showStatus("Устанавливаю scrcpy-server на телефон…")
                            ScrcpyState.StartingServer -> showStatus("Запускаю сервер трансляции…")
                            ScrcpyState.ConnectingStreams -> showStatus("Открываю видеоканал…")
                            is ScrcpyState.Streaming -> showStatus("Трансляция активна: ${state.videoSize.width} × ${state.videoSize.height}")
                            is ScrcpyState.Failed -> showStatus("Ошибка трансляции: ${state.cause.message ?: state.cause.javaClass.simpleName}")
                        }
                    }
                }
                withContext(Dispatchers.IO) {
                    assets.open("scrcpy-server-v4.0").use { server ->
                        mirror.start(
                            server,
                            surfaceView.holder.surface,
                            ScrcpyConfig(maxSize = 1280, videoBitRate = 4_000_000, maxFps = 30)
                        )
                    }
                }
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                showStatus("Не удалось запустить трансляцию: ${error.message ?: error.javaClass.simpleName}")
                scrcpyClient?.close()
                scrcpyClient = null
                adbClient?.close()
                adbClient = null
            } finally {
                connecting.set(false)
            }
        }
    }

    private fun sendKey(keyCode: Int) {
        val mirror = scrcpyClient ?: return
        scope.launch(Dispatchers.IO) {
            runCatching {
                mirror.injectKey(0, keyCode)
                mirror.injectKey(1, keyCode)
            }.onFailure { error -> showStatus("Не удалось отправить команду: ${error.message}") }
        }
    }

    private fun stopMirroring() {
        stateJob?.cancel()
        stateJob = null
        scrcpyClient?.close()
        scrcpyClient = null
        adbClient?.close()
        adbClient = null
        connecting.set(false)
    }

    private fun showStatus(message: String) {
        if (::status.isInitialized) runOnUiThread { status.text = message }
    }
}
