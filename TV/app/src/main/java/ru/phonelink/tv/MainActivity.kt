package ru.phonelink.tv

import android.app.Activity
import android.hardware.usb.UsbManager
import android.os.Bundle
import android.view.Gravity
import android.view.View
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView

class MainActivity : Activity() {
    private lateinit var status: TextView
    private lateinit var details: TextView
    private val usbManager by lazy { getSystemService(USB_SERVICE) as UsbManager }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        buildScreen()
        refreshUsb()
    }

    override fun onResume() {
        super.onResume()
        if (::details.isInitialized) refreshUsb()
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
            text = "Обновить USB-устройства"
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
        val scroll = ScrollView(this).apply { addView(root) }
        setContentView(scroll)
        refresh.requestFocus()
    }

    private fun refreshUsb() {
        val devices = usbManager.deviceList.values.toList()
        status.text = if (devices.isEmpty()) {
            "Ожидание подключения телефона по USB"
        } else {
            "USB-устройств обнаружено: ${devices.size}"
        }
        details.text = if (devices.isEmpty()) {
            "Подключите телефон к USB-порту приставки.\n\nВажно: эта сборка проверяет USB Host и готовит основу TV-клиента. Передача экрана и звука через ADB ещё не реализована."
        } else {
            devices.joinToString("\n\n") { device ->
                "Устройство: ${device.deviceName}\nVID: ${device.vendorId}  PID: ${device.productId}\nИнтерфейсы: ${device.interfaceCount}"
            } + "\n\nСледующий этап: ADB-аутентификация, запуск scrcpy-server и аппаратное декодирование."
        }
    }
}
