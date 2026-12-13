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
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView

class MainActivity : Activity() {
    private lateinit var status: TextView
    private lateinit var details: TextView
    private val usbManager by lazy { getSystemService(USB_SERVICE) as UsbManager }
    private var adbConnection: android.hardware.usb.UsbDeviceConnection? = null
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
                refreshUsb()
                return
            }
            if (intent.getBooleanExtra(UsbManager.EXTRA_PERMISSION_GRANTED, false)) {
                connectAdbInterface(device)
            } else {
                status.text = "USB-доступ не разрешён"
                details.text = "Разреши PhoneLink TV доступ к подключённому телефону и повтори подключение."
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        buildScreen()
        val filter = IntentFilter(permissionAction)
        if (Build.VERSION.SDK_INT >= 33) {
            registerReceiver(permissionReceiver, filter, Context.RECEIVER_NOT_EXPORTED)
        } else {
            @Suppress("DEPRECATION")
            registerReceiver(permissionReceiver, filter)
        }
        refreshUsb()
    }

    override fun onResume() {
        super.onResume()
        if (::details.isInitialized) refreshUsb()
    }

    override fun onDestroy() {
        try { unregisterReceiver(permissionReceiver) } catch (_: IllegalArgumentException) { }
        adbConnection?.close()
        adbConnection = null
        super.onDestroy()
    }

    private fun buildScreen() {
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(36, 24, 36, 24)
            setBackgroundColor(0xFF101827.toInt())
        }
        val title = TextView(this).apply {
            text = "PhoneLink TV"
            textSize = 32f
            setTextColor(0xFFFFFFFF.toInt())
            gravity = Gravity.CENTER
        }
        status = TextView(this).apply {
            textSize = 20f
            setTextColor(0xFF8EE6B1.toInt())
            gravity = Gravity.CENTER
            setPadding(0, 20, 0, 16)
        }
        details = TextView(this).apply {
            textSize = 16f
            setTextColor(0xFFD4DCE8.toInt())
            gravity = Gravity.CENTER
        }
        val refresh = TextView(this).apply {
            text = "Проверить USB / запросить доступ"
            textSize = 18f
            gravity = Gravity.CENTER
            setTextColor(0xFFFFFFFF.toInt())
            setPadding(24, 18, 24, 18)
            isFocusable = true
            isFocusableInTouchMode = true
            setBackgroundColor(0xFF26364D.toInt())
            setOnClickListener { refreshUsb() }
        }
        root.addView(title)
        root.addView(status)
        root.addView(details)
        root.addView(refresh)
        setContentView(ScrollView(this).apply { addView(root) })
        refresh.requestFocus()
    }

    private fun refreshUsb() {
        val devices = usbManager.deviceList.values.toList()
        if (devices.isEmpty()) {
            status.text = "Ожидание телефона по USB"
            details.text = "Подключи Realme C63 к USB-порту X96Q. На телефоне включи отладку по USB.\n\nЕсли Android спросит разрешение на USB-доступ или RSA-ключ — подтверди его."
            return
        }
        val report = devices.joinToString("\n\n") { device ->
            val adb = AdbUsbTransport.findAdbInterface(device)
            "Устройство: ${device.deviceName}\nVID: ${device.vendorId}  PID: ${device.productId}\nИнтерфейсы: ${device.interfaceCount}\nADB-интерфейс: ${if (adb != null) "найден" else "не найден"}"
        }
        status.text = "USB-устройств: ${devices.size}"
        details.text = report + "\n\nНажми кнопку ещё раз после включения USB-отладки. Следующий этап — ADB-авторизация и запуск scrcpy-server."
        devices.firstOrNull { AdbUsbTransport.findAdbInterface(it) != null }?.let { device ->
            if (usbManager.hasPermission(device)) connectAdbInterface(device)
            else requestUsbPermission(device)
        }
    }

    private fun requestUsbPermission(device: UsbDevice) {
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or
            (if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0)
        val permissionIntent = PendingIntent.getBroadcast(this, 0, Intent(permissionAction).setPackage(packageName), flags)
        usbManager.requestPermission(device, permissionIntent)
        status.text = "Ожидаем разрешение USB"
    }

    private fun connectAdbInterface(device: UsbDevice) {
        adbConnection?.close()
        val result = AdbUsbTransport.open(this, device)
        adbConnection = result.connection
        status.text = if (result.connection != null) "ADB USB-интерфейс открыт" else "Не удалось открыть ADB-интерфейс"
        details.text = result.message + "\n\nВажно: USB-доступ и обнаружение ADB-интерфейса — подготовительный этап. ADB-протокол, RSA-рукопожатие, видео и звук пока не реализованы."
    }
}
