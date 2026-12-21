package com.phonelink.capture

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.Build
import android.media.projection.MediaProjectionManager
import android.os.Bundle
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import android.view.Gravity

class MainActivity : Activity() {
    private val requestCapture = 4107
    private val requestAudio = 4108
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
        captureMaxSize = (intent?.getIntExtra(CaptureService.EXTRA_MAX_SIZE, 1280) ?: 1280).coerceIn(480, 2400)
        captureFps = (intent?.getIntExtra(CaptureService.EXTRA_FPS, 30) ?: 30).coerceIn(15, 60)
        captureBitrate = (intent?.getIntExtra(CaptureService.EXTRA_BITRATE, 4_000_000) ?: 4_000_000).coerceIn(1_000_000, 20_000_000)
        status = TextView(this).apply {
            text = "PhoneLink: разрешите захват экрана и звук, затем подключите компьютер."
            textSize = 16f
            gravity = Gravity.CENTER
        }
        val start = Button(this).apply {
            text = "Разрешить передачу экрана и звука"
            setOnClickListener {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q &&
                    checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                    requestPermissions(arrayOf(Manifest.permission.RECORD_AUDIO), requestAudio)
                } else {
                    requestScreenCapture()
                }
            }
        }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setPadding(24, 24, 24, 24)
            addView(status)
            addView(start)
        })
    }

    private fun requestScreenCapture() {
        val manager = getSystemService(MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        startActivityForResult(manager.createScreenCaptureIntent(), requestCapture)
    }

    @Deprecated("Use Activity Result API in production")
    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == requestAudio) {
            status.text = if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED)
                "Разрешение на звук получено. Теперь разрешите захват экрана."
            else "Разрешение на звук не предоставлено. Видео будет работать без системного звука."
            requestScreenCapture()
        }
    }

    @Deprecated("Use Activity Result API in production")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != requestCapture) return
        if (resultCode != RESULT_OK || data == null) {
            status.text = "Разрешение не предоставлено."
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
            status.text = "Запрос принят. Запускаем передачу экрана и звука…"
        } catch (e: Exception) {
            status.text = "ОШИБКА запуска службы: ${e.javaClass.simpleName}: ${e.message ?: "без описания"}"
        }
    }
}
