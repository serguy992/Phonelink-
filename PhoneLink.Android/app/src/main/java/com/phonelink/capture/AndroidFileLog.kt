package com.phonelink.capture

import android.content.Context
import android.net.Uri
import android.os.Process
import android.util.Log
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/** Persistent app diagnostics. Captures explicit events, uncaught crashes and this process' logcat. */
object AndroidFileLog {
    private const val TAG = "PhoneLinkFileLog"
    private const val FILE_NAME = "phonelink-android.log"
    private const val MAX_BYTES = 2_500_000L
    private val lock = Any()
    @Volatile private var logFile: File? = null
    @Volatile private var initialized = false
    @Volatile private var logcatStarted = false

    fun initialize(context: Context) {
        if (initialized) return
        synchronized(lock) {
            if (initialized) return
            logFile = File(context.applicationContext.filesDir, FILE_NAME)
            initialized = true
            write("INFO", TAG, "=== Logger started; app=${context.packageName}; sdk=${android.os.Build.VERSION.SDK_INT}; device=${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL}; pid=${Process.myPid()} ===", null)

            val previous = Thread.getDefaultUncaughtExceptionHandler()
            Thread.setDefaultUncaughtExceptionHandler { thread, error ->
                write("FATAL", thread.name, "Uncaught exception on thread ${thread.name}", error)
                try {
                    previous?.uncaughtException(thread, error)
                } catch (handlerError: Throwable) {
                    write("FATAL", TAG, "Previous crash handler failed", handlerError)
                }
            }

            startLogcatCollector()
        }
    }

    /** Collect Android Log.w/e calls and stack traces emitted by libraries in this app process. */
    private fun startLogcatCollector() {
        if (logcatStarted) return
        logcatStarted = true
        Thread({
            while (true) {
                var process: Process? = null
                try {
                    process = ProcessBuilder(
                        "logcat", "-v", "threadtime", "--pid=${Process.myPid()}"
                    ).redirectErrorStream(true).start()
                    write("INFO", TAG, "App logcat collector started", null)
                    BufferedReader(InputStreamReader(process.inputStream, Charsets.UTF_8)).use { reader ->
                        while (true) {
                            val line = reader.readLine() ?: break
                            if (line.isNotBlank()) appendLogcatLine(line)
                        }
                    }
                    val exitCode = process.waitFor()
                    write("WARN", TAG, "App logcat collector stopped; exitCode=$exitCode. Restarting.", null)
                } catch (error: Throwable) {
                    write("WARN", TAG, "App logcat collector unavailable; will retry", error)
                    try { process?.destroy() } catch (_: Exception) { }
                }
                try { Thread.sleep(2_000) } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    return@Thread
                }
            }
        }, "PhoneLink-LogcatCollector").apply {
            isDaemon = true
            start()
        }
    }

    private fun appendLogcatLine(line: String) {
        // Keep the original Android logcat line (timestamp, pid/tid, priority, tag and message).
        appendEntry(line + "\n")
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
        val timestamp = SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSS", Locale.US).format(Date())
        val stack = if (error != null) "\n" + Log.getStackTraceString(error) else ""
        appendEntry("$timestamp [$level] [$tag] $message$stack\n")
    }

    private fun appendEntry(entry: String) {
        synchronized(lock) {
            val file = logFile ?: return
            try {
                val bytes = entry.toByteArray(Charsets.UTF_8)
                if (file.exists() && file.length() + bytes.size > MAX_BYTES) {
                    val previous = File(file.parentFile, "$FILE_NAME.1")
                    if (previous.exists() && !previous.delete()) {
                        System.err.println("PhoneLink: cannot delete previous diagnostic log")
                    }
                    if (file.exists() && !file.renameTo(previous)) {
                        // Preserve the current log if rotation fails; don't silently discard it.
                        System.err.println("PhoneLink: cannot rotate diagnostic log")
                    }
                }
                file.appendBytes(bytes)
            } catch (error: Exception) {
                // Do not call Android Log here: the logcat collector would recursively record it.
                System.err.println("PhoneLink: cannot write persistent log: ${error.message}")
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
