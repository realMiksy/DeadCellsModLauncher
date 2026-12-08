using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace DcmmInstaller;

/// <summary>
/// Stable and Beta (test) branches of the multiplayer mod, kept fully apart.
/// </summary>
/// <remarks>
/// Only one copy of the mod can sit in coremod\mods (DCCM loads every folder there and both copies
/// have the same mod name). The selected branch's copy lives there; the other branch's copy is
/// parked in coremod\dcmm-branches\&lt;branch&gt;, where DCCM never looks. Switching moves the
/// two, nothing is downloaded or deleted, so returning to Stable gives back exactly the build that
/// was installed before.
///
/// Update checks only ever compare a branch with its own source: Stable with the latest GitHub
/// release (unchanged behaviour), Beta with an imported beta package or the newest GitHub
/// pre-release. A Stable auto-update therefore can never overwrite a Beta build, or the reverse.
///
/// Beta builds keep their co-op saves in a separate folder (MSave-beta, decided by the mod
/// itself), and before every Beta launch the launcher zips both save locations, so a test build
/// cannot cost anyone their progress.
/// </remarks>
public partial class MainWindow
{
    internal enum ModBranch { Stable, Beta }

    private const string BranchMarkerName = ".dcmm-branch";
    private const string ParkedBranchesFolderName = "dcmm-branches";
    private const int SaveBackupsToKeep = 12;

    private ModBranch _branch = ModBranch.Stable;
    private string? _latestLocalZip;

    private static string LauncherDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeadCellsModLauncher");

    private static string SettingsPath => Path.Combine(LauncherDataDir, "settings.json");
    private static string BetaPackagesDir => Path.Combine(LauncherDataDir, "beta-packages");
    private static string SaveBackupsDir => Path.Combine(LauncherDataDir, "save-backups");

    private static string BranchId(ModBranch b) => b == ModBranch.Beta ? "beta" : "stable";

    // ---------------------------------------------------------------- settings

    private void LoadBranchSetting()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            if (doc.RootElement.TryGetProperty("branch", out var b) &&
                string.Equals(b.GetString(), "beta", StringComparison.OrdinalIgnoreCase))
                _branch = ModBranch.Beta;
        }
        catch
        {
            _branch = ModBranch.Stable;
        }
    }

    private void SaveBranchSetting()
    {
        try
        {
            Directory.CreateDirectory(LauncherDataDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new { branch = BranchId(_branch) }));
        }
        catch (Exception ex)
        {
            WriteLog("Could not save launcher settings: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- installed branch

    private string? InstalledModFolder()
    {
        foreach (var folder in new[] { ActiveModPath(), DisabledModPath() })
            if (folder != null && Directory.Exists(folder))
                return folder;
        return null;
    }

    /// <summary>The branch of the copy in coremod\mods. Installs made before branches existed are Stable.</summary>
    private ModBranch? ReadInstalledBranch()
    {
        var folder = InstalledModFolder();
        if (folder == null) return null;
        try
        {
            var marker = Path.Combine(folder, BranchMarkerName);
            if (File.Exists(marker) &&
                string.Equals(File.ReadAllText(marker).Trim(), "beta", StringComparison.OrdinalIgnoreCase))
                return ModBranch.Beta;
        }
        catch
        {
        }
        return ModBranch.Stable;
    }

    private void WriteBranchMarker(string modFolder)
    {
        try { File.WriteAllText(Path.Combine(modFolder, BranchMarkerName), BranchId(_branch)); }
        catch (Exception ex) { WriteLog("Could not write branch marker: " + ex.Message); }
    }

    private string? ParkedBranchPath(ModBranch b)
        => _coremodRoot == null ? null : Path.Combine(_coremodRoot, ParkedBranchesFolderName, BranchId(b), ModFolderName);

    /// <summary>
    /// Makes coremod\mods hold the selected branch: parks whatever other branch is there and
    /// brings back the selected branch's parked copy, if it has one.
    /// </summary>
    private void EnsureInstalledBranchMatchesSelection()
    {
        if (_modsRoot == null || _coremodRoot == null) return;

        var installed = InstalledModFolder();
        var installedBranch = ReadInstalledBranch();
        if (installed != null && installedBranch == _branch)
            return;

        if (installed != null && installedBranch is ModBranch other)
        {
            var park = ParkedBranchPath(other)!;
            Directory.CreateDirectory(Path.GetDirectoryName(park)!);
            if (Directory.Exists(park)) Directory.Delete(park, recursive: true);
            Directory.Move(installed, park);
            WriteLog($"Parked the {BranchId(other)} build at {park}.");
        }

        var parked = ParkedBranchPath(_branch);
        if (parked != null && Directory.Exists(parked))
        {
            var target = IsVanillaMode() ? DisabledModPath()! : ActiveModPath()!;
            Directory.CreateDirectory(_modsRoot);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(parked, target);
            WriteLog($"Restored the parked {BranchId(_branch)} build to {target}.");
        }
    }

    // ---------------------------------------------------------------- switching

    private async void BranchStable_Click(object sender, RoutedEventArgs e) => await SwitchBranchAsync(ModBranch.Stable);
    private async void BranchBeta_Click(object sender, RoutedEventArgs e) => await SwitchBranchAsync(ModBranch.Beta);

    private async Task SwitchBranchAsync(ModBranch target)
    {
        if (_busy || target == _branch) { RefreshBranchUi(); return; }

        if (target == ModBranch.Beta)
        {
            var ok = MessageBox.Show(
                "Switch to the Beta (test) branch?\n\n" +
                "• Your Stable mod is set aside, untouched, and comes back when you switch back.\n" +
                "• Beta keeps its co-op saves separately (MSave-beta).\n" +
                "• Your saves are backed up automatically before every Beta launch.\n" +
                "• Both players need the same Beta build to play together.",
                "Beta branch", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (ok != MessageBoxResult.OK) { RefreshBranchUi(); return; }
        }

        SetBusy(true);
        try
        {
            _branch = target;
            SaveBranchSetting();
            EnsureInstalledBranchMatchesSelection();
            ApplyGameTheme();
            RefreshBranchUi();
            RefreshInstalledVersion();
            SetStatus(target == ModBranch.Beta ? "Switched to the Beta branch." : "Switched back to the Stable branch.");
        }
        catch (Exception ex)
        {
            WriteLog("Branch switch failed: " + ex);
            SetStatus("Could not switch branch: " + ex.Message);
        }
        finally
        {
            SetBusy(false);
            UpdateInstallButtonState();
        }

        await CheckLatestAsync();

        // A branch with nothing installed yet gets its build straight away when one is available.
        if (ReadInstalledVersion() == null && _latestZipUrl != null && !_busy)
            await RunInstallAsync();
    }

    private void RefreshBranchUi()
    {
        Dispatcher.Invoke(() =>
        {
            var beta = _branch == ModBranch.Beta;
            BranchStableBtn.Tag = beta ? null : "selected";
            BranchBetaBtn.Tag = beta ? "selected" : null;
            BetaBanner.Visibility = beta ? Visibility.Visible : Visibility.Collapsed;
            ImportBetaBtn.Visibility = beta ? Visibility.Visible : Visibility.Collapsed;
            BranchLabel.Text = beta ? "BETA · TEST BRANCH" : "STABLE";
        });
    }

    // ---------------------------------------------------------------- beta source

    /// <summary>
    /// Beta update check. An imported package wins (it is what the player explicitly chose to
    /// test); otherwise the newest GitHub pre-release of the mod repository.
    /// </summary>
    private async Task CheckBetaLatestAsync()
    {
        _latestZipUrl = null;
        _latestLocalZip = null;
        _latestVersion = null;
        _latestAssetName = null;
        _latestAssetId = null;
        _latestAssetSize = null;
        _latestAssetCreatedAt = null;
        _latestAssetUpdatedAt = null;
        _latestAssetDigest = null;
        _latestBuildFingerprint = null;

        // GitHub first. An imported package is only used when GitHub has no beta, or when the
        // import is newer than the published one: an old import must never hide (or, worse,
        // reinstall over) a newer published beta.
        {
            SetStatus("Looking for a beta pre-release on GitHub...");
            try
            {
                using var resp = await Http.GetAsync($"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases?per_page=30");
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    foreach (var rel in doc.RootElement.EnumerateArray())
                    {
                        if (!(rel.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)) continue;
                        if (rel.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                        if (!rel.TryGetProperty("assets", out var assets)) continue;

                        foreach (var a in assets.EnumerateArray())
                        {
                            var name = a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

                            _latestVersion = rel.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
                            _latestAssetName = name;
                            _latestZipUrl = a.TryGetProperty("browser_download_url", out var dl) ? dl.GetString() : null;
                            _latestAssetId = a.TryGetProperty("id", out var aid) && aid.TryGetInt64(out var id) ? id : null;
                            _latestAssetSize = a.TryGetProperty("size", out var asz) && asz.TryGetInt64(out var size) ? size : null;
                            _latestAssetCreatedAt = a.TryGetProperty("created_at", out var aca) ? aca.GetString() : null;
                            _latestAssetUpdatedAt = a.TryGetProperty("updated_at", out var aua) ? aua.GetString() : null;
                            _latestAssetDigest = a.TryGetProperty("digest", out var adg) && adg.ValueKind == JsonValueKind.String ? adg.GetString() : null;
                            _latestBuildFingerprint = BuildAssetFingerprint(
                                _latestAssetName, _latestAssetId, _latestAssetSize, _latestAssetCreatedAt, _latestAssetUpdatedAt, _latestAssetDigest);
                            PopulateNews(
                                rel.TryGetProperty("name", out var nm) ? nm.GetString() : null,
                                _latestVersion,
                                rel.TryGetProperty("body", out var bd) ? bd.GetString() : null);
                            break;
                        }

                        if (_latestZipUrl != null) break;
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLog("Beta pre-release check failed: " + ex.Message);
            }
        }

        var local = NewestLocalBetaPackage();
        if (local != null && (_latestZipUrl == null || IsImportNewerThanPublished(local, _latestAssetUpdatedAt)))
        {
            _latestAssetId = null;
            _latestAssetSize = null;
            _latestAssetCreatedAt = null;
            _latestAssetUpdatedAt = null;
            _latestAssetDigest = null;
            UseLocalBetaPackage(local);
        }
        else if (local != null)
        {
            WriteLog("Ignoring the imported beta package " + Path.GetFileName(local) + ": the published beta is newer.");
        }

        Dispatcher.Invoke(() => LatestVer.Text = _latestVersion ?? "no beta yet");

        var installed = ReadInstalledVersion();
        var updateAvailable = RecalculateUpdateAvailable();
        if (_latestZipUrl == null)
        {
            PopulateNews("Beta branch", null,
                "No beta build is available yet.\n\nImport a beta package (.zip) with \"Import beta...\", or wait for a pre-release on GitHub.");
            SetStatus(installed == null
                ? "No beta build available. Import a beta package to test it."
                : "Beta build installed. No newer beta package found.");
        }
        else if (installed == null)
        {
            SetStatus($"Beta {_latestVersion} is ready to install.");
        }
        else if (updateAvailable)
        {
            SetStatus($"New beta build available: {installed} → {_latestVersion}.");
        }
        else
        {
            SetStatus($"You have the latest beta build ({installed}).");
        }

        RefreshUpdateIndicator();
        UpdateInstallButtonState();

        if (updateAvailable && installed != null && AutoUpdateChk.IsChecked == true && _latestZipUrl != null && !_busy)
        {
            SetStatus($"Auto-updating the beta to {_latestVersion}...");
            await RunInstallAsync();
        }
    }

    private static bool IsImportNewerThanPublished(string zipPath, string? publishedUpdatedAt)
    {
        if (!DateTimeOffset.TryParse(publishedUpdatedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var published))
            return false;
        try
        {
            return File.GetLastWriteTimeUtc(zipPath) > published.UtcDateTime;
        }
        catch
        {
            return false;
        }
    }

    private static string? NewestLocalBetaPackage()
    {
        try
        {
            if (!Directory.Exists(BetaPackagesDir)) return null;
            return new DirectoryInfo(BetaPackagesDir).GetFiles("*.zip")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private void UseLocalBetaPackage(string zipPath)
    {
        _latestLocalZip = zipPath;
        _latestZipUrl = new Uri(zipPath).AbsoluteUri;
        _latestAssetName = Path.GetFileName(zipPath);

        string? notes = null;
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var info = zip.Entries.FirstOrDefault(e => e.Name.Equals("modinfo.json", StringComparison.OrdinalIgnoreCase));
            if (info != null)
            {
                using var s = info.Open();
                using var doc = JsonDocument.Parse(s);
                _latestVersion = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            }

            var noteEntry = zip.Entries.FirstOrDefault(e =>
                e.Name.Equals("BETA-NOTES.md", StringComparison.OrdinalIgnoreCase) ||
                e.Name.Equals("CHANGELOG.md", StringComparison.OrdinalIgnoreCase));
            if (noteEntry != null)
            {
                using var reader = new StreamReader(noteEntry.Open());
                notes = reader.ReadToEnd();
            }
        }
        catch (Exception ex)
        {
            WriteLog("Could not read beta package " + zipPath + ": " + ex.Message);
        }

        using (var stream = File.OpenRead(zipPath))
        using (var sha = SHA256.Create())
            _latestBuildFingerprint = Convert.ToHexString(sha.ComputeHash(stream));

        PopulateNews($"Beta {_latestVersion ?? "build"} (imported)", _latestVersion,
            notes ?? $"Imported beta package: {Path.GetFileName(zipPath)}");
    }

    private async void ImportBeta_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new OpenFileDialog
        {
            Title = "Choose a Dead Cells Multiplayer beta package",
            Filter = "Mod package (*.zip)|*.zip",
            Multiselect = false
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            using (var zip = ZipFile.OpenRead(dlg.FileName))
            {
                if (!zip.Entries.Any(x => x.Name.Equals("modinfo.json", StringComparison.OrdinalIgnoreCase)))
                {
                    SetStatus("That zip is not a mod package (no modinfo.json inside).");
                    return;
                }
            }

            Directory.CreateDirectory(BetaPackagesDir);
            var dest = Path.Combine(BetaPackagesDir, Path.GetFileName(dlg.FileName));
            File.Copy(dlg.FileName, dest, overwrite: true);
            File.SetLastWriteTimeUtc(dest, DateTime.UtcNow);

            foreach (var old in new DirectoryInfo(BetaPackagesDir).GetFiles("*.zip")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(3))
                TryDelete(old.FullName);

            SetStatus("Beta package imported.");
            await CheckLatestAsync();
            if (_latestZipUrl != null && !_busy && (ReadInstalledVersion() == null || _updateAvailable))
                await RunInstallAsync();
        }
        catch (Exception ex)
        {
            SetStatus("Could not import the beta package: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- save backups

    /// <summary>
    /// Zips the game's save folder and Steam's cloud copy of Dead Cells saves. Keeps the newest
    /// few. Returns the backup path, or null if there was nothing to back up.
    /// </summary>
    private string? BackupSaves(string reason)
    {
        var sources = new List<(string Root, string Prefix)>();
        if (_gameRoot != null && Directory.Exists(Path.Combine(_gameRoot, "save")))
            sources.Add((Path.Combine(_gameRoot, "save"), "game-save"));

        var steam = ReadSteamPathFromRegistry();
        if (steam != null && Directory.Exists(Path.Combine(steam, "userdata")))
        {
            foreach (var user in Directory.GetDirectories(Path.Combine(steam, "userdata")))
            {
                var remote = Path.Combine(user, DeadCellsSteamAppId.ToString(), "remote");
                if (Directory.Exists(remote))
                    sources.Add((remote, "steam-cloud-" + Path.GetFileName(user)));
            }
        }

        if (sources.Count == 0) return null;

        Directory.CreateDirectory(SaveBackupsDir);
        var path = Path.Combine(SaveBackupsDir, $"{reason}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var files = 0;
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (root, prefix) in sources)
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    // Skip the game's own rotating zip backups: large, and already a backup.
                    if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    var entry = archive.CreateEntry(prefix + "/" + rel, CompressionLevel.Optimal);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var output = entry.Open();
                    input.CopyTo(output);
                    files++;
                }
            }
        }

        foreach (var old in new DirectoryInfo(SaveBackupsDir).GetFiles("*.zip")
                     .OrderByDescending(f => f.CreationTimeUtc).Skip(SaveBackupsToKeep))
            TryDelete(old.FullName);

        WriteLog($"Backed up {files} save file(s) to {path}.");
        return path;
    }

    private void SaveBackups_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = BackupSaves("manual");
            SetStatus(path == null ? "No save files were found to back up." : "Saves backed up to " + path);
            Directory.CreateDirectory(SaveBackupsDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SaveBackupsDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Could not back up saves: " + ex.Message);
        }
    }
}
