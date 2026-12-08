using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace DcmmInstaller;

/// <summary>
/// Which .NET runtime DCCM needs, and getting it installed.
/// </summary>
/// <remarks>
/// DCCM moved from .NET 10 to .NET 11 (its Directory.Build.props targets net11.0). The version
/// is therefore read from the installed DCCM's own runtimeconfig files instead of being hard-coded,
/// and the installer comes from Microsoft's release metadata for that channel, checked against
/// the SHA-512 Microsoft publishes before it is run.
/// </remarks>
public partial class MainWindow
{
    /// <summary>What current DCCM releases target, used before DCCM is installed.</summary>
    private const int DefaultDccmDotNetMajor = 11;

    private const string DotNetReleaseMetadataUrl =
        "https://builds.dotnet.microsoft.com/dotnet/release-metadata/{0}.0/releases.json";

    private const string DotNetDownloadPageFormat = "https://dotnet.microsoft.com/download/dotnet/{0}.0";

    private readonly record struct DotNetRequirement(int Major, bool AcceptsNewerMajor, string Source);

    /// <summary>
    /// The runtime the installed DCCM asks for. A config with rollForward Major/LatestMajor also
    /// runs on any newer major, which is how a .NET 10 DCCM keeps working once .NET 11 is installed.
    /// </summary>
    private DotNetRequirement GetRequiredDotNet()
    {
        var best = (DotNetRequirement?)null;
        try
        {
            var coreRoot = _coremodRoot == null ? null : Path.Combine(_coremodRoot, "core", "host");
            if (coreRoot != null && Directory.Exists(coreRoot))
            {
                foreach (var file in Directory.EnumerateFiles(coreRoot, "*.runtimeconfig.json", SearchOption.AllDirectories))
                {
                    if (!TryReadRuntimeConfig(file, out var major, out var acceptsNewer))
                        continue;
                    // The strictest file wins: the highest major, and exact-major if any file needs it.
                    if (best == null || major > best.Value.Major)
                        best = new DotNetRequirement(major, acceptsNewer, Path.GetFileName(file));
                    else if (major == best.Value.Major && !acceptsNewer)
                        best = best.Value with { AcceptsNewerMajor = false };
                }
            }
        }
        catch
        {
        }

        return best ?? new DotNetRequirement(DefaultDccmDotNetMajor, true, "latest DCCM release");
    }

    private static bool TryReadRuntimeConfig(string path, out int major, out bool acceptsNewerMajor)
    {
        major = 0;
        acceptsNewerMajor = false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("runtimeOptions", out var options))
                return false;

            var rollForward = options.TryGetProperty("rollForward", out var rf) ? rf.GetString() ?? string.Empty : string.Empty;
            acceptsNewerMajor = rollForward.Equals("Major", StringComparison.OrdinalIgnoreCase) ||
                                rollForward.Equals("LatestMajor", StringComparison.OrdinalIgnoreCase);

            IEnumerable<JsonElement> frameworks = Array.Empty<JsonElement>();
            if (options.TryGetProperty("framework", out var single))
                frameworks = new[] { single };
            else if (options.TryGetProperty("frameworks", out var many) && many.ValueKind == JsonValueKind.Array)
                frameworks = many.EnumerateArray().ToArray();

            foreach (var fw in frameworks)
            {
                if (fw.TryGetProperty("name", out var name) &&
                    string.Equals(name.GetString(), "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase) &&
                    fw.TryGetProperty("version", out var ver) &&
                    Version.TryParse((ver.GetString() ?? string.Empty).Split('-')[0], out var v))
                {
                    major = v.Major;
                    return major > 0;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    /// <summary>Every Microsoft.NETCore.App runtime on this PC (x64, machine-wide and per-user).</summary>
    private static IReadOnlyList<string> GetDotNetRuntimeVersions()
    {
        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.NETCore.App"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "shared", "Microsoft.NETCore.App")
        };

        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var version = Path.GetFileName(dir);
                    if (Version.TryParse(version.Split('-')[0], out _))
                        versions.Add(version);
                }
            }
            catch { }
        }

        return versions
            .OrderBy(v => Version.TryParse(v.Split('-')[0], out var p) ? p : new Version(0, 0))
            .ToArray();
    }

    private static IReadOnlyList<string> GetMatchingDotNetRuntimes(DotNetRequirement need) =>
        GetDotNetRuntimeVersions()
            .Where(v => Version.TryParse(v.Split('-')[0], out var p) &&
                        (need.AcceptsNewerMajor ? p.Major >= need.Major : p.Major == need.Major))
            .ToArray();

    private bool HasRequiredDotNetRuntime() => GetMatchingDotNetRuntimes(GetRequiredDotNet()).Count > 0;

    private readonly record struct DotNetInstaller(string Version, string Url, string FileName, string Sha512);

    /// <summary>The newest x64 runtime installer of a .NET channel, from Microsoft's release metadata.</summary>
    private static async Task<DotNetInstaller> ResolveDotNetRuntimeInstallerAsync(int major)
    {
        var url = string.Format(System.Globalization.CultureInfo.InvariantCulture, DotNetReleaseMetadataUrl, major);
        using var response = await Http.GetAsync(url);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        foreach (var release in root.GetProperty("releases").EnumerateArray())
        {
            if (!release.TryGetProperty("runtime", out var runtime) || runtime.ValueKind != JsonValueKind.Object)
                continue;
            if (!runtime.TryGetProperty("files", out var files))
                continue;

            foreach (var file in files.EnumerateArray())
            {
                var rid = file.TryGetProperty("rid", out var r) ? r.GetString() : null;
                var fileUrl = file.TryGetProperty("url", out var u) ? u.GetString() : null;
                var hash = file.TryGetProperty("hash", out var h) ? h.GetString() : null;
                if (rid != "win-x64" || fileUrl == null || hash == null ||
                    !fileUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var version = runtime.TryGetProperty("version", out var rv) ? rv.GetString() ?? "?" : "?";
                return new DotNetInstaller(version, fileUrl, Path.GetFileName(new Uri(fileUrl).LocalPath), hash);
            }
        }

        throw new InvalidOperationException($"Microsoft's release list for .NET {major} has no Windows x64 runtime installer.");
    }

    private async Task InstallDotNetRuntimeAsync(DotNetRequirement need)
    {
        SetStatus($"DCCM needs the .NET {need.Major} Runtime. Looking up the official Microsoft installer...");
        DotNetInstaller installer;
        try
        {
            installer = await ResolveDotNetRuntimeInstallerAsync(need.Major);
        }
        catch (Exception ex)
        {
            WriteLog($"Could not read the .NET {need.Major} release list: {ex.Message}");
            OpenUrl(string.Format(System.Globalization.CultureInfo.InvariantCulture, DotNetDownloadPageFormat, need.Major));
            throw new InvalidOperationException(
                $"The .NET {need.Major} Runtime installer could not be located. The official Microsoft download page has been opened: install the x64 Runtime, then try again.", ex);
        }

        SetStatus($"Downloading the .NET {installer.Version} Runtime from Microsoft...");
        await DownloadAndRunPrerequisiteAsync(
            installer.Url,
            installer.FileName,
            "/install /passive /norestart",
            $".NET {installer.Version} Runtime",
            installer.Sha512);
    }

    private static void VerifySha512(string path, string expectedHex, string displayName)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA512.Create();
        var actual = Convert.ToHexString(sha.ComputeHash(stream));
        if (!actual.Equals(expectedHex.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The downloaded {displayName} installer does not match the checksum Microsoft published, so it was not run. Try again later.");
    }
}
