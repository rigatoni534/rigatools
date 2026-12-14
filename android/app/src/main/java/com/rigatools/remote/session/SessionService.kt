package com.rigatools.remote.session

import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.IBinder
import android.util.Log
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import com.rigatools.remote.MainActivity
import com.rigatools.remote.R

/**
 * Keeps the app in the foreground while a session is live.
 *
 * Android treats a cached (background) app as expendable and aborts its sockets, so the
 * WebSocket dies seconds after Home, the picker or the screen turning off. A foreground
 * service with a visible notification keeps the process out of that state for the whole
 * session, so the socket and any transfer in progress stay alive.
 */
class SessionService : Service() {

    override fun onCreate() {
        super.onCreate()
        ensureChannel()
    }

    @SuppressLint("InlinedApi") // The type int is inlined; ServiceCompat drops it below API 29.
    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val name = intent?.getStringExtra(EXTRA_SERVER).orEmpty()
        val notification = buildNotification(name)
        try {
            ServiceCompat.startForeground(
                this,
                NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE,
            )
            Log.d(TAG, "foreground session notification shown for '$name'")
        } catch (e: Exception) {
            Log.w(TAG, "could not start foreground service", e)
            stopSelf()
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        Log.d(TAG, "foreground session service stopped")
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun buildNotification(serverName: String) = NotificationCompat.Builder(this, CHANNEL_ID)
        .setSmallIcon(R.drawable.ic_session)
        .setContentTitle(
            if (serverName.isBlank()) {
                getString(R.string.app_name)
            } else {
                getString(R.string.session_notification_title, serverName)
            },
        )
        .setContentText(getString(R.string.session_notification_text))
        .setContentIntent(openIntent())
        .setOngoing(true)
        .setOnlyAlertOnce(true)
        .setSilent(true)
        .setCategory(NotificationCompat.CATEGORY_SERVICE)
        .setPriority(NotificationCompat.PRIORITY_LOW)
        .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
        .build()

    private fun openIntent(): PendingIntent {
        val intent = Intent(this, MainActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP)
        return PendingIntent.getActivity(
            this,
            0,
            intent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
    }

    private fun ensureChannel() {
        val manager = getSystemService(NotificationManager::class.java) ?: return
        if (manager.getNotificationChannel(CHANNEL_ID) != null) return
        val channel = NotificationChannel(
            CHANNEL_ID,
            getString(R.string.session_notification_channel),
            NotificationManager.IMPORTANCE_LOW,
        ).apply {
            description = getString(R.string.session_notification_channel_description)
            setShowBadge(false)
        }
        manager.createNotificationChannel(channel)
    }

    companion object {
        private const val TAG = "RigatoolsSession"
        private const val CHANNEL_ID = "session"
        private const val NOTIFICATION_ID = 1
        private const val EXTRA_SERVER = "server"

        /** Starts or updates the foreground session notification. Safe to call repeatedly. */
        fun start(context: Context, serverName: String) {
            val intent = Intent(context, SessionService::class.java)
                .putExtra(EXTRA_SERVER, serverName)
            try {
                ContextCompat.startForegroundService(context, intent)
            } catch (e: Exception) {
                Log.w(TAG, "could not start session service", e)
            }
        }

        fun stop(context: Context) {
            context.stopService(Intent(context, SessionService::class.java))
        }
    }
}
