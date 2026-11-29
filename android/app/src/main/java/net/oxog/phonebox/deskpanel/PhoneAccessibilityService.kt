package net.oxog.phonebox.deskpanel

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Path
import android.os.Build
import android.provider.Settings
import android.text.TextUtils
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo

/**
 * Optional user-enabled AccessibilityService allowing tap, swipe, and screen-text reading.
 * Requires the user to enable PhoneBox under Android Settings > Accessibility.
 */
class PhoneAccessibilityService : AccessibilityService() {

    override fun onServiceConnected() {
        super.onServiceConnected()
        instance = this
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        // On-demand screen reading and gesture dispatch; no background keylogging.
    }

    override fun onInterrupt() {}

    override fun onDestroy() {
        if (instance === this) instance = null
        super.onDestroy()
    }

    fun performTap(x: Float, y: Float): Pair<Boolean, String> {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.N) {
            return false to "Tap gestures require Android 7.0 (API 24) or higher."
        }
        val path = Path().apply { moveTo(x, y) }
        val stroke = GestureDescription.StrokeDescription(path, 0L, 60L)
        val gesture = GestureDescription.Builder().addStroke(stroke).build()
        val ok = dispatchGesture(gesture, null, null)
        return ok to if (ok) "Tapped ($x, $y)" else "Failed to dispatch tap."
    }

    fun performSwipe(x1: Float, y1: Float, x2: Float, y2: Float, durationMs: Long = 300L): Pair<Boolean, String> {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.N) {
            return false to "Swipe gestures require Android 7.0 (API 24) or higher."
        }
        val path = Path().apply {
            moveTo(x1, y1)
            lineTo(x2, y2)
        }
        val dur = durationMs.coerceIn(50L, 2500L)
        val stroke = GestureDescription.StrokeDescription(path, 0L, dur)
        val gesture = GestureDescription.Builder().addStroke(stroke).build()
        val ok = dispatchGesture(gesture, null, null)
        return ok to if (ok) "Swiped ($x1,$y1)->($x2,$y2)" else "Failed to dispatch swipe."
    }

    fun readScreenText(): Pair<Boolean, String> {
        val root = rootInActiveWindow ?: return false to "No active window available to read."
        val lines = ArrayList<String>()
        val pkg = root.packageName?.toString() ?: "unknown"
        lines.add("Active app: $pkg")
        collectText(root, lines, 0)
        return true to lines.take(120).joinToString("\n")
    }

    private fun collectText(node: AccessibilityNodeInfo?, out: MutableList<String>, depth: Int) {
        if (node == null || depth > 20 || out.size >= 120) return
        val text = node.text?.toString()?.trim()
        val desc = node.contentDescription?.toString()?.trim()
        if (!text.isNullOrEmpty()) out.add(text)
        else if (!desc.isNullOrEmpty()) out.add("[$desc]")
        for (i in 0 until node.childCount) {
            collectText(node.getChild(i), out, depth + 1)
        }
    }

    companion object {
        @Volatile
        var instance: PhoneAccessibilityService? = null
            private set

        fun isEnabled(context: Context): Boolean {
            if (instance != null) return true
            val expected = ComponentName(context, PhoneAccessibilityService::class.java).flattenToString()
            val setting = Settings.Secure.getString(context.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES)
                ?: return false
            val splitter = TextUtils.SimpleStringSplitter(':')
            splitter.setString(setting)
            while (splitter.hasNext()) {
                if (splitter.next().equals(expected, ignoreCase = true)) return true
            }
            return false
        }

        fun openSettings(context: Context) {
            val intent = Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            context.startActivity(intent)
        }
    }
}
