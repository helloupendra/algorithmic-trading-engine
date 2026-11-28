plugins {
    id("com.android.application")
}

android {
    namespace = "com.openfno.widget"
    compileSdk = 37

    defaultConfig {
        applicationId = "com.openfno.widget"
        minSdk = 26
        targetSdk = 37
        versionCode = 1
        versionName = "1.0"
    }

    buildTypes {
        release {
            // Unsigned on purpose: a Play upload is signed with the owner's upload key,
            // which never lives in this repository (see README.md).
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"))
        }
    }

    buildFeatures {
        buildConfig = true
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    // org.json ships with Android; the JVM unit tests need a real copy of it.
    testImplementation("org.json:json:20250517")
    testImplementation("junit:junit:4.13.2")
}
