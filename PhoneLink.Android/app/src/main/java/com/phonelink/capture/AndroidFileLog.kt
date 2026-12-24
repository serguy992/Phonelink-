package com.phonelink.capture

import android.content.Context
import android.net.Uri
import android.util.Log
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** Persistent diagnostic log stored privately in filesDir and exportable via the system picker. */
object AndroidFileLog {
    private const val TAG = "PhoneLinkFileLog"
    private const val FILE_NAME = "phonelink-android.log"
    private const val MAX_BYTES = 1_500_000L
    private val lock = Any()
    @Volatile private var logFile: File? = null
    @Volatile private var initialized = false

    fun initialize(context: Context) {
        if (initialized) return
        synchronized(lock) {
            if (initialized) return
            logFile = File(context.applicationContext.filesDir, FILE_NAME)
            initialized = true
            write("INFO", TAG, "=== Logger started; app=${context.packageName}; sdk=${android.os.Build.VERSION.SDK_INT}; device=${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL} ===", null)
            val previous = Thread.getDefaultUncaughtExceptionHandler()
            Thread.setDefaultUncaughtExceptionHandler { thread, error ->
                write("FATAL", thread.name, "Uncaught exception", error)
                previous?.uncaughtException(thread, error)
            }
        }
    }

    fun i(tag: String, message: String) {
        Log.i(tag, message)
        write("INFO", tag, message, null)
    }

    fun w(tag: String, message: String, error: Throwable? = null) {
        Log.w(tag, message, error)
        write("WARN", tag, message, error)
    }

    fun e(tag: String, message: String, error: Throwable? = null) {
        Log.e(tag, message, error)
        write("ERROR", tag, message, error)
    }

    private fun write(level: String, tag: String, message: String, error: Throwable?) {
        synchronized(lock) {
            val file = logFile ?: return
            try {
                if (file.exists() && file.length() >= MAX_BYTES) {
                    val previous = File(file.parentFile, "$FILE_NAME.1")
                    if (previous.exists()) previous.delete()
                    file.renameTo(previous)
                }
                val timestamp = SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSS", Locale.US).format(Date())
                file.appendText("$timestamp [$level] [$tag] $message\n", Charsets.UTF_8)
                if (error != null) file.appendText(Log.getStackTraceString(error) + "\n", Charsets.UTF_8)
            } catch (ignored: Exception) {
                Log.e(TAG, "Cannot write persistent log", ignored)
            }
        }
    }

    fun export(context: Context, uri: Uri): Boolean {
        val file = logFile ?: File(context.applicationContext.filesDir, FILE_NAME)
        if (!file.exists()) return false
        return try {
            context.contentResolver.openOutputStream(uri, "wt")?.use { output ->
                synchronized(lock) {
                    File(file.parentFile, "$FILE_NAME.1").takeIf { it.exists() }?.inputStream()?.use { it.copyTo(output) }
                    file.inputStream().use { it.copyTo(output) }
                }
            } != null
        } catch (error: Exception) {
            e(TAG, "Failed to export Android log", error)
            false
        }
    }
}
