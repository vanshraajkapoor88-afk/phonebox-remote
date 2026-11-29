using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

public sealed record RemoteClientSession(
    string SessionId,
    string DeviceId,
    string Model,
    string Route,
    string RemoteIp,
    long ConnectedAtMs,
    long LastSeenMs,
    bool AccessibilityEnabled,
    bool ScreenStreaming);

public sealed record PhoneScreenFrame(byte[] JpegBytes, int Width, int Height, long TimestampMs, string DeviceId);

/// <summary>
/// Manages authenticated bidirectional WebSocket sessions (<c>/api/remote</c>) over TLS (Tailscale or Wi-Fi)
/// as well as messages forwarded via the optional outward relay.
/// </summary>
public sealed class RemoteSocketHandler(
    ConfigStore cfg,
    RemoteCommandService commands,
    RemoteAuditLogger audit,
    ILogger<RemoteSocketHandler> log,
    RemoteAiService? ai = null,
    RemoteDesktopService? desktop = null,
    KeepAwakeService? keepAwake = null)
{
    private sealed class ConnectedClient
    {
        public required string SessionId { get; init; }
        public required string DeviceId { get; set; }
        public required string Model { get; set; }
        public required string Route { get; set; }
        public required string RemoteIp { get; init; }
        public long ConnectedAtMs { get; init; }
        public long LastSeenMs { get; set; }
        public bool AccessibilityEnabled { get; set; }
        public bool ScreenStreaming { get; set; }
        public required Func<string, CancellationToken, Task> SendAsync { get; init; }
    }

    private readonly ConcurrentDictionary<string, ConnectedClient> _clients = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pendingPhoneCmds = new();
    private readonly Lock _phoneDataLock = new();
    private JsonArray _lastPhoneApps = [];
    private PhoneScreenFrame? _lastScreenFrame;

    public event Action? StateChanged;

    public bool HasConnectedClient => !_clients.IsEmpty;

    public IReadOnlyList<RemoteClientSession> ActiveClients() =>
        _clients.Values
            .OrderByDescending(c => c.LastSeenMs)
            .Select(c => new RemoteClientSession(
                c.SessionId, c.DeviceId, c.Model, c.Route, c.RemoteIp,
                c.ConnectedAtMs, c.LastSeenMs, c.AccessibilityEnabled, c.ScreenStreaming))
            .ToList();

    public JsonArray LastPhoneApps()
    {
        lock (_phoneDataLock) return (JsonArray)_lastPhoneApps.DeepClone();
    }

    public PhoneScreenFrame? LastScreenFrame()
    {
        lock (_phoneDataLock) return _lastScreenFrame;
    }

    public async Task HandleWebSocketEndpointAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var remoteIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var route = ClassifyRoute(ctx.Connection.RemoteIpAddress);
        var deviceId = SanitizeHeader(ctx.Request.Headers["X-PhoneBox-Device"].ToString(), "phone");
        var model = SanitizeHeader(ctx.Request.Headers["X-PhoneBox-Model"].ToString(), "Android");

        if (!AuthorizeToken(ctx.Request.Headers.Authorization.ToString(), out var authReason))
        {
            audit.Record(route, remoteIp, deviceId, "ws_connect", authReason, "UNAUTHENTICATED");
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var sessionId = Guid.NewGuid().ToString("N")[..12];
        var sendLock = new SemaphoreSlim(1, 1);

        async Task SendTextAsync(string text, CancellationToken ct)
        {
            await sendLock.WaitAsync(ct);
            try
            {
                await SendChunkedWebSocketTextAsync(ws, text, route, ct);
            }
            finally { sendLock.Release(); }
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var client = new ConnectedClient
        {
            SessionId = sessionId,
            DeviceId = deviceId,
            Model = model,
            Route = route,
            RemoteIp = remoteIp,
            ConnectedAtMs = now,
            LastSeenMs = now,
            SendAsync = SendTextAsync,
        };
        _clients[sessionId] = client;
        audit.Record(route, remoteIp, deviceId, "ws_connect", $"Model={model}", "CONNECTED");
        StateChanged?.Invoke();
        log.LogInformation("Remote WebSocket connected: {Device} ({Model}) via {Route} ({Ip})", deviceId, model, route, remoteIp);

        try
        {
            await SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "welcome",
                host = Environment.MachineName,
                version = AppPaths.Version,
                route,
                tailscaleIps = Lan.TailscaleAddresses(),
                hosts = Lan.Addresses(),
            }), ctx.RequestAborted);

            await ReceiveLoopAsync(ws, client, ctx.RequestAborted);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex) { log.LogDebug("Remote WebSocket error ({Device}): {Msg}", client.DeviceId, ex.Message); }
        finally
        {
            _clients.TryRemove(sessionId, out _);
            audit.Record(route, remoteIp, client.DeviceId, "ws_disconnect", $"Session={sessionId}", "DISCONNECTED");
            StateChanged?.Invoke();
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            }
        }
    }

    /// <summary>Handles an authenticated relay session message or WebSocket frame uniformly.</summary>
    public async Task ProcessMessageAsync(
        string jsonText,
        string route,
        string sourceIp,
        string fallbackDeviceId,
        Func<string, CancellationToken, Task> sendTextAsync,
        CancellationToken ct,
        string? knownSessionId = null)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(jsonText); }
        catch { return; }
        if (node is not JsonObject obj) return;

        var type = obj["type"]?.GetValue<string>() ?? "";
        var deviceId = obj["deviceId"]?.GetValue<string>() is { Length: > 0 } d ? d : fallbackDeviceId;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (knownSessionId is not null && _clients.TryGetValue(knownSessionId, out var c))
        {
            c.LastSeenMs = now;
            if (obj["deviceId"]?.GetValue<string>() is { Length: > 0 } dev) c.DeviceId = dev;
            if (obj["model"]?.GetValue<string>() is { Length: > 0 } mdl) c.Model = mdl;
            if (obj["accessibility"]?.GetValue<bool?>() is { } acc) c.AccessibilityEnabled = acc;
            if (obj["streaming"]?.GetValue<bool?>() is { } str) c.ScreenStreaming = str;
        }

        switch (type)
        {
            case "ping":
                await sendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "pong",
                    ts = obj["ts"]?.GetValue<long?>() ?? now,
                    route,
                    host = Environment.MachineName,
                }), ct);
                break;

            case "hello":
                if (obj["apps"] is JsonArray appsArr)
                    lock (_phoneDataLock) _lastPhoneApps = (JsonArray)appsArr.DeepClone();
                StateChanged?.Invoke();
                await sendTextAsync(JsonSerializer.Serialize(new
                {
                    type = "hello_ack",
                    host = Environment.MachineName,
                    route,
                    version = AppPaths.Version,
                    tailscaleIps = Lan.TailscaleAddresses(),
                    hosts = Lan.Addresses(),
                }), ct);
                break;

            case "exec":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    var command = obj["command"]?.GetValue<string>() ?? "";
                    var res = await commands.ExecuteAsync(command, route, sourceIp, deviceId, ct);
                    await sendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "exec_result",
                        id = reqId,
                        ok = res.Ok,
                        status = res.Status,
                        output = res.Output,
                        confirmId = res.ConfirmId,
                        warning = res.Warning,
                        durationMs = res.DurationMs,
                    }), ct);
                    break;
                }

            case "confirm":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    var confirmId = obj["confirmId"]?.GetValue<string>() ?? "";
                    var approved = obj["approved"]?.GetValue<bool>() == true;
                    var res = await commands.ConfirmAsync(confirmId, approved, route, sourceIp, deviceId, ct);
                    await sendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "exec_result",
                        id = reqId,
                        ok = res.Ok,
                        status = res.Status,
                        output = res.Output,
                        durationMs = res.DurationMs,
                    }), ct);
                    break;
                }

            case "phone_apps":
                if (obj["apps"] is JsonArray arr)
                    lock (_phoneDataLock) _lastPhoneApps = (JsonArray)arr.DeepClone();
                break;

            case "screen_frame":
                {
                    var b64 = obj["jpegBase64"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(b64) && b64.Length <= 1_400_000)
                    {
                        try
                        {
                            var bytes = Convert.FromBase64String(b64);
                            var w = obj["width"]?.GetValue<int?>() ?? 0;
                            var h = obj["height"]?.GetValue<int?>() ?? 0;
                            lock (_phoneDataLock) _lastScreenFrame = new PhoneScreenFrame(bytes, w, h, now, deviceId);
                        }
                        catch { }
                    }
                    break;
                }

            case "phone_action_result":
                {
                    var reqId = obj["id"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(reqId) && _pendingPhoneCmds.TryRemove(reqId, out var tcs))
                        tcs.TrySetResult((JsonObject)obj.DeepClone());
                    break;
                }

            case "ai_status":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    var snap = ai is not null
                        ? await ai.BuildStatusSnapshotAsync(ct)
                        : new JsonObject { ["enabled"] = false, ["error"] = "AI bridge unavailable." };
                    snap["type"] = "ai_status_result";
                    snap["id"] = reqId;
                    snap["ok"] = true;
                    snap["keepAwake"] = keepAwake?.IsDesired() ?? false;
                    await sendTextAsync(snap.ToJsonString(), ct);
                    break;
                }

            case "ai_ask":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    if (ai is null)
                    {
                        await sendTextAsync(JsonSerializer.Serialize(new { type = "ai_result", id = reqId, ok = false, status = "error", output = "AI service unavailable." }), ct);
                        break;
                    }
                    var target = obj["target"]?.GetValue<string>() ?? "antigravity";
                    var prompt = obj["prompt"]?.GetValue<string>() ?? "";
                    var model = obj["model"]?.GetValue<string>();
                    var reqWrite = obj["allowWrite"]?.GetValue<bool?>() == true;
                    var convId = obj["conversationId"]?.GetValue<string>();
                    var newChat = obj["newChat"]?.GetValue<bool?>() == true;
                    var res = await ai.AskAsync(target, prompt, model, reqWrite, route, sourceIp, deviceId, ct, convId, newChat);
                    await sendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "ai_result",
                        id = reqId,
                        ok = res.Ok,
                        status = res.Status,
                        target = res.Target,
                        output = res.Output,
                        confirmId = res.ConfirmId,
                        warning = res.Warning,
                        readOnly = res.ReadOnly,
                        conversationId = res.ConversationId,
                        durationMs = res.DurationMs,
                    }), ct);
                    break;
                }

            case "ai_confirm":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    if (ai is null)
                    {
                        await sendTextAsync(JsonSerializer.Serialize(new { type = "ai_result", id = reqId, ok = false, status = "error", output = "AI service unavailable." }), ct);
                        break;
                    }
                    var confirmId = obj["confirmId"]?.GetValue<string>() ?? "";
                    var approved = obj["approved"]?.GetValue<bool>() == true;
                    var res = await ai.ConfirmWriteAsync(confirmId, approved, route, sourceIp, deviceId, ct);
                    await sendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "ai_result",
                        id = reqId,
                        ok = res.Ok,
                        status = res.Status,
                        target = res.Target,
                        output = res.Output,
                        readOnly = res.ReadOnly,
                        conversationId = res.ConversationId,
                        durationMs = res.DurationMs,
                    }), ct);
                    break;
                }

            case "pc_screen":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    if (desktop is null)
                    {
                        await sendTextAsync(JsonSerializer.Serialize(new { type = "pc_screen_result", id = reqId, ok = false, error = "Desktop capture service unavailable." }), ct);
                        break;
                    }
                    var maxW = obj["maxWidth"]?.GetValue<int?>() ?? (string.Equals(route, "Tailscale", StringComparison.OrdinalIgnoreCase) ? 560 : 800);
                    var zoom = obj["zoom"]?.GetValue<bool?>() == true;
                    var zoomFactor = obj["zoomFactor"]?.GetValue<double?>() ?? 2.5;
                    var defaultQ = string.Equals(route, "Tailscale", StringComparison.OrdinalIgnoreCase) ? (zoom ? 48L : 40L) : (zoom ? 60L : 52L);
                    var quality = Math.Clamp(obj["quality"]?.GetValue<long?>() ?? defaultQ, 28L, 80L);
                    var frame = desktop.CaptureScreenJpeg(maxW, quality, zoom, zoomFactor);
                    await sendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "pc_screen_result",
                        id = reqId,
                        ok = frame.Ok,
                        jpegBase64 = frame.Ok ? Convert.ToBase64String(frame.JpegBytes) : "",
                        width = frame.Width,
                        height = frame.Height,
                        desktopW = frame.DesktopWidth,
                        desktopH = frame.DesktopHeight,
                        cursorNx = frame.CursorNx,
                        cursorNy = frame.CursorNy,
                        viewLeft = frame.ViewLeftNorm,
                        viewTop = frame.ViewTopNorm,
                        viewWidth = frame.ViewWidthNorm,
                        viewHeight = frame.ViewHeightNorm,
                        error = frame.Error,
                        keepAwake = keepAwake?.IsDesired() ?? false,
                    }), ct);
                    break;
                }

            case "pc_input":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    if (desktop is null)
                    {
                        await sendTextAsync(JsonSerializer.Serialize(new { type = "pc_input_result", id = reqId, ok = false, output = "Desktop input service unavailable." }), ct);
                        break;
                    }
                    var act = obj["action"]?.GetValue<string>() ?? "";
                    var nx = obj["nx"]?.GetValue<double?>() ?? 0.5;
                    var ny = obj["ny"]?.GetValue<double?>() ?? 0.5;
                    var dx = obj["dx"]?.GetValue<int?>() ?? 0;
                    var dy = obj["dy"]?.GetValue<int?>() ?? 0;
                    var delta = obj["delta"]?.GetValue<int?>() ?? -240;
                    var txt = obj["text"]?.GetValue<string>();
                    var keySpec = obj["key"]?.GetValue<string>();
                    var res = desktop.ExecuteInput(act, nx, ny, delta, txt, keySpec, route, sourceIp, deviceId, dx, dy);
                    await sendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "pc_input_result",
                        id = reqId,
                        ok = res.Ok,
                        output = res.Output,
                        durationMs = res.DurationMs,
                    }), ct);
                    break;
                }

            case "keep_awake":
                {
                    var reqId = obj["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..8];
                    var desired = obj["enabled"]?.GetValue<bool?>();
                    var active = keepAwake is not null && (desired is { } v ? keepAwake.SetRuntimeOverride(v) : keepAwake.IsDesired());
                    if (desired is not null)
                        audit.Record(route, sourceIp, deviceId, "keep_awake", desired.Value ? "on" : "off", "OK");
                    await sendTextAsync(JsonSerializer.Serialize(new
                    {
                        type = "keep_awake_result",
                        id = reqId,
                        ok = true,
                        keepAwake = active,
                        output = active ? "Vacation Keep-Awake enabled (laptop stays awake on AC)." : "Vacation Keep-Awake disabled.",
                    }), ct);
                    break;
                }
        }
    }

    public void RegisterVirtualClient(string sessionId, string deviceId, string model, string route, string remoteIp, Func<string, CancellationToken, Task> sendAsync)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _clients[sessionId] = new ConnectedClient
        {
            SessionId = sessionId,
            DeviceId = deviceId,
            Model = model,
            Route = route,
            RemoteIp = remoteIp,
            ConnectedAtMs = now,
            LastSeenMs = now,
            SendAsync = sendAsync,
        };
        StateChanged?.Invoke();
    }

    public void UnregisterVirtualClient(string sessionId)
    {
        if (_clients.TryRemove(sessionId, out _)) StateChanged?.Invoke();
    }

    public async Task<JsonObject> SendPhoneActionAsync(string action, JsonObject? args, CancellationToken ct)
    {
        var client = _clients.Values.OrderByDescending(c => c.LastSeenMs).FirstOrDefault();
        if (client is null)
            return new JsonObject { ["ok"] = false, ["error"] = "No remote phone is currently connected over WebSocket/Relay." };

        var id = Guid.NewGuid().ToString("N")[..10];
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPhoneCmds[id] = tcs;

        var payload = new JsonObject
        {
            ["type"] = "phone_cmd",
            ["id"] = id,
            ["action"] = action,
        };
        if (args is not null)
        {
            foreach (var kv in args)
                payload[kv.Key] = kv.Value?.DeepClone();
        }

        try
        {
            await client.SendAsync(payload.ToJsonString(), ct);
            audit.Record(client.Route, client.RemoteIp, client.DeviceId, "phone_cmd:" + action, args?.ToJsonString() ?? "", "SENT");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var reg = timeout.Token.Register(() => tcs.TrySetCanceled(timeout.Token));
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "Timed out waiting for the phone to respond." };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
        finally
        {
            _pendingPhoneCmds.TryRemove(id, out _);
        }
    }

    public bool AuthorizeToken(string? authHeader, out string reason)
    {
        var lanToken = cfg.Get().Lan.Token;
        var envToken = EnvConfig.Get("PHONEBOX_REMOTE_TOKEN");
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            reason = "Missing Bearer token";
            return false;
        }

        var given = authHeader[7..];
        var matchesLan = !string.IsNullOrEmpty(lanToken) && FixedEquals(given, lanToken);
        var matchesEnv = !string.IsNullOrEmpty(envToken) && FixedEquals(given, envToken);
        if (matchesLan || matchesEnv)
        {
            reason = "ok";
            return true;
        }
        reason = "Invalid Bearer token";
        return false;
    }

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private async Task ReceiveLoopAsync(WebSocket ws, ConnectedClient client, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (ms.Length + result.Count > 2 * 1024 * 1024) throw new WebSocketException("Message too large");
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text)
            {
                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                await ProcessMessageAsync(text, client.Route, client.RemoteIp, client.DeviceId, client.SendAsync, ct, client.SessionId);
            }
        }
    }

    internal static string ClassifyRoute(IPAddress? addr)
    {
        if (addr is null) return "Wi-Fi";
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (IPAddress.IsLoopback(addr)) return "Local";
        if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = addr.GetAddressBytes();
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return "Tailscale";
        }
        return "Wi-Fi";
    }

    private static Task SendChunkedWebSocketTextAsync(WebSocket ws, string text, string route, CancellationToken ct) =>
        SendPayloadAsync(
            route,
            text,
            async (chunk, endOfMessage, innerCt) =>
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage, innerCt);
            },
            ct);

    internal static async Task SendPayloadAsync(
        string route,
        string text,
        Func<ReadOnlyMemory<byte>, bool, CancellationToken, Task> sendFrame,
        CancellationToken ct,
        int tailscaleChunkBytes = 820,
        int paceDelayMs = 2)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (!string.Equals(route, "Tailscale", StringComparison.OrdinalIgnoreCase) || bytes.Length <= tailscaleChunkBytes)
        {
            await sendFrame(bytes, true, ct);
            return;
        }

        for (var offset = 0; offset < bytes.Length; offset += tailscaleChunkBytes)
        {
            var count = Math.Min(tailscaleChunkBytes, bytes.Length - offset);
            var isEnd = offset + count >= bytes.Length;
            await sendFrame(bytes.AsMemory(offset, count), isEnd, ct);
            if (!isEnd && paceDelayMs > 0)
                await Task.Delay(paceDelayMs, ct);
        }
    }

    private static string SanitizeHeader(string value, string fallback)
    {
        var clean = new string(value.Where(ch => ch >= ' ' && ch <= '~').ToArray()).Trim();
        return clean.Length > 0 ? clean[..Math.Min(clean.Length, 48)] : fallback;
    }
}
