import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

/**
 * 发布用的签名密钥（**debug 和 release 共用同一把**）。
 *
 * 为什么不用 Android 自动生成的 debug.keystore：
 *   那个文件是 SDK 在**每台编译机上各自生成**的，换台电脑编译出来的签名就变了。
 *   分发给别人后，用户装下一版会报 INSTALL_FAILED_UPDATE_INCOMPATIBLE，
 *   只能卸载重装（prefs 里的触摸校准 / 账号 IP 全丢）。
 *   而且它的口令是公开的 `android`，谁都能伪造"你的"更新包。
 *
 * keystore.properties 不在版本库里（见 .gitignore）。
 * 文件不存在时**优雅退化**：release 回落到默认 debug 签名，让别人 clone
 * 下来也能直接 `assembleDebug`，不至于因为缺密钥编不过。
 */
val keystoreProps = Properties().apply {
    val f = rootProject.file("keystore.properties")
    if (f.exists()) f.inputStream().use { load(it) }
}

android {
    namespace = "com.screenlink.android"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.screenlink.android"
        minSdk = 24
        targetSdk = 34
        // ⚠️ **版本号要和 Windows 端对齐**（2026-12-30 改）。
        //    以前一直写 1.0，发布出去的包却叫 ScreenLink-1.0.1-android.apk ——
        //    平板上「关于」里显示 1.0，跟发布版本对不上。
        //    versionCode 每次发布要**递增**（升级安装靠它）。
        //    ⚠️ 这两个值**不参与协议握手**（协议版本是 Protocol.kt 里的 PROTOCOL_VERSION=2），
        //    所以改它们不会影响两端连通性 ✓
        versionCode = 2
        versionName = "1.0.1"
    }

    signingConfigs {
        if (keystoreProps.isNotEmpty()) {
            create("screenlink") {
                storeFile = rootProject.file(keystoreProps.getProperty("storeFile"))
                storePassword = keystoreProps.getProperty("storePassword")
                keyAlias = keystoreProps.getProperty("keyAlias")
                keyPassword = keystoreProps.getProperty("keyPassword")
            }
        }
    }

    buildTypes {
        debug {
            isMinifyEnabled = false
            // 用同一把发布密钥签 debug 包 —— 这样 adb install -r 升级时
            // 不会因为签名不一致被系统拒绝。debuggable 仍由 buildType 决定，
            // 日志照常能抓。
            if (keystoreProps.isNotEmpty()) {
                signingConfig = signingConfigs.getByName("screenlink")
            }
            // ⚠️ 开启 buildConfig 才能用 BuildConfig.DEBUG 判断构建类型 ——
            //    MainActivity 靠它把「adb 调试后门」限制在 debug 构建里
            //    （导出的 Activity 不校验调用方 = 任意 App 都能注入按键/CAD）。
            buildConfigField("boolean", "ALLOW_DEBUG_TRIGGERS", "true")
        }
        release {
            isMinifyEnabled = false
            if (keystoreProps.isNotEmpty()) {
                signingConfig = signingConfigs.getByName("screenlink")
            }
            // 生产构建**禁止**调试触发（adb 注入按键 / CAD）。
            buildConfigField("boolean", "ALLOW_DEBUG_TRIGGERS", "false")
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
        }
    }

    buildFeatures {
        buildConfig = true
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    packaging {
        resources.excludes += setOf("META-INF/*.kotlin_module")
    }
}

dependencies {
    // 全部使用 Android 官方 API（MediaCodec / SurfaceView / 前台服务），不引入第三方库

    // 仅用于本地单元测试（协议编解码 / Annex-B / SPS / 几何换算）
    testImplementation("junit:junit:4.13.2")
}
