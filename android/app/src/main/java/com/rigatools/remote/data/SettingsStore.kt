package com.rigatools.remote.data

import android.content.Context

enum class ThemeMode { Auto, Light, Dark }

/**
 * Plain preferences for the last host, port, theme choice and whether a session
 * was live when the process stopped. The pairing token is never stored here;
 * see [SecureTokenStore].
 */
class SettingsStore(context: Context) {

    private val prefs = context.getSharedPreferences("rigatools_settings", Context.MODE_PRIVATE)

    var host: String
        get() = prefs.getString(KEY_HOST, "").orEmpty()
        set(value) = prefs.edit().putString(KEY_HOST, value).apply()

    var port: String
        get() = prefs.getString(KEY_PORT, "6767").orEmpty()
        set(value) = prefs.edit().putString(KEY_PORT, value).apply()

    var themeMode: ThemeMode
        get() = when (prefs.getString(KEY_THEME, ThemeMode.Auto.name)) {
            ThemeMode.Light.name -> ThemeMode.Light
            ThemeMode.Dark.name -> ThemeMode.Dark
            else -> ThemeMode.Auto
        }
        set(value) = prefs.edit().putString(KEY_THEME, value.name).apply()

    /** True while a session was connected or reconnecting, so the next start can reconnect. */
    var sessionActive: Boolean
        get() = prefs.getBoolean(KEY_SESSION_ACTIVE, false)
        set(value) = prefs.edit().putBoolean(KEY_SESSION_ACTIVE, value).apply()

    private companion object {
        const val KEY_HOST = "host"
        const val KEY_PORT = "port"
        const val KEY_THEME = "theme"
        const val KEY_SESSION_ACTIVE = "session_active"
    }
}
