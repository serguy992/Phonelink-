package com.phonelink.capture

import android.app.Application

class PhoneLinkApplication : Application() {
    override fun onCreate() {
        super.onCreate()
        AndroidFileLog.initialize(this)
    }
}
