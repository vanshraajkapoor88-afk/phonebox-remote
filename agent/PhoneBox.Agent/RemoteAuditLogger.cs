using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record RemoteAuditEntry(
    string Timestamp,
    string Route,
    string SourceIp,
    string DeviceId,
    string Action,
    string Detail,
    string Outcome,
    long DurationMs);

/// <summary>
/// Records every remote connection, rejected authentication attempt, command request,
/// dangerous-command confirmation, and result to an append-only audit log on the laptop.
/// </summary>
public sealed class RemoteAuditLogger
{
    private const int MaxRecent = 80;
    private readonly Lock _lock = new();
    private readonly LinkedList<RemoteAuditEntry> _recent = new();

    public string LogPath { get; }

    public RemoteAuditLogger()
    {
        var configured = EnvConfig.Get("PHONEBOX_AUDIT_LOG");
        LogPath = !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(AppPaths.LocalDir, "remote-actions.log");
    }

    public void Record(string route, string sourceIp, string deviceId, string action, string detail, string outcome, long durationMs = 0)
    {
        var entry = new RemoteAuditEntry(
            DateTimeOffset.UtcNow.ToString("O"),
            Sanitize(route, 24),
            Sanitize(sourceIp, 64),
            Sanitize(deviceId, 48),
            Sanitize(action, 64),
            Sanitize(detail, 240),
            Sanitize(outcome, 32),
            durationMs);

        lock (_lock)
        {
            _recent.AddFirst(entry);
            while (_recent.Count > MaxRecent) _recent.RemoveLast();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
                File.AppendAllText(LogPath, line);
            }
            catch
            {
                // Logging must never crash the agent if disk is temporarily busy.
            }
        }
    }

    public IReadOnlyList<RemoteAuditEntry> Recent(int limit = 40)
    {
        lock (_lock)
            return _recent.Take(Math.Clamp(limit, 1, MaxRecent)).ToList();
    }

    private static string Sanitize(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var clean = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen] + "...";
    }
}
