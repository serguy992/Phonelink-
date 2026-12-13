import java.net.URL
import java.security.MessageDigest

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

val scrcpyServerVersion = "4.0"
val scrcpyServerSha256 = "84924bd564a1eb6089c872c7521f968058977f91f5ff02514a8c74aff3210f3a"
val generatedScrcpyAssets = layout.buildDirectory.dir("generated/scrcpyAssets")
val downloadScrcpyServer by tasks.registering {
    val serverFile = generatedScrcpyAssets.map { it.file("scrcpy-server-v$scrcpyServerVersion") }
    outputs.file(serverFile)
    doLast {
        val output = serverFile.get().asFile
        if (!output.exists() || sha256(output) != scrcpyServerSha256) {
            output.parentFile.mkdirs()
            URL("https://github.com/Genymobile/scrcpy/releases/download/v$scrcpyServerVersion/scrcpy-server-v$scrcpyServerVersion")
                .openStream().use { input -> output.outputStream().use { out -> input.copyTo(out) } }
        }
        check(sha256(output) == scrcpyServerSha256) {
            "scrcpy-server checksum mismatch; refusing to package an unverified server"
        }
    }
}

fun sha256(file: java.io.File): String =
    MessageDigest.getInstance("SHA-256").digest(file.readBytes())
        .joinToString("") { "%02x".format(it) }

android {
    namespace = "ru.phonelink.tv"
    compileSdk = 35

    defaultConfig {
        applicationId = "ru.phonelink.tv"
        minSdk = 26
        targetSdk = 28
        versionCode = 2
        versionName = "0.2.0"
    }

    sourceSets.getByName("main").assets.srcDir(generatedScrcpyAssets)
    tasks.named("preBuild").configure { dependsOn(downloadScrcpyServer) }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
}

dependencies {
    implementation("com.github.Ernest-su:adb:v0.2.1")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.1")
}
