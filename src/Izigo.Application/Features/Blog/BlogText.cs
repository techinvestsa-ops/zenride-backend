using System.Text.RegularExpressions;

namespace Izigo.Application.Features.Blog;

/// <summary>
/// What the website understands in an article. Anything else would break its build,
/// so it is refused when the article is saved.
/// </summary>
public static partial class BlogText
{
    public static readonly string[] Categories = ["news", "riders", "drivers", "safety", "packages"];

    /// <summary>App pictures the website has.</summary>
    public static readonly string[] Shots =
        ["choose", "complete", "earn", "online", "request", "home", "join", "matched", "ontrip", "send", "track"];

    private static readonly Dictionary<string, string[]> Fares = new()
    {
        ["car"] = ["base", "perKm", "min", "wait", "cancel"], ["bike"] = ["base", "perKm", "min", "wait", "cancel"],
        ["seat"] = ["base", "perKm", "min"], ["parcel"] = ["base", "perKm", "min"], ["bigParcel"] = ["base", "perKm", "min"],
    };

    [GeneratedRegex(@"\{(\w+)(?:\.(\w+))?\}")] private static partial Regex Value();
    [GeneratedRegex(@"^!\[(.*)\]\((.*)\)$", RegexOptions.Multiline)] private static partial Regex Shot();
    [GeneratedRegex(@"(?<!!)\[[^\]\[]+\]\(([^)]*)\)")] private static partial Regex Link();
    [GeneratedRegex(@"^(/[^/\\]|/$|#|https://[^\s/]+\.[^\s]+$|mailto:|tel:)")] private static partial Regex SafeLink();
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")] public static partial Regex SlugShape();
    [GeneratedRegex(@"^blog/[0-9a-f]{32}\.(jpg|png|webp)$")] public static partial Regex CoverShape();

    /// <summary>The first thing the website cannot show, or null.</summary>
    public static (string Code, string What)? Problem(string text)
    {
        foreach (Match m in Value().Matches(text))
        {
            var (name, part) = (m.Groups[1].Value, m.Groups[2].Value);
            if (name == "share" && part == "") continue;
            if (!Fares.TryGetValue(name, out var parts) || !parts.Contains(part)) return ("UNKNOWN_VALUE", m.Value);
        }
        foreach (Match m in Shot().Matches(text.Replace("\r", "")))
            foreach (var name in m.Groups[2].Value.Split(','))
                if (!Shots.Contains(name)) return ("UNKNOWN_PICTURE", name);
        foreach (Match m in Link().Matches(text))
            if (!SafeLink().IsMatch(m.Groups[1].Value)) return ("BAD_LINK", m.Groups[1].Value);
        return null;
    }

    public static string Slug(string title)
    {
        var plain = string.Concat(title.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark));
        var slug = NotSlug().Replace(plain.ToLowerInvariant(), "-").Trim('-');
        return slug.Length > 80 ? slug[..80].Trim('-') : slug;
    }

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NotSlug();
}
