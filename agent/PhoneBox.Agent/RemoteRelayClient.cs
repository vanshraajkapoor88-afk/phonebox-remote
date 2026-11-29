using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

/// <summary>
/// Optional outward WebSocket relay client for long-distance fallback when Tailscale cannot connect directly.
/// Active only when <c>PHONEBOX_RELAY_URL</c> is set in <c>.env</c>. Every command still carries and validates
/// the shared <c>PHONEBOX_REMOTE_TOKEN</c> end-to-end so the relay itself cannot run commands.
/// </summary>
public sealed class RemoteRelayClient(
    ConfigStore cfg,
    RemoteSocketHandler handler,
    RemoteAuditLogger audit,
    ILogger<RemoteRelayClient> log) : BackgroundService
{
    private volatile string _status = "disabled";
    private readonly SemaphoreSlim _wake = new(0, 1);
    private CancellationTokenSource? _attemptCts;
    public string Status => _status;

    private void SignalReconnect(bool cancelActive)
    {
        if (cancelActive)
        {
            try { _attemptCts?.Cancel(); } catch { }
        }
        if (_wake.CurrentCount == 0)
        {
            try { _wake.Release(); } catch { }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var relayUrl = EnvConfig.Get("PHONEBOX_RELAY_URL");
        if (string.IsNullOrWhiteSpace(relayUrl))
        {
            _status = "disabled";
            return;
        }

        void OnNetworkChanged(object? _, EventArgs __) => SignalReconnect(cancelActive: false);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
#if WINDOWS
        void OnPowerMode(object? _, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
                SignalReconnect(cancelActive: true);
        }
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerMode;
#endif

        var room = EnvConfig.Get("PHONEBOX_RELAY_ROOM") ?? Environment.MachineName;
        var backoffSec = 2;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    _status = "connecting";
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _attemptCts = attemptCts;
                    using var ws = new ClientWebSocket();
                    var token = EnvConfig.EnsureRemoteToken(cfg);
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
                    ws.Options.SetRequestHeader("X-PhoneBox-Role", "laptop");
                    ws.Options.SetRequestHeader("X-PhoneBox-Room", room);

                    var uri = BuildRelayUri(relayUrl, "laptop", room);
                    await ws.ConnectAsync(uri, attemptCts.Token);
                    _status = "connected";
                    backoffSec = 2;
                    log.LogInformation("Connected to outward relay {Host} (room {Room})", uri.Host, room);
                    audit.Record("Relay", uri.Host, "relay", "relay_connect", $"Room={room}", "CONNECTED");

                    var sendLock = new SemaphoreSlim(1, 1);
                    async Task SendAsync(string text, CancellationToken sendCt)
                    {
                        await sendLock.WaitAsync(sendCt);
                        try
                        {
                            if (ws.State == WebSocketState.Open)
                                await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, sendCt);
                        }
                        finally { sendLock.Release(); }
                    }

                    var sessionId = "relay-" + room;
                    handler.RegisterVirtualClient(sessionId, "relay-phone", "Phone (Relay)", "Relay", uri.Host, SendAsync);
                    try
                    {
                        await ReceiveLoopAsync(ws, uri.Host, SendAsync, sessionId, attemptCts.Token);
                    }
                    finally
                    {
                        handler.UnregisterVirtualClient(sessionId);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (OperationCanceledException)
                {
                    backoffSec = 2;
                }
                catch (Exception ex)
                {
                    _status = $"reconnecting ({ex.Message})";
                    log.LogDebug("Relay connection dropped: {Msg}", ex.Message);
                }
                finally
                {
                    _attemptCts = null;
                }

                try { await _wake.WaitAsync(TimeSpan.FromSeconds(backoffSec), ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                backoffSec = Math.Min(30, backoffSec * 2);
            }
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
#if WINDOWS
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerMode;
#endif
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, string relayHost, Func<string, CancellationToken, Task> sendAsync, string sessionId, CancellationToken ct)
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

            if (result.MessageType != WebSocketMessageType.Text) continue;
            var raw = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            var obj = JsonNode.Parse(raw) as JsonObject;
            if (obj is null) continue;

            // Relay control messages (peer_online/peer_offline) vs end-to-end phone messages
            var msgType = obj["type"]?.GetValue<string>() ?? "";
            if (msgType is "relay_ack" or "peer_status") continue;

            // Require matching authToken on every forwarded remote command frame
            var frameToken = obj["authToken"]?.GetValue<string>();
            if (!VerifyToken(frameToken))
            {
                var deviceId = obj["deviceId"]?.GetValue<string>() ?? "relay-unknown";
                audit.Record("Relay", relayHost, deviceId, "relay_msg", msgType, "UNAUTHENTICATED");
                continue;
            }

            await handler.ProcessMessageAsync(raw, "Relay", relayHost, "relay-phone", sendAsync, ct, sessionId);
        }
    }

    private bool VerifyToken(string? given)
    {
        if (string.IsNullOrEmpty(given)) return false;
        var lanToken = cfg.Get().Lan.Token;
        var envToken = EnvConfig.Get("PHONEBOX_REMOTE_TOKEN");
        var okLan = !string.IsNullOrEmpty(lanToken) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(lanToken));
        var okEnv = !string.IsNullOrEmpty(envToken) && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(envToken));
        return okLan || okEnv;
    }

    private static Uri BuildRelayUri(string baseUrl, string role, string room)
    {
        var sep = baseUrl.Contains('?') ? '&' : '?';
        return new Uri($"{baseUrl.TrimEnd('/')}{sep}role={Uri.EscapeDataString(role)}&room={Uri.EscapeDataString(room)}");
    }
}
