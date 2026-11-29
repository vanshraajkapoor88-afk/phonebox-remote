using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

public sealed record AiTargetStatus(
    string Id,
    string Name,
    bool Available,
    string Detail,
    IReadOnlyList<string> Models);

public sealed record AiResponse(
    bool Ok,
    string Status,
    string Output,
    string Target,
    string? ConfirmId = null,
    string? Warning = null,
    bool ReadOnly = true,
    long DurationMs = 0,
    string? ConversationId = null);

/// <summary>
/// Authenticated, audit-logged gateway allowing the phone to inspect live laptop AI sessions
/// (Antigravity, Claude Code, Codex, Cursor, OpenCode, Grok) and send prompts to local AIs
/// (Antigravity SDK, Ollama, Claude CLI, Codex CLI, Gemini CLI). Read-only by default.
/// </summary>
public sealed class RemoteAiService(
    ConfigStore cfg,
    SessionMonitor sessions,
    RemoteAuditLogger audit,
    ILogger<RemoteAiService> log)
{
    private sealed record PendingAiWrite(string DeviceId, string Target, string Prompt, string? Model, string? ConversationId, long ExpiresAtMs);

    private static readonly HttpClient OllamaHttp = new()
    {
        BaseAddress = new Uri("http://127.0.0.1:11434"),
        Timeout = TimeSpan.FromSeconds(70),
    };

    private static readonly HashSet<string> AllowedTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity", "antigravity-ollama", "ollama", "claude", "codex", "gemini", "sessions"
    };

    private static readonly TimeSpan ConfirmTtl = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<string, PendingAiWrite> _pendingWrites = new();
    private readonly ConcurrentDictionary<string, string> _conversations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<(string Role, string Content)>> _ollamaHistory = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEnabled()
    {
        if (string.Equals(EnvConfig.Get("PHONEBOX_AI_ENABLED"), "false", StringComparison.OrdinalIgnoreCase))
            return false;
        return cfg.Get().RemoteAi.Enabled;
    }

    public bool IsWriteAllowed()
    {
        if (string.Equals(EnvConfig.Get("PHONEBOX_AI_ALLOW_WRITES"), "true", StringComparison.OrdinalIgnoreCase))
            return true;
        return cfg.Get().RemoteAi.AllowWrites;
    }

    public string ResolveWorkspace()
    {
        var configured = EnvConfig.Get("PHONEBOX_AI_WORKSPACE");
        if (string.IsNullOrWhiteSpace(configured))
            configured = cfg.Get().RemoteAi.AllowedWorkspace;

        var fallback = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(configured)) return fallback;

        try
        {
            var full = Path.GetFullPath(configured.Trim());
            return Directory.Exists(full) ? full : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    public async Task<JsonObject> BuildStatusSnapshotAsync(CancellationToken ct)
    {
        var targets = await DetectTargetsAsync(ct);
        var activeSessions = sessions.Snapshot();
        var antigravityRunning = IsProcessRunning("Antigravity");

        var targetsArr = new JsonArray();
        foreach (var t in targets)
        {
            var models = new JsonArray();
            foreach (var m in t.Models) models.Add(m);
            targetsArr.Add(new JsonObject
            {
                ["id"] = t.Id,
                ["name"] = t.Name,
                ["available"] = t.Available,
                ["detail"] = t.Detail,
                ["models"] = models,
            });
        }

        var sessArr = new JsonArray();
        foreach (var s in activeSessions.Take(12))
        {
            sessArr.Add(new JsonObject
            {
                ["id"] = s.Id,
                ["tool"] = s.Tool,
                ["name"] = s.Name,
                ["project"] = s.Project,
                ["status"] = s.Status,
                ["model"] = s.Model ?? "",
                ["title"] = s.Title ?? "",
                ["since"] = s.Since,
            });
        }

        return new JsonObject
        {
            ["enabled"] = IsEnabled(),
            ["allowWrites"] = IsWriteAllowed(),
            ["workspace"] = ResolveWorkspace(),
            ["antigravitySessionsEnabled"] = cfg.Get().Antigravity.Sessions,
            ["antigravityDesktopRunning"] = antigravityRunning,
            ["targets"] = targetsArr,
            ["sessions"] = sessArr,
        };
    }

    public Task<AiResponse> AskAsync(
        string rawTarget,
        string rawPrompt,
        string? model,
        bool requestWrite,
        string route,
        string sourceIp,
        string deviceId,
        CancellationToken ct,
        string? conversationId = null,
        bool newChat = false) =>
        AskCoreAsync(rawTarget, rawPrompt, model, requestWrite, route, sourceIp, deviceId, ct, conversationId, newChat);

    private async Task<AiResponse> AskCoreAsync(
        string rawTarget,
        string rawPrompt,
        string? model,
        bool requestWrite,
        string route,
        string sourceIp,
        string deviceId,
        CancellationToken ct,
        string? explicitConversationId,
        bool newChat)
    {
        var sw = Stopwatch.StartNew();
        var target = (rawTarget ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(target)) target = "antigravity";

        if (!IsEnabled())
        {
            audit.Record(route, sourceIp, deviceId, $"ai:{target}", "disabled", "DENIED_AI_DISABLED", sw.ElapsedMilliseconds);
            return new AiResponse(false, "denied", "Remote AI access is turned off in laptop Settings (.env PHONEBOX_AI_ENABLED).", target, DurationMs: sw.ElapsedMilliseconds);
        }

        if (!AllowedTargets.Contains(target))
        {
            audit.Record(route, sourceIp, deviceId, $"ai:{target}", "unknown target", "DENIED_TARGET", sw.ElapsedMilliseconds);
            return new AiResponse(false, "denied", $"Unknown AI target '{target}'. Supported: antigravity, antigravity-ollama, ollama, claude, codex, gemini, sessions.", target, DurationMs: sw.ElapsedMilliseconds);
        }

        var prompt = (rawPrompt ?? "").Trim();
        if (target == "sessions")
        {
            var summary = await FormatSessionsSummaryAsync(ct);
            audit.Record(route, sourceIp, deviceId, "ai:sessions", "list", "ALLOWED", sw.ElapsedMilliseconds);
            return new AiResponse(true, "ok", summary, target, ReadOnly: true, DurationMs: sw.ElapsedMilliseconds);
        }

        var threadKey = $"{deviceId}:{target}";
        if (newChat)
        {
            _conversations.TryRemove(threadKey, out _);
            _ollamaHistory.TryRemove(threadKey, out _);
        }
        var activeConvId = !string.IsNullOrWhiteSpace(explicitConversationId)
            ? explicitConversationId.Trim()
            : (_conversations.TryGetValue(threadKey, out var savedId) ? savedId : null);

        if (prompt.Length == 0 || prompt.Length > 4000)
        {
            audit.Record(route, sourceIp, deviceId, $"ai:{target}", "invalid prompt len", "INVALID", sw.ElapsedMilliseconds);
            return new AiResponse(false, "invalid", "Prompt must be between 1 and 4000 characters.", target, DurationMs: sw.ElapsedMilliseconds);
        }

        if (requestWrite)
        {
            if (!IsWriteAllowed())
            {
                audit.Record(route, sourceIp, deviceId, $"ai:{target}", "write requested while read-only", "DENIED_READ_ONLY", sw.ElapsedMilliseconds);
                return new AiResponse(false, "denied", "Read-only mode is enforced on the laptop. Enable 'Allow Remote AI File Edits' in Settings first.", target, DurationMs: sw.ElapsedMilliseconds);
            }

            PruneExpired();
            var confirmId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var warning = $"Allow '{target}' AI to create/edit files inside '{ResolveWorkspace()}' for this prompt?";
            _pendingWrites[confirmId] = new PendingAiWrite(deviceId, target, prompt, model, activeConvId, DateTimeOffset.UtcNow.Add(ConfirmTtl).ToUnixTimeMilliseconds());
            audit.Record(route, sourceIp, deviceId, $"ai:{target}", Truncate(prompt, 120), "NEEDS_CONFIRM", sw.ElapsedMilliseconds);
            return new AiResponse(false, "confirm_required", warning, target, ConfirmId: confirmId, Warning: warning, ReadOnly: false, DurationMs: sw.ElapsedMilliseconds, ConversationId: activeConvId);
        }

        var res = await DispatchPromptAsync(target, prompt, model, allowWrite: false, activeConvId, threadKey, ct);
        if (!string.IsNullOrWhiteSpace(res.ConversationId)) _conversations[threadKey] = res.ConversationId;
        audit.Record(route, sourceIp, deviceId, $"ai:{target}", Truncate(prompt, 120), res.Ok ? "ALLOWED" : res.Status.ToUpperInvariant(), sw.ElapsedMilliseconds);
        return res with { DurationMs = sw.ElapsedMilliseconds };
    }

    public async Task<AiResponse> ConfirmWriteAsync(string confirmId, bool approved, string route, string sourceIp, string deviceId, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        PruneExpired();
        if (string.IsNullOrWhiteSpace(confirmId) || !_pendingWrites.TryRemove(confirmId, out var pending))
        {
            audit.Record(route, sourceIp, deviceId, "ai_confirm", confirmId ?? "", "EXPIRED_OR_INVALID", sw.ElapsedMilliseconds);
            return new AiResponse(false, "expired", "AI confirmation token expired or was not found.", "antigravity", DurationMs: sw.ElapsedMilliseconds);
        }

        if (!string.Equals(pending.DeviceId, deviceId, StringComparison.Ordinal))
        {
            audit.Record(route, sourceIp, deviceId, $"ai:{pending.Target}", "device mismatch", "DENIED_DEVICE_MISMATCH", sw.ElapsedMilliseconds);
            return new AiResponse(false, "denied", "AI write confirmation rejected: device mismatch.", pending.Target, DurationMs: sw.ElapsedMilliseconds);
        }

        if (!approved)
        {
            audit.Record(route, sourceIp, deviceId, $"ai:{pending.Target}", Truncate(pending.Prompt, 120), "CANCELLED", sw.ElapsedMilliseconds);
            return new AiResponse(true, "cancelled", "Cancelled AI file-edit request.", pending.Target, DurationMs: sw.ElapsedMilliseconds);
        }

        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > pending.ExpiresAtMs || !IsWriteAllowed())
        {
            audit.Record(route, sourceIp, deviceId, $"ai:{pending.Target}", Truncate(pending.Prompt, 120), "EXPIRED", sw.ElapsedMilliseconds);
            return new AiResponse(false, "expired", "AI write confirmation expired or writes were disabled.", pending.Target, DurationMs: sw.ElapsedMilliseconds);
        }

        var threadKey = $"{deviceId}:{pending.Target}";
        var res = await DispatchPromptAsync(pending.Target, pending.Prompt, pending.Model, allowWrite: true, pending.ConversationId, threadKey, ct);
        if (!string.IsNullOrWhiteSpace(res.ConversationId)) _conversations[threadKey] = res.ConversationId;
        audit.Record(route, sourceIp, deviceId, $"ai:{pending.Target}", Truncate(pending.Prompt, 120), res.Ok ? "CONFIRMED_OK" : "CONFIRMED_FAILED", sw.ElapsedMilliseconds);
        return res with { DurationMs = sw.ElapsedMilliseconds };
    }

    private async Task<AiResponse> DispatchPromptAsync(string target, string prompt, string? model, bool allowWrite, string? conversationId, string threadKey, CancellationToken ct)
    {
        var workspace = ResolveWorkspace();
        var chosenModel = string.IsNullOrWhiteSpace(model) ? cfg.Get().RemoteAi.DefaultModel : model.Trim();

        return target switch
        {
            "antigravity" or "antigravity-ollama" => await RunAntigravitySdkAsync(target, prompt, workspace, chosenModel, allowWrite, conversationId, ct),
            "ollama" => await RunOllamaAsync(prompt, chosenModel, threadKey, ct),
            "claude" => await RunCliPromptAsync("claude", ["-p", prompt, "--output-format", "text"], workspace, ct),
            "codex" => await RunCliPromptAsync("codex", ["exec", prompt], workspace, ct),
            "gemini" => await RunCliPromptAsync("gemini", ["-p", prompt], workspace, ct),
            _ => new AiResponse(false, "denied", $"Unsupported AI target '{target}'.", target),
        };
    }

    private async Task<IReadOnlyList<AiTargetStatus>> DetectTargetsAsync(CancellationToken ct)
    {
        var list = new List<AiTargetStatus>();
        var python = FindExecutable("python") ?? FindExecutable("python3");
        var sdkCheck = python is not null ? await ProbeAntigravitySdkAsync(python, ct) : (Installed: false, HasKey: false);
        var hasEnvKey = !string.IsNullOrWhiteSpace(EnvConfig.Get("GEMINI_API_KEY") ?? EnvConfig.Get("GOOGLE_API_KEY"));
        var hasKey = sdkCheck.HasKey || hasEnvKey;

        list.Add(new AiTargetStatus(
            "antigravity",
            "Antigravity (Gemini SDK)",
            sdkCheck.Installed && hasKey,
            !sdkCheck.Installed ? "Install python google-antigravity SDK"
                : !hasKey ? "SDK ready; set GEMINI_API_KEY in .env to prompt (or use Sessions / Ollama)"
                : "Ready (Read-only tools enabled)",
            []));

        var ollamaModels = await FetchOllamaModelsAsync(ct);
        var ollamaExe = FindExecutable("ollama");
        list.Add(new AiTargetStatus(
            "ollama",
            "Ollama (Local)",
            ollamaModels.Count > 0,
            ollamaModels.Count > 0 ? $"Running locally ({ollamaModels.Count} model(s))"
                : ollamaExe is not null ? "Installed, server not running (run 'ollama serve' or pull a model)"
                : "Not installed",
            ollamaModels));

        if (sdkCheck.Installed && ollamaModels.Count > 0)
        {
            list.Add(new AiTargetStatus(
                "antigravity-ollama",
                "Antigravity + Ollama",
                true,
                $"Antigravity local agent using Ollama ({ollamaModels[0]})",
                ollamaModels));
        }

        foreach (var (id, name) in new[] { ("claude", "Claude Code CLI"), ("codex", "Codex CLI"), ("gemini", "Gemini CLI") })
        {
            var bin = FindExecutable(id);
            list.Add(new AiTargetStatus(id, name, bin is not null, bin is not null ? "CLI found on PATH" : "Not installed on PATH", []));
        }

        return list;
    }

    private async Task<string> FormatSessionsSummaryAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        var agyRunning = IsProcessRunning("Antigravity");
        sb.AppendLine($"Antigravity Desktop app: {(agyRunning ? "Running" : "Not running")}");
        sb.AppendLine($"Antigravity session watcher: {(cfg.Get().Antigravity.Sessions ? "Enabled" : "Off (enable in Settings -> General)")}");

        var list = sessions.Snapshot();
        if (list.Count == 0)
        {
            sb.AppendLine("No active/recent AI sessions detected right now.");
        }
        else
        {
            sb.AppendLine($"Active/recent laptop AI sessions ({list.Count}):");
            foreach (var s in list.Take(10))
            {
                var titlePart = !string.IsNullOrWhiteSpace(s.Title) ? $" \"{s.Title}\"" : "";
                var modelPart = !string.IsNullOrWhiteSpace(s.Model) ? $" [{s.Model}]" : "";
                sb.AppendLine($"- {s.Tool} | {s.Project}{titlePart}{modelPart} -> {s.Status}");
            }
        }

        var ollamaModels = await FetchOllamaModelsAsync(ct);
        if (ollamaModels.Count > 0)
            sb.AppendLine("Ollama local models: " + string.Join(", ", ollamaModels));

        return sb.ToString().TrimEnd();
    }

    private async Task<AiResponse> RunAntigravitySdkAsync(string target, string prompt, string workspace, string model, bool allowWrite, string? conversationId, CancellationToken ct)
    {
        var python = FindExecutable("python") ?? FindExecutable("python3");
        if (python is null)
            return new AiResponse(false, "error", "Python is not installed on PATH on the laptop.", target);

        string effectiveModel = model;
        if (target == "antigravity-ollama" && string.IsNullOrEmpty(effectiveModel))
        {
            var models = await FetchOllamaModelsAsync(ct);
            if (models.Count == 0)
                return new AiResponse(false, "error", "Ollama is not running or has no local models pulled yet.", target);
            effectiveModel = models[0];
        }

        var scriptPath = EnsurePythonBridgeScript();
        var psi = new ProcessStartInfo(python)
        {
            WorkingDirectory = workspace,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--target");
        psi.ArgumentList.Add(target);
        psi.ArgumentList.Add("--workspace");
        psi.ArgumentList.Add(workspace);
        if (!string.IsNullOrEmpty(effectiveModel))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(effectiveModel);
        }
        if (!string.IsNullOrWhiteSpace(conversationId))
        {
            psi.ArgumentList.Add("--conversation-id");
            psi.ArgumentList.Add(conversationId);
        }
        if (allowWrite) psi.ArgumentList.Add("--allow-write");

        var gemKey = EnvConfig.Get("GEMINI_API_KEY") ?? EnvConfig.Get("GOOGLE_API_KEY");
        if (!string.IsNullOrWhiteSpace(gemKey))
            psi.Environment["GEMINI_API_KEY"] = gemKey;

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return new AiResponse(false, "error", "Failed to start Python Antigravity bridge.", target);

            await proc.StandardInput.WriteAsync(prompt);
            await proc.StandardInput.FlushAsync(ct);
            proc.StandardInput.Close();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(95));

            var outTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);

            var stdout = (await outTask).Trim();
            var stderr = (await errTask).Trim();
            if (!string.IsNullOrEmpty(stdout))
            {
                var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? stdout;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                    var cid = root.TryGetProperty("conversationId", out var cEl) ? cEl.GetString() : conversationId;
                    var msg = ok
                        ? (root.TryGetProperty("output", out var oEl) ? oEl.GetString() : null) ?? "(done)"
                        : (root.TryGetProperty("error", out var eEl) ? eEl.GetString() : null) ?? "Antigravity SDK returned an error.";
                    return new AiResponse(ok, ok ? "ok" : "error", msg, target, ReadOnly: !allowWrite, ConversationId: cid);
                }
                catch { }
            }

            var fallbackErr = !string.IsNullOrEmpty(stderr) ? stderr : $"Python exited with code {proc.ExitCode}.";
            return new AiResponse(false, "error", Truncate(fallbackErr, 1200), target, ReadOnly: !allowWrite, ConversationId: conversationId);
        }
        catch (OperationCanceledException)
        {
            return new AiResponse(false, "error", "Antigravity agent timed out after 95 seconds.", target, ReadOnly: !allowWrite, ConversationId: conversationId);
        }
        catch (Exception ex)
        {
            log.LogDebug("Antigravity bridge failed: {Msg}", ex.Message);
            return new AiResponse(false, "error", ex.Message, target, ReadOnly: !allowWrite, ConversationId: conversationId);
        }
    }

    private async Task<AiResponse> RunOllamaAsync(string prompt, string model, string threadKey, CancellationToken ct)
    {
        try
        {
            var chosen = model;
            if (string.IsNullOrWhiteSpace(chosen))
            {
                var available = await FetchOllamaModelsAsync(ct);
                if (available.Count == 0)
                {
                    return new AiResponse(false, "error",
                        "No local Ollama models found (or Ollama server is stopped). Start Ollama on the laptop and run e.g. 'ollama pull llama3.2'.",
                        "ollama");
                }
                chosen = available[0];
            }

            var history = _ollamaHistory.GetOrAdd(threadKey, _ => []);
            List<object> messages;
            lock (history)
            {
                messages = [new { role = "system", content = "You are a concise assistant running locally on the user's laptop via PhoneBox." }];
                foreach (var (r, c) in history.TakeLast(10))
                    messages.Add(new { role = r, content = c });
                messages.Add(new { role = "user", content = prompt });
            }

            var reqBody = new { model = chosen, stream = false, messages };
            using var resp = await OllamaHttp.PostAsJsonAsync("/api/chat", reqBody, ct);
            if (!resp.IsSuccessStatusCode)
                return new AiResponse(false, "error", $"Ollama returned HTTP {(int)resp.StatusCode}.", "ollama");

            var json = await resp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            var reply = json.TryGetProperty("message", out var msgObj) && msgObj.TryGetProperty("content", out var contentEl)
                ? contentEl.GetString()
                : null;
            var cleanReply = string.IsNullOrWhiteSpace(reply) ? "(empty Ollama reply)" : reply.Trim();

            lock (history)
            {
                history.Add(("user", prompt));
                history.Add(("assistant", cleanReply));
                if (history.Count > 12) history.RemoveRange(0, history.Count - 12);
            }

            return new AiResponse(true, "ok", cleanReply, "ollama", ReadOnly: true, ConversationId: threadKey);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new AiResponse(false, "error", "Could not reach local Ollama at 127.0.0.1:11434. Start Ollama on your laptop first.", "ollama");
        }
    }

    private async Task<AiResponse> RunCliPromptAsync(string tool, IEnumerable<string> args, string workspace, CancellationToken ct)
    {
        var exe = FindExecutable(tool);
        if (exe is null)
            return new AiResponse(false, "error", $"'{tool}' CLI is not installed on PATH on this laptop.", tool);

        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workspace,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return new AiResponse(false, "error", $"Failed to start '{tool}'.", tool);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));

            var outTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeout.Token);
            await proc.WaitForExitAsync(timeout.Token);

            var text = (await outTask).Trim();
            var err = (await errTask).Trim();
            var combined = string.IsNullOrEmpty(text) ? err : text;
            if (string.IsNullOrWhiteSpace(combined)) combined = $"{tool} exited with code {proc.ExitCode}.";
            return new AiResponse(proc.ExitCode == 0, proc.ExitCode == 0 ? "ok" : "error", Truncate(combined, 4000), tool, ReadOnly: true);
        }
        catch (OperationCanceledException)
        {
            return new AiResponse(false, "error", $"'{tool}' timed out after 75 seconds.", tool);
        }
        catch (Exception ex)
        {
            return new AiResponse(false, "error", ex.Message, tool);
        }
    }

    private static async Task<(bool Installed, bool HasKey)> ProbeAntigravitySdkAsync(string python, CancellationToken ct)
    {
        try
        {
            var script = EnsurePythonBridgeScript();
            var psi = new ProcessStartInfo(python)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add("--check");
            var gemKey = EnvConfig.Get("GEMINI_API_KEY") ?? EnvConfig.Get("GOOGLE_API_KEY");
            if (!string.IsNullOrWhiteSpace(gemKey)) psi.Environment["GEMINI_API_KEY"] = gemKey;

            using var proc = Process.Start(psi);
            if (proc is null) return (false, false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var json = (await proc.StandardOutput.ReadToEndAsync(timeout.Token)).Trim();
            await proc.WaitForExitAsync(timeout.Token);
            if (string.IsNullOrEmpty(json)) return (false, false);
            using var doc = JsonDocument.Parse(json);
            var installed = doc.RootElement.TryGetProperty("sdkInstalled", out var s) && s.ValueKind == JsonValueKind.True;
            var hasKey = doc.RootElement.TryGetProperty("hasGeminiKey", out var k) && k.ValueKind == JsonValueKind.True;
            return (installed, hasKey);
        }
        catch
        {
            return (false, false);
        }
    }

    private static async Task<IReadOnlyList<string>> FetchOllamaModelsAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1400));
            using var resp = await OllamaHttp.GetAsync("/api/tags", timeout.Token);
            if (!resp.IsSuccessStatusCode) return [];
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: timeout.Token);
            if (!doc.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) return [];
            var list = new List<string>();
            foreach (var item in models.EnumerateArray())
            {
                if (item.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } name)
                    list.Add(name);
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    private static string EnsurePythonBridgeScript()
    {
        var path = Path.Combine(AppPaths.LocalDir, "remote_ai.py");
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("remote_ai.py")
            ?? throw new FileNotFoundException("Embedded remote_ai.py resource missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var content = reader.ReadToEnd();

        try
        {
            Directory.CreateDirectory(AppPaths.LocalDir);
            if (!File.Exists(path) || File.ReadAllText(path, Encoding.UTF8) != content)
                File.WriteAllText(path, content, Encoding.UTF8);
        }
        catch
        {
            var temp = Path.Combine(Path.GetTempPath(), "phonebox-remote_ai.py");
            File.WriteAllText(temp, content, Encoding.UTF8);
            return temp;
        }
        return path;
    }

    internal static string? FindExecutable(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };

        foreach (var dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool IsProcessRunning(string name)
    {
        try
        {
            var procs = Process.GetProcessesByName(name);
            try { return procs.Length > 0; }
            finally { foreach (var p in procs) p.Dispose(); }
        }
        catch { return false; }
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var kv in _pendingWrites)
        {
            if (kv.Value.ExpiresAtMs <= now) _pendingWrites.TryRemove(kv.Key, out _);
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "\n... (truncated)";
}
