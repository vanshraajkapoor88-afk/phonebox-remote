package net.oxog.phonebox.deskpanel

import android.content.Context
import android.content.SharedPreferences
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.Base64
import org.json.JSONObject
import java.io.BufferedReader
import java.io.BufferedWriter
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.InputStreamReader
import java.io.OutputStream
import java.io.OutputStreamWriter
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URI
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

/**
 * Persistent bidirectional TLS / Relay WebSocket client for wireless laptop control,
 * phone app orchestration, accessibility commands, and screen streaming.
 * Includes automatic exponential-backoff reconnect and heartbeat ping/pong.
 */
object RemoteWebSocketClient {

    enum class Status { DISCONNECTED, RECONNECTING, CONNECTED }

    data class ConnectionSnapshot(
        val status: Status,
        val mode: String,
        val host: String,
        val detail: String,
    ) {
        fun toJson(): String = JSONObject()
            .put("status", status.name.lowercase())
            .put("mode", mode)
            .put("host", host)
            .put("detail", detail)
            .toString()
    }

    interface Listener {
        fun onStatusChanged(snapshot: ConnectionSnapshot)
    }

    private val mainHandler by lazy { Handler(Looper.getMainLooper()) }
    private val listeners = CopyOnWriteArraySet<Listener>()
    private val pendingCallbacks = ConcurrentHashMap<String, (JSONObject) -> Unit>()
    private val writeExecutor = Executors.newSingleThreadExecutor()
    private val random = SecureRandom()
    private val started = AtomicBoolean(false)
    private val wakeSignal = Object()
    @Volatile private var connectedEndpointKey: String = ""

    private val pairingPrefsListener = SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
        if (key == "pcs" || key == "active" || key == "relay_url" || key == "relay_room") {
            val ctx = appContext ?: return@OnSharedPreferenceChangeListener
            val nextKey = computeEndpointKey(AgentLink(ctx))
            // Only drop & reconnect when the paired device, token, port, or relay target actually changed;
            // host list refreshes from welcome/hello_ack keep the working socket alive.
            if (snapshot.status != Status.CONNECTED || nextKey != connectedEndpointKey) {
                reconnectNow()
            }
        }
    }

    @Volatile private var appContext: Context? = null
    @Volatile private var link: AgentLink? = null
    @Volatile private var currentSocket: Socket? = null
    @Volatile private var currentOut: OutputStream? = null
    @Volatile private var currentAuthToken: String = ""
    @Volatile private var currentIsRelay: Boolean = false
    @Volatile private var currentIsTailscale: Boolean = false
    @Volatile private var screenFrameBusy = AtomicBoolean(false)

    @Volatile
    var snapshot = ConnectionSnapshot(Status.DISCONNECTED, "", "", "Not paired yet")
        private set

    private fun computeEndpointKey(l: AgentLink): String {
        val pc = l.activePc()
        return "${pc?.id ?: ""}|${pc?.token ?: ""}|${pc?.port ?: 0}|${l.relayUrl()}|${l.relayRoom()}"
    }

    @Suppress("DEPRECATION")
    fun isPhoneVpnActive(context: Context): Boolean = runCatching {
        val cm = context.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return@runCatching true
        cm.allNetworks.any { net ->
            cm.getNetworkCapabilities(net)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true
        }
    }.getOrDefault(true)

    fun init(context: Context) {
        val ctx = context.applicationContext
        appContext = ctx
        if (link == null) link = AgentLink(ctx)
        if (started.compareAndSet(false, true)) {
            ctx.getSharedPreferences(AgentLink.PAIRING_PREFS, Context.MODE_PRIVATE)
                .registerOnSharedPreferenceChangeListener(pairingPrefsListener)
            registerNetworkCallback(ctx)
            Thread({ connectionLoop() }, "phonebox-remote-ws").apply { isDaemon = true }.start()
        }
    }

    private fun registerNetworkCallback(ctx: Context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.N) return
        runCatching {
            val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager ?: return
            cm.registerDefaultNetworkCallback(object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) {
                    if (snapshot.status != Status.CONNECTED) {
                        synchronized(wakeSignal) { wakeSignal.notifyAll() }
                    }
                }
                override fun onLost(network: Network) {
                    if (snapshot.status == Status.CONNECTED) {
                        runCatching { currentSocket?.close() }
                    }
                    synchronized(wakeSignal) { wakeSignal.notifyAll() }
                }
            })
        }
    }

    fun addListener(listener: Listener) {
        listeners.add(listener)
        listener.onStatusChanged(snapshot)
    }

    fun removeListener(listener: Listener) {
        listeners.remove(listener)
    }

    fun reconnectNow() {
        val ctx = appContext ?: return
        init(ctx)
        runCatching { currentSocket?.close() }
        synchronized(wakeSignal) { wakeSignal.notifyAll() }
    }

    private fun failPendingCallback(id: String, reason: String) {
        val cb = pendingCallbacks.remove(id) ?: return
        mainHandler.post {
            cb(JSONObject().put("ok", false).put("status", "offline").put("error", reason).put("output", reason))
        }
    }

    private fun failAllPendingCallbacks(reason: String) {
        for (id in pendingCallbacks.keys().toList()) {
            failPendingCallback(id, reason)
        }
    }

    private fun sendRpc(type: String, extra: JSONObject?, onResult: (JSONObject) -> Unit) {
        val id = UUID.randomUUID().toString().take(8)
        pendingCallbacks[id] = onResult
        val msg = (extra ?: JSONObject())
            .put("type", type)
            .put("id", id)
        mainHandler.postDelayed({
            if (pendingCallbacks.containsKey(id)) {
                failPendingCallback(id, "Request timed out.")
            }
        }, 8500L)
        sendJson(msg) { err ->
            failPendingCallback(id, err)
        }
    }

    fun sendExec(command: String, onResult: (JSONObject) -> Unit) =
        sendRpc("exec", JSONObject().put("command", command), onResult)

    fun sendConfirm(confirmId: String, approved: Boolean, onResult: (JSONObject) -> Unit) =
        sendRpc("confirm", JSONObject().put("confirmId", confirmId).put("approved", approved), onResult)

    fun sendAiStatus(onResult: (JSONObject) -> Unit) =
        sendRpc("ai_status", null, onResult)

    fun sendAiAsk(
        target: String,
        prompt: String,
        allowWrite: Boolean = false,
        model: String? = null,
        conversationId: String? = null,
        newChat: Boolean = false,
        onResult: (JSONObject) -> Unit
    ) {
        val body = JSONObject()
            .put("target", target)
            .put("prompt", prompt)
            .put("allowWrite", allowWrite)
            .put("newChat", newChat)
        if (!model.isNullOrBlank()) body.put("model", model.trim())
        if (!conversationId.isNullOrBlank()) body.put("conversationId", conversationId.trim())
        sendRpc("ai_ask", body, onResult)
    }

    fun sendAiConfirm(confirmId: String, approved: Boolean, onResult: (JSONObject) -> Unit) =
        sendRpc("ai_confirm", JSONObject().put("confirmId", confirmId).put("approved", approved), onResult)

    fun sendPcScreen(
        maxWidth: Int = 1024,
        zoom: Boolean = false,
        zoomFactor: Double = 2.5,
        quality: Int? = null,
        onResult: (JSONObject) -> Unit
    ) {
        val body = JSONObject()
            .put("maxWidth", maxWidth)
            .put("zoom", zoom)
            .put("zoomFactor", zoomFactor)
        if (quality != null) body.put("quality", quality)
        sendRpc("pc_screen", body, onResult)
    }

    fun sendPcInput(
        action: String,
        nx: Double = 0.5,
        ny: Double = 0.5,
        delta: Int = -240,
        text: String? = null,
        key: String? = null,
        dx: Int = 0,
        dy: Int = 0,
        onResult: (JSONObject) -> Unit
    ) {
        val body = JSONObject()
            .put("action", action)
            .put("nx", nx)
            .put("ny", ny)
            .put("delta", delta)
            .put("dx", dx)
            .put("dy", dy)
        if (text != null) body.put("text", text)
        if (key != null) body.put("key", key)
        sendRpc("pc_input", body, onResult)
    }

    fun sendKeepAwake(enabled: Boolean?, onResult: (JSONObject) -> Unit) {
        val body = JSONObject()
        if (enabled != null) body.put("enabled", enabled)
        sendRpc("keep_awake", body, onResult)
    }

    fun sendScreenFrame(jpegBase64: String, width: Int, height: Int, ts: Long) {
        if (snapshot.status != Status.CONNECTED) return
        if (!screenFrameBusy.compareAndSet(false, true)) return
        val msg = JSONObject()
            .put("type", "screen_frame")
            .put("jpegBase64", jpegBase64)
            .put("width", width)
            .put("height", height)
            .put("ts", ts)
            .put("streaming", true)
        writeExecutor.execute {
            try {
                writeFrameText(attachEnvelope(msg))
            } catch (_: Exception) {
            } finally {
                screenFrameBusy.set(false)
            }
        }
    }

    private fun attachEnvelope(obj: JSONObject): String {
        val l = link
        if (l != null) {
            obj.put("deviceId", l.getDeviceId())
            obj.put("model", l.getDeviceModel())
        }
        appContext?.let { ctx ->
            obj.put("accessibility", PhoneAccessibilityService.isEnabled(ctx))
            obj.put("streaming", PhoneScreenStreamService.isStreaming)
        }
        if (currentIsRelay && currentAuthToken.isNotEmpty()) {
            obj.put("authToken", currentAuthToken)
        }
        return obj.toString()
    }

    private fun sendJson(obj: JSONObject, onError: ((String) -> Unit)? = null) {
        if (snapshot.status != Status.CONNECTED || currentOut == null) {
            onError?.invoke("Not connected to laptop. Check Tailscale/Wi-Fi or wireless settings.")
            return
        }
        writeExecutor.execute {
            try {
                writeFrameText(attachEnvelope(obj))
            } catch (e: Exception) {
                onError?.invoke("Send failed: ${e.message}")
                runCatching { currentSocket?.close() }
            }
        }
    }

    private fun updateStatus(status: Status, mode: String, host: String, detail: String) {
        val next = ConnectionSnapshot(status, mode, host, detail)
        snapshot = next
        mainHandler.post {
            for (l in listeners) l.onStatusChanged(next)
        }
    }

    private fun connectionLoop() {
        var backoffMs = 1500L
        while (true) {
            val ctx = appContext ?: break
            val l = AgentLink(ctx)
            link = l
            val pc = l.activePc()
            val relayUrl = l.relayUrl()
            val relayRoom = l.relayRoom().ifBlank { pc?.name ?: "default" }

            if (pc == null && relayUrl.isBlank()) {
                if (UsbKey.pin(ctx) != null && l.syncUsbPairingNow()) {
                    l.setAutoConnectEnabled(true)
                    continue
                }
                updateStatus(Status.DISCONNECTED, "", "", "Not paired yet — plug USB or tap Auto-Pair")
                waitForWake(5000L)
                continue
            }

            var connectedOnce = false
            if (pc != null && pc.hosts.isNotEmpty()) {
                val orderedHosts = AgentLink.orderHostsWithLanReachability(pc.hosts, pc.port)
                for (host in orderedHosts) {
                    val mode = classifyHost(host)
                    updateStatus(Status.RECONNECTING, mode, host, "Connecting to $host:${pc.port}...")
                    try {
                        connectDirect(ctx, l, pc, host, mode)
                        connectedOnce = true
                        backoffMs = 1500L
                        break
                    } catch (_: Exception) {
                        // try next address
                    }
                }
            }

            if (!connectedOnce && relayUrl.isNotBlank() && pc != null) {
                updateStatus(Status.RECONNECTING, "Relay", relayUrl, "Connecting via relay...")
                try {
                    connectRelay(ctx, l, relayUrl, relayRoom, pc.token)
                    connectedOnce = true
                    backoffMs = 1500L
                } catch (_: Exception) {
                }
            }

            if (!connectedOnce) {
                // If direct/relay failed and USB tunnel is present, automatically refresh hosts/token from USB.
                if (UsbKey.pin(ctx) != null && l.syncUsbPairingNow()) {
                    backoffMs = 1500L
                    continue
                }
                val targetDesc = pc?.hosts?.firstOrNull() ?: relayUrl
                val vpnNote = if (pc?.hosts?.any { AgentLink.isTailscaleHost(it) } == true && !isPhoneVpnActive(ctx)) {
                    " · Tailscale VPN OFF on phone"
                } else ""
                updateStatus(Status.RECONNECTING, "", targetDesc, "Waiting to reconnect (${backoffMs / 1000}s)$vpnNote...")
                waitForWake(backoffMs)
                backoffMs = (backoffMs * 2).coerceAtMost(15_000L)
            } else {
                waitForWake(1000L)
            }
        }
    }

    private fun waitForWake(ms: Long) {
        synchronized(wakeSignal) {
            try { wakeSignal.wait(ms) } catch (_: InterruptedException) {}
        }
    }

    private fun connectDirect(ctx: Context, l: AgentLink, pc: AgentLink.Pc, host: String, mode: String) {
        val factory = l.getPinnedFactory(pc.id)
        val raw = factory.createSocket()
        try {
            raw.tcpNoDelay = true
            raw.connect(InetSocketAddress(host, pc.port), 3500)
            val ssl = raw as SSLSocket
            ssl.soTimeout = 5000
            ssl.startHandshake()

            val secKey = performUpgrade(ssl, "$host:${pc.port}", "/api/remote", pc.token, l)
            ssl.soTimeout = 35_000
            runSession(ctx, ssl, mode, host, pc.token, isRelay = false, secKey = secKey)
        } finally {
            runCatching { raw.close() }
        }
    }

    private fun connectRelay(ctx: Context, l: AgentLink, relayUrl: String, room: String, token: String) {
        val uri = URI(relayUrl.trim())
        val isTls = uri.scheme.equals("wss", ignoreCase = true) || uri.scheme.equals("https", ignoreCase = true)
        val port = if (uri.port > 0) uri.port else if (isTls) 443 else 80
        val sep = if ((uri.rawQuery ?: "").isNotEmpty()) "&" else "?"
        val basePath = if (uri.rawPath.isNullOrEmpty()) "/" else uri.rawPath
        val path = "$basePath${if (uri.rawQuery != null) "?${uri.rawQuery}" else ""}${sep}role=phone&room=${android.net.Uri.encode(room)}"

        val sock = if (isTls) {
            (SSLSocketFactory.getDefault() as SSLSocketFactory).createSocket()
        } else {
            Socket()
        }
        try {
            sock.tcpNoDelay = true
            sock.connect(InetSocketAddress(uri.host, port), 5000)
            sock.soTimeout = 6000
            if (sock is SSLSocket) sock.startHandshake()
            performUpgrade(sock, uri.host + if (uri.port > 0) ":${uri.port}" else "", path, token, l)
            sock.soTimeout = 35_000
            runSession(ctx, sock, "Relay", uri.host, token, isRelay = true, secKey = "")
        } finally {
            runCatching { sock.close() }
        }
    }

    private fun performUpgrade(sock: Socket, hostHeader: String, path: String, token: String, l: AgentLink): String {
        val nonce = ByteArray(16).also { random.nextBytes(it) }
        val secKey = Base64.encodeToString(nonce, Base64.NO_WRAP)
        val expectedAccept = Base64.encodeToString(
            MessageDigest.getInstance("SHA-1")
                .digest((secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray(Charsets.US_ASCII)),
            Base64.NO_WRAP
        )

        val writer = BufferedWriter(OutputStreamWriter(sock.outputStream, Charsets.US_ASCII))
        writer.write("GET $path HTTP/1.1\r\n")
        writer.write("Host: $hostHeader\r\n")
        writer.write("Upgrade: websocket\r\n")
        writer.write("Connection: Upgrade\r\n")
        writer.write("Sec-WebSocket-Key: $secKey\r\n")
        writer.write("Sec-WebSocket-Version: 13\r\n")
        writer.write("Authorization: Bearer $token\r\n")
        writer.write("X-PhoneBox-Device: ${l.getDeviceId()}\r\n")
        writer.write("X-PhoneBox-Model: ${l.getDeviceModel()}\r\n\r\n")
        writer.flush()

        val reader = BufferedReader(InputStreamReader(sock.inputStream, Charsets.US_ASCII))
        val statusLine = reader.readLine() ?: throw IOException("No WebSocket handshake response")
        if (!statusLine.contains("101")) throw IOException("WebSocket rejected: $statusLine")
        var hasAccept = false
        while (true) {
            val line = reader.readLine() ?: break
            if (line.isEmpty()) break
            if (line.startsWith("Sec-WebSocket-Accept:", ignoreCase = true) && line.substringAfter(':').trim() == expectedAccept) {
                hasAccept = true
            }
        }
        if (!hasAccept) throw IOException("Invalid Sec-WebSocket-Accept")
        return secKey
    }

    private fun runSession(ctx: Context, sock: Socket, mode: String, host: String, token: String, isRelay: Boolean, secKey: String) {
        currentSocket = sock
        currentOut = sock.outputStream
        currentAuthToken = token
        currentIsRelay = isRelay
        currentIsTailscale = (mode == "Tailscale")
        connectedEndpointKey = link?.let { computeEndpointKey(it) } ?: ""
        updateStatus(Status.CONNECTED, mode, host, "Connected via $mode ($host)")

        // Send lightweight hello immediately so hello_ack arrives before bulky app metadata over Tailscale
        sendJson(JSONObject().put("type", "hello"))
        writeExecutor.execute {
            runCatching {
                val appsMsg = JSONObject()
                    .put("type", "phone_apps")
                    .put("apps", AppLauncherManager.listAsJson(ctx))
                sendJson(appsMsg)
            }
        }

        val pingThread = Thread({
            while (currentSocket === sock && !sock.isClosed) {
                try {
                    Thread.sleep(15_000L)
                    if (currentSocket !== sock || sock.isClosed) break
                    sendJson(JSONObject().put("type", "ping").put("ts", System.currentTimeMillis()))
                } catch (_: InterruptedException) {
                    break
                } catch (_: Exception) {
                    break
                }
            }
        }, "phonebox-ws-ping").apply { isDaemon = true }
        pingThread.start()

        try {
            val dis = DataInputStream(sock.inputStream)
            val textBuf = ByteArrayOutputStream()
            while (!sock.isClosed) {
                val b0 = dis.readUnsignedByte()
                val b1 = dis.readUnsignedByte()
                val fin = (b0 and 0x80) != 0
                val opcode = b0 and 0x0F
                val masked = (b1 and 0x80) != 0
                var len = (b1 and 0x7F).toLong()
                if (len == 126L) len = dis.readUnsignedShort().toLong()
                else if (len == 127L) len = dis.readLong()
                if (len < 0 || len > 2 * 1024 * 1024) throw IOException("Frame too large")

                val maskKey = if (masked) ByteArray(4).also { dis.readFully(it) } else null
                val payload = ByteArray(len.toInt())
                dis.readFully(payload)
                if (maskKey != null) {
                    for (i in payload.indices) payload[i] = (payload[i].toInt() xor maskKey[i % 4].toInt()).toByte()
                }

                when (opcode) {
                    0x8 -> break // Close
                    0x9 -> writeExecutor.execute { runCatching { writeRawFrame(0x8A, payload) } } // Ping -> Pong
                    0xA -> {} // Pong
                    0x1, 0x0 -> {
                        textBuf.write(payload)
                        if (fin) {
                            val text = textBuf.toString(Charsets.UTF_8.name())
                            textBuf.reset()
                            handleIncomingText(ctx, text)
                        }
                    }
                }
            }
        } finally {
            pingThread.interrupt()
            failAllPendingCallbacks("Connection lost, reconnecting...")
            if (currentSocket === sock) {
                currentSocket = null
                currentOut = null
                currentIsRelay = false
                currentIsTailscale = false
                updateStatus(Status.RECONNECTING, mode, host, "Connection lost, reconnecting...")
            }
        }
    }

    private fun handleIncomingText(ctx: Context, jsonText: String) {
        val obj = runCatching { JSONObject(jsonText) }.getOrNull() ?: return
        when (obj.optString("type")) {
            "welcome", "hello_ack" -> {
                val fresh = ArrayList<String>()
                obj.optJSONArray("tailscaleIps")?.let { arr ->
                    for (i in 0 until arr.length()) fresh.add(arr.optString(i, ""))
                }
                obj.optJSONArray("hosts")?.let { arr ->
                    for (i in 0 until arr.length()) fresh.add(arr.optString(i, ""))
                }
                if (fresh.isNotEmpty()) {
                    link?.mergeKnownHosts(fresh)
                }
            }
            "exec_result", "ai_result", "ai_status_result", "pc_screen_result", "pc_input_result", "keep_awake_result" -> {
                val id = obj.optString("id")
                val cb = pendingCallbacks.remove(id) ?: return
                mainHandler.post { cb(obj) }
            }
            "phone_cmd" -> {
                val id = obj.optString("id")
                val action = obj.optString("action")
                val (ok, output) = executePhoneAction(ctx, action, obj)
                sendJson(
                    JSONObject()
                        .put("type", "phone_action_result")
                        .put("id", id)
                        .put("ok", ok)
                        .put("output", output)
                )
            }
        }
    }

    private fun executePhoneAction(ctx: Context, action: String, obj: JSONObject): Pair<Boolean, String> = when (action) {
        "list_apps" -> {
            val apps = AppLauncherManager.listAsJson(ctx)
            sendJson(JSONObject().put("type", "phone_apps").put("apps", apps))
            true to "Sent ${apps.length()} installed apps."
        }
        "launch_app" -> AppLauncherManager.launchApp(ctx, obj.optString("packageName"))
        "read_screen" -> PhoneAccessibilityService.instance?.readScreenText()
            ?: (false to "AccessibilityService is off. Enable PhoneBox in Android Settings > Accessibility.")
        "tap" -> PhoneAccessibilityService.instance?.performTap(
            obj.optDouble("x", 500.0).toFloat(),
            obj.optDouble("y", 500.0).toFloat()
        ) ?: (false to "AccessibilityService is off.")
        "swipe" -> PhoneAccessibilityService.instance?.performSwipe(
            obj.optDouble("x", 500.0).toFloat(),
            obj.optDouble("y", 1400.0).toFloat(),
            obj.optDouble("x2", 500.0).toFloat(),
            obj.optDouble("y2", 500.0).toFloat(),
            obj.optLong("durationMs", 300L)
        ) ?: (false to "AccessibilityService is off.")
        "stop_stream" -> {
            PhoneScreenStreamService.stop(ctx)
            true to "Phone screen stream stopped."
        }
        "start_stream" -> {
            if (PhoneScreenStreamService.isStreaming) {
                true to "Phone screen stream is already active."
            } else {
                false to "Tap 'Start Screen Stream' in PhoneBox Remote Control on the phone to grant Android screen capture consent."
            }
        }
        else -> false to "Unknown phone action: $action"
    }

    @Synchronized
    private fun writeFrameText(text: String) {
        val payload = text.toByteArray(Charsets.UTF_8)
        val maxChunk = 760
        if (!currentIsTailscale || payload.size <= maxChunk) {
            writeRawFrame(0x81, payload)
            return
        }
        // Carrier IPv6 CLAT + Tailscale tun drops packets >= 1228 bytes; split into <= 760-byte RFC 6455 fragments.
        var offset = 0
        var first = true
        while (offset < payload.size) {
            val end = minOf(offset + maxChunk, payload.size)
            val isLast = end >= payload.size
            val opcode = when {
                first && isLast -> 0x81
                first -> 0x01
                isLast -> 0x80
                else -> 0x00
            }
            writeRawFrame(opcode, payload.copyOfRange(offset, end))
            first = false
            offset = end
            if (!isLast) {
                runCatching { Thread.sleep(4L) }
            }
        }
    }

    @Synchronized
    private fun writeRawFrame(headerByte: Int, payload: ByteArray) {
        val out = currentOut ?: throw IOException("Socket not open")
        val mask = ByteArray(4).also { random.nextBytes(it) }
        val header = ByteArrayOutputStream()
        header.write(headerByte)
        val len = payload.size
        when {
            len <= 125 -> header.write(0x80 or len)
            len <= 65535 -> {
                header.write(0x80 or 126)
                header.write((len ushr 8) and 0xFF)
                header.write(len and 0xFF)
            }
            else -> {
                header.write(0x80 or 127)
                val l = len.toLong()
                for (shift in 56 downTo 0 step 8) header.write(((l ushr shift) and 0xFF).toInt())
            }
        }
        header.write(mask)
        val maskedPayload = ByteArray(len)
        for (i in 0 until len) maskedPayload[i] = (payload[i].toInt() xor mask[i % 4].toInt()).toByte()
        out.write(header.toByteArray())
        out.write(maskedPayload)
        out.flush()
    }

    internal fun prioritizeTailscale(hosts: List<String>): List<String> =
        AgentLink.prioritizeTailscale(hosts)

    internal fun classifyHost(host: String): String =
        if (AgentLink.isTailscaleHost(host)) "Tailscale" else "Wi-Fi"
}
