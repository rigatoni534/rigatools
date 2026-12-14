package com.rigatools.remote

import android.app.Application
import com.rigatools.remote.session.SessionRepository

/**
 * Owns the pieces that must outlive the activity: the WebSocket session holder.
 * This is a plain service locator; the app has exactly one of each.
 */
class RigatoolsApplication : Application() {

    lateinit var sessionRepository: SessionRepository
        private set

    override fun onCreate() {
        super.onCreate()
        sessionRepository = SessionRepository(this)
    }
}
