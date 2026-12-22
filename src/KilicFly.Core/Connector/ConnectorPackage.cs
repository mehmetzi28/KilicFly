using System.Text.Json;
using System.Text.RegularExpressions;

namespace KilicFly.Core.Connector;

/// <summary>Finds MSFS 2024's add-on folder and puts the tablet app there. The files are embedded in this assembly.</summary>
public static partial class ConnectorPackage
{
    public const string FolderName = "kilicfly-connector";
    private const string AppFolder = "html_ui/efb_ui/efb_apps/KilicFly";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The version of the embedded app, from the first line of the script.</summary>
    public static string Version { get; } = ScriptVersion().Match(System.Text.Encoding.ASCII.GetString(Resource("KilicFly.js").AsSpan(0, 200))).Groups[1].Value;

    [GeneratedRegex(@"KilicFly connector (\d+\.\d+\.\d+)")]
    private static partial Regex ScriptVersion();

    [GeneratedRegex("""^\s*InstalledPackagesPath\s+"([^"]+)"\s*$""", RegexOptions.Multiline)]
    private static partial Regex PackagesPath();

    /// <summary>MSFS 2024's settings file: Microsoft Store or Xbox app, then Steam.</summary>
    public static IEnumerable<string> SettingsFiles(string localAppData, string roamingAppData) =>
    [
        Path.Combine(localAppData, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache", "UserCfg.opt"),
        Path.Combine(roamingAppData, "Microsoft Flight Simulator 2024", "UserCfg.opt"),
    ];

    /// <summary>
    /// The add-on folder named by the sim's settings: Community2024 (add-ons for 2024 only) where there is one,
    /// else Community. Null when MSFS 2024 isn't found.
    /// </summary>
    public static string? FindCommunityFolder(IEnumerable<string> settingsFiles)
    {
        foreach (var file in settingsFiles)
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            var root = PackagesPath().Match(text.ReplaceLineEndings("\n")).Groups[1].Value;
            if (root.Length == 0) continue;
            foreach (var name in new[] { "Community2024", "Community" })
                if (Path.Combine(root, name) is var folder && Directory.Exists(folder)) return folder;
        }
        return null;
    }

    /// <summary>The installed version, or null when the app isn't installed.</summary>
    public static string? InstalledVersion(string community)
    {
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(community, FolderName, "manifest.json")));
            return manifest.RootElement.TryGetProperty("package_version", out var v) ? v.GetString() : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        catch (JsonException) { return ""; } // half written: installing again repairs it
    }

    /// <summary>Installs or updates the app. MSFS reads new add-ons only when it starts.</summary>
    public static void Install(string community)
    {
        var root = Path.Combine(community, FolderName);
        var content = new List<object>();
        foreach (var (path, bytes) in new[]
                 {
                     ($"{AppFolder}/KilicFly.js", Resource("KilicFly.js")),
                     ($"{AppFolder}/Assets/app-icon.svg", Resource("app-icon.svg")),
                 })
        {
            var target = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
            content.Add(new { path, size = bytes.Length, date = File.GetLastWriteTimeUtc(target).ToFileTimeUtc() });
        }
        File.WriteAllText(Path.Combine(root, "layout.json"), JsonSerializer.Serialize(new { content }, Json));
        // Last, so a manifest means the rest is there.
        File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new
        {
            dependencies = Array.Empty<object>(),
            content_type = "MISC",
            title = "KilicFly connector",
            manufacturer = "",
            creator = "KilicFly",
            package_version = Version,
            minimum_game_version = "1.0.0",
            release_notes = new { neutral = new { LastUpdate = "", OlderHistory = "" } },
        }, Json));
    }

    public static void Uninstall(string community)
    {
        var root = Path.Combine(community, FolderName);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private static byte[] Resource(string name)
    {
        using var stream = typeof(ConnectorPackage).Assembly.GetManifestResourceStream("connector/" + name)
            ?? throw new InvalidOperationException($"{name} is missing from KilicFly.Core.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
