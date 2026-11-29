using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;

namespace PhoneBox.Agent;

public sealed record WindowsAppItem(string Name, string LaunchTarget, string SourceKind);

/// <summary>
/// Safe, read-only Windows application discovery and launcher unifying desktop Start Menu shortcuts (.lnk),
/// installed desktop executables, and Microsoft Store / AppsFolder AppIDs without shell interpolation.
/// </summary>
internal static class WindowsAppLauncher
{
    private static readonly string[] SkipWords = ["uninstall", "remove ", "repair ", "manual", "readme", "license", "documentation", "release notes"];

    /// <summary>Lists launchable Windows apps (Start Menu shortcuts + shell:AppsFolder items), filtering out dead paths.</summary>
    public static IReadOnlyList<WindowsAppItem> ListInstalled(Func<IEnumerable<WindowsAppItem>>? customProvider = null)
    {
        if (customProvider is not null)
            return NormalizeAndSort(customProvider());
        if (!OperatingSystem.IsWindows())
            return [];

        var collected = new List<WindowsAppItem>();
        try
        {
            var done = new ManualResetEventSlim(false);
            var t = new Thread(() =>
            {
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        CollectShellAppsFolder(collected);
                        CollectStartMenuLinks(collected);
                    }
                }
                catch { }
                finally { done.Set(); }
            })
            { IsBackground = true };
#pragma warning disable CA1416
            t.SetApartmentState(ApartmentState.STA);
#pragma warning restore CA1416
            t.Start();
            done.Wait(TimeSpan.FromSeconds(4));
        }
        catch { }

        return NormalizeAndSort(collected);
    }

    internal static IReadOnlyList<WindowsAppItem> NormalizeAndSort(IEnumerable<WindowsAppItem> raw)
    {
        var byTarget = new Dictionary<string, WindowsAppItem>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, WindowsAppItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in raw)
        {
            var name = (item.Name ?? "").Trim();
            var target = (item.LaunchTarget ?? "").Trim();
            if (name.Length == 0 || target.Length == 0) continue;
            if (IsMaintenanceName(name)) continue;

            var normalized = item with { Name = name, LaunchTarget = target };
            if (!byTarget.TryAdd(target, normalized)) continue;
            if (!byName.ContainsKey(name))
                byName[name] = normalized;
        }

        return byName.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Finds the best app match by exact name, stem, prefix, or substring.</summary>
    public static WindowsAppItem? FindBestMatch(string query, IEnumerable<WindowsAppItem> items)
    {
        var q = CleanQuery(query);
        if (q.Length == 0) return null;

        var list = items.ToList();
        return list.FirstOrDefault(a => a.Name.Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(a => Path.GetFileNameWithoutExtension(a.LaunchTarget).Equals(q, StringComparison.OrdinalIgnoreCase))
            ?? list.Where(a => a.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                   .OrderBy(a => a.Name.Length).FirstOrDefault()
            ?? list.Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                   .OrderBy(a => a.Name.Length).FirstOrDefault();
    }

    /// <summary>Launches a validated Windows app path or shell:AppsFolder target using UseShellExecute = true.</summary>
    public static string? TryLaunch(string launchTarget)
    {
        var target = (launchTarget ?? "").Trim();
        if (target.Length == 0) return "Empty app target.";

        try
        {
            string fileName;
            if (Path.IsPathRooted(target))
            {
                if (!File.Exists(target)) return $"Executable not found: {target}";
                fileName = target;
            }
            else if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                fileName = target;
            }
            else
            {
                fileName = @"shell:AppsFolder\" + target;
            }

#if WINDOWS
            Shortcuts.LetTheNewWindowComeForward();
#endif
            Process.Start(new ProcessStartInfo(fileName) { UseShellExecute = true });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    internal static string CleanQuery(string raw)
    {
        var q = (raw ?? "").Trim();
        if (q.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase))
        {
            q = q[@"shell:AppsFolder\".Length..];
            var bang = q.LastIndexOf('!');
            if (bang >= 0 && bang + 1 < q.Length) q = q[(bang + 1)..];
            if (q.Equals("App", StringComparison.OrdinalIgnoreCase)) q = "";
        }
        if (q.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || q.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            q = Path.GetFileNameWithoutExtension(q);
        return q.Trim();
    }

    private static bool IsMaintenanceName(string name) =>
        SkipWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    [SupportedOSPlatform("windows")]
    private static void CollectShellAppsFolder(List<WindowsAppItem> sink)
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return;
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return;
            var folder = shellType.InvokeMember("NameSpace", BindingFlags.InvokeMethod, null, shell, ["shell:AppsFolder"]);
            if (folder is null) return;
            var items = folder.GetType().InvokeMember("Items", BindingFlags.InvokeMethod, null, folder, null);
            if (items is not System.Collections.IEnumerable enumerable) return;

            foreach (var entry in enumerable)
            {
                if (entry is null) continue;
                var et = entry.GetType();
                var name = et.InvokeMember("Name", BindingFlags.GetProperty, null, entry, null) as string;
                var path = et.InvokeMember("Path", BindingFlags.GetProperty, null, entry, null) as string;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;
                if (Path.IsPathRooted(path) && !File.Exists(path)) continue;
                sink.Add(new WindowsAppItem(name.Trim(), path.Trim(), "AppsFolder"));
            }
        }
        catch { }
    }

    [SupportedOSPlatform("windows")]
    private static void CollectStartMenuLinks(List<WindowsAppItem> sink)
    {
        var wshType = Type.GetTypeFromProgID("WScript.Shell");
        object? wsh = wshType is not null ? Activator.CreateInstance(wshType) : null;

        var dirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        }.Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d));

        foreach (var dir in dirs)
        {
            IEnumerable<string> links;
            try { links = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories); }
            catch { continue; }

            foreach (var lnk in links)
            {
                var name = Path.GetFileNameWithoutExtension(lnk);
                if (string.IsNullOrWhiteSpace(name) || IsMaintenanceName(name)) continue;

                // Validate .lnk target when pointing to a rooted file so uninstalled leftovers are filtered out.
                if (wsh is not null && wshType is not null)
                {
                    try
                    {
                        var sc = wshType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, wsh, [lnk]);
                        var target = sc?.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string;
                        if (!string.IsNullOrWhiteSpace(target) && Path.IsPathRooted(target) && !File.Exists(target))
                            continue;
                        var resolved = !string.IsNullOrWhiteSpace(target) && File.Exists(target) ? target : lnk;
                        sink.Add(new WindowsAppItem(name, resolved, "StartMenu"));
                        continue;
                    }
                    catch { }
                }
                sink.Add(new WindowsAppItem(name, lnk, "StartMenu"));
            }
        }
    }
}
