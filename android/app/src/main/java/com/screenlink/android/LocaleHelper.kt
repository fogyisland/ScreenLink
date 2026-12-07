package com.screenlink.android

import android.content.Context
import android.content.res.Configuration
import android.os.LocaleList
import java.util.Locale

/**
 * 界面语言（中文 / English）的读取与资源包装。
 *
 * ## 为什么需要它
 *
 * Manifest 的 `configChanges` **不含 `locale`** → 系统语言变化会重建 Activity，
 * 资源按新语言重新解析，这部分不用管。
 * 但用户想在**应用内**固定一种语言（比如系统是中文、想用英文界面），
 * 就得自己覆盖 `Configuration`：
 *
 *   * [MainActivity.attachBaseContext] / [ScreenLinkService.attachBaseContext]
 *     调 [wrap] → 之后 `getString()` / 布局里的 `@string/...` 全是所选语言；
 *   * 服务**不会**因为语言切换而重建，所以它另外用 `l10n()`（每次按当前偏好
 *     重新包装）—— 否则切换语言后通知栏文案还是旧的。
 *
 * ## 为什么不用 AppCompatDelegate.setApplicationLocales
 *
 * MainActivity 是 `android.app.Activity`，本项目**没有 androidx 依赖**
 * （只有一个 junit 测试依赖），所以走 `attachBaseContext` + `createConfigurationContext`。
 *
 * ## 资源回退
 *
 * `res/values/` 是中文（默认），`res/values-en/` 是英文。
 * 偏好为 [LANG_SYSTEM] 时按**系统**语言列表重建 Context：
 * 系统是英文 → 英文；系统是中文或**其它任何语言** → 回退到默认（中文）。
 */
object LocaleHelper {

    /** 存偏好用的 SharedPreferences 名（与 MainActivity / ScreenLinkService 共用）。 */
    private const val PREFS = ScreenLinkService.PREFS

    /**
     * 界面语言偏好的键（值 = [LANG_SYSTEM] / [LANG_ZH] / [LANG_EN]）。
     *
     * ⚠️ 别和现有 key 混用/改名：`calib_x` / `calib_y` / `nativeScale` /
     * `windowsIp` / `windowsIme` / `network_mode` 都要原样保留。
     */
    const val KEY_LANGUAGE = "language"

    /** 跟随系统语言（默认）。 */
    const val LANG_SYSTEM = "system"

    /** 强制简体中文。 */
    const val LANG_ZH = "zh"

    /** 强制英文。 */
    const val LANG_EN = "en"

    /** 全部可选值，顺序与设置面板下拉框一致。 */
    val LANGUAGES = listOf(LANG_SYSTEM, LANG_ZH, LANG_EN)

    /** 当前保存的语言偏好（读不到/值不认识时一律当"跟随系统"）。 */
    fun savedLanguage(context: Context): String = try {
        val v: String? = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .getString(KEY_LANGUAGE, LANG_SYSTEM)
        if (v == LANG_ZH || v == LANG_EN) v else LANG_SYSTEM
    } catch (e: Exception) {
        LANG_SYSTEM
    }

    /** 偏好值 → Locale；[LANG_SYSTEM] 返回 null（表示"别覆盖"）。 */
    fun localeOf(lang: String): Locale? = when (lang) {
        LANG_ZH -> Locale.SIMPLIFIED_CHINESE
        LANG_EN -> Locale.ENGLISH
        else -> null
    }

    /**
     * 返回按当前偏好覆盖过语言的 Context。
     *
     * 每次都重新读偏好并新建 Configuration —— 服务端就是这么在**运行时**
     * 跟上语言切换的（它不会随 Activity 一起重建）。
     *
     * ⚠️ 「跟随系统」时**不能**原样返回 `context`：服务的 base context 在创建时
     * 就按当时的偏好固定了语言，从 English 切回「跟随系统」后直接用它会拿回旧的英文
     * （实测：底部状态消息和通知栏都还停在英文）。所以要显式按**系统**语言列表重建。
     */
    fun wrap(context: Context): Context {
        return try {
            val config = Configuration(context.resources.configuration)
            val locale = localeOf(savedLanguage(context))
            if (locale != null) {
                // minSdk = 24 = N，LocaleList / setLocales 可直接用
                config.setLocales(LocaleList(locale))
                config.setLayoutDirection(locale)
            } else {
                val sys = LocaleList.getDefault()
                config.setLocales(sys)
                if (!sys.isEmpty) config.setLayoutDirection(sys[0])
            }
            context.createConfigurationContext(config)
        } catch (e: Exception) {
            // 极少数 ROM 上 createConfigurationContext 会抛 —— 宁可退回系统语言也别崩
            context
        }
    }
}
