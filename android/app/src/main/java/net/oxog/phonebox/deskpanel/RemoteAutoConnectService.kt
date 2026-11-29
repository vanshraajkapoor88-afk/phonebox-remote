package net.oxog.phonebox.deskpanel

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.content.pm.ShortcutInfo
import android.content.pm.ShortcutManager
import android.graphics.drawable.Icon
import android.os.Build
import android.os.IBinder
import androidx.annotation.RequiresApi

/**
 * Keeps the encrypted Tailscale / Wi-Fi / Relay remote connection alive in the background so PhoneBox
 * reconnects automatically across network changes and phone reboots without opening the app manually.
 */
class RemoteAutoConnectService : Service(), RemoteWebSocketClient.Listener {

    private val prefsListener = SharedPreferences.OnSharedPreferenceChangeListener { _, _ ->
        val link = AgentLink(this)
        if (!shouldRun(link)) {
            stopSelf()
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        getSharedPreferences(AgentLink.PAIRING_PREFS, Context.MODE_PRIVATE)
            .registerOnSharedPreferenceChangeListener(prefsListener)
        RemoteWebSocketClient.addListener(this)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        try {
            val notif = buildNotification(RemoteWebSocketClient.snapshot)
            if (Build.VERSION.SDK_INT >= 34) {
                startForeground(NOTIFICATION_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
            } else {
                startForeground(NOTIFICATION_ID, notif)
            }
        } catch (_: Exception) {
            stopSelf()
            return START_NOT_STICKY
        }

        val link = AgentLink(this)
        if (!shouldRun(link)) {
            stopSelf()
            return START_NOT_STICKY
        }

        RemoteWebSocketClient.init(applicationContext)
        if (intent?.action == ACTION_RECONNECT) {
            RemoteWebSocketClient.reconnectNow()
        }
        return START_STICKY
    }

    override fun onStatusChanged(snapshot: RemoteWebSocketClient.ConnectionSnapshot) {
        runCatching {
            val nm = getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
            nm.notify(NOTIFICATION_ID, buildNotification(snapshot))
        }
    }

    override fun onDestroy() {
        RemoteWebSocketClient.removeListener(this)
        getSharedPreferences(AgentLink.PAIRING_PREFS, Context.MODE_PRIVATE)
            .unregisterOnSharedPreferenceChangeListener(prefsListener)
        super.onDestroy()
    }

    private fun buildNotification(snapshot: RemoteWebSocketClient.ConnectionSnapshot): Notification {
        val immutable = if (Build.VERSION.SDK_INT >= 23) PendingIntent.FLAG_IMMUTABLE else 0
        val openIntent = Intent(this, RemoteControlActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT)
        val openPending = PendingIntent.getActivity(this, 10, openIntent, immutable or PendingIntent.FLAG_UPDATE_CURRENT)

        val reconnectIntent = Intent(this, RemoteAutoConnectService::class.java).setAction(ACTION_RECONNECT)
        val reconnectPending = PendingIntent.getService(this, 11, reconnectIntent, immutable or PendingIntent.FLAG_UPDATE_CURRENT)

        val builder = if (Build.VERSION.SDK_INT >= 26) {
            val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
            nm.createNotificationChannel(
                NotificationChannel(CHANNEL_ID, "PhoneBox Auto-Connect", NotificationManager.IMPORTANCE_LOW)
            )
            Notification.Builder(this, CHANNEL_ID)
        } else {
            @Suppress("DEPRECATION")
            Notification.Builder(this).setPriority(Notification.PRIORITY_MIN)
        }

        val statusLine = when (snapshot.status) {
            RemoteWebSocketClient.Status.CONNECTED -> snapshot.detail
            RemoteWebSocketClient.Status.RECONNECTING -> snapshot.detail.ifBlank { "Auto-reconnecting to laptop..." }
            RemoteWebSocketClient.Status.DISCONNECTED -> snapshot.detail.ifBlank { "Waiting for laptop pairing..." }
        }

        @Suppress("DEPRECATION")
        builder.addAction(R.drawable.ic_tile, "Reconnect", reconnectPending)
        return builder
            .setSmallIcon(R.drawable.ic_tile)
            .setContentTitle("PhoneBox Auto-Connect")
            .setContentText(statusLine)
            .setContentIntent(openPending)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .build()
    }

    companion object {
        private const val CHANNEL_ID = "remote_auto_connect"
        private const val NOTIFICATION_ID = 9
        const val ACTION_RECONNECT = "net.oxog.phonebox.ACTION_RECONNECT_REMOTE"
        const val ACTION_OPEN_REMOTE = "net.oxog.phonebox.OPEN_REMOTE"
        const val EXTRA_FORCE_PANEL = "force_panel"

        internal fun shouldRun(link: AgentLink): Boolean =
            link.isAutoConnectEnabled() && (link.activePc() != null || link.relayUrl().isNotBlank())

        fun sync(context: Context) {
            val app = context.applicationContext
            val link = AgentLink(app)
            val enable = shouldRun(link)
            setReceiverEnabled(app, enable)
            if (Build.VERSION.SDK_INT >= 25) {
                ShortcutApi25.publish(app)
            }
            val intent = Intent(app, RemoteAutoConnectService::class.java)
            if (!enable) {
                runCatching { app.stopService(intent) }
                return
            }
            try {
                if (Build.VERSION.SDK_INT >= 26) app.startForegroundService(intent)
                else app.startService(intent)
            } catch (_: Exception) {
                // Background start may be restricted by the OS until the user opens an activity or tile.
            }
        }

        private fun setReceiverEnabled(ctx: Context, enabled: Boolean) {
            runCatching {
                val pm = ctx.packageManager
                val comp = ComponentName(ctx, RemoteBootReceiver::class.java)
                val target = if (enabled) PackageManager.COMPONENT_ENABLED_STATE_ENABLED
                else PackageManager.COMPONENT_ENABLED_STATE_DEFAULT
                if (pm.getComponentEnabledSetting(comp) != target) {
                    pm.setComponentEnabledSetting(comp, target, PackageManager.DONT_KILL_APP)
                }
            }
        }

        fun canPinShortcut(context: Context): Boolean =
            Build.VERSION.SDK_INT >= 26 && ShortcutApi26.isPinSupported(context)

        fun pinRemoteShortcut(context: Context): Boolean =
            Build.VERSION.SDK_INT >= 26 && ShortcutApi26.requestPin(context)
    }

    @RequiresApi(Build.VERSION_CODES.N_MR1)
    private object ShortcutApi25 {
        fun buildInfo(ctx: Context): ShortcutInfo {
            val launch = Intent(ACTION_OPEN_REMOTE, null, ctx, MainActivity::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            return ShortcutInfo.Builder(ctx, "phonebox_remote_direct")
                .setShortLabel("PhoneBox Remote")
                .setLongLabel("Open PhoneBox Remote Control")
                .setIcon(Icon.createWithResource(ctx, R.mipmap.ic_launcher))
                .setIntent(launch)
                .build()
        }

        fun publish(ctx: Context) {
            runCatching {
                val sm = ctx.getSystemService(ShortcutManager::class.java) ?: return
                sm.dynamicShortcuts = listOf(buildInfo(ctx))
            }
        }
    }

    @RequiresApi(Build.VERSION_CODES.O)
    private object ShortcutApi26 {
        fun isPinSupported(ctx: Context): Boolean = runCatching {
            ctx.getSystemService(ShortcutManager::class.java)?.isRequestPinShortcutSupported == true
        }.getOrDefault(false)

        fun requestPin(ctx: Context): Boolean = runCatching {
            val sm = ctx.getSystemService(ShortcutManager::class.java) ?: return false
            if (!sm.isRequestPinShortcutSupported) return false
            val info = ShortcutApi25.buildInfo(ctx)
            sm.requestPinShortcut(info, null)
        }.getOrDefault(false)
    }
}
