plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// Release builds receive their version from the release workflow (-PversionName / -PversionCode).
val hibikiVersionName = (project.findProperty("versionName") as String?) ?: "0.1.0"
val hibikiVersionCode = (project.findProperty("versionCode") as String?)?.toIntOrNull() ?: 1

// The release keystore is provided by CI secrets through environment variables.
// Local builds without them still produce an unsigned release APK for testing.
val releaseKeystorePath = System.getenv("ANDROID_KEYSTORE_PATH")?.takeIf { it.isNotBlank() }
val releaseStorePassword = System.getenv("ANDROID_KEYSTORE_PASSWORD")?.takeIf { it.isNotBlank() }
val releaseKeyAlias = System.getenv("ANDROID_KEY_ALIAS")?.takeIf { it.isNotBlank() }
val releaseKeyPassword = System.getenv("ANDROID_KEY_PASSWORD")?.takeIf { it.isNotBlank() }
val releaseSigningReady =
    releaseKeystorePath != null &&
        releaseStorePassword != null &&
        releaseKeyAlias != null &&
        releaseKeyPassword != null

android {
    namespace = "io.github.serina765p.hibiki"
    compileSdk = 34

    defaultConfig {
        applicationId = "io.github.serina765p.hibiki"
        minSdk = 26
        targetSdk = 34
        versionCode = hibikiVersionCode
        versionName = hibikiVersionName
    }

    signingConfigs {
        create("release") {
            if (releaseSigningReady) {
                storeFile = file(releaseKeystorePath!!)
                storePassword = releaseStorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
            }
        }
    }

    buildTypes {
        debug {
            isMinifyEnabled = false
        }
        release {
            isMinifyEnabled = false
            if (releaseSigningReady) {
                signingConfig = signingConfigs.getByName("release")
            }
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro",
            )
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    buildFeatures {
        viewBinding = true
    }

    sourceSets {
        // JVM unit tests load the repository's golden vectors directly; nothing is copied.
        // app module dir + ../../docs == <repo>/docs, exposed as classpath resource /test-vectors.json.
        getByName("test") {
            resources.srcDir("../../docs")
        }
    }

    testOptions {
        unitTests {
            isIncludeAndroidResources = false
        }
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("com.google.android.material:material:1.12.0")
    implementation("androidx.constraintlayout:constraintlayout:2.1.4")
    implementation("androidx.activity:activity-ktx:1.9.3")

    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
}
