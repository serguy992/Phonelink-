package com.phonelink.capture

import android.app.Activity
import android.content.Intent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.IntentFilter
import android.os.Build
import android.media.projection.MediaProjectionManager
import android.os.Bundle
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.view.Gravity

class MainActivity : Activity() {
    private val requestCapture = 4107
    private val requestExportLog = 4108
    private var captureMaxSize = 1280
    private var captureFps = 30
    private var captureBitrate = 4_000_000
    private lateinit var status: TextView
    private var receiverRegistered = false
    private val statusReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent?.action == CaptureService.ACTION_STATUS) {
                status.text = intent.getStringExtra(CaptureService.EXTRA_STATUS) ?: "Статус PhoneLink обновлён."
            }
        }
    }

    override fun onStart() {
        super.onStart()
        val filter = IntentFilter(CaptureService.ACTION_STATUS)
        if (Build.VERSION.SDK_INT >= 33) registerReceiver(statusReceiver, filter, RECEIVER_NOT_EXPORTED)
        else registerReceiver(statusReceiver, filter)
        receiverRegistered = true
    }

    override fun onStop() {
        if (receiverRegistered) {
            unregisterReceiver(statusReceiver)
            receiverRegistered = false
        }
        super.onStop()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        AndroidFileLog.initialize(this)
        AndroidFileLog.i("MainActivity", "PhoneLink Capture activity created")
        captureMaxSize = (intent?.getIntExtra(CaptureService.EXTRA_MAX_SIZE, 1280) ?: 1280).coerceIn(480, 2400)
        captureFps = (intent?.getIntExtra(CaptureService.EXTRA_FPS, 30) ?: 30).coerceIn(15, 60)
        captureBitrate = (intent?.getIntExtra(CaptureService.EXTRA_BITRATE, 4_000_000) ?: 4_000_000).coerceIn(1_000_000, 20_000_000)
        status = TextView(this).apply {
            text = "PhoneLink: разрешите захват экрана, затем подключите компьютер."
            textSize = 16f
            gravity = Gravity.CENTER
        }
        val exportLog = Button(this).apply {
            text = "Сохранить журнал ошибок"
            setOnClickListener {
                val intent = Intent(Intent.ACTION_CREATE_DOCUMENT).apply {
                    addCategory(Intent.CATEGORY_OPENABLE)
                    type = "text/plain"
                    putExtra(Intent.EXTRA_TITLE, "PhoneLink-Android-Diagnostics.txt")
                }
                startActivityForResult(intent, requestExportLog)
            }
        }
        val start = Button(this).apply {
            text = "Разрешить передачу экрана"
            setOnClickListener {
                val manager = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                startActivityForResult(manager.createScreenCaptureIntent(), requestCapture)
            }
        }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(24, 24, 24, 24)
            addView(status)
            addView(start)
            addView(exportLog)
        })
    }

    @Deprecated("Use Activity Result API in production")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == requestExportLog) {
            if (resultCode == RESULT_OK && data?.data != null) {
                val saved = AndroidFileLog.export(this, data.data!!)
                status.text = if (saved) "Журнал PhoneLink сохранён." else "Не удалось сохранить журнал."
                AndroidFileLog.i("MainActivity", "User requested Android diagnostic log export; success=$saved")
            }
            return
        }
        if (requestCode != requestCapture) return
        if (resultCode != RESULT_OK || data == null) {
            status.text = "Разрешение не предоставлено."
            AndroidFileLog.w("MainActivity", "Screen capture permission was not granted")
            return
        }
        val service = Intent(this, CaptureService::class.java).apply {
            putExtra(CaptureService.EXTRA_RESULT_CODE, resultCode)
            putExtra(CaptureService.EXTRA_RESULT_DATA, data)
            putExtra(CaptureService.EXTRA_MAX_SIZE, captureMaxSize)
            putExtra(CaptureService.EXTRA_FPS, captureFps)
            putExtra(CaptureService.EXTRA_BITRATE, captureBitrate)
        }
        try {
            startForegroundService(service)
            status.text = "Запрос принят. Проверяем запуск захвата и TCP-сервера…"
            AndroidFileLog.i("MainActivity", "Foreground capture service start requested")
        } catch (e: Exception) {
            status.text = "ОШИБКА запуска службы: ${e.javaClass.simpleName}: ${e.message ?: "без описания"}"
            AndroidFileLog.e("MainActivity", "Failed to start foreground capture service", e)
        }
    }
}
