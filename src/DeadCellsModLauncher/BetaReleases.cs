using System.Globalization;
using System.Text.Json;

namespace DcmmInstaller;

/// <summary>Picks the beta to offer from the mod repository's GitHub releases.</summary>
internal static class BetaReleases
{
    /// <summary>
    /// The newest published pre-release that contains a mod package, whoever published it.
    /// GitHub's own order cannot be used: it sorts by the date of the tagged commit, so a beta
    /// tagged on an older commit is listed below betas it replaces.
    /// </summary>
    public static (JsonElement Release, JsonElement Asset)? Newest(JsonElement releases)
    {
        (JsonElement Release, JsonElement Asset)? best = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (!IsTrue(release, "prerelease") || IsTrue(release, "draft")) continue;
            if (ModPackage(release) is not { } asset) continue;
            if (best is not { } current || Compare(release, asset, current.Release, current.Asset) > 0)
                best = (release, asset);
        }
        return best;
    }

    /// <summary>The mod's zip. Some releases also carry the mod loader as win-x64.zip.</summary>
    private static JsonElement? ModPackage(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        JsonElement? anyZip = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = Text(asset, "name") ?? "";
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("DeadCellsMultiplayerMod", StringComparison.OrdinalIgnoreCase)) return asset;
            if (!name.Equals("win-x64.zip", StringComparison.OrdinalIgnoreCase)) anyZip ??= asset;
        }
        return anyZip;
    }

    private static int Compare(JsonElement releaseA, JsonElement assetA, JsonElement releaseB, JsonElement assetB)
    {
        var byVersion = CompareVersions(Text(releaseA, "tag_name"), Text(releaseB, "tag_name"));
        return byVersion != 0 ? byVersion : Uploaded(assetA).CompareTo(Uploaded(assetB));
    }

    /// <summary>
    /// Semantic version order: 0.9.0-beta.2 &lt; 0.9.0-beta.10 &lt; 0.9.0 &lt; 0.9.1-beta.1.
    /// A tag that is not a version sorts below every tag that is.
    /// </summary>
    public static int CompareVersions(string? a, string? b)
    {
        var x = Parse(a);
        var y = Parse(b);
        if (x is null || y is null) return (x is null ? 0 : 1) - (y is null ? 0 : 1);

        var byNumber = x.Value.Number.CompareTo(y.Value.Number);
        if (byNumber != 0) return byNumber;

        var (preA, preB) = (x.Value.Pre, y.Value.Pre);
        if (preA.Length == 0 || preB.Length == 0)
            return (preA.Length == 0 ? 1 : 0) - (preB.Length == 0 ? 1 : 0);

        for (var i = 0; i < Math.Min(preA.Length, preB.Length); i++)
        {
            var numericA = int.TryParse(preA[i], NumberStyles.None, CultureInfo.InvariantCulture, out var na);
            var numericB = int.TryParse(preB[i], NumberStyles.None, CultureInfo.InvariantCulture, out var nb);
            var part = numericA && numericB ? na.CompareTo(nb)
                : numericA != numericB ? (numericA ? -1 : 1)
                : string.Compare(preA[i], preB[i], StringComparison.OrdinalIgnoreCase);
            if (part != 0) return part;
        }
        return preA.Length.CompareTo(preB.Length);
    }

    private static (Version Number, string[] Pre)? Parse(string? tag)
    {
        var text = (tag ?? "").Trim().TrimStart('v', 'V').TrimStart('.').Split('+')[0];
        var dash = text.IndexOf('-');
        var core = (dash < 0 ? text : text[..dash]).Split('.');
        if (core.Length is < 2 or > 3) return null;

        var numbers = new int[3];
        for (var i = 0; i < core.Length; i++)
            if (!int.TryParse(core[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;

        var pre = dash < 0 ? [] : text[(dash + 1)..].Split('.', StringSplitOptions.RemoveEmptyEntries);
        return (new Version(numbers[0], numbers[1], numbers[2]), pre);
    }

    private static DateTimeOffset Uploaded(JsonElement asset)
        => DateTimeOffset.TryParse(Text(asset, "updated_at"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue;

    private static bool IsTrue(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
