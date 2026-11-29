using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

public sealed record RemoteExecResponse(
    bool Ok,
    string Status,
    string Output,
    string? ConfirmId = null,
    string? Warning = null,
    long DurationMs = 0);

/// <summary>
/// Safe remote instruction dispatcher for the phone-to-laptop wireless channel.
/// Enforces an explicit command whitelist, requires 2-step confirmation for destructive/power actions,
/// rejects shell metacharacters, and logs every request through <see cref="RemoteAuditLogger"/>.
/// </summary>
public sealed partial class RemoteCommandService(
    ConfigStore cfg,
    SystemMonitor system,
    ProcessMonitor procs,
    AudioControl audio,
    MediaMonitor media,
    AppCatalog apps,
    RemoteAuditLogger audit,
    ILogger<RemoteCommandService> log)
{
    private sealed record PendingConfirm(string DeviceId, string NormalizedCommand, string Warning, long ExpiresAtMs);

    private readonly ConcurrentDictionary<string, PendingConfirm> _pending = new();
    private static readonly TimeSpan ConfirmTtl = TimeSpan.FromSeconds(60);
    private static readonly char[] ForbiddenShellChars = ['&', '|', ';', '>', '<', '`', '$', '\r', '\n'];

    private static readonly HashSet<string> HardBlockedVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "format", "diskpart", "cipher", "bcdedit", "reg", "regedit", "mkfs", "dd", "fdisk", "powershell", "pwsh", "cmd", "bash", "sh"
    };

    private static readonly HashSet<string> ConfirmVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "shutdown", "restart", "reboot", "kill", "taskkill", "delete", "del", "rm", "rmdir", "erase"
    };

    public async Task<RemoteExecResponse> ExecuteAsync(string rawCommand, string route, string sourceIp, string deviceId, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var cmd = (rawCommand ?? "").Trim();
        if (cmd.Length == 0)
            return Done(false, "invalid", "Empty command.", route, sourceIp, deviceId, "(empty)", sw);

        if (cmd.Length > 300 || cmd.IndexOfAny(ForbiddenShellChars) >= 0)
        {
            audit.Record(route, sourceIp, deviceId, "exec", cmd, "DENIED_UNSAFE_CHARS", sw.ElapsedMilliseconds);
            return new RemoteExecResponse(false, "denied",
                "Rejected: shell chaining operators (&, |, ;, >, <, $, `) are disabled for security.", DurationMs: sw.ElapsedMilliseconds);
        }

        var parts = SplitArgs(cmd);
        if (parts.Count == 0)
            return Done(false, "invalid", "Could not parse command.", route, sourceIp, deviceId, cmd, sw);

        var verb = parts[0].ToLowerInvariant();
        var args = parts.Skip(1).ToArray();

        if (HardBlockedVerbs.Contains(verb))
        {
            audit.Record(route, sourceIp, deviceId, verb, cmd, "DENIED_BLOCKED", sw.ElapsedMilliseconds);
            return new RemoteExecResponse(false, "denied",
                $"'{verb}' is blocked for security. Use built-in safe commands (type 'help').", DurationMs: sw.ElapsedMilliseconds);
        }

        if (ConfirmVerbs.Contains(verb))
        {
            return CreateConfirmation(verb, args, cmd, route, sourceIp, deviceId, sw);
        }

        var res = await RunWhitelistedAsync(verb, args, cmd, ct);
        audit.Record(route, sourceIp, deviceId, verb, cmd, res.Ok ? "ALLOWED" : res.Status.ToUpperInvariant(), sw.ElapsedMilliseconds);
        return res with { DurationMs = sw.ElapsedMilliseconds };
    }

    public async Task<RemoteExecResponse> ConfirmAsync(string confirmId, bool approved, string route, string sourceIp, string deviceId, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        PruneExpired();
        if (string.IsNullOrWhiteSpace(confirmId) || !_pending.TryRemove(confirmId, out var pending))
        {
            audit.Record(route, sourceIp, deviceId, "confirm", confirmId ?? "", "EXPIRED_OR_INVALID", sw.ElapsedMilliseconds);
            return new RemoteExecResponse(false, "expired", "Confirmation token expired or not found.", DurationMs: sw.ElapsedMilliseconds);
        }
        if (!string.Equals(pending.DeviceId, deviceId, StringComparison.Ordinal))
        {
            audit.Record(route, sourceIp, deviceId, "confirm", pending.NormalizedCommand, "DENIED_DEVICE_MISMATCH", sw.ElapsedMilliseconds);
            return new RemoteExecResponse(false, "denied", "Confirmation rejected: device mismatch.", DurationMs: sw.ElapsedMilliseconds);
        }
        if (!approved)
        {
            audit.Record(route, sourceIp, deviceId, "confirm", pending.NormalizedCommand, "CANCELLED", sw.ElapsedMilliseconds);
            return new RemoteExecResponse(true, "cancelled", "Cancelled: " + pending.NormalizedCommand, DurationMs: sw.ElapsedMilliseconds);
        }
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > pending.ExpiresAtMs)
        {
            audit.Record(route, sourceIp, deviceId, "confirm", pending.NormalizedCommand, "EXPIRED", sw.ElapsedMilliseconds);
            return new RemoteExecResponse(false, "expired", "Confirmation expired (60 s limit).", DurationMs: sw.ElapsedMilliseconds);
        }

        var parts = SplitArgs(pending.NormalizedCommand);
        var verb = parts[0].ToLowerInvariant();
        var args = parts.Skip(1).ToArray();
        var res = await ExecuteDangerousConfirmedAsync(verb, args, ct);
        audit.Record(route, sourceIp, deviceId, verb, pending.NormalizedCommand, res.Ok ? "CONFIRMED_OK" : "CONFIRMED_FAILED", sw.ElapsedMilliseconds);
        return res with { DurationMs = sw.ElapsedMilliseconds };
    }

    private RemoteExecResponse CreateConfirmation(string verb, string[] args, string rawCmd, string route, string sourceIp, string deviceId, Stopwatch sw)
    {
        PruneExpired();
        // Validate dangerous targets before even offering confirmation
        if (verb is "delete" or "del" or "rm" or "rmdir" or "erase")
        {
            if (args.Length != 1)
            {
                audit.Record(route, sourceIp, deviceId, verb, rawCmd, "DENIED_PATH", sw.ElapsedMilliseconds);
                return new RemoteExecResponse(false, "denied", "Usage: delete <relative-path-inside-home>", DurationMs: sw.ElapsedMilliseconds);
            }
            if (!ResolveSafeHomePath(args[0], out var target, out var err))
            {
                audit.Record(route, sourceIp, deviceId, verb, rawCmd, "DENIED_PATH", sw.ElapsedMilliseconds);
                return new RemoteExecResponse(false, "denied", "Rejected: " + err, DurationMs: sw.ElapsedMilliseconds);
            }
            if (!File.Exists(target) && !Directory.Exists(target))
                return Done(false, "error", $"Not found inside user folder: {args[0]}", route, sourceIp, deviceId, rawCmd, sw);
        }
        else if (verb is "kill" or "taskkill" && args.Length == 0)
        {
            return Done(false, "invalid", "Usage: kill <pid-or-process-name>", route, sourceIp, deviceId, rawCmd, sw);
        }

        var warning = verb switch
        {
            "shutdown" => "This will shut down your laptop immediately (5-second delay).",
            "restart" or "reboot" => "This will restart your laptop immediately (5-second delay).",
            "kill" or "taskkill" => $"This will terminate process '{string.Join(' ', args)}'.",
            _ => $"This will permanently delete '{args[0]}' inside your user folder.",
        };

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var expires = DateTimeOffset.UtcNow.Add(ConfirmTtl).ToUnixTimeMilliseconds();
        _pending[token] = new PendingConfirm(deviceId, rawCmd, warning, expires);
        audit.Record(route, sourceIp, deviceId, verb, rawCmd, "NEEDS_CONFIRM", sw.ElapsedMilliseconds);
        return new RemoteExecResponse(false, "confirm_required", warning, token, warning, sw.ElapsedMilliseconds);
    }

    private async Task<RemoteExecResponse> RunWhitelistedAsync(string verb, string[] args, string rawCmd, CancellationToken ct)
    {
        switch (verb)
        {
            case "help":
                return new RemoteExecResponse(true, "ok", HelpText());

            case "whoami":
                return new RemoteExecResponse(true, "ok", $"{Environment.UserDomainName}\\{Environment.UserName}");

            case "hostname":
                return new RemoteExecResponse(true, "ok", Environment.MachineName);

            case "pwd":
                return new RemoteExecResponse(true, "ok", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            case "date":
            case "time":
                return new RemoteExecResponse(true, "ok", $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} (UTC {DateTimeOffset.UtcNow:HH:mm:ss})");

            case "uptime":
                var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
                return new RemoteExecResponse(true, "ok", $"Uptime: {(int)up.TotalDays}d {up.Hours:D2}h {up.Minutes:D2}m {up.Seconds:D2}s");

            case "battery":
                return new RemoteExecResponse(true, "ok", ReadBatteryText());

            case "network":
            case "ip":
                var addrs = Lan.Addresses();
                var ts = Lan.TailscaleAddresses();
                return new RemoteExecResponse(true, "ok",
                    $"Host: {Environment.MachineName}\nTailscale IPs: {(ts.Count > 0 ? string.Join(", ", ts) : "(not detected)")}\nAll LAN/Tailscale IPs: {(addrs.Count > 0 ? string.Join(", ", addrs) : "(none)")}");

            case "sysinfo":
                return new RemoteExecResponse(true, "ok", BuildSysInfo());

            case "ls":
            case "dir":
                return ListDirectory(args.Length > 0 ? args[0] : "");

            case "ps":
                return ListProcesses(args.Length > 0 ? args[0] : null);

            case "ping":
                if (args.Length != 1 || !SafeHostRegex().IsMatch(args[0]))
                    return new RemoteExecResponse(false, "invalid", "Usage: ping <hostname-or-ip>");
                return await RunToolAsync("ping", OperatingSystem.IsWindows() ? ["-n", "2", args[0]] : ["-c", "2", args[0]], ct);

            case "git-status":
                var dirArg = args.Length > 0 ? args[0] : "";
                if (!ResolveSafeHomePath(dirArg, out var gitDir, out var gitErr, allowRoot: true))
                    return new RemoteExecResponse(false, "denied", gitErr!);
                return await RunToolAsync("git", ["-C", gitDir, "status", "-sb"], ct);

            case "media":
                var mAct = args.Length > 0 ? args[0].ToLowerInvariant() : "playpause";
                if (mAct is not ("playpause" or "next" or "prev"))
                    return new RemoteExecResponse(false, "invalid", "Usage: media <playpause|next|prev>");
                var mOk = await media.Control(mAct, null);
                return new RemoteExecResponse(mOk, mOk ? "ok" : "error", mOk ? $"Media: {mAct}" : "No active media player responded.");

            case "volume":
                return HandleVolume(args);

            case "lock":
                Shortcuts.LockComputer();
                return new RemoteExecResponse(true, "ok", "Laptop screen locked.");

            case "shortcut":
                if (args.Length != 1)
                    return new RemoteExecResponse(false, "invalid", "Usage: shortcut <id>");
                var scErr = Shortcuts.Run(cfg.Get(), args[0], log, audio: audio);
                return new RemoteExecResponse(scErr is null, scErr is null ? "ok" : "error", scErr ?? $"Ran shortcut '{args[0]}'.");

            case "open-app":
                if (args.Length == 0)
                    return new RemoteExecResponse(false, "invalid", "Usage: open-app <app-name-or-shortcut>");
                return OpenSafeApp(string.Join(' ', args));

            case "apps":
                return ListSafeApps(args.Length > 0 ? string.Join(' ', args) : null);

            default:
                // Optional user-defined safe commands in .env PHONEBOX_ALLOWED_COMMANDS
                var extra = EnvConfig.GetCsv("PHONEBOX_ALLOWED_COMMANDS");
                if (extra.Any(allowed => rawCmd.Equals(allowed, StringComparison.OrdinalIgnoreCase)
                    || verb.Equals(allowed, StringComparison.OrdinalIgnoreCase)))
                {
                    return await RunToolAsync(verb, args, ct);
                }
                return new RemoteExecResponse(false, "denied", $"'{verb}' is not in the command whitelist. Type 'help' to see allowed commands.");
        }
    }

    private async Task<RemoteExecResponse> ExecuteDangerousConfirmedAsync(string verb, string[] args, CancellationToken ct)
    {
        switch (verb)
        {
            case "shutdown":
                if (OperatingSystem.IsWindows())
                    return await RunToolAsync("shutdown.exe", ["/s", "/t", "5"], ct);
                return await RunToolAsync("shutdown", ["-h", "+0"], ct);

            case "restart":
            case "reboot":
                if (OperatingSystem.IsWindows())
                    return await RunToolAsync("shutdown.exe", ["/r", "/t", "5"], ct);
                return await RunToolAsync("shutdown", ["-r", "+0"], ct);

            case "kill":
            case "taskkill":
                if (!cfg.Get().AllowKill())
                    return new RemoteExecResponse(false, "denied", "Process termination is disabled in PhoneBox Settings.");
                var target = args[0];
                var r = int.TryParse(target, out var pid) ? procs.KillPid(pid) : procs.Kill(target);
                return new RemoteExecResponse(r.Killed > 0, r.Killed > 0 ? "ok" : "error",
                    r.Killed > 0 ? $"Ended {r.Killed} instance(s) of '{target}'." : (r.Error ?? $"Could not end '{target}'."));

            case "delete":
            case "del":
            case "rm":
            case "rmdir":
            case "erase":
                if (args.Length != 1)
                    return new RemoteExecResponse(false, "denied", "Usage: delete <relative-path-inside-home>");
                if (!ResolveSafeHomePath(args[0], out var fullPath, out var pathErr))
                    return new RemoteExecResponse(false, "denied", pathErr ?? "Invalid path.");
                try
                {
                    if (File.Exists(fullPath)) { File.Delete(fullPath); return new RemoteExecResponse(true, "ok", $"Deleted file: {args[0]}"); }
                    if (Directory.Exists(fullPath)) { Directory.Delete(fullPath, recursive: false); return new RemoteExecResponse(true, "ok", $"Deleted empty folder: {args[0]}"); }
                    return new RemoteExecResponse(false, "error", "Path not found.");
                }
                catch (Exception ex) { return new RemoteExecResponse(false, "error", ex.Message); }

            default:
                return new RemoteExecResponse(false, "denied", "Action not supported.");
        }
    }

    private RemoteExecResponse HandleVolume(string[] args)
    {
        if (args.Length == 0)
        {
            var cur = audio.Current();
            return cur is null
                ? new RemoteExecResponse(false, "error", "Audio status unavailable.")
                : new RemoteExecResponse(true, "ok", $"Volume: {cur.Volume}% (muted: {cur.Muted})");
        }
        var arg = args[0].ToLowerInvariant();
        var ok = arg switch
        {
            "up" => audio.Step(+5),
            "down" => audio.Step(-5),
            "mute" => audio.ToggleMute(),
            _ when int.TryParse(arg, out var lvl) => audio.SetVolume(Math.Clamp(lvl, 0, 100)),
            _ => false,
        };
        var after = audio.Current();
        return ok
            ? new RemoteExecResponse(true, "ok", after is null ? "Volume updated." : $"Volume: {after.Volume}% (muted: {after.Muted})")
            : new RemoteExecResponse(false, "invalid", "Usage: volume [up|down|mute|0..100]");
    }

    private RemoteExecResponse OpenSafeApp(string query)
    {
        var searchQuery = query;
        string? shortcutErr = null;

        // 1. Check configured PhoneBox shortcuts first; fall through on failure (e.g. Store vs desktop install mismatch)
        var config = cfg.Get();
        var sc = config.Shortcuts.FirstOrDefault(s =>
            s.Id.Equals(query, StringComparison.OrdinalIgnoreCase) ||
            s.Label.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (sc is not null)
        {
            shortcutErr = Shortcuts.Run(config, sc.Id, log, audio: audio);
            if (shortcutErr is null)
                return new RemoteExecResponse(true, "ok", $"Launched shortcut '{sc.Label}'.");
            searchQuery = string.IsNullOrWhiteSpace(sc.Label) ? query : sc.Label;
        }

        // 2. macOS AppCatalog
        if (OperatingSystem.IsMacOS())
        {
            var app = apps.List().FirstOrDefault(a =>
                a.Id.Equals(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                a.Name.Contains(searchQuery, StringComparison.OrdinalIgnoreCase));
            if (app is not null)
            {
                var err = apps.Open(app.Id);
                return new RemoteExecResponse(err is null, err is null ? "ok" : "error", err ?? $"Opened {app.Name}.");
            }
        }

        // 3. Unified Windows Start Menu (.lnk) + Store AppsFolder launcher
        if (OperatingSystem.IsWindows())
        {
            var installed = WindowsAppLauncher.ListInstalled();
            var hit = WindowsAppLauncher.FindBestMatch(searchQuery, installed)
                ?? (sc is not null ? WindowsAppLauncher.FindBestMatch(sc.Cmd, installed) : null);
            if (hit is not null)
            {
                var err = WindowsAppLauncher.TryLaunch(hit.LaunchTarget);
                return new RemoteExecResponse(err is null, err is null ? "ok" : "error", err ?? $"Opened {hit.Name}.");
            }
        }

        return shortcutErr is not null
            ? new RemoteExecResponse(false, "error", shortcutErr)
            : new RemoteExecResponse(false, "not_found", $"No matching app or shortcut found for '{query}'. Try 'apps {query}'.");
    }

    private RemoteExecResponse ListSafeApps(string? filter)
    {
        var q = (filter ?? "").Trim();
        var lines = new List<string>();
        var shortcuts = cfg.Get().Shortcuts
            .Where(s => q.Length == 0 || s.Label.Contains(q, StringComparison.OrdinalIgnoreCase) || s.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(s => $"[Shortcut] {s.Label} (id: {s.Id})")
            .Take(20);
        lines.AddRange(shortcuts);

        if (OperatingSystem.IsWindows())
        {
            var winApps = WindowsAppLauncher.ListInstalled()
                .Where(a => q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(35)
                .Select(a => $"[{a.SourceKind}] {a.Name}");
            lines.AddRange(winApps);
        }
        else if (AppCatalog.Supported)
        {
            var catalogApps = apps.List()
                .Where(a => q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(35)
                .Select(a => $"[App] {a.Name}");
            lines.AddRange(catalogApps);
        }

        var text = lines.Count > 0 ? string.Join('\n', lines) : $"No apps matching '{q}'.";
        return new RemoteExecResponse(true, "ok", text);
    }

    private RemoteExecResponse ListDirectory(string subPath)
    {
        if (!ResolveSafeHomePath(subPath, out var fullPath, out var err, allowRoot: true))
            return new RemoteExecResponse(false, "denied", err!);
        if (!Directory.Exists(fullPath))
            return new RemoteExecResponse(false, "error", $"Directory not found: {subPath}");

        var sb = new StringBuilder();
        sb.AppendLine($"Directory: {fullPath}");
        var count = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(fullPath).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (count++ >= 60) { sb.AppendLine("... (truncated at 60 items)"); break; }
            var name = Path.GetFileName(entry);
            sb.AppendLine(Directory.Exists(entry) ? $"[DIR]  {name}" : $"[FILE] {name}");
        }
        return new RemoteExecResponse(true, "ok", sb.ToString().TrimEnd());
    }

    private RemoteExecResponse ListProcesses(string? filter)
    {
        var list = procs.Snapshot();
        var filtered = string.IsNullOrWhiteSpace(filter)
            ? list
            : list.Where(p => p.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        var sb = new StringBuilder();
        foreach (var p in filtered.Take(15))
            sb.AppendLine($"{p.Title,-26} CPU {p.Cpu,5:0.0}%  RAM {p.MemMb,7:0.0} MB  (x{p.Count})");
        var text = sb.Length > 0 ? sb.ToString().TrimEnd() : "Process sampling warming up; try again in 2 seconds.";
        return new RemoteExecResponse(true, "ok", text);
    }

    private string BuildSysInfo()
    {
        var s = system.Snapshot();
        var sb = new StringBuilder();
        sb.AppendLine($"Host: {Environment.MachineName} ({Environment.OSVersion})");
        if (s is not null)
        {
            sb.AppendLine($"CPU: {s.CpuName} ({(s.Cpu is { } c ? $"{c:0.0}%" : "n/a")})");
            sb.AppendLine($"RAM: {s.RamUsedGb:0.1} / {s.RamTotalGb:0.1} GB");
            if (s.Gpu is { } g) sb.AppendLine($"GPU: {g.Name} ({(g.Util is { } u ? $"{u:0}%" : "n/a")})");
            sb.AppendLine($"Net: Down {s.NetDownBps / 1024:0.0} KB/s · Up {s.NetUpBps / 1024:0.0} KB/s");
        }
        var ts = Lan.TailscaleAddresses();
        sb.AppendLine($"Tailscale IP: {(ts.Count > 0 ? string.Join(", ", ts) : "not detected")}");
        return sb.ToString().TrimEnd();
    }

    private static string ReadBatteryText()
    {
#if WINDOWS
        var p = System.Windows.Forms.SystemInformation.PowerStatus;
        var pct = p.BatteryLifePercent <= 1f ? $"{Math.Round(p.BatteryLifePercent * 100):0}%" : "Unknown";
        return $"Battery: {pct}, Power line: {p.PowerLineStatus}, Status: {p.BatteryChargeStatus}";
#else
        return "Battery status is available on Windows laptops.";
#endif
    }

    private static bool ResolveSafeHomePath(string input, out string fullPath, out string? error, bool allowRoot = false)
    {
        var home = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var trimmed = (input ?? "").Trim();
        if (trimmed.Length == 0)
        {
            fullPath = home;
            error = allowRoot ? null : "Path is required.";
            return allowRoot;
        }
        if (Path.IsPathRooted(trimmed))
        {
            fullPath = "";
            error = "Absolute paths outside your user folder are blocked; pass a relative path inside your user folder.";
            return false;
        }
        var combined = Path.GetFullPath(Path.Combine(home, trimmed));
        var homePrefix = home.EndsWith(Path.DirectorySeparatorChar) ? home : home + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(homePrefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(combined, home, StringComparison.OrdinalIgnoreCase))
        {
            fullPath = "";
            error = "Path traversal outside your user folder is blocked.";
            return false;
        }
        fullPath = combined;
        error = null;
        return true;
    }

    private static async Task<RemoteExecResponse> RunToolAsync(string file, string[] args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return new RemoteExecResponse(false, "error", $"Could not start {file}.");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            var outTask = p.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = p.StandardError.ReadToEndAsync(timeoutCts.Token);
            await p.WaitForExitAsync(timeoutCts.Token);
            var text = (await outTask).Trim();
            var err = (await errTask).Trim();
            if (string.IsNullOrEmpty(text)) text = err;
            if (text.Length > 4000) text = text[..4000] + "\n...(truncated)";
            return new RemoteExecResponse(p.ExitCode == 0, p.ExitCode == 0 ? "ok" : "error",
                string.IsNullOrEmpty(text) ? $"Exit code {p.ExitCode}" : text);
        }
        catch (Exception ex)
        {
            return new RemoteExecResponse(false, "error", ex.Message);
        }
    }

    private RemoteExecResponse Done(bool ok, string status, string output, string route, string sourceIp, string deviceId, string cmd, Stopwatch sw)
    {
        audit.Record(route, sourceIp, deviceId, "exec", cmd, status.ToUpperInvariant(), sw.ElapsedMilliseconds);
        return new RemoteExecResponse(ok, status, output, DurationMs: sw.ElapsedMilliseconds);
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var kv in _pending)
            if (kv.Value.ExpiresAtMs <= now) _pending.TryRemove(kv.Key, out _);
    }

    private static List<string> SplitArgs(string input)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        var inQuote = false;
        var quoteChar = '\0';
        foreach (var ch in input)
        {
            if (inQuote)
            {
                if (ch == quoteChar) inQuote = false;
                else cur.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                inQuote = true;
                quoteChar = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
            }
            else cur.Append(ch);
        }
        if (cur.Length > 0) list.Add(cur.ToString());
        return list;
    }

    private static string HelpText() =>
        """
        Allowed Safe Commands:
          sysinfo                 CPU, RAM, GPU, network & Tailscale summary
          whoami | hostname | pwd | date | uptime | battery | network
          ls [rel-path]           List files inside your user folder
          ps [filter]             Top running processes
          ping <host>             Ping host (2 packets)
          git-status [rel-path]   Git short status inside user folder
          media <playpause|next|prev>
          volume [up|down|mute|0..100]
          apps [filter]           List shortcuts & installed laptop apps
          open-app <name>         Open a shortcut, Start Menu, or Store app
          shortcut <id>           Trigger a saved PhoneBox shortcut
          lock                    Lock laptop screen

        Dangerous Commands (2-step confirmation required):
          shutdown | restart | kill <pid|name> | delete <rel-path>
        """;

    [GeneratedRegex(@"^[A-Za-z0-9.\-:]{1,100}$")]
    private static partial Regex SafeHostRegex();
}
