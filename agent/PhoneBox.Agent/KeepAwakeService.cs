using System.Runtime.InteropServices;

namespace PhoneBox.Agent;

/// <summary>
/// Optional "Vacation Mode" keep-awake background service. When enabled in Settings, .env (PHONEBOX_KEEP_AWAKE=true),
/// or toggled remotely from the phone, prevents Windows from automatically entering Sleep while plugged in or idle
/// without forcing the monitor display on (so Screen Off still powers down the screen).
/// </summary>
public sealed class KeepAwakeService(ConfigStore cfg, ILogger<KeepAwakeService> log) : BackgroundService
{
    // -1 = defer to config/.env, 0 = forced off, 1 = forced on
    private int _runtimeOverride = -1;
    private volatile bool _active;

    public bool IsActive => _active;

    public bool IsDesired()
    {
        var ov = Volatile.Read(ref _runtimeOverride);
        if (ov >= 0) return ov == 1;
        if (string.Equals(EnvConfig.Get("PHONEBOX_KEEP_AWAKE"), "true", StringComparison.OrdinalIgnoreCase))
            return true;
        return cfg.Get().RemoteAi.KeepAwake;
    }

    public bool SetRuntimeOverride(bool? enabled)
    {
        Volatile.Write(ref _runtimeOverride, enabled switch { null => -1, true => 1, false => 0 });
        var want = IsDesired();
        ApplyExecutionState(want);
        return want;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
#if WINDOWS
        void OnPowerMode(object? _, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
                ApplyExecutionState(IsDesired());
        }
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerMode;
#endif
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ApplyExecutionState(IsDesired());
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
#if WINDOWS
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerMode;
#endif
            ApplyExecutionState(false);
        }
    }

    private void ApplyExecutionState(bool enable)
    {
        if (_active != enable)
            log.LogInformation("Vacation Keep-Awake mode {State}", enable ? "enabled" : "disabled");
        _active = enable;
#if WINDOWS
        const uint ES_SYSTEM_REQUIRED = 0x00000001;
        const uint ES_CONTINUOUS = 0x80000000;
        SetThreadExecutionState(enable ? (ES_CONTINUOUS | ES_SYSTEM_REQUIRED) : ES_CONTINUOUS);
#endif
    }

#if WINDOWS
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);
#endif
}
