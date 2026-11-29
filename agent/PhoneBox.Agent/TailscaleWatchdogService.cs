using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Keeps Windows Tailscale connected automatically at startup, after Sleep/Resume, and on network changes
/// when the user has already signed in (<c>BackendState == Stopped</c>), without ever launching interactive login prompts.
/// </summary>
public sealed class TailscaleWatchdogService(ILogger<TailscaleWatchdogService> log) : BackgroundService
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private long _lastRecoverMs;
    private volatile string _state = "Unknown";

    public string CurrentState => _state;

    internal static bool ShouldRecoverFromBackendState(string? backendState, bool hasTailscaleIp)
    {
        if (hasTailscaleIp) return false;
        return string.Equals(backendState, "Stopped", StringComparison.OrdinalIgnoreCase);
    }

    private void SignalCheck()
    {
        if (_wake.CurrentCount == 0)
        {
            try { _wake.Release(); } catch { }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var tailscaleExe = FindTailscaleBinary();
        if (tailscaleExe is null)
        {
            _state = "Not installed";
            return;
        }

        void OnNetworkChanged(object? _, EventArgs __) => SignalCheck();
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
#if WINDOWS
        void OnPowerMode(object? _, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
                SignalCheck();
        }
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerMode;
#endif
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await CheckAndRecoverAsync(tailscaleExe, ct);
                var waitSec = Lan.TailscaleAddresses().Count > 0 ? 30 : 10;
                try { await _wake.WaitAsync(TimeSpan.FromSeconds(waitSec), ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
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

    private async Task CheckAndRecoverAsync(string tailscaleExe, CancellationToken ct)
    {
        var hasIp = Lan.TailscaleAddresses().Count > 0;
        var (backendState, selfOnline) = await ReadBackendStatusAsync(tailscaleExe, ct);
        if (!string.IsNullOrEmpty(backendState))
            _state = selfOnline ? backendState : $"{backendState} (offline)";
        else if (hasIp)
            _state = "Running";

        if (hasIp && selfOnline) return;

        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastRecoverMs) < 12_000) return;

        if (!ShouldRecoverFromBackendState(backendState, hasIp) &&
            !(hasIp && !selfOnline && string.Equals(backendState, "Stopped", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Interlocked.Exchange(ref _lastRecoverMs, now);
        _state = "Recovering";
        log.LogInformation("Tailscale is Stopped; running unattended auto-connect");
        await RunQuietAsync(tailscaleExe, ["up", "--unattended"], TimeSpan.FromSeconds(15), ct);
        var (afterState, afterOnline) = await ReadBackendStatusAsync(tailscaleExe, ct);
        if (!string.IsNullOrEmpty(afterState))
            _state = afterOnline ? afterState : $"{afterState} (connecting)";
    }

    private static string? FindTailscaleBinary()
    {
        var winDefault = @"C:\Program Files\Tailscale\tailscale.exe";
        if (OperatingSystem.IsWindows() && File.Exists(winDefault)) return winDefault;
        return RemoteAiService.FindExecutable("tailscale");
    }

    private static async Task<(string? BackendState, bool SelfOnline)> ReadBackendStatusAsync(string exe, CancellationToken ct)
    {
        var output = await RunQuietAsync(exe, ["status", "--json"], TimeSpan.FromSeconds(6), ct);
        if (string.IsNullOrWhiteSpace(output)) return (null, false);
        try
        {
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            var state = root.TryGetProperty("BackendState", out var el) ? el.GetString() : null;
            var online = root.TryGetProperty("Self", out var selfEl)
                && selfEl.TryGetProperty("Online", out var onEl)
                && onEl.ValueKind == JsonValueKind.True;
            return (state, online);
        }
        catch
        {
            return (null, false);
        }
    }

    private static async Task<string?> RunQuietAsync(string exe, IReadOnlyList<string> args, TimeSpan timeoutLimit, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutLimit);
            var outText = await proc.StandardOutput.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);
            return outText;
        }
        catch
        {
            return null;
        }
    }
}
