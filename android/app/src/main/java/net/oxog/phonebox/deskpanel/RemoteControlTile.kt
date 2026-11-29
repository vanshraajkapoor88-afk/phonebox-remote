package net.oxog.phonebox.deskpanel

import android.annotation.SuppressLint
import android.app.PendingIntent
import android.content.Intent
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import androidx.annotation.RequiresApi

/**
 * Quick Settings tile ("PhoneBox Remote"): shows live wireless connection status and opens RemoteControlActivity
 * directly in one tap without going through the landscape desk panel.
 */
@RequiresApi(Build.VERSION_CODES.N)
class RemoteControlTile : TileService() {
    override fun onStartListening() {
        val snap = RemoteWebSocketClient.snapshot
        qsTile?.apply {
            state = when (snap.status) {
                RemoteWebSocketClient.Status.CONNECTED -> Tile.STATE_ACTIVE
                else -> Tile.STATE_INACTIVE
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                subtitle = when (snap.status) {
                    RemoteWebSocketClient.Status.CONNECTED -> snap.mode.ifBlank { "Connected" }
                    RemoteWebSocketClient.Status.RECONNECTING -> "Reconnecting"
                    RemoteWebSocketClient.Status.DISCONNECTED -> "Setup"
                }
            }
            updateTile()
        }
    }

    @SuppressLint("StartActivityAndCollapseDeprecated")
    override fun onClick() {
        RemoteAutoConnectService.sync(this)
        val open = Intent(this, RemoteControlActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT)
        if (Build.VERSION.SDK_INT >= 34) {
            startActivityAndCollapse(
                PendingIntent.getActivity(this, 12, open, PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)
            )
        } else {
            @Suppress("DEPRECATION")
            startActivityAndCollapse(open)
        }
    }
}
