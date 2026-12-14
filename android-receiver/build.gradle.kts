// Root build script for the LAN-Speaker Android receiver.
// The build is intentionally wrapper-free: CI uses Gradle 8.9 directly.
plugins {
    // Officially supported combination: Gradle 8.9 + AGP 8.7.2 + Kotlin 2.1.0 + JDK 17.
    id("com.android.application") version "8.7.2" apply false
    id("org.jetbrains.kotlin.android") version "2.1.0" apply false
}
