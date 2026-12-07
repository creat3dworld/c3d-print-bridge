// C3D Print Bridge — "Get updates" (tray menu, v1.1.0).
//
// UPDATE PATHS (2026.1207.1648, CONTRACT.md §Y): TWO paths,
// in this order.
//   1. DASHBOARD-SERVED (buyer-facing): the bridge asks its
//      configured dashboard (GET bridge/update, Bearer bridge
//      key, channel stable|beta from config) for the latest
//      version + download URL, and pulls the update from
//      there. A buyer bridge must never need GitHub.
//   2. GITHUB (internal/dev + fallback): the public raw
//      Program.cs fetch (+ gh CLI fallback), as before. Used
//      when the dashboard cannot answer (404/not-implemented/
//      network/invalid) and for her own shop's dev builds.
//      The GitHub repo owner (creat3dworld) stays as the
//      dev/update source identifier — NOT as a buyer-facing
//      default and NOT as a dashboard domain.
// The check never reports "up to date" when neither path
// could answer.
//
// PUBLIC-FIRST DESIGN (owner decision, Oct 20, 2026: the repo is
// being moved from private to public; the flip was in progress,
// not confirmed, when this was written, so both paths exist):
//   1. Try an UNAUTHENTICATED check first: fetch Program.cs from
//      the public raw URL and read its Version constant. No token
//      is stored on the PC, and no token is ever asked for here.
//   2. Only if that fetch returns 404 (the repo is still private)
//      fall back to the GitHub CLI sign-in: if `gh auth status`
//      passes, fetch the same file through `gh api` and read its
//      version. If `gh` is not signed in, report that plainly and
//      stop — never fake a version check, never claim up-to-date
//      on a failed check.
// A network failure or any other error is reported as FAILED
// with its reason, never as up-to-date.
//
// Updating, when a newer version is confirmed, reuses the normal
// installer in the existing source folder (or a fresh public
// download of it when the source folder has no git history).
// bridge-config.json and bridge-key.txt are never touched by
// the update: the installer only overwrites the program itself.
// After the installer finishes, the update script verifies the
// new version by running the new exe with --version and reports
// the result itself, because the tray app has already closed by
// then (its exe would otherwise be locked on Windows).
//
// INSTALL LOCATION (owner rule, Dec 3, 2026): the update installs
// IN PLACE — wherever this bridge is currently installed, derived
// from the running exe's own folder (StartUpdate passes the parent
// of Config.AppDir as installRoot). No install path is hardcoded
// in the updater. The only default is C:\C3D_Bridge, used when no
// location can be determined (fresh install / location not set) —
// never as an override for an existing install.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace C3DBridge;

public enum UpdateCheckResultKind
{
    UpToDate,
    Available,
    NeedsSignIn,
    Failed,
    /// <summary>Dec 3, 2026 (Marlena): the version could not
    /// be found or read, so do NOT stop, report "up to date",
    /// or report "version could not be read" — reinstall the
    /// latest build from GitHub main instead. Never get stuck
    /// on an unreadable version; the fallback is always
    /// reinstall latest.</summary>
    ReinstallLatest,
}

public sealed record UpdateCheckResult(UpdateCheckResultKind Kind, string CurrentVersion, string? LatestVersion, string Detail, string? DownloadUrl = null, string Source = "github");

public static class Updater
{
    /// <summary>2026.1206.1809-firmware-push (CONTRACT.md §V):
    /// true from the moment this process launches its own update
    /// script (StartUpdate) until the process exits. The
    /// firmware-push gate reads it: a push is refused while the
    /// bridge itself is mid-update, so an update can never kill
    /// a push mid-install. Set only by StartUpdate; never
    /// cleared (the process exits right after an update starts).</summary>
    public static volatile bool UpdateStarted;

    // Exact repo name as verified on GitHub (owner lower-case,
    // repo with capital C). Raw + API URLs are case-insensitive
    // on GitHub, but keep the verified spelling anyway.
    public const string RepoOwner = "creat3dworld";
    public const string RepoName = "C3d-print-bridge";
    public const string Branch = "main";

    // Default install root, used ONLY when the running bridge's own
    // location cannot be determined (fresh install / location not
    // set). Owner rule, Dec 3, 2026. Never used to override an
    // existing install's location — the update installs in place.
    public const string DefaultInstallRoot = @"C:\C3D_Bridge";

    // Cache-buster: GitHub's raw file cache can serve the previous
    // version for minutes after a push, so Get updates wrongly
    // reports "already up to date" on a new version. A unique
    // query string per check makes each check a fresh fetch
    // (raw serves the same file regardless of query), and the
    // no-cache headers tell any intermediate cache not to reuse
    // an old copy either. Added Oct 22, 2026 per user request.
    private static string RawUrl =>
        $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/{Branch}/src/C3DBridge/Program.cs?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

    // Version scheme (Oct 21, 2026): YYYY.MMDD.HHMM, 24-hour, to the minute.
    // If two revisions land within the same minute, append .# to the
    // end (e.g. 2026.1021.2258.1, then .2) so each push is a distinct,
    // newer version. Old dotted versions (1.1.0 etc.) are still parsed,
    // and any DDMMYYYYHHMM version is treated as newer than any dotted version.
    private static string? ParseVersion(string programCs)
    {
        var m = Regex.Match(programCs, @"Version\s*=\s*""(\d{12})""");
        if (m.Success) return m.Groups[1].Value;
        // The Version constant is YYYY.MMDD.HHMM[-slug] (e.g.
        // "2026.1203.1790-install-slicers") or a plain dotted
        // version, with an optional .N for two builds in the
        // same minute. The -slug is a human label only — the
        // numeric core is what orders versions, so it is
        // returned without the suffix. (CompareVersions splits
        // on '.' and would read "1790-install-slicers" as 0,
        // so a suffixed version must never reach it whole.
        // This is the 11:27:59 Dec 3, 2026 failure: the old
        // regex demanded the closing quote right after the
        // numeric core, so every suffixed version — which is
        // every build since 2026.1109 — read as "the version
        // file was fetched but its version could not be read"
        // and auto-update could never fire.)
        m = Regex.Match(programCs, @"Version\s*=\s*""(\d+\.\d+\.\d+(?:\.\d+)?)(?:-[A-Za-z0-9._-]*)?""");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Numeric core of a version string: the
    /// YYYY.MMDD.HHMM[.N] part with any -slug stripped. The
    /// Version constant carries a human -slug (e.g.
    /// "2026.1203.1790-install-slicers") but the slug is NOT
    /// part of the ordering, so every comparison must run on
    /// cores, never on the raw string. (Dec 3, 2026: the
    /// updater compared the parsed GitHub core
    /// "2026.1203.1790" against the raw local
    /// "2026.1203.1790-install-slicers"; CompareVersions
    /// split the suffixed part on '.' and read it as 0, so
    /// 1790 > 0 and the updater "found" an update every 60
    /// seconds forever — the 1790 auto-update loop.)</summary>
    private static string VersionCore(string version)
    {
        var m = Regex.Match(version, @"^(\d+\.\d+\.\d+(?:\.\d+)?)(?:-[A-Za-z0-9._-]*)?$");
        if (m.Success) return m.Groups[1].Value;
        var stamp = Regex.Match(version, @"^(\d{12})$");
        if (stamp.Success) return stamp.Groups[1].Value;
        return version;
    }

    private static int CompareVersions(string a, string b)
    {
        // Compare cores only: a suffix difference alone
        // (e.g. -install-slicers vs plain) is never an
        // update. Equal cores mean up to date; only a
        // strictly greater GitHub core is an update.
        a = VersionCore(a);
        b = VersionCore(b);
        var aStamp = a.Length == 12 && a.All(char.IsDigit);
        var bStamp = b.Length == 12 && b.All(char.IsDigit);
        if (aStamp && bStamp) return string.CompareOrdinal(a, b);
        if (aStamp) return 1;
        if (bStamp) return -1;
        var pa = a.Split('.').Select(s => int.TryParse(s, out var n) ? n : 0).ToArray();
        var pb = b.Split('.').Select(s => int.TryParse(s, out var n) ? n : 0).ToArray();
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : 0;
            var y = i < pb.Length ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    /// <summary>UPDATE-NOTIFY (2026.1206.1805): whether a
    /// dashboard-advertised latest version is strictly newer
    /// than this running bridge. The dashboard hint is only
    /// ever a hint — the caller must still verify with
    /// CheckForUpdateAsync (the GitHub read) before acting.
    /// A suffix-only difference is never an update.</summary>
    public static bool IsUpdateAvailable(string? latestVersion)
    {
        if (string.IsNullOrWhiteSpace(latestVersion)) return false;
        return CompareVersions(latestVersion.Trim(), Program.Version) > 0;
    }

    /// <summary>UPDATE-NOTIFY (2026.1206.1805): whether two
    /// version strings name the same release (numeric cores
    /// equal; a -slug difference alone is never a
    /// difference). Used by the notifier: the dashboard
    /// advertises the full slugged version while the
    /// GitHub-verified version is the numeric core, and
    /// the two must compare equal.</summary>
    public static bool IsSameVersion(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return CompareVersions(a.Trim(), b.Trim()) == 0;
    }

    private static async Task<(bool Ok, string Output)> RunGhAsync(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("gh", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "gh could not be started.");
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return (proc.ExitCode == 0, (stdout + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>DASHBOARD-SERVED UPDATES (2026.1207.1648,
    /// CONTRACT.md §Y): ask the configured dashboard for
    /// the latest bridge version + download URL. GitHub
    /// stays the internal/dev channel and the fallback; a
    /// buyer bridge must never need GitHub. Returns (ok,
    /// latestVersion, downloadUrl, detail). ok=false means
    /// the dashboard could not answer (404/not-implemented/
    /// network/invalid) — the caller falls back to the
    /// GitHub check and logs plainly. Never throws; never
    /// reports up-to-date on a failed check.</summary>
    public static async Task<(bool Ok, string? LatestVersion, string? DownloadUrl, string Detail)> CheckForDashboardUpdateAsync(
        string dashboardBaseUrl, string? apiKey, string channel, CancellationToken ct = default)
    {
        var current = Program.Version;
        var baseUrl = (dashboardBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0)
            return (false, null, null, "no dashboard URL configured");
        var safeChannel = string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim().ToLowerInvariant();
        if (safeChannel is not ("stable" or "beta")) safeChannel = "stable";
        var url = $"{baseUrl}/wp-json/c3d-shipping/v1/bridge/update?channel={Uri.EscapeDataString(safeChannel)}&current={Uri.EscapeDataString(current)}";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            if (!string.IsNullOrWhiteSpace(apiKey))
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());
            using var res = await http.GetAsync(url, ct);
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
                return (false, null, null, "dashboard update endpoint not implemented (404)");
            if (!res.IsSuccessStatusCode)
                return (false, null, null, $"dashboard update check got HTTP {(int)res.StatusCode}");
            var json = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var latest = root.TryGetProperty("latest_version", out var lv) ? lv.GetString() : null;
            var downloadUrl = root.TryGetProperty("download_url", out var du) ? du.GetString() : null;
            if (string.IsNullOrWhiteSpace(latest))
                return (false, null, null, "dashboard answered but gave no usable latest_version");
            return (true, latest.Trim(), string.IsNullOrWhiteSpace(downloadUrl) ? null : downloadUrl.Trim(),
                $"Dashboard ({safeChannel} channel) reports latest v{latest.Trim()}.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, null, null, $"dashboard update check failed: {ex.Message}");
        }
    }

    /// <summary>DASHBOARD-SERVED UPDATES (2026.1207.1648,
    /// §Y): the combined check — dashboard first, GitHub
    /// fallback. A buyer bridge updates from its own
    /// dashboard; a dev build still comes from GitHub when
    /// the dashboard cannot answer. The result's Source
    /// says which path answered ("dashboard" | "github");
    /// DownloadUrl is set only on a dashboard Available.</summary>
    public static async Task<UpdateCheckResult> CheckForUpdateWithDashboardAsync(
        string dashboardBaseUrl, string? apiKey, string channel, CancellationToken ct = default)
    {
        var current = Program.Version;
        var (ok, latest, downloadUrl, detail) = await CheckForDashboardUpdateAsync(dashboardBaseUrl, apiKey, channel, ct);
        if (!ok)
        {
            Program.Log($"Update check: {detail}; falling back to the GitHub check.");
            return await CheckForUpdateAsync();
        }
        if (CompareVersions(latest!, current) <= 0)
            return new UpdateCheckResult(UpdateCheckResultKind.UpToDate, current, latest,
                $"Already up to date (v{current}) — checked against your dashboard.", null, "dashboard");
        return new UpdateCheckResult(UpdateCheckResultKind.Available, current, latest,
            $"Version v{latest} is available from your dashboard (you have v{current}).", downloadUrl, "dashboard");
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync()
    {
        var current = Program.Version;
        // Path 1: public, unauthenticated.
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            http.DefaultRequestHeaders.Pragma.ParseAdd("no-cache");
            using var res = await http.GetAsync(RawUrl);
            if (res.IsSuccessStatusCode)
            {
                var text = await res.Content.ReadAsStringAsync();
                var latest = ParseVersion(text);
                if (latest is null)
                    // Dec 3, 2026 (Marlena): a version that
                    // cannot be read is not a failure to report
                    // — reinstall the latest from GitHub main.
                    return new UpdateCheckResult(UpdateCheckResultKind.ReinstallLatest, current, null,
                        "The version could not be read, so the latest bridge will be reinstalled.");
                if (CompareVersions(latest, current) <= 0)
                    return new UpdateCheckResult(UpdateCheckResultKind.UpToDate, current, latest,
                        $"Already up to date (v{current}).");
                return new UpdateCheckResult(UpdateCheckResultKind.Available, current, latest,
                    $"Version v{latest} is available (you have v{current}).");
            }
            if (res.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                // The server answered but no version could be
                // determined — reinstall the latest (Dec 3,
                // 2026 rule) instead of reporting a failure.
                return new UpdateCheckResult(UpdateCheckResultKind.ReinstallLatest, current, null,
                    $"The version check got HTTP {(int)res.StatusCode} with no readable version, so the latest bridge will be reinstalled.");
            }
            // 404 on the raw URL: either the repo is still private
            // or the file moved. Fall through to the gh path, which
            // distinguishes those cases by its own result.
        }
        catch (Exception ex)
        {
            // Deliberately still Failed, not ReinstallLatest:
            // an exception here means GitHub could not be
            // reached at all (no network / DNS / timeout), so
            // the reinstall download would fail too — and the
            // update closes the bridge first, which would
            // strand it down. The bridge stays up and retries
            // next cycle. The reinstall-latest rule covers a
            // version that cannot be found or read, not a
            // server that cannot be reached.
            return new UpdateCheckResult(UpdateCheckResultKind.Failed, current, null,
                $"Version check failed: {ex.Message}");
        }

        // Path 2 (fallback only): repo still private, gh sign-in.
        var (authOk, _) = await RunGhAsync("auth status");
        if (!authOk)
        {
            return new UpdateCheckResult(UpdateCheckResultKind.NeedsSignIn, current, null,
                "Could not check for updates: the repo still looks private and GitHub is not signed in on this PC. Run 'gh auth login' in PowerShell once, then try Get updates again — or reinstall with the normal install command, which handles sign-in for you.");
        }
        var (apiOk, apiOut) = await RunGhAsync(
            $"api repos/{RepoOwner}/{RepoName}/contents/src/C3DBridge/Program.cs --jq .content");
        if (!apiOk)
        {
            // Fetch attempted, no version — reinstall the
            // latest (Dec 3, 2026 rule).
            return new UpdateCheckResult(UpdateCheckResultKind.ReinstallLatest, current, null,
                "Version check failed through GitHub sign-in, so the latest bridge will be reinstalled.");
        }
        try
        {
            var cleaned = new string(apiOut.Where(c => !char.IsWhiteSpace(c)).ToArray());
            var bytes = Convert.FromBase64String(cleaned);
            var latest = ParseVersion(Encoding.UTF8.GetString(bytes));
            if (latest is null)
                return new UpdateCheckResult(UpdateCheckResultKind.ReinstallLatest, current, null,
                    "The version could not be read, so the latest bridge will be reinstalled.");
            if (CompareVersions(latest, current) <= 0)
                return new UpdateCheckResult(UpdateCheckResultKind.UpToDate, current, latest,
                    $"Already up to date (v{current}).");
            return new UpdateCheckResult(UpdateCheckResultKind.Available, current, latest,
                $"Version v{latest} is available (you have v{current}).");
        }
        catch (Exception ex)
        {
            // Content undecodable = version inconclusive —
            // reinstall the latest (Dec 3, 2026 rule).
            return new UpdateCheckResult(UpdateCheckResultKind.ReinstallLatest, current, null,
                $"Version check could not read the version ({ex.Message}), so the latest bridge will be reinstalled.");
        }
    }

    /// <summary>PROMPT-FREE UPDATES (2026.1206.1806,
    /// Marlena Dec 6, 2026): whether this bridge process
    /// runs with a full administrator token. The Dec 6
    /// 04:15 episode — the bridge exited for the 1802
    /// update and the installer's UAC prompt sat unclicked
    /// until 07:57 — happened because the bridge ran
    /// NON-elevated: its scheduled task was registered
    /// without RunLevel Highest, so the update script had to
    /// self-elevate with -Verb RunAs and Windows asked.
    /// The 1806 installer registers the task at Highest, so
    /// a bridge installed by 1806+ is elevated and the
    /// update script never re-requests elevation. False on
    /// non-Windows (the harness runs on Linux) and never
    /// throws.</summary>
    public static bool IsProcessElevated()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Launch the update script and return. The caller
    /// must close the tray app right after this returns, so the
    /// installer can overwrite the exe. The script itself runs
    /// the installer, verifies the new --version, reports the
    /// result in its own message box, and starts the bridge task.
    /// latestVersion is null for a reinstall-latest (the version
    /// could not be read): the script then verifies the new exe
    /// reports ANY version instead of matching a specific one.
    /// downloadUrl (dashboard-served update, §Y) replaces the
    /// git-pull/GitHub-zip source: the script downloads that zip
    /// (self-authenticating URL) instead. Returns false (with a
    /// reason) when the update cannot even be started; a started
    /// update reports its own outcome.</summary>
    public static bool StartUpdate(string? latestVersion, out string reason, string? downloadUrl = null)
    {
        reason = "";
        try
        {
            var appDir = Config.AppDir;
            // Install in place: derive the install root from where
            // this bridge is actually installed (parent of the
            // running exe's folder). Fall back to the default only
            // when that cannot be determined. Owner rule, Dec 3, 2026.
            var parent = Directory.GetParent(appDir)?.FullName ?? DefaultInstallRoot;
            var sourceDir = Path.Combine(parent, "source");
            var installer = Path.Combine(sourceDir, "Install-C3DBridge.ps1");
            if (!File.Exists(installer))
            {
                // No source folder yet (e.g. installed from a zip, not the
                // installer): do NOT fail here. The update script below
                // downloads the public repo zip into the source folder
                // first, so the installer exists by the time it runs.
                Program.Log("Update: no installer in the source folder; the update script will download the repo first.");
            }
            var scriptPath = Path.Combine(Path.GetTempPath(), "C3DBridge-update.ps1");
            var script = BuildUpdateScript(parent, sourceDir, installer, appDir, latestVersion, downloadUrl);
            File.WriteAllText(scriptPath, script);
            // PROMPT-FREE UPDATES (2026.1206.1806): record
            // whether this process is elevated before the
            // script runs — when elevated the script's
            // self-elevation branch does not fire and there
            // is no UAC prompt at all. When NOT elevated the
            // script will ask once (the Dec 6 04:15 failure
            // mode); the 1806 installer fixes the task so
            // the NEXT update does not.
            Program.Log($"Update: starting the update script (this bridge process is {(IsProcessElevated() ? "elevated — no UAC prompt expected" : "NOT elevated — the update script will ask for elevation once")}).");
            // Hide the updater PowerShell window entirely: the
            // update reports its result in its own message box,
            // so a leftover console window after a reinstall is
            // just clutter (reported Oct 22, 2026). Errors still
            // surface via that message box, not via the console.
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Process.Start(psi);
            // 2026.1206.1809-firmware-push: the update is now
            // launched — the bridge is mid-update until this
            // process exits, and a firmware push must refuse
            // while this flag stands.
            UpdateStarted = true;
            return true;
        }
        catch (Exception ex)
        {
            reason = $"Could not start the update: {ex.Message}";
            return false;
        }
    }

    private static string BuildUpdateScript(string installRoot, string sourceDir, string installer, string appDir, string? latestVersion, string? downloadUrl = null)
    {
        // No secrets in this script: public repo URLs only, plus
        // local paths. The private-repo fallback (gh) is not used
        // here: if the repo was still private, the check above
        // already required gh sign-in, and git/gh then use that
        // sign-in for the fetch. A public repo needs no auth.
        // A dashboard download URL (§Y) is self-authenticating
        // (short-lived token in the query string) and needs no
        // header either — it is the ONLY source when set: the
        // git-pull branch is skipped, because the dashboard zip
        // is authoritative for that update. The zip shape must
        // match the GitHub archive: a single top-level folder
        // containing the source tree with
        // src/C3DBridge/C3DBridge.csproj + the installer.
        // latestVersion is null for a reinstall-latest (the
        // version could not be read): the script then verifies
        // the new exe reports ANY version instead of matching
        // a specific one.
        var zipUrl = $@"https://github.com/{RepoOwner}/{RepoName}/archive/refs/heads/{Branch}.zip";
        var dashboardZipUrl = string.IsNullOrWhiteSpace(downloadUrl) ? null : downloadUrl.Trim().Replace("'", "''");
        var sourceStep = dashboardZipUrl is null
            ? $@"
if (Test-Path '{sourceDir}\\.git') {{
    Write-Host 'Updating the bridge source (git pull)...'
    git -C '{sourceDir}' pull
}} else {{
    Write-Host 'Refreshing the bridge source (public download)...'
    $zip = Join-Path $env:TEMP 'c3d-bridge-update.zip'
    Invoke-WebRequest -Uri '{zipUrl}' -OutFile $zip -UseBasicParsing
    $tmp = Join-Path $env:TEMP 'c3d-bridge-update-src'
    if (Test-Path $tmp) {{ Remove-Item $tmp -Recurse -Force }}
    Expand-Archive $zip $tmp
    $inner = Get-ChildItem $tmp -Directory | Select-Object -First 1
    if (Test-Path '{sourceDir}') {{ Remove-Item '{sourceDir}' -Recurse -Force }}
    Move-Item $inner.FullName '{sourceDir}'
    Remove-Item $zip -Force -ErrorAction SilentlyContinue
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}}"
            : $@"
Write-Host 'Downloading the bridge update from the dashboard...'
$zip = Join-Path $env:TEMP 'c3d-bridge-update.zip'
Invoke-WebRequest -Uri '{dashboardZipUrl}' -OutFile $zip -UseBasicParsing
$tmp = Join-Path $env:TEMP 'c3d-bridge-update-src'
if (Test-Path $tmp) {{ Remove-Item $tmp -Recurse -Force }}
Expand-Archive $zip $tmp
$inner = Get-ChildItem $tmp -Directory | Select-Object -First 1
if (Test-Path '{sourceDir}') {{ Remove-Item '{sourceDir}' -Recurse -Force }}
Move-Item $inner.FullName '{sourceDir}'
Remove-Item $zip -Force -ErrorAction SilentlyContinue
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue";
        var versionLabel = latestVersion is null ? "the latest version" : $"v{latestVersion}";
        var versionMatch = latestVersion is null ? @"C3D Print Bridge \d" : Regex.Escape(latestVersion);
        var successText = latestVersion is null
            ? "'Bridge reinstalled to the latest version (' + $ver + '). It is starting now.'"
            : "'Bridge updated to ' + $ver + '. It is starting now.'";
        var failText = latestVersion is null
            ? "'Bridge reinstall did not verify: the installed program reports ' + $ver + '. Your old config and key were preserved. Try Get updates again, or reinstall with the normal install command.'"
            : $"'Bridge update did not verify: expected v{latestVersion}, the installed program reports ' + $ver + '. Your old config and key were preserved. Try Get updates again, or reinstall with the normal install command.'";
        return $@"
$ErrorActionPreference = 'Stop'
# Self-elevate (admin + Bypass) before doing any work; the non-elevated
# instance exits right after relaunching, so only one copy runs.
# PROMPT-FREE UPDATES (2026.1206.1806): this branch fires ONLY when
# the bridge itself runs non-elevated. The 1806 installer registers
# the bridge task at RunLevel Highest, so a bridge installed by
# 1806+ is elevated and never reaches this branch — no UAC prompt,
# no waiting on a tap. A bridge still running from an older install
# (task without RunLevel) prompts once here; the 1806 install then
# fixes the task, so later updates are prompt-free.
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {{
    Start-Process powershell.exe -Verb RunAs -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    exit
}}
# 2026.1204.1795-watchdog: tell the watchdog an update is
# running — it must not restart the bridge mid-install. The
# installer creates the same lock and removes it at its end;
# this copy covers the git-pull/download window before the
# installer starts. Removed after the version check below,
# on the success path and the failure path alike.
New-Item -ItemType File -Force -Path '{installRoot}\bridge-updating.lock' | Out-Null
Write-Host 'C3D Print Bridge updater — updating to {versionLabel}...'
# QUEUE-CLEARING (2026.1206.1803, item 3): back up the
# diagnostic evidence BEFORE stopping the bridge — the
# 08:01 Dec 6 update wiped bridge.log and the failed-slices
# folders, destroying the only record of two 04:01 Bambu
# Studio access-violation crashes. The backup runs while the
# bridge is still alive (its own --backup-log), and a backup
# failure ABORTS the update: a failed evidence copy is a
# reason not to update, never a reason to update blind.
# The installer also preserves failed-slices + bridge.log
# from the app dir itself, so the evidence survives even if
# this step's Bridge-Backup copy is the only one.
Write-Host 'Backing up bridge.log and failed slices before the update...'
& '{appDir}\C3DBridge.exe' --backup-log
if ($LASTEXITCODE -ne 0) {{
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.MessageBox]::Show('Bridge update aborted: the pre-update backup failed (exit code ' + $LASTEXITCODE + '). The bridge was NOT stopped and NOT updated — the diagnostic evidence could not be copied first. Try Get updates again, or back up the log manually.', 'C3D Print Bridge')
    Remove-Item '{installRoot}\bridge-updating.lock' -Force -ErrorAction SilentlyContinue
    exit 1
}}
Start-Sleep -Seconds 3
Get-Process C3DBridge -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
{sourceStep}
if (-not (Test-Path '{sourceDir}\src\C3DBridge\C3DBridge.csproj')) {{
    $foundProj = Get-ChildItem '{sourceDir}' -Recurse -Filter 'C3DBridge.csproj' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $foundProj) {{
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.MessageBox]::Show('Update source is incomplete: project file not found in {sourceDir}. The old bridge was NOT touched. Try Get updates again, or install the prebuilt version instead.', 'C3D Print Bridge')
        exit 1
    }}
}}
Write-Host 'Running the installer in place ({installRoot}) — your config and key are preserved...'
powershell -NoProfile -ExecutionPolicy Bypass -File '{installer}' -InstallDir '{installRoot}' -SourceDir '{sourceDir}' -FromUpdate
$ver = & '{installRoot}\app\C3DBridge.exe' --version 2>$null
Remove-Item '{installRoot}\bridge-updating.lock' -Force -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.Windows.Forms
if ($ver -match '{versionMatch}') {{
    Start-ScheduledTask -TaskName 'C3D Print Bridge' -ErrorAction SilentlyContinue
    [System.Windows.Forms.MessageBox]::Show({successText}, 'C3D Print Bridge')
}} else {{
    [System.Windows.Forms.MessageBox]::Show({failText}, 'C3D Print Bridge')
}}
";
    }
}
