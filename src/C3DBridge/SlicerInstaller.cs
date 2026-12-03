// C3D Print Bridge — install / update the slicers on demand
// (2026.1203.1790-install-slicers, Marlena Dec 3, 2026:
// "The bridge should have a install Slicers function, to call
// the latest installers").
//
// For each of the three known slicers, fetch the latest official
// installer from its GitHub latest release (same repos and asset
// patterns the installer script uses — Install-C3DBridge.ps1
// Get-GitHubLatestInstallerUrl), download it with curl.exe
// (built into Windows 10/11; .NET HttpClient only when curl.exe
// is missing), verify it is a real installer (exists, >= 1 MB —
// the same bar as the installer script), and run it silently
// (NSIS /S) into the dashboard default location (or the
// C:\Program Files fallback when no default is stored) — never
// into the bridge folder, and never deleting a slicer or a
// slicer folder. The installed exe is discovered afterwards and
// its path written into bridge-config.json (only when the
// configured path is blank or points at a missing exe — a
// working local path is never overwritten).
//
// A slicer already present at the latest version is left alone:
// the installed exe's file version is compared against the
// latest release tag (no download needed for the comparison).
// When the tag does not parse as a version, or the installed
// version cannot be read, the installed copy is left alone
// with the reason — the bridge never spends a ~439 MB download
// on a version it cannot prove is newer. A download/install
// failure fails honestly for that slicer only (result "failed"
// + an install_failed error report) and the other slicers
// still run.
//
// Triggered two ways: the `install_slicers` farm control
// (contract §F.1 — machine-level, no printer) and the tray
// menu / `C3DBridge.exe --install-slicers`. The control path
// runs the install on a background task so a large download
// never stalls the poll loop; the control-report carries one
// line per slicer when it finishes.

using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace C3DBridge;

public static class SlicerInstaller
{
    /// <summary>One slicer: the installer-script table,
    /// mirrored in C# (same repos, same asset patterns,
    /// same display folders). ExeNames lists every exe
    /// name the slicer's installer is known to put on
    /// disk — OrcaSlicer's is hyphenated
    /// (orca-slicer.exe; the unhyphenated name is the
    /// installer's own false-negative, see AGENTS.md Nov
    // 24, 2026) and Snapmaker Orca has two variants.</summary>
    public sealed record SlicerSpec(
        string Key,
        string Repo,
        string AssetPattern,
        string Display,
        string[] ExeNames);

    public static readonly SlicerSpec[] Specs = new[]
    {
        new SlicerSpec("bambu-studio", "bambulab/BambuStudio",
            "Bambu_Studio_win-*.exe", "Bambu Studio",
            new[] { "bambu-studio.exe" }),
        new SlicerSpec("snapmaker-orca", "Snapmaker/OrcaSlicer",
            "Snapmaker_Orca_Windows_Installer_*.exe", "Snapmaker Orca",
            new[] { "snapmaker-orca.exe", "Snapmaker Orca.exe" }),
        new SlicerSpec("orcaslicer", "OrcaSlicer/OrcaSlicer",
            "OrcaSlicer_Windows_Installer_V*_x64.exe", "OrcaSlicer",
            new[] { "orca-slicer.exe", "orcaslicer.exe" }),
    };

    /// <summary>One slicer's outcome. Outcome is
    /// "installed" / "already_present" / "failed".
    /// Detail is one plain line for the control-report
    /// and the console (never a path the operator must
    /// act on without context).</summary>
    public sealed record SlicerInstallResult(
        string Slicer, string Outcome, string Detail);

    /// <summary>Minimum size for a downloaded installer to
    /// count as real — the installer script's 1 MB bar.
    /// A smaller file is an error page or a stub, never an
    /// installer, and is never run.</summary>
    public const long MinInstallerBytes = 1_048_576;

    /// <summary>Install target for a slicer: the dashboard
    /// default location when the local config stores one,
    /// else C:\Program Files\&lt;Display&gt;. NEVER the
    /// bridge folder: a stored default that IS the bridge
    /// install (or inside it) falls back to Program Files
    /// — a slicer must never land in D:\C3D-Tools\Bridge,
    /// where a bridge reinstall would wipe it.</summary>
    public static string InstallDirFor(SlicerSpec spec, BridgeConfig cfg)
    {
        string? stored = null;
        if (cfg.SlicerDefaultLocations.TryGetValue(spec.Key, out var loc)
            && !string.IsNullOrWhiteSpace(loc))
            stored = loc.Trim();
        var dir = stored ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            spec.Display);
        var appDir = Config.AppDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var norm = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(norm, appDir, StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith(appDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || norm.StartsWith(appDir + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                spec.Display);
        }
        return dir;
    }

    /// <summary>Find an installed exe for a slicer without
    /// touching the config: the configured path first
    /// (when it exists), then the dashboard default
    /// location (directly under it, in a slicer-word /
    /// display-name / no-space subfolder), then the
    /// C:\Program Files fallback paths. Every known exe
    /// name variant is tried. Returns the first path that
    /// actually exists, or null.</summary>
    public static string? FindInstalledExe(SlicerSpec spec, BridgeConfig cfg)
    {
        var configured = MachineInfo.ConfiguredPathFor(cfg, spec.Key);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            try { if (File.Exists(configured.Trim())) return configured.Trim(); } catch { /* a miss, not a crash */ }
        }
        var locations = new List<string>();
        if (cfg.SlicerDefaultLocations.TryGetValue(spec.Key, out var loc)
            && !string.IsNullOrWhiteSpace(loc))
        {
            var l = loc.Trim();
            locations.Add(l);
            locations.Add(Path.Combine(l, spec.Key));
            locations.Add(Path.Combine(l, spec.Display));
            locations.Add(Path.Combine(l, spec.Display.Replace(" ", "")));
        }
        locations.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            spec.Display));
        foreach (var dir in locations)
        {
            foreach (var exe in spec.ExeNames)
            {
                var candidate = Path.Combine(dir, exe);
                try { if (File.Exists(candidate)) return candidate; } catch { /* a miss, not a crash */ }
            }
        }
        return null;
    }

    /// <summary>Installed exe's file version, or null when
    /// it cannot be read (no exe, or no version resource).
    /// Never throws: an unreadable version is "unknown",
    /// never a crash and never a reason to reinstall.</summary>
    public static Version? InstalledVersion(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        try
        {
            var raw = FileVersionInfo.GetVersionInfo(exePath.Trim()).FileVersion;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return Version.TryParse(raw.Trim(), out var v) ? v : null;
        }
        catch { return null; }
    }

    /// <summary>Parse a GitHub release tag into a version:
    /// "v2.9.1" -&gt; 2.9.1, "2.5.1" -&gt; 2.5.1. Anything
    /// that does not start with a dotted numeric version
    /// returns null — an unparseable tag never triggers a
    /// download.</summary>
    public static Version? ParseReleaseTagVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim().TrimStart('v', 'V');
        var m = Regex.Match(t, @"^(\d+(?:\.\d+){0,3})");
        if (!m.Success) return null;
        return Version.TryParse(m.Groups[1].Value, out var v) ? v : null;
    }

    /// <summary>Pick the installer asset out of a GitHub
    /// latest-release JSON body: the first asset whose
    /// name matches the wildcard pattern, with a
    /// browser_download_url on https://github.com/.
    /// Returns (url, tag) — url null when no asset
    /// matches or the URL is not a github.com download
    /// (nothing is ever downloaded from an unverified
    /// source). Pure JSON in / out, so the harness can
    /// pin it with no network.</summary>
    public static (string? Url, string? Tag) PickLatestInstallerUrl(string releaseJson, string assetPattern)
    {
        string? tag = null;
        try
        {
            using var doc = JsonDocument.Parse(releaseJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String)
                tag = t.GetString();
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return (null, tag);
            var regex = new Regex("^" + Regex.Escape(assetPattern).Replace(@"\*", ".*") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                    continue;
                var name = nameEl.GetString() ?? "";
                if (!regex.IsMatch(name)) continue;
                if (!asset.TryGetProperty("browser_download_url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String)
                    continue;
                var url = urlEl.GetString() ?? "";
                if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                    continue;
                return (url, tag);
            }
        }
        catch { return (null, tag); }
        return (null, tag);
    }

    /// <summary>Resolve a slicer's latest installer URL from
    /// the GitHub latest release (same endpoint and
    /// User-Agent as the installer script). Returns
    /// (url, tag, reason) — reason is "" on success, else
    /// the plain failure for the per-slicer report.</summary>
    public static async Task<(string? Url, string? Tag, string Reason)> ResolveLatestInstallerUrlAsync(
        SlicerSpec spec, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("C3DBridge/1.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        string json;
        try
        {
            using var res = await http.GetAsync(
                "https://api.github.com/repos/" + spec.Repo + "/releases/latest", ct);
            if (!res.IsSuccessStatusCode)
                return (null, null, $"GitHub latest release for {spec.Repo} answered HTTP {(int)res.StatusCode}.");
            json = await res.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex)
        {
            return (null, null, $"Could not reach the GitHub latest release for {spec.Repo} ({ex.Message}).");
        }
        var (url, tag) = PickLatestInstallerUrl(json, spec.AssetPattern);
        if (url is null)
            return (null, tag, $"No asset matching '{spec.AssetPattern}' in the latest {spec.Repo} release.");
        return (url, tag, "");
    }

    /// <summary>A downloaded file counts as a real installer
    /// only when it exists and is at least 1 MB. Pure file
    /// check, so the harness can pin it with no network.</summary>
    public static bool VerifyInstallerFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length >= MinInstallerBytes;
        }
        catch { return false; }
    }

    /// <summary>Download an installer with curl.exe (built
    /// into Windows 10/11): `curl.exe -L --fail -o file
    /// url`. --fail makes an HTTP error fail instead of
    /// writing an error page to disk. Returns (ok,
    /// reason). When curl.exe is MISSING (Win32Exception
    /// on start), falls back to .NET HttpClient — the only
    /// fallback; a curl download failure is reported
    /// honestly, never silently retried another way.</summary>
    public static async Task<(bool Ok, string Reason)> DownloadInstallerAsync(
        string url, string destPath, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("curl.exe",
                "-sS -L --fail -o \"" + destPath + "\" " + url)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, "curl.exe could not be started.");
            // Drain both streams while the download runs:
            // a redirected stream nobody reads fills its
            // pipe buffer and blocks the child (curl's
            // progress meter writes to stderr constantly).
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            var exited = await Task.Run(() => proc.WaitForExit(600_000), ct);
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return (false, "curl.exe timed out after 10 minutes.");
            }
            await Task.WhenAll(outTask, errTask);
            if (proc.ExitCode != 0)
            {
                var err = (await errTask).Trim();
                if (err.Length > 200) err = err[..200];
                return (false, $"curl.exe failed (exit {proc.ExitCode})" +
                    (err.Length > 0 ? $": {err}" : "."));
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // curl.exe missing: .NET HttpClient fallback.
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("C3DBridge/1.0");
                using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!res.IsSuccessStatusCode)
                    return (false, $"Installer download answered HTTP {(int)res.StatusCode}.");
                await using var stream = await res.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(destPath);
                await stream.CopyToAsync(file, ct);
            }
            catch (Exception ex)
            {
                return (false, $"Installer download failed ({ex.Message}).");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Installer download failed ({ex.Message}).");
        }
        if (!VerifyInstallerFile(destPath))
            return (false, "The downloaded installer is missing or suspiciously small (under 1 MB). Nothing installed.");
        return (true, "");
    }

    /// <summary>Run one installer silently (NSIS /S) into
    /// its directory. /D must be the last argument and is
    /// left unquoted even when the path contains spaces
    /// (NSIS rule — same as the installer script).
    /// Returns (ok, reason); a non-zero exit is a failure,
    /// never a partial install claim.</summary>
    public static async Task<(bool Ok, string Reason)> RunInstallerAsync(
        string installerPath, string installDir, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(installerPath, "/S /D=" + installDir)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return (false, "The installer could not be started.");
            // Drain both streams while it runs (same pipe
            // rule as the curl download above).
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            var exited = await Task.Run(() => proc.WaitForExit(600_000), ct);
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return (false, "The installer timed out after 10 minutes.");
            }
            await Task.WhenAll(outTask, errTask);
            if (proc.ExitCode != 0)
                return (false, $"The installer exited with code {proc.ExitCode}. Nothing recorded in bridge-config.json.");
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"The installer could not run ({ex.Message}).");
        }
    }

    /// <summary>Install / update all three slicers. Loads
    /// the local config fresh, works slicer by slicer
    /// (a failure fails that slicer only), and returns one
    /// result per slicer in dashboard order. Never deletes
    /// a slicer or a slicer folder; never installs into
    /// the bridge folder. A slicer whose exe is already
    /// present at the latest release version is reported
    /// "already_present" with its version — no download.
    /// Failures are also reported to the dashboard as
    /// install_failed / source install (contract §Q.4),
    /// so a failed slicer surfaces in the bridge errors
    /// table, not just in the log.</summary>
    public static async Task<List<SlicerInstallResult>> InstallSlicersAsync(
        ErrorReporter errors, CancellationToken ct)
    {
        var results = new List<SlicerInstallResult>();
        var (loaded, loadError) = Config.Load();
        if (loaded is null)
        {
            var reason = $"Could not read the local bridge config ({loadError}); no slicer was installed.";
            Program.Log($"[install-slicers] {reason}");
            foreach (var spec in Specs)
                results.Add(new SlicerInstallResult(spec.Key, "failed", reason));
            return results;
        }
        var cfg = loaded;
        foreach (var spec in Specs)
        {
            try
            {
                results.Add(await InstallOneAsync(spec, errors, cfg, ct));
            }
            catch (Exception ex)
            {
                var reason = $"Unexpected failure ({ex.Message}).";
                Program.Log($"[install-slicers] {spec.Key}: {reason}");
                await errors.ReportAsync("install_failed", "error", "install",
                    $"Slicer '{spec.Key}' could not be installed.", reason, "", "", ct);
                results.Add(new SlicerInstallResult(spec.Key, "failed", reason));
            }
            // Re-load: the previous slicer may have saved a
            // path into the config (a fresh load keeps every
            // other field, same as SlicerSetup).
            var (reloaded, _) = Config.Load();
            if (reloaded is not null) cfg = reloaded;
        }
        return results;
    }

    private static async Task<SlicerInstallResult> InstallOneAsync(
        SlicerSpec spec, ErrorReporter errors,
        BridgeConfig cfg, CancellationToken ct)
    {
        var installed = FindInstalledExe(spec, cfg);
        var installedVersion = InstalledVersion(installed);
        var (url, tag, resolveReason) = await ResolveLatestInstallerUrlAsync(spec, ct);
        if (url is null)
        {
            var reason = resolveReason.Length > 0 ? resolveReason
                : $"Could not verify a download URL from the official {spec.Repo} latest release. Nothing downloaded.";
            Program.Log($"[install-slicers] {spec.Key}: FAILED — {reason}");
            await errors.ReportAsync("install_failed", "error", "install",
                $"Slicer '{spec.Key}' could not be installed.", reason, "", "", ct);
            return new SlicerInstallResult(spec.Key, "failed", reason);
        }
        // Already present at the latest version: left alone.
        // The comparison needs BOTH versions; when either
        // side is unreadable the installed copy stays —
        // the bridge never spends a large download on a
        // version it cannot prove is newer.
        var latestVersion = ParseReleaseTagVersion(tag);
        if (installed is not null)
        {
            if (installedVersion is not null && latestVersion is not null
                && installedVersion >= latestVersion)
            {
                var detail = $"Already present ({installedVersion}, latest {tag}); left alone.";
                Program.Log($"[install-slicers] {spec.Key}: {detail}");
                return new SlicerInstallResult(spec.Key, "already_present", detail);
            }
            if (installedVersion is null || latestVersion is null)
            {
                var detail = installedVersion is null
                    ? $"Already present (installed version unreadable, latest {tag ?? "unknown"}); left alone."
                    : $"Already present ({installedVersion}; latest release tag '{tag ?? "unknown"}' did not parse as a version); left alone.";
                Program.Log($"[install-slicers] {spec.Key}: {detail}");
                return new SlicerInstallResult(spec.Key, "already_present", detail);
            }
            Program.Log($"[install-slicers] {spec.Key}: installed {installedVersion}, latest is {tag} — updating.");
        }
        else
        {
            Program.Log($"[install-slicers] {spec.Key}: not found — downloading the latest release ({tag}) from {spec.Repo}.");
        }

        var installDir = InstallDirFor(spec, cfg);
        var fileName = Path.GetFileName(new Uri(url).AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = spec.Key + "-installer.exe";
        var installerPath = Path.Combine(Path.GetTempPath(), fileName);
        var (dlOk, dlReason) = await DownloadInstallerAsync(url, installerPath, ct);
        if (!dlOk)
        {
            Program.Log($"[install-slicers] {spec.Key}: FAILED — {dlReason}");
            await errors.ReportAsync("install_failed", "error", "install",
                $"Slicer '{spec.Key}' could not be installed.", dlReason, "", "", ct);
            return new SlicerInstallResult(spec.Key, "failed", dlReason);
        }
        Program.Log($"[install-slicers] {spec.Key}: installing silently to {installDir} (NSIS /S)...");
        var (runOk, runReason) = await RunInstallerAsync(installerPath, installDir, ct);
        try { File.Delete(installerPath); } catch { /* a leftover in TEMP is harmless */ }
        if (!runOk)
        {
            Program.Log($"[install-slicers] {spec.Key}: FAILED — {runReason}");
            await errors.ReportAsync("install_failed", "error", "install",
                $"Slicer '{spec.Key}' could not be installed.", runReason, "", "", ct);
            return new SlicerInstallResult(spec.Key, "failed", runReason);
        }
        // Re-discover: the installer must have left a real
        // exe behind, or the install did not take.
        var (after, _) = Config.Load();
        var found = FindInstalledExe(spec, after ?? cfg);
        if (found is null)
        {
            var reason = $"The installer ran but no {string.Join(" / ", spec.ExeNames)} was found afterwards at {installDir}. Nothing recorded in bridge-config.json.";
            Program.Log($"[install-slicers] {spec.Key}: FAILED — {reason}");
            await errors.ReportAsync("install_failed", "error", "install",
                $"Slicer '{spec.Key}' could not be installed.", reason, "", "", ct);
            return new SlicerInstallResult(spec.Key, "failed", reason);
        }
        // Record the path (only when the configured path is
        // blank or points at a missing exe — a working local
        // path is never overwritten).
        try
        {
            var (current, _) = Config.Load();
            if (current is not null)
            {
                var existing = MachineInfo.ConfiguredPathFor(current, spec.Key);
                var existingWorks = !string.IsNullOrWhiteSpace(existing) && File.Exists(existing.Trim());
                if (!existingWorks)
                {
                    Config.Save(MachineInfo.WithSlicerPath(current, spec.Key, found));
                    Program.Log($"[install-slicers] {spec.Key}: path written to bridge-config.json.");
                }
            }
        }
        catch (Exception ex)
        {
            Program.Log($"[install-slicers] {spec.Key}: installed at {found}, but its path could not be written to bridge-config.json ({ex.Message}). The bridge's SlicerSetup will discover it on first start.");
        }
        var newVersion = InstalledVersion(found);
        var installedDetail = newVersion is null
            ? $"Installed; exe at {found}."
            : $"Installed ({newVersion}); exe at {found}.";
        Program.Log($"[install-slicers] {spec.Key}: {installedDetail}");
        return new SlicerInstallResult(spec.Key, "installed", installedDetail);
    }
}
