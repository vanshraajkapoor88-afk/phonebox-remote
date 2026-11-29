package net.oxog.phonebox.deskpanel

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.AlertDialog
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.BitmapFactory
import android.graphics.Typeface
import android.media.projection.MediaProjectionManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.util.Base64
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast
import java.util.concurrent.Executors
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * Native wireless remote control console for:
 * 1) Connecting to the laptop over Tailscale / Wi-Fi / Relay without USB,
 * 2) Sending safe commands or quick actions to the laptop (with 2-step confirmation for dangerous ones),
 * 3) Listing and launching installed phone apps via PackageManager,
 * 4) Managing AccessibilityService gestures/screen reading and MediaProjection screen streaming.
 */
class RemoteControlActivity : Activity(), RemoteWebSocketClient.Listener {

    private lateinit var theme: BridgeTheme
    private lateinit var link: AgentLink
    private lateinit var statusDot: View
    private lateinit var statusText: TextView
    private lateinit var openTailscaleBtn: Button
    private lateinit var outputView: TextView
    private lateinit var cmdInput: EditText
    private lateinit var accessStatus: TextView
    private lateinit var streamStatus: TextView
    private lateinit var streamToggleBtn: Button
    private lateinit var aiStatusView: TextView
    private lateinit var aiThreadStatus: TextView
    private lateinit var aiPromptInput: EditText
    private lateinit var aiOutputView: TextView
    private lateinit var aiAllowWriteSwitch: Switch
    private val aiTargetButtons = LinkedHashMap<String, Button>()
    private var selectedAiTarget = "antigravity"
    private var currentAiConversationId: String? = null
    private var pendingNewAiChat = false
    private lateinit var keepAwakeSwitch: Switch
    private var suppressKeepAwakeToggle = false
    private lateinit var pcScreenImage: ImageView
    private lateinit var pcScreenStatus: TextView
    private lateinit var pcLiveSwitch: Switch
    private lateinit var pcZoomSwitch: Switch
    private lateinit var pcTapMovesCursorSwitch: Switch
    private lateinit var pcRightClickSwitch: Switch
    private lateinit var pcDragBtn: Button
    private lateinit var pcSpeedBtn: Button
    private lateinit var pcTypeInput: EditText
    private var viewLeftNorm = 0.0
    private var viewTopNorm = 0.0
    private var viewWidthNorm = 1.0
    private var viewHeightNorm = 1.0
    private var dragHeld = false
    private var trackpadSpeed = 1.6f
    private var pendingDx = 0f
    private var pendingDy = 0f
    private var moveFlushScheduled = false
    private val screenPollHandler = Handler(Looper.getMainLooper())
    private val screenDecodeExecutor = Executors.newSingleThreadExecutor()
    private var isFetchingScreen = false
    private var fetchStartedAtMs = 0L
    private val delayedRefreshRunnable = Runnable {
        if (!isDestroyed) fetchPcScreen()
    }
    private val moveFlushRunnable = Runnable {
        moveFlushScheduled = false
        flushPendingCursorMove(refreshAfter = false)
    }
    private val screenPollRunnable = Runnable {
        if (!isDestroyed && ::pcLiveSwitch.isInitialized && pcLiveSwitch.isChecked) {
            fetchPcScreen()
        }
    }
    private lateinit var appsContainer: LinearLayout
    private lateinit var appSearchInput: EditText
    private var allApps: List<AppLauncherManager.InstalledApp> = emptyList()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        theme = BridgeTheme(this)
        link = AgentLink(this)
        RemoteWebSocketClient.init(applicationContext)
        RemoteAutoConnectService.sync(applicationContext)

        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(theme.page)
            setPadding(theme.dp(16), theme.dp(14), theme.dp(16), theme.dp(20))
        }
        theme.keepClearOfSystemBars(root)

        // Header bar
        val header = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        header.addView(makeBtn("← Panel", secondary = true) {
            startActivity(
                Intent(this, MainActivity::class.java)
                    .putExtra(RemoteAutoConnectService.EXTRA_FORCE_PANEL, true)
                    .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            )
            finish()
        })
        header.addView(TextView(this).apply {
            text = "Remote Control"
            textSize = 20f
            typeface = Typeface.DEFAULT_BOLD
            setTextColor(theme.text)
            setPadding(theme.dp(12), 0, 0, 0)
        }, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        root.addView(header)

        // 1. Wireless Connection & Auto-Connect Card
        val connCard = makeCard()
        connCard.addView(sectionTitle("Wireless & Auto-Connect (Tailscale / Wi-Fi / Relay)"))
        val statusRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, theme.dp(4), 0, theme.dp(8))
        }
        statusDot = View(this).apply { background = theme.dot(theme.grey) }
        statusRow.addView(statusDot, LinearLayout.LayoutParams(theme.dp(10), theme.dp(10)))
        statusText = TextView(this).apply {
            textSize = 14f
            setTextColor(theme.text)
            setPadding(theme.dp(8), 0, 0, 0)
        }
        statusRow.addView(statusText, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        connCard.addView(statusRow)

        val wirelessSwitch = Switch(this).apply {
            text = "Wireless-only mode (skip USB checks)"
            setTextColor(theme.text)
            isChecked = link.isWirelessOnly()
            setOnCheckedChangeListener { _, on ->
                link.setWirelessOnly(on)
                RemoteWebSocketClient.reconnectNow()
            }
        }
        connCard.addView(wirelessSwitch)

        val autoConnectSwitch = Switch(this).apply {
            text = "Auto-connect in background (boot + Wi-Fi/5G)"
            setTextColor(theme.text)
            isChecked = link.isAutoConnectEnabled()
            setOnCheckedChangeListener { _, on ->
                link.setAutoConnectEnabled(on)
                if (on && Build.VERSION.SDK_INT >= 33 &&
                    checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                ) {
                    requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQ_NOTIF_PERM)
                }
                RemoteAutoConnectService.sync(applicationContext)
                if (on) RemoteWebSocketClient.reconnectNow()
            }
        }
        connCard.addView(autoConnectSwitch)

        val startInRemoteSwitch = Switch(this).apply {
            text = "Open PhoneBox directly to Remote (skip panel)"
            setTextColor(theme.text)
            isChecked = link.isStartInRemoteEnabled()
            setOnCheckedChangeListener { _, on ->
                link.setStartInRemoteEnabled(on)
            }
        }
        connCard.addView(startInRemoteSwitch)

        val connBtns = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(8), 0, 0)
        }
        connBtns.addView(makeBtn("Auto-Pair") { tryAutoPairNow() },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        connBtns.addView(makeBtn("Wireless Setup", secondary = true) { showWirelessSetupDialog() },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        connBtns.addView(makeBtn("Reconnect", secondary = true) {
            RemoteAutoConnectService.sync(applicationContext)
            RemoteWebSocketClient.reconnectNow()
            Toast.makeText(this, "Reconnecting...", Toast.LENGTH_SHORT).show()
        }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        connCard.addView(connBtns)

        if (RemoteAutoConnectService.canPinShortcut(this)) {
            val pinRow = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                setPadding(0, theme.dp(6), 0, 0)
            }
            pinRow.addView(makeBtn("Pin 'PhoneBox Remote' Icon to Home Screen", secondary = true) {
                val ok = RemoteAutoConnectService.pinRemoteShortcut(this)
                if (!ok) Toast.makeText(this, "Launcher does not support pinned shortcuts.", Toast.LENGTH_SHORT).show()
            }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
            connCard.addView(pinRow)
        }

        openTailscaleBtn = makeBtn("Start Tailscale VPN / Enable Always-On VPN", secondary = true) {
            Toast.makeText(
                this,
                "Tip: Also enable Settings > Network > VPN > Tailscale > Always-on VPN for automatic mobile-data connect.",
                Toast.LENGTH_LONG
            ).show()
            val launch = packageManager.getLaunchIntentForPackage("com.tailscale.ipn")
                ?: Intent("android.settings.VPN_SETTINGS")
            runCatching { startActivity(launch) }.onFailure {
                runCatching { startActivity(Intent("android.settings.VPN_SETTINGS")) }
            }
        }.apply {
            visibility = View.GONE
        }
        connCard.addView(openTailscaleBtn, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = theme.dp(6)
        })
        root.addView(connCard, cardParams())

        // 2. Laptop Control Card
        val cmdCard = makeCard()
        cmdCard.addView(sectionTitle("Control Laptop Remotely"))
        val quickGrid = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        val row1 = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        listOf("SysInfo" to "sysinfo", "Procs" to "ps", "Network" to "network", "Battery" to "battery").forEach { (label, cmd) ->
            row1.addView(makeBtn(label, secondary = true) { runCommand(cmd) },
                LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        }
        val row2 = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, theme.dp(8))
        }
        listOf("Play/Pause" to "media playpause", "Vol +" to "volume up", "Vol -" to "volume down", "Lock PC" to "lock").forEach { (label, cmd) ->
            row2.addView(makeBtn(label, secondary = true) { runCommand(cmd) },
                LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        }
        quickGrid.addView(row1)
        quickGrid.addView(row2)
        cmdCard.addView(quickGrid)

        val inputRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        cmdInput = EditText(this).apply {
            hint = "Command (e.g. sysinfo, ls, ps, open-app code, help)"
            setSingleLine()
            setTextColor(theme.text)
            setHintTextColor(theme.muted)
            background = theme.roundRect(theme.page, 8, theme.cardStroke)
            setPadding(theme.dp(10), theme.dp(8), theme.dp(10), theme.dp(8))
        }
        inputRow.addView(cmdInput, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        inputRow.addView(makeBtn("Run") {
            val c = cmdInput.text.toString().trim()
            if (c.isNotEmpty()) runCommand(c)
        }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            leftMargin = theme.dp(6)
        })
        inputRow.addView(makeBtn("Help", secondary = true) { runCommand("help") },
            LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
                leftMargin = theme.dp(6)
            })
        cmdCard.addView(inputRow)

        outputView = TextView(this).apply {
            text = "Ready. Connect over Tailscale or Wi-Fi and run a command."
            textSize = 12.5f
            typeface = Typeface.MONOSPACE
            setTextColor(theme.text)
            background = theme.roundRect(theme.page, 8, theme.cardStroke)
            setPadding(theme.dp(10), theme.dp(10), theme.dp(10), theme.dp(10))
        }
        cmdCard.addView(outputView, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = theme.dp(10)
        })
        root.addView(cmdCard, cardParams())

        // 2b. Laptop AI Access Card (Antigravity, Ollama & CLIs)
        val aiCard = makeCard()
        aiCard.addView(sectionTitle("Laptop AI Access (Antigravity & Local AIs)"))
        aiStatusView = TextView(this).apply {
            text = "Connect to laptop to check Antigravity, Ollama & CLI AIs."
            textSize = 12.5f
            setTextColor(theme.muted)
            setPadding(0, 0, 0, theme.dp(8))
        }
        aiCard.addView(aiStatusView)

        val aiRow1 = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        listOf("Antigravity" to "antigravity", "Ollama" to "ollama", "Agy+Ollama" to "antigravity-ollama").forEach { (label, id) ->
            val btn = makeBtn(label, secondary = id != selectedAiTarget) { selectAiTarget(id) }
            aiTargetButtons[id] = btn
            aiRow1.addView(btn, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        }
        val aiRow2 = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, theme.dp(8))
        }
        listOf("Claude" to "claude", "Codex" to "codex", "Gemini CLI" to "gemini").forEach { (label, id) ->
            val btn = makeBtn(label, secondary = id != selectedAiTarget) { selectAiTarget(id) }
            aiTargetButtons[id] = btn
            aiRow2.addView(btn, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        }
        aiCard.addView(aiRow1)
        aiCard.addView(aiRow2)

        aiAllowWriteSwitch = Switch(this).apply {
            text = "Allow file edits (requires Settings toggle + confirm)"
            setTextColor(theme.text)
            isChecked = false
        }
        aiCard.addView(aiAllowWriteSwitch)

        val aiInputRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, theme.dp(6), 0, 0)
        }
        aiPromptInput = EditText(this).apply {
            hint = "Ask laptop AI (e.g. explain this project or summarize files)"
            setTextColor(theme.text)
            setHintTextColor(theme.muted)
            background = theme.roundRect(theme.page, 8, theme.cardStroke)
            setPadding(theme.dp(10), theme.dp(8), theme.dp(10), theme.dp(8))
        }
        aiInputRow.addView(aiPromptInput, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        aiInputRow.addView(makeBtn("Ask AI") {
            val q = aiPromptInput.text.toString().trim()
            if (q.isNotEmpty()) askLaptopAi(selectedAiTarget, q)
        }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            leftMargin = theme.dp(6)
        })
        aiCard.addView(aiInputRow)

        val aiQuickRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(8), 0, 0)
        }
        aiQuickRow.addView(makeBtn("View Antigravity & AI Sessions", secondary = true) {
            askLaptopAi("sessions", "list")
        }, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        aiQuickRow.addView(makeBtn("Refresh AI Status", secondary = true) {
            refreshAiStatus()
        }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        aiCard.addView(aiQuickRow)

        val aiThreadRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, theme.dp(6), 0, 0)
        }
        aiThreadStatus = TextView(this).apply {
            text = "Thread: New conversation"
            textSize = 12f
            setTextColor(theme.muted)
        }
        aiThreadRow.addView(aiThreadStatus, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        aiThreadRow.addView(makeBtn("New Chat", secondary = true) { resetAiThread() })
        aiCard.addView(aiThreadRow)

        aiOutputView = TextView(this).apply {
            text = "Pick an AI target (e.g. Antigravity, Ollama) and send a prompt, or tap 'View Antigravity & AI Sessions'."
            textSize = 13f
            setTextColor(theme.text)
            background = theme.roundRect(theme.page, 8, theme.cardStroke)
            setPadding(theme.dp(10), theme.dp(10), theme.dp(10), theme.dp(10))
        }
        aiCard.addView(aiOutputView, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = theme.dp(8)
        })
        root.addView(aiCard, cardParams())

        // 2c. Live Laptop Screen & Vacation Mode Card
        val screenCard = makeCard()
        screenCard.addView(sectionTitle("Live Laptop Screen & Vacation Controls"))
        keepAwakeSwitch = Switch(this).apply {
            text = "Vacation Keep-Awake (stay online, allow Screen Off)"
            setTextColor(theme.text)
            setOnCheckedChangeListener { _, on ->
                if (suppressKeepAwakeToggle) return@setOnCheckedChangeListener
                RemoteWebSocketClient.sendKeepAwake(on) { res ->
                    if (res.optBoolean("ok", false)) {
                        pcScreenStatus.text = res.optString("output", "Updated Keep-Awake.")
                    } else {
                        suppressKeepAwakeToggle = true
                        isChecked = !on
                        suppressKeepAwakeToggle = false
                        pcScreenStatus.text = res.optString("output", "Could not update Keep-Awake.")
                    }
                }
            }
        }
        screenCard.addView(keepAwakeSwitch)
        screenCard.addView(TextView(this).apply {
            text = "Note: Screen View & remote input work once Windows is unlocked. If your laptop rebooted to the Windows password screen, sign in first via a Windows service companion (RustDesk / Chrome Remote Desktop)."
            textSize = 11.5f
            setTextColor(theme.muted)
            setPadding(0, theme.dp(2), 0, theme.dp(8))
        })

        val screenBar = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, 0, 0, theme.dp(4))
        }
        screenBar.addView(makeBtn("Refresh") { fetchPcScreen() },
            LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { rightMargin = theme.dp(8) })
        pcLiveSwitch = Switch(this).apply {
            text = "Live"
            setTextColor(theme.text)
            setOnCheckedChangeListener { _, on ->
                screenPollHandler.removeCallbacks(screenPollRunnable)
                if (on) screenPollHandler.post(screenPollRunnable)
            }
        }
        screenBar.addView(pcLiveSwitch, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        pcZoomSwitch = Switch(this).apply {
            text = "Zoom 2.5x"
            setTextColor(theme.text)
            setOnCheckedChangeListener { _, _ ->
                fetchPcScreen()
            }
        }
        screenBar.addView(pcZoomSwitch)
        screenCard.addView(screenBar)

        val modeBar = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, 0, 0, theme.dp(6))
        }
        pcTapMovesCursorSwitch = Switch(this).apply {
            text = "Tap Moves Cursor Only"
            setTextColor(theme.text)
        }
        modeBar.addView(pcTapMovesCursorSwitch, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        pcRightClickSwitch = Switch(this).apply {
            text = "R-Click"
            setTextColor(theme.text)
        }
        modeBar.addView(pcRightClickSwitch)
        screenCard.addView(modeBar)

        pcScreenStatus = TextView(this).apply {
            text = "Tap 'Refresh' to view desktop + glowing cursor. Turn on 'Zoom 2.5x' or use the Trackpad below for tiny web links."
            textSize = 12f
            setTextColor(theme.muted)
            setPadding(0, 0, 0, theme.dp(6))
        }
        screenCard.addView(pcScreenStatus)

        pcScreenImage = object : ImageView(this) {
            override fun performClick(): Boolean = super.performClick()
        }.apply {
            scaleType = ImageView.ScaleType.FIT_XY
            background = theme.roundRect(theme.page, 8, theme.cardStroke)
            setOnTouchListener { v, ev ->
                if (drawable == null) return@setOnTouchListener false
                when (ev.actionMasked) {
                    MotionEvent.ACTION_DOWN -> {
                        v.parent?.requestDisallowInterceptTouchEvent(true)
                        true
                    }
                    MotionEvent.ACTION_UP -> {
                        v.parent?.requestDisallowInterceptTouchEvent(false)
                        v.performClick()
                        val w = v.width.coerceAtLeast(1)
                        val h = v.height.coerceAtLeast(1)
                        val rx = (ev.x / w.toFloat()).toDouble().coerceIn(0.0, 1.0)
                        val ry = (ev.y / h.toFloat()).toDouble().coerceIn(0.0, 1.0)
                        val nx = (viewLeftNorm + rx * viewWidthNorm).coerceIn(0.0, 1.0)
                        val ny = (viewTopNorm + ry * viewHeightNorm).coerceIn(0.0, 1.0)
                        val holdMs = ev.eventTime - ev.downTime
                        val act = when {
                            pcRightClickSwitch.isChecked || holdMs >= 500L -> "right_click"
                            pcTapMovesCursorSwitch.isChecked -> "move_abs"
                            else -> "tap"
                        }
                        sendPcInputAndRefresh(act, nx = nx, ny = ny)
                        true
                    }
                    MotionEvent.ACTION_CANCEL -> {
                        v.parent?.requestDisallowInterceptTouchEvent(false)
                        false
                    }
                    else -> false
                }
            }
        }
        screenCard.addView(pcScreenImage, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, theme.dp(180)))

        var tpDownX = 0f
        var tpDownY = 0f
        var tpLastX = 0f
        var tpLastY = 0f
        var tpMoved = false
        val pcTrackpad = object : TextView(this) {
            override fun performClick(): Boolean = super.performClick()
        }.apply {
            text = "CURSOR TRACKPAD\nSlide to aim cursor · Tap = Left-Click · Hold = Right-Click"
            textSize = 12f
            gravity = Gravity.CENTER
            setTextColor(theme.muted)
            background = theme.roundRect(theme.page, 10, theme.accent)
            setPadding(theme.dp(10), theme.dp(10), theme.dp(10), theme.dp(10))
            setOnTouchListener { v, ev ->
                when (ev.actionMasked) {
                    MotionEvent.ACTION_DOWN -> {
                        v.parent?.requestDisallowInterceptTouchEvent(true)
                        tpDownX = ev.x
                        tpDownY = ev.y
                        tpLastX = ev.x
                        tpLastY = ev.y
                        tpMoved = false
                        true
                    }
                    MotionEvent.ACTION_MOVE -> {
                        val dx = (ev.x - tpLastX) * trackpadSpeed
                        val dy = (ev.y - tpLastY) * trackpadSpeed
                        tpLastX = ev.x
                        tpLastY = ev.y
                        if (abs(ev.x - tpDownX) + abs(ev.y - tpDownY) > 14f) tpMoved = true
                        pendingDx += dx
                        pendingDy += dy
                        if (!moveFlushScheduled) {
                            moveFlushScheduled = true
                            screenPollHandler.postDelayed(moveFlushRunnable, 45)
                        }
                        true
                    }
                    MotionEvent.ACTION_UP -> {
                        v.parent?.requestDisallowInterceptTouchEvent(false)
                        screenPollHandler.removeCallbacks(moveFlushRunnable)
                        moveFlushScheduled = false
                        if (tpMoved) {
                            flushPendingCursorMove(refreshAfter = true)
                        } else {
                            v.performClick()
                            pendingDx = 0f
                            pendingDy = 0f
                            val holdMs = ev.eventTime - ev.downTime
                            val act = if (pcRightClickSwitch.isChecked || holdMs >= 480L) "right_click_here" else "click"
                            sendPcInputAndRefresh(act)
                        }
                        true
                    }
                    MotionEvent.ACTION_CANCEL -> {
                        v.parent?.requestDisallowInterceptTouchEvent(false)
                        screenPollHandler.removeCallbacks(moveFlushRunnable)
                        moveFlushScheduled = false
                        pendingDx = 0f
                        pendingDy = 0f
                        false
                    }
                    else -> false
                }
            }
        }
        screenCard.addView(pcTrackpad, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, theme.dp(108)).apply {
            topMargin = theme.dp(8)
        })

        val clickRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, 0)
        }
        clickRow.addView(makeBtn("Left Click") { sendPcInputAndRefresh("click") },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        clickRow.addView(makeBtn("2x Click", secondary = true) { sendPcInputAndRefresh("double_click_here") },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        clickRow.addView(makeBtn("R-Click", secondary = true) { sendPcInputAndRefresh("right_click_here") },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        pcDragBtn = makeBtn("Hold Drag", secondary = true) {
            val next = !dragHeld
            RemoteWebSocketClient.sendPcInput(if (next) "mouse_down" else "mouse_up") { res ->
                val ok = res.optBoolean("ok", false)
                if (ok) {
                    dragHeld = next
                    pcDragBtn.text = if (dragHeld) "Release" else "Hold Drag"
                }
                pcScreenStatus.text = res.optString("output", "Updated drag state")
            }
        }
        clickRow.addView(pcDragBtn, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        screenCard.addView(clickRow)

        val nudgeRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, 0)
        }
        listOf(
            Triple("←", -8, 0),
            Triple("↑", 0, -8),
            Triple("↓", 0, 8),
            Triple("→", 8, 0)
        ).forEach { (lbl, ndx, ndy) ->
            nudgeRow.addView(makeBtn(lbl, secondary = true) { sendPcInputAndRefresh("nudge", dx = ndx, dy = ndy) },
                LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        }
        pcSpeedBtn = makeBtn("1.6x", secondary = true) {
            trackpadSpeed = when {
                trackpadSpeed < 1.2f -> 1.6f
                trackpadSpeed < 2.2f -> 2.8f
                else -> 0.8f
            }
            pcSpeedBtn.text = if (trackpadSpeed < 1.0f) "0.8x" else if (trackpadSpeed < 2.0f) "1.6x" else "2.8x"
        }
        nudgeRow.addView(pcSpeedBtn, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        screenCard.addView(nudgeRow)

        val pcTypeRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, theme.dp(8), 0, 0)
        }
        pcTypeInput = EditText(this).apply {
            hint = "Type text onto active laptop window..."
            textSize = 13.5f
            setTextColor(theme.text)
            setHintTextColor(theme.muted)
            background = theme.roundRect(theme.page, 8, theme.cardStroke)
            setPadding(theme.dp(10), theme.dp(8), theme.dp(10), theme.dp(8))
            setSingleLine()
        }
        pcTypeRow.addView(pcTypeInput, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        pcTypeRow.addView(makeBtn("Type") {
            val txt = pcTypeInput.text.toString()
            if (txt.isNotEmpty()) sendPcInputAndRefresh("type", text = txt)
        }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { leftMargin = theme.dp(6) })
        screenCard.addView(pcTypeRow)

        val keyRow1 = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, 0)
        }
        listOf("Enter" to "enter", "Esc" to "esc", "Tab" to "tab", "Bksp" to "backspace").forEach { (label, key) ->
            keyRow1.addView(makeBtn(label, secondary = true) { sendPcInputAndRefresh("key", key = key) },
                LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        }
        screenCard.addView(keyRow1)

        val keyRow2 = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, 0)
        }
        keyRow2.addView(makeBtn("Win", secondary = true) { sendPcInputAndRefresh("key", key = "win") },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        keyRow2.addView(makeBtn("Alt+Tab", secondary = true) { sendPcInputAndRefresh("key", key = "alt+tab") },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        keyRow2.addView(makeBtn("Scroll Up", secondary = true) { sendPcInputAndRefresh("scroll", delta = 240) },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply { rightMargin = theme.dp(6) })
        keyRow2.addView(makeBtn("Scroll Dn", secondary = true) { sendPcInputAndRefresh("scroll", delta = -240) },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
        screenCard.addView(keyRow2)

        val powerRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, 0)
        }
        listOf("Screen Off" to "screen-off", "Restart" to "restart", "Shutdown" to "shutdown").forEachIndexed { idx, (label, cmd) ->
            powerRow.addView(makeBtn(label, secondary = true) { runCommand(cmd) },
                LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply {
                    if (idx < 2) rightMargin = theme.dp(6)
                })
        }
        screenCard.addView(powerRow)
        root.addView(screenCard, cardParams())

        // 3. Phone Device Controls (Accessibility + MediaProjection)
        val devCard = makeCard()
        devCard.addView(sectionTitle("Phone Automation & Screen Stream"))
        accessStatus = TextView(this).apply { textSize = 13.5f; setTextColor(theme.muted) }
        devCard.addView(accessStatus)
        val accBtns = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, theme.dp(6), 0, theme.dp(10))
        }
        accBtns.addView(makeBtn("Accessibility Settings", secondary = true) {
            PhoneAccessibilityService.openSettings(this)
        })
        accBtns.addView(makeBtn("Test Read Screen", secondary = true) {
            val res = PhoneAccessibilityService.instance?.readScreenText()
            if (res == null) {
                Toast.makeText(this, "Enable PhoneBox AccessibilityService first.", Toast.LENGTH_LONG).show()
            } else {
                appendOutput(res.second)
            }
        }, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            leftMargin = theme.dp(8)
        })
        devCard.addView(accBtns)

        streamStatus = TextView(this).apply { textSize = 13.5f; setTextColor(theme.muted) }
        devCard.addView(streamStatus)
        streamToggleBtn = makeBtn("Start Screen Stream") { toggleScreenStream() }
        devCard.addView(streamToggleBtn, LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            topMargin = theme.dp(6)
        })
        root.addView(devCard, cardParams())

        // 4. Phone App Launcher (PackageManager)
        val appsCard = makeCard()
        appsCard.addView(sectionTitle("Phone App Launcher (PackageManager)"))
        appSearchInput = EditText(this).apply {
            hint = "Search installed apps on your phone..."
            setSingleLine()
            setTextColor(theme.text)
            setHintTextColor(theme.muted)
            background = theme.roundRect(theme.page, 8, theme.cardStroke)
            setPadding(theme.dp(10), theme.dp(8), theme.dp(10), theme.dp(8))
            addTextChangedListener(object : TextWatcher {
                override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
                override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
                override fun afterTextChanged(s: Editable?) { renderApps(s?.toString() ?: "") }
            })
        }
        appsCard.addView(appSearchInput, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
            bottomMargin = theme.dp(8)
        })
        appsContainer = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        appsCard.addView(appsContainer)
        root.addView(appsCard, cardParams())

        val scroll = ScrollView(this).apply {
            setBackgroundColor(theme.page)
            addView(root)
        }
        setContentView(scroll)
        loadInstalledApps()
    }

    override fun onResume() {
        super.onResume()
        RemoteWebSocketClient.addListener(this)
        refreshDeviceCapabilityStatus()
    }

    override fun onPause() {
        screenPollHandler.removeCallbacks(screenPollRunnable)
        screenPollHandler.removeCallbacks(moveFlushRunnable)
        screenPollHandler.removeCallbacks(delayedRefreshRunnable)
        moveFlushScheduled = false
        isFetchingScreen = false
        refreshQueuedAfterFetch = false
        pendingDx = 0f
        pendingDy = 0f
        RemoteWebSocketClient.removeListener(this)
        super.onPause()
    }

    override fun onDestroy() {
        screenDecodeExecutor.shutdownNow()
        super.onDestroy()
    }

    override fun onStatusChanged(snapshot: RemoteWebSocketClient.ConnectionSnapshot) {
        val dotColor = when (snapshot.status) {
            RemoteWebSocketClient.Status.CONNECTED -> theme.good
            RemoteWebSocketClient.Status.RECONNECTING -> theme.wait
            RemoteWebSocketClient.Status.DISCONNECTED -> theme.bad
        }
        statusDot.background = theme.dot(dotColor)
        val needVpnHint = snapshot.status != RemoteWebSocketClient.Status.CONNECTED &&
            !RemoteWebSocketClient.isPhoneVpnActive(this) &&
            link.activePc()?.hosts?.any { AgentLink.isTailscaleHost(it) } == true
        statusText.text = if (needVpnHint) {
            "${snapshot.detail}\nPhone Tailscale VPN is OFF — tap below or enable Always-on VPN."
        } else {
            snapshot.detail
        }
        if (::openTailscaleBtn.isInitialized) {
            openTailscaleBtn.visibility = if (needVpnHint) View.VISIBLE else View.GONE
        }
        if (snapshot.status == RemoteWebSocketClient.Status.CONNECTED) {
            refreshAiStatus()
            if (::pcLiveSwitch.isInitialized && pcLiveSwitch.isChecked) {
                screenPollHandler.removeCallbacks(screenPollRunnable)
                screenPollHandler.post(screenPollRunnable)
            }
        }
    }

    private fun refreshDeviceCapabilityStatus() {
        val accOn = PhoneAccessibilityService.isEnabled(this)
        accessStatus.text = if (accOn) "AccessibilityService: Enabled (tap, swipe & read-screen ready)" else "AccessibilityService: Off (enable in Android Accessibility Settings)"
        accessStatus.setTextColor(if (accOn) theme.good else theme.wait)

        val streaming = PhoneScreenStreamService.isStreaming
        streamStatus.text = if (streaming) "MediaProjection Screen Stream: Active" else "MediaProjection Screen Stream: Stopped"
        streamStatus.setTextColor(if (streaming) theme.good else theme.muted)
        streamToggleBtn.text = if (streaming) "Stop Screen Stream" else "Start Screen Stream"
    }

    private fun toggleScreenStream() {
        if (PhoneScreenStreamService.isStreaming) {
            PhoneScreenStreamService.stop(this)
            refreshDeviceCapabilityStatus()
            return
        }
        val mgr = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
        @Suppress("DEPRECATION")
        startActivityForResult(mgr.createScreenCaptureIntent(), REQ_MEDIA_PROJECTION)
    }

    @Deprecated("Deprecated in Java")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == REQ_MEDIA_PROJECTION) {
            if (resultCode == RESULT_OK && data != null) {
                PhoneScreenStreamService.start(this, resultCode, data)
                Toast.makeText(this, "Screen streaming started", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(this, "Screen capture cancelled", Toast.LENGTH_SHORT).show()
            }
            refreshDeviceCapabilityStatus()
        }
    }

    private fun runCommand(command: String) {
        appendOutput("> $command\nRunning...")
        RemoteWebSocketClient.sendExec(command) { res ->
            val status = res.optString("status")
            val out = res.optString("output")
            if (status == "confirm_required") {
                val confirmId = res.optString("confirmId")
                val warning = res.optString("warning", out)
                showDangerousConfirmDialog(command, confirmId, warning)
            } else {
                appendOutput("> $command\n$out")
            }
        }
    }

    private fun showDangerousConfirmDialog(command: String, confirmId: String, warning: String) {
        showConfirmModal(
            title = "Confirm Dangerous Action",
            body = "Command: $command\n\n$warning\n\nDo you want to proceed?",
            onConfirm = {
                RemoteWebSocketClient.sendConfirm(confirmId, true) { res ->
                    appendOutput("> $command (confirmed)\n${res.optString("output")}")
                }
            },
            onCancel = {
                RemoteWebSocketClient.sendConfirm(confirmId, false) { res ->
                    appendOutput("> $command\n${res.optString("output")}")
                }
            }
        )
    }

    private fun showConfirmModal(title: String, body: String, onConfirm: () -> Unit, onCancel: () -> Unit) {
        AlertDialog.Builder(this)
            .setTitle(title)
            .setMessage(body)
            .setPositiveButton("Confirm") { _, _ -> onConfirm() }
            .setNegativeButton("Cancel") { _, _ -> onCancel() }
            .show()
    }

    private fun selectAiTarget(id: String) {
        selectedAiTarget = id
        for ((key, btn) in aiTargetButtons) {
            val selected = key == id
            btn.setTextColor(if (selected) 0xFFFFFFFF.toInt() else theme.text)
            btn.background = theme.pressable(theme.roundRect(if (selected) theme.accent else theme.page, 8, if (selected) null else theme.cardStroke))
        }
    }

    private fun refreshAiStatus() {
        RemoteWebSocketClient.sendAiStatus { d ->
            if (!d.optBoolean("ok", true)) {
                aiStatusView.text = d.optString("output", "Could not read AI status.")
                return@sendAiStatus
            }
            val enabled = d.optBoolean("enabled", true)
            val allowWrites = d.optBoolean("allowWrites", false)
            val ka = d.optBoolean("keepAwake", false)
            if (::keepAwakeSwitch.isInitialized) {
                suppressKeepAwakeToggle = true
                keepAwakeSwitch.isChecked = ka
                suppressKeepAwakeToggle = false
            }
            val agyApp = if (d.optBoolean("antigravityDesktopRunning", false)) "Running" else "Stopped"
            val sessCount = d.optJSONArray("sessions")?.length() ?: 0
            val targets = d.optJSONArray("targets")
            val readyList = ArrayList<String>()
            if (targets != null) {
                for (i in 0 until targets.length()) {
                    val t = targets.optJSONObject(i) ?: continue
                    if (t.optBoolean("available", false)) readyList.add(t.optString("id"))
                }
            }
            val modeTxt = if (!enabled) "Disabled" else if (allowWrites) "Read/Write (confirm)" else "Read-only"
            aiStatusView.text = "AI Policy: $modeTxt · Ready: ${if (readyList.isEmpty()) "Sessions viewer" else readyList.joinToString(", ")} · Antigravity App: $agyApp · Active Sessions: $sessCount"
        }
    }

    private fun resetAiThread() {
        currentAiConversationId = null
        pendingNewAiChat = true
        aiThreadStatus.text = "Thread: Fresh chat (next prompt starts a new thread)"
        aiOutputView.text = "Started a fresh conversation thread."
    }

    private fun updateAiThreadLabel(cidRaw: String) {
        val cid = cidRaw.trim()
        if (cid.isNotEmpty() && cid != "null") {
            currentAiConversationId = cid
            val shortId = if (cid.length > 10) "${cid.take(10)}…" else cid
            aiThreadStatus.text = "Thread: Continuing ($shortId)"
        }
    }

    private fun askLaptopAi(target: String, prompt: String) {
        val isSessions = target == "sessions"
        val wantWrite = !isSessions && aiAllowWriteSwitch.isChecked
        val startNew = !isSessions && pendingNewAiChat
        if (startNew) pendingNewAiChat = false
        val convId = if (isSessions || startNew) null else currentAiConversationId
        aiOutputView.text = "[$target] Thinking on laptop..."
        RemoteWebSocketClient.sendAiAsk(target, prompt, allowWrite = wantWrite, conversationId = convId, newChat = startNew) { res ->
            updateAiThreadLabel(res.optString("conversationId", ""))
            val status = res.optString("status")
            val out = res.optString("output")
            if (status == "confirm_required") {
                val cid = res.optString("confirmId")
                val warn = res.optString("warning", out)
                showConfirmModal(
                    title = "Confirm AI File Edits",
                    body = "$warn\n\nAllow '$target' to write inside your laptop workspace for this turn?",
                    onConfirm = {
                        aiOutputView.text = "[$target] Running confirmed edit turn..."
                        RemoteWebSocketClient.sendAiConfirm(cid, true) { r2 ->
                            updateAiThreadLabel(r2.optString("conversationId", ""))
                            aiOutputView.text = "[$target]\n${r2.optString("output")}"
                        }
                    },
                    onCancel = {
                        RemoteWebSocketClient.sendAiConfirm(cid, false) { r2 ->
                            aiOutputView.text = r2.optString("output")
                        }
                    }
                )
            } else {
                aiOutputView.text = "[$target]\n$out"
            }
        }
    }

    private var refreshQueuedAfterFetch = false

    private fun scheduleScreenRefresh(delayMs: Long = 220L) {
        screenPollHandler.removeCallbacks(delayedRefreshRunnable)
        screenPollHandler.postDelayed(delayedRefreshRunnable, delayMs)
    }

    private fun flushPendingCursorMove(refreshAfter: Boolean) {
        val dx = pendingDx.roundToInt().coerceIn(-400, 400)
        val dy = pendingDy.roundToInt().coerceIn(-400, 400)
        if (dx == 0 && dy == 0) {
            if (refreshAfter) scheduleScreenRefresh(140L)
            return
        }
        pendingDx -= dx
        pendingDy -= dy
        RemoteWebSocketClient.sendPcInput("move", dx = dx, dy = dy) { res ->
            if (refreshAfter && res.optBoolean("ok", false)) scheduleScreenRefresh(160L)
        }
    }

    private fun finishScreenCycle(retryDelayMs: Long? = null) {
        isFetchingScreen = false
        if (refreshQueuedAfterFetch) {
            refreshQueuedAfterFetch = false
            fetchPcScreen()
            return
        }
        if (::pcLiveSwitch.isInitialized && pcLiveSwitch.isChecked && !isDestroyed) {
            val defaultPauseMs = if (RemoteWebSocketClient.snapshot.mode == "Tailscale") 420L else 220L
            screenPollHandler.removeCallbacks(screenPollRunnable)
            screenPollHandler.postDelayed(screenPollRunnable, retryDelayMs ?: defaultPauseMs)
        }
    }

    private fun fetchPcScreen() {
        val now = System.currentTimeMillis()
        if (isFetchingScreen && (now - fetchStartedAtMs) < 9_000L) {
            refreshQueuedAfterFetch = true
            return
        }
        isFetchingScreen = true
        fetchStartedAtMs = now
        val zoomOn = ::pcZoomSwitch.isInitialized && pcZoomSwitch.isChecked
        val overTailscale = RemoteWebSocketClient.snapshot.mode == "Tailscale"
        val reqWidth = when {
            overTailscale && zoomOn -> 600
            overTailscale -> 560
            else -> 800
        }
        val reqQuality = when {
            overTailscale && zoomOn -> 46
            overTailscale -> 38
            zoomOn -> 60
            else -> 52
        }
        RemoteWebSocketClient.sendPcScreen(maxWidth = reqWidth, zoom = zoomOn, zoomFactor = 2.5, quality = reqQuality) { res ->
            val ka = res.optBoolean("keepAwake", false)
            if (::keepAwakeSwitch.isInitialized) {
                suppressKeepAwakeToggle = true
                keepAwakeSwitch.isChecked = ka
                suppressKeepAwakeToggle = false
            }
            if (!res.optBoolean("ok", false)) {
                pcScreenStatus.text = res.optString("error", res.optString("output", "Desktop capture failed."))
                finishScreenCycle(retryDelayMs = 1500L)
                return@sendPcScreen
            }
            val b64 = res.optString("jpegBase64", "")
            if (b64.isEmpty()) {
                pcScreenStatus.text = "Empty screen frame."
                finishScreenCycle(retryDelayMs = 1200L)
                return@sendPcScreen
            }
            val vLeft = res.optDouble("viewLeft", 0.0).coerceIn(0.0, 1.0)
            val vTop = res.optDouble("viewTop", 0.0).coerceIn(0.0, 1.0)
            val vWidth = res.optDouble("viewWidth", 1.0).coerceIn(0.05, 1.0)
            val vHeight = res.optDouble("viewHeight", 1.0).coerceIn(0.05, 1.0)
            val frameW = res.optInt("width", 720).coerceAtLeast(1)
            val frameH = res.optInt("height", 405).coerceAtLeast(1)
            val dw = res.optInt("desktopW", frameW)
            val dh = res.optInt("desktopH", frameH)

            runCatching {
                screenDecodeExecutor.execute {
                    val bytes = try { Base64.decode(b64, Base64.DEFAULT) } catch (_: Exception) { ByteArray(0) }
                    val bmp = if (bytes.isNotEmpty()) BitmapFactory.decodeByteArray(bytes, 0, bytes.size) else null
                    screenPollHandler.post {
                        if (isDestroyed) return@post
                        if (bmp != null) {
                            viewLeftNorm = vLeft
                            viewTopNorm = vTop
                            viewWidthNorm = vWidth
                            viewHeightNorm = vHeight
                            val lp = pcScreenImage.layoutParams
                            val viewW = if (pcScreenImage.width > 0) pcScreenImage.width else (resources.displayMetrics.widthPixels - theme.dp(56)).coerceAtLeast(theme.dp(240))
                            if (lp != null && viewW > 0) {
                                val targetH = (viewW * frameH / frameW).coerceAtLeast(theme.dp(120))
                                if (lp.height != targetH) {
                                    lp.height = targetH
                                    pcScreenImage.layoutParams = lp
                                }
                            }
                            pcScreenImage.setImageBitmap(bmp)
                            val modeNote = if (zoomOn) "Zoomed 2.5x (${dw}x${dh})" else "Desktop ${dw}x${dh}"
                            pcScreenStatus.text = "$modeNote · Trackpad or tap to click · Long-press = R-Click"
                        } else {
                            pcScreenStatus.text = "Could not decode desktop image."
                        }
                        finishScreenCycle(retryDelayMs = 250L)
                    }
                }
            }.onFailure {
                finishScreenCycle(retryDelayMs = 1000L)
            }
        }
    }

    private fun sendPcInputAndRefresh(
        action: String,
        nx: Double = 0.5,
        ny: Double = 0.5,
        delta: Int = -240,
        text: String? = null,
        key: String? = null,
        dx: Int = 0,
        dy: Int = 0
    ) {
        RemoteWebSocketClient.sendPcInput(action, nx, ny, delta, text, key, dx, dy) { res ->
            val ok = res.optBoolean("ok", false)
            pcScreenStatus.text = res.optString("output", if (ok) "Sent $action" else "Input failed")
            if (ok && action == "type") pcTypeInput.setText("")
            if (ok) scheduleScreenRefresh(240L)
        }
    }

    private fun appendOutput(text: String) {
        outputView.text = text
    }

    private fun loadInstalledApps() {
        Thread {
            val loaded = AppLauncherManager.listLaunchableApps(this)
            runOnUiThread {
                if (!isDestroyed) {
                    allApps = loaded
                    renderApps(appSearchInput.text?.toString() ?: "")
                }
            }
        }.start()
    }

    private fun renderApps(query: String) {
        val q = query.trim().lowercase()
        val matches = allApps.filter { q.isEmpty() || it.label.lowercase().contains(q) || it.pkg.lowercase().contains(q) }.take(25)
        appsContainer.removeAllViews()
        if (matches.isEmpty()) {
            appsContainer.addView(TextView(this).apply { text = "No matching apps."; setTextColor(theme.muted) })
            return
        }
        for (app in matches) {
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPadding(0, theme.dp(4), 0, theme.dp(4))
            }
            val labelCol = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
            labelCol.addView(TextView(this).apply { text = app.label; textSize = 14.5f; setTextColor(theme.text) })
            labelCol.addView(TextView(this).apply { text = app.pkg; textSize = 11.5f; setTextColor(theme.muted) })
            row.addView(labelCol, LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f))
            row.addView(makeBtn("Open", secondary = true) {
                val (ok, msg) = AppLauncherManager.launchApp(this, app.pkg)
                if (!ok) Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
            })
            appsContainer.addView(row)
        }
    }

    private fun readClipboardText(): String = try {
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
        cm?.primaryClip?.takeIf { it.itemCount > 0 }?.getItemAt(0)?.coerceToText(this)?.toString()?.trim() ?: ""
    } catch (_: Exception) {
        ""
    }

    private fun tryAutoPairNow() {
        val clip = readClipboardText()
        statusText.text = "Checking USB tunnel & clipboard pairing..."
        Thread {
            val freshLink = AgentLink(applicationContext)
            var ok = false
            var msg = ""
            if (clip.isNotEmpty() && (AgentLink.parsePairingConfigJson(clip) != null || AgentLink.PairLink.parse(Uri.parse(clip)) != null)) {
                val res = freshLink.importPairingPayload(clip)
                ok = res.first
                msg = res.second
            }
            if (!ok) {
                if (freshLink.syncUsbPairingNow()) {
                    freshLink.setAutoConnectEnabled(true)
                    ok = true
                    msg = "Auto-paired via USB (${freshLink.activePc()?.hosts?.joinToString(", ") ?: "ready"})."
                } else if (msg.isEmpty()) {
                    msg = "No USB tunnel or PhoneBox pairing JSON found in clipboard."
                }
            }
            runOnUiThread {
                if (isDestroyed) return@runOnUiThread
                if (ok) {
                    RemoteAutoConnectService.sync(applicationContext)
                    RemoteWebSocketClient.reconnectNow()
                }
                Toast.makeText(this, msg, Toast.LENGTH_LONG).show()
                statusText.text = msg
            }
        }.start()
    }

    private fun showWirelessSetupDialog() {
        val existing = link.activePc()
        val box = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(theme.dp(18), theme.dp(10), theme.dp(18), theme.dp(4))
        }
        fun field(hintText: String, initial: String, secret: Boolean = false): EditText = EditText(this).apply {
            hint = hintText
            setText(initial)
            setSingleLine()
            if (secret) inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
        }.also { box.addView(it) }

        val hostIn = field("Tailscale or Wi-Fi IP(s), comma-separated (e.g. 100.x.y.z)", existing?.hosts?.joinToString(", ") ?: "")
        val portIn = field("Wireless Port (default 8766)", (existing?.port ?: 8766).toString())
        val fpIn = field("Laptop Cert SHA-256 Fingerprint (64 hex chars)", existing?.id ?: "")
        val tokIn = field("Bearer Token (from .env / Settings)", existing?.token ?: "", secret = true)
        val relayUrlIn = field("Optional Relay URL (e.g. wss://relay.example.com)", link.relayUrl())
        val relayRoomIn = field("Optional Relay Room (default: laptop name)", link.relayRoom())

        box.addView(makeBtn("Paste Pairing JSON from Clipboard", secondary = true) {
            val parsed = AgentLink.parsePairingConfigJson(readClipboardText())
            if (parsed == null) {
                Toast.makeText(this, "Copy config first from Settings -> Copy Phone Pairing Config.", Toast.LENGTH_LONG).show()
            } else {
                hostIn.setText(parsed.hosts.joinToString(", "))
                portIn.setText(parsed.port.toString())
                fpIn.setText(parsed.fingerprint)
                tokIn.setText(parsed.token)
                relayUrlIn.setText(parsed.relayUrl)
                relayRoomIn.setText(parsed.relayRoom)
                Toast.makeText(this, "Filled pairing config for ${parsed.name}.", Toast.LENGTH_SHORT).show()
            }
        }, 0, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { bottomMargin = theme.dp(8) })

        AlertDialog.Builder(this)
            .setTitle("Wireless & Tailscale Setup")
            .setView(ScrollView(this).apply { addView(box) })
            .setPositiveButton("Save & Connect") { _, _ ->
                val hosts = hostIn.text.toString().split(',').map { it.trim() }.filter { it.isNotEmpty() }
                val port = portIn.text.toString().trim().toIntOrNull()?.coerceIn(1024, 65535) ?: 8766
                val fp = fpIn.text.toString().trim()
                val tok = tokIn.text.toString().trim()
                val relay = relayUrlIn.text.toString().trim()
                val room = relayRoomIn.text.toString().trim()
                if (tok.isEmpty()) {
                    Toast.makeText(this, "Bearer token is required for authentication.", Toast.LENGTH_LONG).show()
                    return@setPositiveButton
                }
                if (hosts.isNotEmpty()) {
                    if (fp.length != 64) {
                        Toast.makeText(this, "Enter the 64-character SHA-256 certificate fingerprint from Settings.", Toast.LENGTH_LONG).show()
                        return@setPositiveButton
                    }
                    link.saveManualPc("Laptop", hosts, port, fp, tok)
                } else if (relay.isNotEmpty()) {
                    link.saveManualPc("Laptop (Relay)", emptyList(), port, "0".repeat(64), tok)
                }
                link.saveRelay(relay, room)
                link.setAutoConnectEnabled(true)
                RemoteAutoConnectService.sync(applicationContext)
                RemoteWebSocketClient.reconnectNow()
                Toast.makeText(this, "Saved wireless settings. Connecting...", Toast.LENGTH_SHORT).show()
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun makeCard() = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        background = theme.roundRect(theme.card, 14, theme.cardStroke)
        setPadding(theme.dp(14), theme.dp(12), theme.dp(14), theme.dp(14))
    }

    private fun cardParams() = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply {
        topMargin = theme.dp(12)
    }

    private fun sectionTitle(title: String) = TextView(this).apply {
        text = title
        textSize = 15.5f
        typeface = Typeface.DEFAULT_BOLD
        setTextColor(theme.text)
        setPadding(0, 0, 0, theme.dp(6))
    }

    private fun makeBtn(label: String, secondary: Boolean = false, onClick: () -> Unit) = Button(this).apply {
        text = label
        isAllCaps = false
        textSize = 13f
        setTextColor(if (secondary) theme.text else 0xFFFFFFFF.toInt())
        background = theme.pressable(theme.roundRect(if (secondary) theme.page else theme.accent, 8, if (secondary) theme.cardStroke else null))
        setPadding(theme.dp(10), theme.dp(6), theme.dp(10), theme.dp(6))
        minHeight = theme.dp(38)
        setOnClickListener { onClick() }
    }

    companion object {
        private const val REQ_MEDIA_PROJECTION = 5042
        private const val REQ_NOTIF_PERM = 5043
    }
}
