using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class RemoteAndQuotasTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-remote-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private (RemoteCommandService Cmd, RemoteAuditLogger Audit, ConfigStore Cfg) BuildRemoteService(string auditFile)
    {
        var prevAudit = Environment.GetEnvironmentVariable("PHONEBOX_AUDIT_LOG");
        Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", auditFile);
        try
        {
            var cfg = new ConfigStore(Path.Combine(_root, "config.json"));
            var sys = new SystemMonitor(NullLogger<SystemMonitor>.Instance, cfg);
            var sess = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg);
            var procs = new ProcessMonitor(NullLogger<ProcessMonitor>.Instance, sess);
            var audio = new AudioControl();
            var media = new MediaMonitor(NullLogger<MediaMonitor>.Instance);
            var apps = new AppCatalog(cfg, NullLogger<AppCatalog>.Instance);
            var audit = new RemoteAuditLogger();
            var svc = new RemoteCommandService(cfg, sys, procs, audio, media, apps, audit, NullLogger<RemoteCommandService>.Instance);
            return (svc, audit, cfg);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", prevAudit);
        }
    }

    [Fact]
    public async Task WhitelistedCommandsExecuteAndWriteAuditLog()
    {
        var auditFile = Path.Combine(_root, "remote-actions.log");
        var (svc, audit, _) = BuildRemoteService(auditFile);

        var helpRes = await svc.ExecuteAsync("help", "Tailscale", "100.64.0.10", "dev-1", CancellationToken.None);
        var hostRes = await svc.ExecuteAsync("hostname", "Tailscale", "100.64.0.10", "dev-1", CancellationToken.None);

        Assert.True(helpRes.Ok);
        Assert.Equal("ok", helpRes.Status);
        Assert.Contains("Allowed Safe Commands:", helpRes.Output);
        Assert.True(hostRes.Ok);
        Assert.False(string.IsNullOrWhiteSpace(hostRes.Output));

        Assert.True(File.Exists(auditFile));
        var logText = File.ReadAllText(auditFile);
        Assert.Contains("\"Action\":\"help\"", logText);
        Assert.Contains("\"Outcome\":\"ALLOWED\"", logText);
        Assert.True(audit.Recent(10).Count >= 2);
    }

    [Fact]
    public async Task UnsafeCharactersBlockedVerbsAndUnlistedCommandsAreDenied()
    {
        var (svc, audit, _) = BuildRemoteService(Path.Combine(_root, "audit-deny.log"));

        var chained = await svc.ExecuteAsync("whoami && dir", "Wi-Fi", "192.168.1.22", "dev-1", CancellationToken.None);
        var shellVerb = await svc.ExecuteAsync("powershell -Command Get-Process", "Wi-Fi", "192.168.1.22", "dev-1", CancellationToken.None);
        var unlisted = await svc.ExecuteAsync("curl https://example.com", "Relay", "relay", "dev-1", CancellationToken.None);

        Assert.False(chained.Ok);
        Assert.Equal("denied", chained.Status);
        Assert.False(shellVerb.Ok);
        Assert.Equal("denied", shellVerb.Status);
        Assert.False(unlisted.Ok);
        Assert.Equal("denied", unlisted.Status);

        var recent = audit.Recent(10);
        Assert.Contains(recent, e => e.Outcome == "DENIED_UNSAFE_CHARS");
        Assert.Contains(recent, e => e.Outcome == "DENIED_BLOCKED");
    }

    [Fact]
    public async Task DangerousCommandsRequireTwoStepConfirmationAndMatchDevice()
    {
        var (svc, audit, _) = BuildRemoteService(Path.Combine(_root, "audit-confirm.log"));

        var req1 = await svc.ExecuteAsync("shutdown", "Tailscale", "100.64.0.12", "phone-A", CancellationToken.None);
        Assert.False(req1.Ok);
        Assert.Equal("confirm_required", req1.Status);
        Assert.False(string.IsNullOrWhiteSpace(req1.ConfirmId));

        var mismatch = await svc.ConfirmAsync(req1.ConfirmId!, approved: true, "Tailscale", "100.64.0.99", "phone-B", CancellationToken.None);
        Assert.False(mismatch.Ok);
        Assert.Equal("denied", mismatch.Status);

        var req2 = await svc.ExecuteAsync("restart", "Tailscale", "100.64.0.12", "phone-A", CancellationToken.None);
        Assert.Equal("confirm_required", req2.Status);

        var cancel = await svc.ConfirmAsync(req2.ConfirmId!, approved: false, "Tailscale", "100.64.0.12", "phone-A", CancellationToken.None);
        Assert.True(cancel.Ok);
        Assert.Equal("cancelled", cancel.Status);

        Assert.Contains(audit.Recent(10), e => e.Outcome == "DENIED_DEVICE_MISMATCH");
        Assert.Contains(audit.Recent(10), e => e.Outcome == "CANCELLED");
    }

    [Fact]
    public async Task DeleteOutsideHomeDirectoryIsRejected()
    {
        var (svc, _, _) = BuildRemoteService(Path.Combine(_root, "audit-path.log"));

        var traversal = await svc.ExecuteAsync("delete ../secret.txt", "Tailscale", "100.64.0.12", "phone-A", CancellationToken.None);
        var absPath = await svc.ExecuteAsync("delete /etc/passwd", "Tailscale", "100.64.0.12", "phone-A", CancellationToken.None);

        Assert.False(traversal.Ok);
        Assert.Equal("denied", traversal.Status);
        Assert.False(absPath.Ok);
        Assert.Equal("denied", absPath.Status);
    }

    [Fact]
    public void EnvConfigParsesQuotedAndExportLinesAndLanAuthValidatesRemoteToken()
    {
        var envFile = Path.Combine(_root, ".env");
        File.WriteAllText(envFile, """
            # comment
            PHONEBOX_REMOTE_TOKEN="tok-super-secret-value-12345"
            export PHONEBOX_WIRELESS_PORT='8766'
            """);

        var parsed = EnvConfig.ParseFile(envFile).ToDictionary(x => x.Key, x => x.Value);
        Assert.Equal("tok-super-secret-value-12345", parsed["PHONEBOX_REMOTE_TOKEN"]);
        Assert.Equal("8766", parsed["PHONEBOX_WIRELESS_PORT"]);

        var prevToken = Environment.GetEnvironmentVariable("PHONEBOX_REMOTE_TOKEN");
        Environment.SetEnvironmentVariable("PHONEBOX_REMOTE_TOKEN", "env-token-0123456789abcdef");
        try
        {
            var lan = new LanConfig { Enabled = false, Token = "cfg-token-0123456789abcdef", WebhookToken = "hook-token-abcdef" };
            Assert.True(Lan.IsWirelessEnabled(lan));
            Assert.Equal(Lan.LanAccess.Phone, Lan.AuthorizeRequest(lan, "GET", new PathString("/api/remote"), "", "Bearer env-token-0123456789abcdef", null));
            Assert.Equal(Lan.LanAccess.Denied, Lan.AuthorizeRequest(lan, "GET", new PathString("/api/remote"), "", "Bearer wrong-token", null));
            Assert.Equal(Lan.LanAccess.Denied, Lan.AuthorizeRequest(lan, "GET", new PathString("/api/settings"), "", "Bearer env-token-0123456789abcdef", null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PHONEBOX_REMOTE_TOKEN", prevToken);
        }
    }

    [Fact]
    public void CodexBarCatalogAndProviderOptionsCoverAllAiProviders()
    {
        var catalog = CodexBar.Catalog();
        Assert.True(catalog.Count >= 25);
        foreach (var id in new[] { "claude", "codex", "antigravity", "grok", "cursor", "copilot", "gemini", "windsurf", "deepseek", "ollama" })
            Assert.Contains(catalog, item => item.Id == id && !string.IsNullOrWhiteSpace(item.Name));

        var cfgPath = Path.Combine(_root, "ai-options.json");
        File.WriteAllText(cfgPath, """
            {
              "codexBar": {
                "providers": ["claude", "codex", "cursor", "gemini"],
                "providerOptions": {
                  "cursor": { "enabled": true, "livePolling": false, "showInStatus": true, "refreshIntervalSec": 120, "sourceMode": "codexbar" },
                  "gemini": { "enabled": true, "livePolling": true, "showInStatus": false, "refreshIntervalSec": 5, "sourceMode": "bogus" },
                  "codex": { "enabled": true, "livePolling": true, "showInStatus": true, "refreshIntervalSec": 99999, "sourceMode": "auto" }
                }
              }
            }
            """);

        var cfg = new ConfigStore(cfgPath).Get();
        Assert.True(cfg.CodexBar.CodexLiveQuota);
        Assert.Equal("codexbar", cfg.CodexBar.ProviderOptions["cursor"].SourceMode);
        Assert.Equal(120, cfg.CodexBar.ProviderOptions["cursor"].RefreshIntervalSec);
        Assert.Equal("auto", cfg.CodexBar.ProviderOptions["gemini"].SourceMode);
        Assert.Equal(30, cfg.CodexBar.ProviderOptions["gemini"].RefreshIntervalSec);
        Assert.False(cfg.CodexBar.ProviderOptions["gemini"].ShowInStatus);
        Assert.Equal(3600, cfg.CodexBar.ProviderOptions["codex"].RefreshIntervalSec);
    }

    [Fact]
    public async Task RemoteAiServiceEnforcesReadOnlyModeConfirmationsAndSessions()
    {
        var auditFile = Path.Combine(_root, "audit-ai.log");
        var prevAudit = Environment.GetEnvironmentVariable("PHONEBOX_AUDIT_LOG");
        var prevAiEnabled = Environment.GetEnvironmentVariable("PHONEBOX_AI_ENABLED");
        var prevAiWrite = Environment.GetEnvironmentVariable("PHONEBOX_AI_ALLOW_WRITES");
        Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", auditFile);
        Environment.SetEnvironmentVariable("PHONEBOX_AI_ENABLED", null);
        Environment.SetEnvironmentVariable("PHONEBOX_AI_ALLOW_WRITES", null);
        try
        {
            var cfgPath = Path.Combine(_root, "remote-ai.json");
            File.WriteAllText(cfgPath, """
                {
                  "remoteAi": {
                    "enabled": true,
                    "allowWrites": false,
                    "allowedWorkspace": ""
                  }
                }
                """);
            var cfg = new ConfigStore(cfgPath);
            Assert.True(cfg.Get().RemoteAi.Enabled);
            Assert.False(cfg.Get().RemoteAi.AllowWrites);

            var sess = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg);
            var audit = new RemoteAuditLogger();
            var ai = new RemoteAiService(cfg, sess, audit, NullLogger<RemoteAiService>.Instance);

            var sessRes = await ai.AskAsync("sessions", "list", null, requestWrite: false, "Tailscale", "100.64.0.10", "dev-1", CancellationToken.None);
            Assert.True(sessRes.Ok);
            Assert.Contains("Antigravity Desktop app:", sessRes.Output);

            var badTarget = await ai.AskAsync("unknown-ai", "hello", null, requestWrite: false, "Tailscale", "100.64.0.10", "dev-1", CancellationToken.None);
            Assert.False(badTarget.Ok);
            Assert.Equal("denied", badTarget.Status);

            var writeDenied = await ai.AskAsync("antigravity", "edit file", null, requestWrite: true, "Tailscale", "100.64.0.10", "dev-1", CancellationToken.None);
            Assert.False(writeDenied.Ok);
            Assert.Equal("denied", writeDenied.Status);

            // Unlock writes in config -> must still require 2-step phone confirmation & match device
            File.WriteAllText(cfgPath, """{ "remoteAi": { "enabled": true, "allowWrites": true } }""");
            var cfgWrite = new ConfigStore(cfgPath);
            var aiWrite = new RemoteAiService(cfgWrite, sess, audit, NullLogger<RemoteAiService>.Instance);

            var needConfirm = await aiWrite.AskAsync("antigravity", "create notes.txt", null, requestWrite: true, "Tailscale", "100.64.0.10", "phone-A", CancellationToken.None);
            Assert.False(needConfirm.Ok);
            Assert.Equal("confirm_required", needConfirm.Status);
            Assert.False(string.IsNullOrWhiteSpace(needConfirm.ConfirmId));

            var wrongDev = await aiWrite.ConfirmWriteAsync(needConfirm.ConfirmId!, approved: true, "Tailscale", "100.64.0.22", "phone-B", CancellationToken.None);
            Assert.False(wrongDev.Ok);
            Assert.Equal("denied", wrongDev.Status);

            var needConfirm2 = await aiWrite.AskAsync("antigravity", "create notes.txt", null, requestWrite: true, "Tailscale", "100.64.0.10", "phone-A", CancellationToken.None);
            var cancelled = await aiWrite.ConfirmWriteAsync(needConfirm2.ConfirmId!, approved: false, "Tailscale", "100.64.0.10", "phone-A", CancellationToken.None);
            Assert.True(cancelled.Ok);
            Assert.Equal("cancelled", cancelled.Status);

            Environment.SetEnvironmentVariable("PHONEBOX_AI_ENABLED", "false");
            var disabledRes = await aiWrite.AskAsync("sessions", "list", null, requestWrite: false, "Tailscale", "100.64.0.10", "phone-A", CancellationToken.None);
            Assert.False(disabledRes.Ok);
            Assert.Equal("denied", disabledRes.Status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", prevAudit);
            Environment.SetEnvironmentVariable("PHONEBOX_AI_ENABLED", prevAiEnabled);
            Environment.SetEnvironmentVariable("PHONEBOX_AI_ALLOW_WRITES", prevAiWrite);
        }
    }

    [Fact]
    public async Task WindowsAppLauncherAndAppsCommandResolveDesktopAndStoreApps()
    {
        var items = WindowsAppLauncher.NormalizeAndSort([
            new WindowsAppItem("Uninstall Spotify", @"C:\temp\uninst.exe", "StartMenu"),
            new WindowsAppItem("Spotify", @"C:\Users\vansh\AppData\Roaming\Spotify\Spotify.exe", "AppsFolder"),
            new WindowsAppItem("WhatsApp", "5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App", "AppsFolder"),
            new WindowsAppItem("Visual Studio Code", "Microsoft.VisualStudioCode", "AppsFolder"),
        ]);

        Assert.DoesNotContain(items, x => x.Name.Contains("Uninstall"));
        var byStoreAlias = WindowsAppLauncher.FindBestMatch(@"shell:AppsFolder\SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", items);
        Assert.NotNull(byStoreAlias);
        Assert.Equal("Spotify", byStoreAlias!.Name);

        var wa = WindowsAppLauncher.FindBestMatch("whatsapp", items);
        Assert.NotNull(wa);
        Assert.Equal("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App", wa!.LaunchTarget);

        var (svc, _, _) = BuildRemoteService(Path.Combine(_root, "audit-apps.log"));
        var listRes = await svc.ExecuteAsync("apps", "Tailscale", "100.64.0.10", "dev-1", CancellationToken.None);
        Assert.True(listRes.Ok);
        Assert.Equal("ok", listRes.Status);
    }

    [Fact]
    public async Task RemoteAiPreservesExplicitConversationIdAndResetsOnNewChat()
    {
        var prevAudit = Environment.GetEnvironmentVariable("PHONEBOX_AUDIT_LOG");
        var prevAiEnabled = Environment.GetEnvironmentVariable("PHONEBOX_AI_ENABLED");
        var prevAiWrite = Environment.GetEnvironmentVariable("PHONEBOX_AI_ALLOW_WRITES");
        Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", Path.Combine(_root, "audit-ai-thread.log"));
        Environment.SetEnvironmentVariable("PHONEBOX_AI_ENABLED", "true");
        Environment.SetEnvironmentVariable("PHONEBOX_AI_ALLOW_WRITES", null);
        try
        {
            var cfgPath = Path.Combine(_root, "cfg-thread.json");
            File.WriteAllText(cfgPath, """{ "remoteAi": { "enabled": true, "allowWrites": true, "keepAwake": true } }""");
            var cfg = new ConfigStore(cfgPath);
            Assert.True(cfg.Get().RemoteAi.KeepAwake);

            var sess = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg);
            var audit = new RemoteAuditLogger();
            var ai = new RemoteAiService(cfg, sess, audit, NullLogger<RemoteAiService>.Instance);

            var res = await ai.AskAsync(
                "antigravity", "plan step 1", null, requestWrite: true,
                "Tailscale", "100.64.0.10", "phone-A", CancellationToken.None,
                conversationId: "thread-42", newChat: false);
            Assert.Equal("confirm_required", res.Status);
            Assert.Equal("thread-42", res.ConversationId);

            var resetRes = await ai.AskAsync(
                "antigravity", "fresh start", null, requestWrite: true,
                "Tailscale", "100.64.0.10", "phone-A", CancellationToken.None,
                conversationId: null, newChat: true);
            Assert.Equal("confirm_required", resetRes.Status);
            Assert.Null(resetRes.ConversationId);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", prevAudit);
            Environment.SetEnvironmentVariable("PHONEBOX_AI_ENABLED", prevAiEnabled);
            Environment.SetEnvironmentVariable("PHONEBOX_AI_ALLOW_WRITES", prevAiWrite);
        }
    }
}

[CollectionDefinition("Input sinks", DisableParallelization = true)]
public sealed class InputSinksCollection { }

[Collection("Input sinks")]
public sealed class VacationDesktopInputTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-desktop-test-").FullName;
    private readonly Action<KeySender.MouseCall>? _prevMouseSink = KeySender.TestMouseSink;
    private readonly Action<string>? _prevKeySink = KeySender.TestKeySink;
    private readonly Func<string, bool>? _prevTypeSink = KeySender.TestTypeSink;
    private readonly string? _prevAuditEnv = Environment.GetEnvironmentVariable("PHONEBOX_AUDIT_LOG");
    private readonly string? _prevKeepAwakeEnv = Environment.GetEnvironmentVariable("PHONEBOX_KEEP_AWAKE");

    public void Dispose()
    {
        KeySender.TestMouseSink = _prevMouseSink;
        KeySender.TestKeySink = _prevKeySink;
        KeySender.TestTypeSink = _prevTypeSink;
        Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", _prevAuditEnv);
        Environment.SetEnvironmentVariable("PHONEBOX_KEEP_AWAKE", _prevKeepAwakeEnv);
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void RemoteDesktopInputMapsMouseScrollKeysAndRedactsTypedSecrets()
    {
        var auditPath = Path.Combine(_root, "desktop-audit.log");
        Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", auditPath);
        var mouseCalls = new List<KeySender.MouseCall>();
        var keyCalls = new List<string>();
        var typedTexts = new List<string>();
        KeySender.TestMouseSink = mouseCalls.Add;
        KeySender.TestKeySink = keyCalls.Add;
        KeySender.TestTypeSink = t => { typedTexts.Add(t); return true; };

        var audit = new RemoteAuditLogger();
        var desktop = new RemoteDesktopService(audit);

        Assert.True(desktop.ExecuteInput("tap", 0.5, 0.25, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Contains(mouseCalls, c => c.Action == "moveAbs" && Math.Abs(c.Dx - 32768) <= 1 && Math.Abs(c.Dy - 16384) <= 1);
        Assert.Contains(mouseCalls, c => c.Action == "click");

        mouseCalls.Clear();
        Assert.True(desktop.ExecuteInput("double_click", 0.1, 0.9, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Equal(2, mouseCalls.Count(c => c.Action == "click"));

        mouseCalls.Clear();
        Assert.True(desktop.ExecuteInput("right_click", 0.8, 0.2, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Contains(mouseCalls, c => c.Action == "rightClick");

        mouseCalls.Clear();
        Assert.True(desktop.ExecuteInput("scroll", -1, -1, 5000, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Contains(mouseCalls, c => c.Action == "scroll" && c.Delta == 600);
        Assert.DoesNotContain(mouseCalls, c => c.Action == "moveAbs");

        mouseCalls.Clear();
        Assert.True(desktop.ExecuteInput("move_abs", 0.25, 0.75, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Contains(mouseCalls, c => c.Action == "moveAbs" && Math.Abs(c.Dx - 16384) <= 1 && Math.Abs(c.Dy - 49151) <= 1);
        Assert.DoesNotContain(mouseCalls, c => c.Action == "click");

        mouseCalls.Clear();
        Assert.True(desktop.ExecuteInput("move", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A", dx: 18, dy: -12).Ok);
        Assert.Contains(mouseCalls, c => c.Action == "move" && c.Dx == 18 && c.Dy == -12);

        mouseCalls.Clear();
        Assert.True(desktop.ExecuteInput("nudge", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A", dx: 900, dy: -900).Ok);
        Assert.Contains(mouseCalls, c => c.Action == "move" && c.Dx == 400 && c.Dy == -400);

        mouseCalls.Clear();
        Assert.True(desktop.ExecuteInput("click", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.True(desktop.ExecuteInput("double_click_here", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.True(desktop.ExecuteInput("right_click_here", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.True(desktop.ExecuteInput("mouse_down", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.True(desktop.ExecuteInput("mouse_up", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Equal(3, mouseCalls.Count(c => c.Action == "click"));
        Assert.Contains(mouseCalls, c => c.Action == "rightClick");
        Assert.Contains(mouseCalls, c => c.Action == "mouseDown");
        Assert.Contains(mouseCalls, c => c.Action == "mouseUp");

        var full = RemoteDesktopService.ComputeCropBounds(1920, 1080, 960, 540, zoom: false, 2.5);
        Assert.Equal((0, 0, 1920, 1080), full);
        var zoomed = RemoteDesktopService.ComputeCropBounds(1920, 1080, 960, 540, zoom: true, 2.5);
        Assert.Equal((576, 324, 768, 432), zoomed);
        var corner = RemoteDesktopService.ComputeCropBounds(1920, 1080, 20, 20, zoom: true, 2.5);
        Assert.Equal((0, 0, 768, 432), corner);

        Assert.True(desktop.ExecuteInput("key", 0.5, 0.5, 0, null, "alt+tab", "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Contains("alt+tab", keyCalls);
        Assert.False(desktop.ExecuteInput("key", 0.5, 0.5, 0, null, "bad++key", "Tailscale", "100.64.0.10", "phone-A").Ok);

        Assert.True(desktop.ExecuteInput("type", 0.5, 0.5, 0, "SecretPass123!", null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.Contains("SecretPass123!", typedTexts);
        Assert.False(desktop.ExecuteInput("type", 0.5, 0.5, 0, "", null, "Tailscale", "100.64.0.10", "phone-A").Ok);
        Assert.False(desktop.ExecuteInput("type", 0.5, 0.5, 0, new string('a', 501), null, "Tailscale", "100.64.0.10", "phone-A").Ok);

        var bad = desktop.ExecuteInput("unknown_act", 0.5, 0.5, 0, null, null, "Tailscale", "100.64.0.10", "phone-A");
        Assert.False(bad.Ok);

        var auditText = File.ReadAllText(auditPath);
        Assert.DoesNotContain("SecretPass123!", auditText);
        Assert.Contains("DENIED_ACTION", auditText);
        var entries = audit.Recent(20);
        Assert.Contains(entries, e => e.Action == "pc_type" && e.Detail == "<redacted len=14>");
    }

    [Fact]
    public void KeepAwakeHonorsConfigEnvAndRuntimeOverride()
    {
        Environment.SetEnvironmentVariable("PHONEBOX_KEEP_AWAKE", null);
        var cfgPath = Path.Combine(_root, "cfg-keepawake.json");
        File.WriteAllText(cfgPath, """{ "remoteAi": { "keepAwake": false } }""");
        var cfg = new ConfigStore(cfgPath);
        using var ka = new KeepAwakeService(cfg, NullLogger<KeepAwakeService>.Instance);

        Assert.False(ka.IsDesired());
        Assert.True(ka.SetRuntimeOverride(true));
        Assert.True(ka.IsDesired());
        Assert.True(ka.IsActive);

        Assert.False(ka.SetRuntimeOverride(false));
        Assert.False(ka.IsDesired());
        Assert.False(ka.IsActive);

        Assert.False(ka.SetRuntimeOverride(null));
        Environment.SetEnvironmentVariable("PHONEBOX_KEEP_AWAKE", "true");
        Assert.True(ka.IsDesired());

        Environment.SetEnvironmentVariable("PHONEBOX_KEEP_AWAKE", null);
        File.WriteAllText(cfgPath, """{ "remoteAi": { "keepAwake": true } }""");
        var cfgOn = new ConfigStore(cfgPath);
        using var kaOn = new KeepAwakeService(cfgOn, NullLogger<KeepAwakeService>.Instance);
        Assert.True(kaOn.IsDesired());
    }

    [Fact]
    public async Task RemoteSocketHelloAckIncludesDiscoveredHostsArray()
    {
        var auditPath = Path.Combine(_root, "ws-hello-audit.log");
        Environment.SetEnvironmentVariable("PHONEBOX_AUDIT_LOG", auditPath);
        var cfg = new ConfigStore(Path.Combine(_root, "cfg-ws.json"));
        var sys = new SystemMonitor(NullLogger<SystemMonitor>.Instance, cfg);
        var sess = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg);
        var procs = new ProcessMonitor(NullLogger<ProcessMonitor>.Instance, sess);
        var apps = new AppCatalog(cfg, NullLogger<AppCatalog>.Instance);
        var audit = new RemoteAuditLogger();
        var cmd = new RemoteCommandService(cfg, sys, procs, new AudioControl(), new MediaMonitor(NullLogger<MediaMonitor>.Instance), apps, audit, NullLogger<RemoteCommandService>.Instance);
        var handler = new RemoteSocketHandler(cfg, cmd, audit, NullLogger<RemoteSocketHandler>.Instance);

        string? reply = null;
        await handler.ProcessMessageAsync("""{"type":"hello","apps":[]}""", "Tailscale", "100.64.0.10", "dev-1", (txt, _) =>
        {
            reply = txt;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.NotNull(reply);
        using var doc = JsonDocument.Parse(reply!);
        Assert.Equal("hello_ack", doc.RootElement.GetProperty("type").GetString());
        Assert.True(doc.RootElement.TryGetProperty("hosts", out var hostsEl) && hostsEl.ValueKind == JsonValueKind.Array);
        Assert.True(doc.RootElement.TryGetProperty("tailscaleIps", out var tsEl) && tsEl.ValueKind == JsonValueKind.Array);
    }

    [Fact]
    public void TailscaleWatchdogRecoversOnlyWhenStoppedWithoutTailscaleIp()
    {
        Assert.True(TailscaleWatchdogService.ShouldRecoverFromBackendState("Stopped", hasTailscaleIp: false));
        Assert.False(TailscaleWatchdogService.ShouldRecoverFromBackendState("Stopped", hasTailscaleIp: true));
        Assert.False(TailscaleWatchdogService.ShouldRecoverFromBackendState("Running", hasTailscaleIp: false));
        Assert.False(TailscaleWatchdogService.ShouldRecoverFromBackendState("NeedsLogin", hasTailscaleIp: false));
        Assert.False(TailscaleWatchdogService.ShouldRecoverFromBackendState(null, hasTailscaleIp: false));
    }

    [Fact]
    public async Task RemoteSocketHandlerChunksLargeTailscalePayloadsUnderMtuCeiling()
    {
        var payload = new string('A', 2100);

        var tsFrames = new List<(byte[] Bytes, bool End)>();
        await RemoteSocketHandler.SendPayloadAsync(
            "Tailscale",
            payload,
            (chunk, endOfMessage, _) =>
            {
                tsFrames.Add((chunk.ToArray(), endOfMessage));
                return Task.CompletedTask;
            },
            CancellationToken.None,
            tailscaleChunkBytes: 820,
            paceDelayMs: 0);

        Assert.Equal(3, tsFrames.Count);
        Assert.All(tsFrames, frame => Assert.InRange(frame.Bytes.Length, 1, 820));
        Assert.False(tsFrames[0].End);
        Assert.False(tsFrames[1].End);
        Assert.True(tsFrames[2].End);
        var reassembled = Encoding.UTF8.GetString(tsFrames.SelectMany(f => f.Bytes).ToArray());
        Assert.Equal(payload, reassembled);

        var wifiFrames = new List<(byte[] Bytes, bool End)>();
        await RemoteSocketHandler.SendPayloadAsync(
            "Wi-Fi",
            payload,
            (chunk, endOfMessage, _) =>
            {
                wifiFrames.Add((chunk.ToArray(), endOfMessage));
                return Task.CompletedTask;
            },
            CancellationToken.None,
            tailscaleChunkBytes: 820,
            paceDelayMs: 0);

        Assert.Single(wifiFrames);
        Assert.True(wifiFrames[0].End);
        Assert.Equal(payload.Length, wifiFrames[0].Bytes.Length);
    }

    [Fact]
    public void UpdateServiceBlocksUpstreamSelfUpdateByDefaultWhileAllowingCustomRepo()
    {
        var defaultCfgPath = Path.Combine(_root, "upd-default.json");
        File.WriteAllText(defaultCfgPath, """{"updates":{"auto":true,"repo":"ersinkoc/phonebox"}}""");
        var defaultCfg = new ConfigStore(defaultCfgPath);
        Assert.True(UpdateService.IsUpstreamSelfUpdateDisabled(defaultCfg.Get()));

        var customCfgPath = Path.Combine(_root, "upd-custom.json");
        File.WriteAllText(customCfgPath, """{"updates":{"auto":true,"repo":"my-fork/phonebox"}}""");
        var customCfg = new ConfigStore(customCfgPath);
        Assert.False(UpdateService.IsUpstreamSelfUpdateDisabled(customCfg.Get()));

        var adb = new AdbReverse(defaultCfg, NullLogger<AdbReverse>.Instance);
        var upd = new UpdateService(defaultCfg, adb, new TestLifetime(), NullLogger<UpdateService>.Instance);
        upd.MarkUpstreamBlocked();
        var st = upd.Status();
        Assert.False(st.AgentUpdate);
        Assert.False(st.AppUpdate);
        Assert.Equal("idle", st.State);
        Assert.Contains("custom PhoneBox Remote", st.Error);
    }

    private sealed class TestLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
