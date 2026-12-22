using System.Text.Json;

namespace KilicFly.Core;

/// <summary>Who took an aircraft photo and under which licence KilicFly shows it.</summary>
public sealed record PhotoCredit(long TypeId, string Aircraft, string File, string Author, string License, string LicenseUrl, string PageUrl)
{
    /// <summary>The license text, or the photo's page when the license has none (public domain).</summary>
    public string LicenseLink => LicenseUrl.Length > 0 ? LicenseUrl : PageUrl;
    public string AuthorText => $"{Aircraft}: {Author}";
}

/// <summary>Reads Assets/Aircraft/credits.json, the list that goes with the hangar's photos.</summary>
public static class PhotoCredits
{
    public static IReadOnlyList<PhotoCredit> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(e => new PhotoCredit(
            e.GetProperty("id").GetInt64(), Text(e, "aircraft"), Text(e, "file"), Text(e, "author"),
            Text(e, "license"), Link(e, "license_url"), Link(e, "page"))).ToList();
    }

    private static string Link(JsonElement e, string name) => Text(e, name) is var s && s.StartsWith("http://", StringComparison.Ordinal) ? "https" + s[4..] : s;

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}
