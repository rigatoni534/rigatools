import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.plugin.compose")
}

// Signing values come from android/keystore.properties (git-ignored) or the environment.
val keystoreProperties = Properties().apply {
    val file = rootProject.file("keystore.properties")
    if (file.exists()) {
        file.inputStream().use { load(it) }
    }
}

fun signingValue(envName: String, key: String): String? =
    System.getenv(envName)?.takeIf { it.isNotBlank() }
        ?: keystoreProperties.getProperty(key)?.takeIf { it.isNotBlank() }

android {
    namespace = "com.rigatools.remote"
    compileSdk {
        version = release(37) {
            minorApiLevel = 2
        }
    }

    defaultConfig {
        applicationId = "com.rigatools.remote"
        minSdk = 26
        targetSdk = 37
        versionCode = 2
        versionName = "0.1.0"
    }

    signingConfigs {
        create("release") {
            val storePath = signingValue("RIGATOOLS_KEYSTORE", "storeFile")
            val storeSecret = signingValue("RIGATOOLS_KEYSTORE_PASSWORD", "storePassword")
            val aliasValue = signingValue("RIGATOOLS_KEY_ALIAS", "keyAlias")
            val keySecret = signingValue("RIGATOOLS_KEY_PASSWORD", "keyPassword")
            if (storePath != null && storeSecret != null && aliasValue != null && keySecret != null) {
                storeFile = file(storePath)
                storePassword = storeSecret
                keyAlias = aliasValue
                keyPassword = keySecret
            }
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    buildTypes {
        release {
            val releaseSigning = signingConfigs.getByName("release")
            if (releaseSigning.storeFile != null) {
                signingConfig = releaseSigning
            }
        }
    }
}

dependencies {
    implementation(platform("androidx.compose:compose-bom:2026.12.00"))
    implementation("androidx.activity:activity-compose:1.13.0")
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.11.1")
    // FileProvider hands the downloaded APK to the system installer.
    implementation("androidx.core:core:1.19.1")
    // WebSocket control channel for protocol v1. OkHttp also streams the file downloads.
    implementation("com.squareup.okhttp3:okhttp:5.3.2")
    // CameraX shows the viewfinder; ML Kit reads the QR code in its frames.
    implementation("androidx.camera:camera-core:1.6.2")
    implementation("androidx.camera:camera-camera2:1.6.2")
    implementation("androidx.camera:camera-lifecycle:1.6.2")
    implementation("androidx.camera:camera-view:1.6.2")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.11.1")
    implementation("com.google.mlkit:barcode-scanning:17.3.0")

    testImplementation("junit:junit:4.13.2")
}
