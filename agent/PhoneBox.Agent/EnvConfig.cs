using System.Security.Cryptography;

namespace PhoneBox.Agent;

/// <summary>
/// Loads configuration overrides from a local <c>.env</c> file without hardcoding secrets or IPs in code.
/// Search order: current working directory, application base directory, and <see cref="AppPaths.ConfigDir"/>.
/// </summary>
public static class EnvConfig
{
    private static readonly Lock Sync = new();
    private static Dictionary<string, string>? _loaded;
    private static string? _activeEnvPath;

    public static string DefaultUserEnvPath => Path.Combine(AppPaths.ConfigDir, ".env");

    public static void Load(string? explicitPath = null)
    {
        lock (Sync)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(explicitPath)) candidates.Add(explicitPath);
            candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), ".env"));
            candidates.Add(Path.Combine(AppContext.BaseDirectory, ".env"));
            candidates.Add(DefaultUserEnvPath);

            foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(path)) continue;
                _activeEnvPath ??= path;
                foreach (var (k, v) in ParseFile(path))
                {
                    if (!map.ContainsKey(k)) map[k] = v;
                }
            }
            _loaded = map;
        }
    }

    internal static IEnumerable<(string Key, string Value)> ParseFile(string path)
    {
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                line = line[7..].Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 && ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
                val = val[1..^1];
            if (key.Length > 0) yield return (key, val);
        }
    }

    public static string? Get(string key)
    {
        var fromProcess = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(fromProcess)) return fromProcess.Trim();
        lock (Sync)
        {
            if (_loaded is null) return null;
            return _loaded.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        }
    }

    public static int? GetInt(string key, int min = 1, int max = 65535) =>
        int.TryParse(Get(key), out var n) && n >= min && n <= max ? n : null;

    public static IReadOnlyList<string> GetCsv(string key) =>
        (Get(key) ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(x => x.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <summary>
    /// Ensures a shared authentication token exists without hardcoding one.
    /// Reads <c>PHONEBOX_REMOTE_TOKEN</c> from environment / <c>.env</c>; if missing, falls back to
    /// <see cref="LanConfig.Token"/> or generates a fresh 256-bit token and saves it in the user's private <c>.env</c>.
    /// </summary>
    public static string EnsureRemoteToken(ConfigStore cfg)
    {
        if (Get("PHONEBOX_REMOTE_TOKEN") is { Length: >= 16 } envToken)
            return envToken;

        var existing = cfg.Get().Lan.Token;
        if (!string.IsNullOrWhiteSpace(existing) && existing.Length >= 16)
            return existing;

        var generated = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        lock (Sync)
        {
            var target = _activeEnvPath ?? DefaultUserEnvPath;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var lines = File.Exists(target) ? File.ReadAllLines(target).ToList() : [];
                var replaced = false;
                for (var i = 0; i < lines.Count; i++)
                {
                    if (lines[i].TrimStart().StartsWith("PHONEBOX_REMOTE_TOKEN=", StringComparison.OrdinalIgnoreCase))
                    {
                        lines[i] = $"PHONEBOX_REMOTE_TOKEN={generated}";
                        replaced = true;
                        break;
                    }
                }
                if (!replaced) lines.Add($"PHONEBOX_REMOTE_TOKEN={generated}");
                using var fs = AppPaths.CreatePrivate(target);
                using var sw = new StreamWriter(fs);
                foreach (var l in lines) sw.WriteLine(l);
                _loaded ??= new(StringComparer.OrdinalIgnoreCase);
                _loaded["PHONEBOX_REMOTE_TOKEN"] = generated;
                _activeEnvPath = target;
            }
            catch
            {
                // Still keep the generated token in memory if file write fails.
            }
        }
        return generated;
    }

    public static string? ActiveEnvFilePath
    {
        get { lock (Sync) { return _activeEnvPath; } }
    }
}
