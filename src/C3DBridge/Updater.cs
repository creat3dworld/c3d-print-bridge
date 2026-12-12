// C3D Print Bridge — "Get updates" (tray menu, v1.1.0).
//
// UPDATE PATHS (2026.1207.1648, CONTRACT.md §Y): TWO paths,
// in this order.
//   1. DASHBOARD-SERVED (buyer-facing, THE delivery path):
//      the bridge asks its configured dashboard (GET
//      bridge/update, Bearer bridge key, channel stable|beta
//      from config) for the latest version + download URL +
//      sha256/size, and pulls the update from there. The
//      dashboard is the delivery mechanism; a buyer bridge
//      must never need GitHub.
//   2. GITHUB (internal/dev FALLBACK ONLY): the public raw
//      Program.cs fetch (+ gh CLI fallback), as before. Used
//      ONLY when the dashboard has no release or is
//      unreachable (404/not-implemented/network/invalid) and
//      for her own shop's dev builds.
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

public sealed record UpdateCheckResult(UpdateCheckResultKind Kind, string CurrentVersion, string? LatestVersion, string Detail, string? DownloadUrl = null, string Source = "github",
    string? Sha256 = null, long? Size = null, bool? DashboardAutoUpdate = null, string? UpdateCommand = null, string? CommandId = null);

/// <summary>2026.1211.1540-bridge-updates-dashboard: the
/// parsed dashboard update-check response. Sha256/Size pin
/// the dashboard zip (verified in the update script BEFORE
/// the bridge is stopped); AutoUpdate/UpdateCommand/
/// CommandId are the dashboard's update controls riding the
/// check response (the heartbeat carries the same controls
/// as bridge_auto_update / bridge_update_command).</summary>
public sealed record DashboardUpdateInfo(string? LatestVersion, string? DownloadUrl, string? Sha256, long? Size,
    bool? AutoUpdate, string? UpdateCommand, string? CommandId);

/// <summary>2026.1211.1540: the update marker the update
/// script writes in the install root (NO secret in it —
/// versions, command id, status, detail, timestamps only).
/// The script cannot report to the dashboard itself (that
/// would need the bridge key in a script file, and
/// self-elevation would drop any env var carrying it), so
/// it records the outcome here and the bridge reports it:
/// terminal statuses (succeeded/failed/rolled_back) on the
/// next status cycle, and a still-"installing" marker on
/// the next startup (succeeded when the running version is
/// the marker's target, failed when it is not).</summary>
public sealed record UpdateMarker(string? TargetVersion, string? FromVersion, string? CommandId,
    string Status, string? Detail, DateTime? StartedUtc);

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

    /// <summary>2026.1211.1540: marker file name in the
    /// install root (parent of the app/config dir).</summary>
    public const string UpdateMarkerFileName = "bridge-update-pending.json";

    public static string UpdateMarkerPath(string? installRoot = null)
    {
        var root = installRoot;
        if (string.IsNullOrWhiteSpace(root))
            root = Directory.GetParent(Config.AppDir)?.FullName ?? Config.AppDir;
        return Path.Combine(root, UpdateMarkerFileName);
    }

    /// <summary>Read the update marker, or null when absent /
    /// unreadable / not a marker. Never throws: a corrupt
    /// marker must never block startup.</summary>
    public static UpdateMarker? ReadUpdateMarker(string? installRoot = null)
    {
        try
        {
            var path = UpdateMarkerPath(installRoot);
            if (!File.Exists(path)) return null;
            return ParseUpdateMarker(File.ReadAllText(path));
        }
        catch { return null; }
    }

    internal static UpdateMarker? ParseUpdateMarker(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string? Str(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                    ? NullIfBlank(el.GetString()) : null;
            var status = (Str("status") ?? "").Trim().ToLowerInvariant();
            if (status.Length == 0) return null;
            DateTime? started = null;
            var startedRaw = Str("started_utc");
            if (startedRaw is not null && DateTime.TryParse(startedRaw,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var parsed))
                started = parsed;
            return new UpdateMarker(Str("target_version"), Str("from_version"),
                Str("command_id"), status, Str("detail"), started);
        }
        catch { return null; }
    }

    internal static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>2026.1211.1540: parse an update command value
    /// in either shape the dashboard may serve it: a plain
    /// string ("update_now") or an object carrying the
    /// command under command/action/type plus its id under
    /// command_id/id — the dashboard's shape is
    /// {id, action: 'update_now', target_version, channel,
    /// queued_at} (§Y). Returns (command, commandId,
    /// targetVersion, channel), any possibly null. Never
    /// throws.</summary>
    internal static (string? Command, string? CommandId, string? TargetVersion, string? Channel) ParseUpdateCommand(JsonElement el)
    {
        try
        {
            if (el.ValueKind == JsonValueKind.String)
                return (NullIfBlank(el.GetString())?.ToLowerInvariant(), null, null, null);
            if (el.ValueKind != JsonValueKind.Object) return (null, null, null, null);
            string? command = null, commandId = null;
            foreach (var name in new[] { "command", "action", "type" })
                if (command is null && el.TryGetProperty(name, out var c) && c.ValueKind == JsonValueKind.String)
                    command = NullIfBlank(c.GetString())?.ToLowerInvariant();
            foreach (var name in new[] { "command_id", "id" })
            {
                if (commandId is not null || !el.TryGetProperty(name, out var idEl)) continue;
                commandId = idEl.ValueKind switch
                {
                    JsonValueKind.String => NullIfBlank(idEl.GetString()),
                    JsonValueKind.Number => idEl.GetRawText(),
                    _ => null,
                };
            }
            string? targetVersion = null, channel = null;
            if (el.TryGetProperty("target_version", out var tvEl) && tvEl.ValueKind == JsonValueKind.String)
                targetVersion = NullIfBlank(tvEl.GetString());
            if (el.TryGetProperty("channel", out var chEl) && chEl.ValueKind == JsonValueKind.String)
            {
                var ch = NullIfBlank(chEl.GetString())?.ToLowerInvariant();
                if (ch is "stable" or "beta") channel = ch;
            }
            return (command, commandId, targetVersion, channel);
        }
        catch { return (null, null, null, null); }
    }

    /// <summary>2026.1211.1540: parse the dashboard
    /// update-check response body: latest_version,
    /// download_url, sha256, size, auto_update,
    /// update_command (+ command_id alongside it). Every
    /// field is optional and type-checked — a wrong-typed
    /// field reads as absent, never as a guess. A sha256
    /// that is not 64 hex chars is dropped (it could never
    /// verify; the script then has no pin rather than a
    /// broken one). Pure, so the harness pins it.</summary>
    internal static DashboardUpdateInfo ParseDashboardUpdateResponse(string json)
    {
        var empty = new DashboardUpdateInfo(null, null, null, null, null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return empty;
            string? Str(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                    ? NullIfBlank(el.GetString()) : null;
            var sha = Str("sha256")?.ToLowerInvariant();
            if (sha is not null && !(sha.Length == 64 && sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
                sha = null;
            long? size = null;
            if (root.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number
                && sizeEl.TryGetInt64(out var sizeVal) && sizeVal > 0)
                size = sizeVal;
            bool? autoUpdate = null;
            if (root.TryGetProperty("auto_update", out var auEl)
                && auEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                autoUpdate = auEl.GetBoolean();
            string? command = null, commandId = Str("command_id");
            if (root.TryGetProperty("update_command", out var cmdEl))
            {
                var (parsedCommand, embeddedId, _, _) = ParseUpdateCommand(cmdEl);
                command = parsedCommand;
                commandId ??= embeddedId;
            }
            return new DashboardUpdateInfo(Str("latest_version"), Str("download_url"),
                sha, size, autoUpdate, command, commandId);
        }
        catch { return empty; }
    }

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
    public static string VersionCore(string version)
    {
        // Marlena Dec 12 2026: validation on the FIRST 3
        // sets of numbers (YYYY.MMDD.HHMM), ignore everything
        // after — slug and any 4th numeric set never affect
        // newer/equal/desired/switch decisions. Full slug is
        // still displayed and stored.
        var m = Regex.Match(version.Trim(), @"^(\d+)\.(\d+)\.(\d+)(?:\.\d+)?(?:-[A-Za-z0-9._-]*)?$");
        if (m.Success) return $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}";
        var stamp = Regex.Match(version.Trim(), @"^(\d{12})(?:-[A-Za-z0-9._-]*)?$");
        if (stamp.Success) return stamp.Groups[1].Value;
        return version.Trim();
    }

    /// <summary>Canonical match pattern for a version label,
    /// for the generated PowerShell verify step
    /// (2026.1212.0830-canonical-version-verify). A Stable
    /// label "2026.1212.0758-main" and the program version
    /// "2026.1212.0758-ab-update-supervisor" are the SAME
    /// release: only the YYYY.MMDD.HHMM core identifies it,
    /// the -slug is a human name. The legacy script matched
    /// the label literally, so a correctly installed bridge
    /// "failed" verify and rollback then failed on the
    /// in-use app dir (Dec 12 2026 08:26 EST). This pattern
    /// matches the core with ANY slug (or none), bounded so
    /// a longer core never prefix-matches.</summary>
    public static string CanonicalVersionRegex(string version)
        => @"(?<![0-9.])" + Regex.Escape(VersionCore(version))
           + @"(?:\.\d+)?(?:-[A-Za-z0-9._-]*)?(?![0-9])";

    /// <summary>THE version compare (Marlena Dec 12 2026):
    /// first 3 number sets only, slug ignored. -1/0/1.
    /// Same core different slug = 0 (equal, no switch, no
    /// update). Older core = -1. A 12-digit stamp core is
    /// read as its 3 sets so it compares against dotted.</summary>
    public static int CompareVersionCores(string a, string b)
    {
        static int[] Sets(string v)
        {
            var core = VersionCore(v);
            if (core.Length == 12 && core.All(char.IsDigit))
                return new[] { int.Parse(core[..4]), int.Parse(core[4..8]), int.Parse(core[8..12]) };
            var parts = core.Split('.')
                .Select(s => int.TryParse(s, out var n) ? n : 0).ToArray();
            return parts.Concat(new[] { 0, 0, 0 }).Take(3).ToArray();
        }
        var pa = Sets(a);
        var pb = Sets(b);
        for (var i = 0; i < 3; i++)
            if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
        return 0;
    }

    private static int CompareVersions(string a, string b)
        => CompareVersionCores(a, b);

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
            // 2026.1212.0752-update-check-unwedge: hard cap.
            // RunGhAsync had NO timeout — a hung gh (auth prompt,
            // network wedge) held the update-notify section gate
            // forever on 2026.1211.2319-invoke-bounded-exitcode
            // (no gate lease there), so 'checking' never resolved
            // and no later cycle could retry. Kill the tree.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            using var ghCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await proc.WaitForExitAsync(ghCts.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, "gh timed out after 15s and was killed.");
            }
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return (proc.ExitCode == 0, (stdout + stderr).Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>DASHBOARD-SERVED UPDATES (2026.1207.1648,
    /// CONTRACT.md §Y; 2026.1211.1540): ask the configured
    /// dashboard — THE delivery path — for the latest bridge
    /// version + download URL + sha256/size pin + its
    /// auto_update / update_command controls. GitHub stays
    /// the internal/dev fallback ONLY, for when the
    /// dashboard has no release or is unreachable; a buyer
    /// bridge must never need GitHub. Returns (ok, info,
    /// detail). ok=false means the dashboard could not
    /// answer (404/not-implemented/network/invalid/no
    /// release) — the caller falls back to the GitHub check
    /// and logs plainly. Never throws; never reports
    /// up-to-date on a failed check.</summary>
    public static async Task<(bool Ok, DashboardUpdateInfo? Info, string Detail)> CheckForDashboardUpdateAsync(
        string dashboardBaseUrl, string? apiKey, string channel, CancellationToken ct = default, string? machineId = null)
    {
        var current = Program.Version;
        var baseUrl = (dashboardBaseUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0)
            return (false, null, "no dashboard URL configured");
        var safeChannel = string.IsNullOrWhiteSpace(channel) ? "stable" : channel.Trim().ToLowerInvariant();
        if (safeChannel is not ("stable" or "beta")) safeChannel = "stable";
        var url = $"{baseUrl}/wp-json/c3d-shipping/v1/bridge/update?channel={Uri.EscapeDataString(safeChannel)}&current={Uri.EscapeDataString(current)}"
            + (string.IsNullOrWhiteSpace(machineId) ? "" : $"&machine_id={Uri.EscapeDataString(machineId.Trim())}");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            if (!string.IsNullOrWhiteSpace(apiKey))
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());
            using var res = await http.GetAsync(url, ct);
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
                return (false, null, "dashboard update endpoint not implemented (404)");
            if (!res.IsSuccessStatusCode)
                return (false, null, $"dashboard update check got HTTP {(int)res.StatusCode}");
            var json = await res.Content.ReadAsStringAsync(ct);
            var info = ParseDashboardUpdateResponse(json);
            if (string.IsNullOrWhiteSpace(info.LatestVersion))
                return (false, null, "dashboard answered but gave no usable latest_version (no release)");
            return (true, info,
                $"Dashboard ({safeChannel} channel) reports latest v{info.LatestVersion}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            // 2026.1212.0752-update-check-unwedge: HttpClient's
            // own 15s Timeout surfaces as TaskCanceledException
            // with ct NOT cancelled. Rethrowing it (the old code)
            // escaped CheckForUpdateWithDashboardAsync, so no
            // GitHub fallback ran and no failed status was ever
            // reported — dashboard stuck on 'checking' while
            // every cycle silently re-failed. A timeout is a
            // failed check: return ok=false and let the caller
            // fall back / report / retry.
            return (false, null, $"dashboard update check timed out: {ex.Message}");
        }
        catch (Exception ex)
        {
            return (false, null, $"dashboard update check failed: {ex.Message}");
        }
    }

    /// <summary>DASHBOARD-SERVED UPDATES (2026.1207.1648,
    /// §Y; 2026.1211.1540): the combined check — dashboard
    /// first (it is the delivery path), GitHub fallback
    /// ONLY when the dashboard has no release or is
    /// unreachable. The result's Source says which path
    /// answered ("dashboard" | "github"); DownloadUrl +
    /// Sha256/Size + the dashboard's auto_update /
    /// update_command controls ride a dashboard result.</summary>
    public static async Task<UpdateCheckResult> CheckForUpdateWithDashboardAsync(
        string dashboardBaseUrl, string? apiKey, string channel, CancellationToken ct = default, string? machineId = null)
    {
        var current = Program.Version;
        var (ok, info, detail) = await CheckForDashboardUpdateAsync(dashboardBaseUrl, apiKey, channel, ct, machineId);
        if (!ok || info is null)
        {
            Program.Log($"Update check: {detail}; falling back to the GitHub check (fallback only — the dashboard is the delivery path).");
            return await CheckForUpdateAsync();
        }
        if (CompareVersions(info.LatestVersion!, current) <= 0)
            return new UpdateCheckResult(UpdateCheckResultKind.UpToDate, current, info.LatestVersion,
                $"Already up to date (v{current}) — checked against your dashboard.", null, "dashboard",
                info.Sha256, info.Size, info.AutoUpdate, info.UpdateCommand, info.CommandId);
        return new UpdateCheckResult(UpdateCheckResultKind.Available, current, info.LatestVersion,
            $"Version v{info.LatestVersion} is available from your dashboard (you have v{current}).",
            info.DownloadUrl, "dashboard",
            info.Sha256, info.Size, info.AutoUpdate, info.UpdateCommand, info.CommandId);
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
    /// installer can overwrite the exe. The script itself
    /// downloads + verifies the update BEFORE stopping the
    /// bridge, backs up the app dir, runs the installer,
    /// verifies the new --version, rolls back to the backup
    /// when verification fails, writes the outcome marker
    /// (no secret — the bridge reports it to the dashboard),
    /// reports the result in its own message box, and starts
    /// the bridge task on every outcome.
    /// latestVersion is null for a reinstall-latest (the version
    /// could not be read): the script then verifies the new exe
    /// reports ANY version instead of matching a specific one.
    /// downloadUrl (dashboard-served update, §Y — the dashboard
    /// is the delivery path) replaces the git-pull/GitHub-zip
    /// fallback source: the script downloads that zip
    /// (self-authenticating URL) instead, and when sha256 is
    /// set it verifies the downloaded zip's SHA-256 (and size,
    /// when set) before expanding or installing anything — a
    /// mismatch aborts with the old bridge untouched.
    /// commandId rides into the marker so the bridge's status
    /// reports can name the dashboard command. Returns false
    /// (with a reason) when the update cannot even be started;
    /// a started update reports its own outcome.</summary>
    public static bool StartUpdate(string? latestVersion, out string reason, string? downloadUrl = null,
        string? sha256 = null, string? commandId = null, long? size = null)
    {
        reason = "";
        var normalizedSha = NullIfBlank(sha256)?.ToLowerInvariant();
        if (normalizedSha is not null
            && !(normalizedSha.Length == 64 && normalizedSha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
        {
            reason = "Could not start the update: the dashboard gave a SHA-256 that is not 64 hex characters, so the download could not be verified.";
            return false;
        }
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
                // downloads the update zip into the source folder
                // first, so the installer exists by the time it runs.
                Program.Log("Update: no installer in the source folder; the update script will download the update first.");
            }
            var scriptPath = Path.Combine(Path.GetTempPath(), "C3DBridge-update.ps1");
            var script = BuildUpdateScript(parent, sourceDir, installer, appDir, latestVersion, downloadUrl,
                normalizedSha, commandId, size);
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

    private static string Ps(string? value) => (value ?? "").Replace("'", "''");

    private static string BuildUpdateScript(string installRoot, string sourceDir, string installer, string appDir, string? latestVersion, string? downloadUrl = null,
        string? sha256 = null, string? commandId = null, long? size = null)
    {
        // No secrets in this script: the dashboard download URL
        // is self-authenticating (short-lived token), the
        // GitHub fallback URLs are public, and the marker it
        // writes carries versions/command id/status only. The
        // bridge key is NEVER in here and never passed by env
        // var (self-elevation would drop it anyway) — the
        // bridge itself reports status to the dashboard before
        // exiting and again on next startup from the marker.
        // A dashboard download URL (§Y) is the ONLY source when
        // set: the git-pull branch is skipped, because the
        // dashboard zip is authoritative for that update — the
        // dashboard is the delivery path, GitHub is fallback
        // only. The zip shape matches the GitHub archive (a
        // single top-level folder containing the source tree),
        // with a root-level source tree also accepted.
        // latestVersion is null for a reinstall-latest (the
        // version could not be read): the script then verifies
        // the new exe reports ANY version instead of matching
        // a specific one.
        //
        // ORDER (2026.1211.1540): backup-log, then download +
        // SHA-256/size verify + expand, ALL before the bridge
        // is stopped — a bad download aborts with the old
        // bridge untouched and its task restarted. Only then:
        // stop, back up the app dir, install, verify the new
        // version, and roll the app dir back from the backup
        // when verification fails.
        var zipUrl = $@"https://github.com/{RepoOwner}/{RepoName}/archive/refs/heads/{Branch}.zip";
        var dashboardZipUrl = string.IsNullOrWhiteSpace(downloadUrl) ? null : Ps(downloadUrl.Trim());
        var expectedSha = NullIfBlank(sha256)?.ToLowerInvariant();
        var expandStep = $@"
    $tmp = Join-Path $env:TEMP 'c3d-bridge-update-src'
    if (Test-Path $tmp) {{ Remove-Item $tmp -Recurse -Force }}
    Expand-Archive $zip $tmp
    if (Test-Path (Join-Path $tmp 'src\C3DBridge\C3DBridge.csproj')) {{
        $innerPath = $tmp
    }} else {{
        $inner = Get-ChildItem $tmp -Directory | Select-Object -First 1
        if (-not $inner) {{ throw 'The downloaded update zip is empty or has no source folder.' }}
        $innerPath = $inner.FullName
    }}
    if (Test-Path '{Ps(sourceDir)}') {{ Remove-Item '{Ps(sourceDir)}' -Recurse -Force }}
    Move-Item $innerPath '{Ps(sourceDir)}'
    Remove-Item $zip -Force -ErrorAction SilentlyContinue
    if (Test-Path $tmp) {{ Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }}";
        string sourceStep;
        if (dashboardZipUrl is null)
        {
            sourceStep = $@"
if (Test-Path '{Ps(sourceDir)}\.git') {{
    Write-Host 'Updating the bridge source (git pull, GitHub fallback)...'
    $gitExit = Invoke-Bounded 'git' @('-C', '{Ps(sourceDir)}', 'pull') 180
    if ($gitExit -ne 0) {{ throw ('git pull failed or timed out (exit code ' + $gitExit + ').') }}
}} else {{
    Write-Host 'Refreshing the bridge source (public GitHub download, fallback)...'
    $zip = Join-Path $env:TEMP 'c3d-bridge-update.zip'
    Invoke-WebRequest -Uri '{zipUrl}' -OutFile $zip -UseBasicParsing -TimeoutSec 180{expandStep}
}}";
        }
        else
        {
            var verifyStep = "";
            if (size is > 0)
                verifyStep += $@"
$downloadedSize = (Get-Item $zip).Length
if ($downloadedSize -ne {size.Value}) {{
    throw ('Downloaded update size mismatch: expected {size.Value} bytes, got ' + $downloadedSize + '. Aborting before install; the old bridge was not touched.')
}}";
            if (expectedSha is not null)
                verifyStep += $@"
$actualSha256 = (Get-FileHash -Algorithm SHA256 -Path $zip).Hash.ToLowerInvariant()
if ($actualSha256 -ne '{expectedSha}') {{
    throw ('Downloaded update SHA-256 mismatch: expected {expectedSha}, got ' + $actualSha256 + '. Aborting before install; the old bridge was not touched.')
}}
Write-Host 'Downloaded update SHA-256 verified.'";
            sourceStep = $@"
Write-Host 'Downloading the bridge update from the dashboard...'
$zip = Join-Path $env:TEMP 'c3d-bridge-update.zip'
Invoke-WebRequest -Uri '{dashboardZipUrl}' -OutFile $zip -UseBasicParsing -TimeoutSec 180{verifyStep}{expandStep}";
        }
        var versionLabel = latestVersion is null ? "the latest version" : $"v{latestVersion}";
        // Canonical verify (2026.1212.0830): the label may be
        // YYYY.MMDD.HHMM-main while the program reports
        // YYYY.MMDD.HHMM-<slug> — same core, same release.
        var versionMatch = latestVersion is null ? @"C3D Print Bridge \d" : CanonicalVersionRegex(latestVersion);
        var fromVersionMatch = CanonicalVersionRegex(Program.Version);
        var successText = latestVersion is null
            ? "'Bridge reinstalled to the latest version (' + $ver + '). It is starting now.'"
            : "'Bridge updated to ' + $ver + '. It is starting now.'";
        return $@"
$ErrorActionPreference = 'Stop'
# Self-elevate (admin + Bypass) before doing any work; the non-elevated
# instance exits right after relaunching, so only one copy runs.
# PROMPT-FREE UPDATES (2026.1206.1806): this branch fires ONLY when
# the bridge itself runs non-elevated. The 1806 installer registers
# the bridge task at RunLevel Highest, so a bridge installed by
# 1806+ is elevated and never reaches this branch - no UAC prompt,
# no waiting on a tap. A bridge still running from an older install
# (task without RunLevel) prompts once here; the 1806 install then
# fixes the task, so later updates are prompt-free.
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {{
    Start-Process powershell.exe -Verb RunAs -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    exit
}}
# 2026.1211.1540-bridge-updates-dashboard: outcome marker in
# the install root. NO secret in it (versions, command id,
# status, detail, timestamps only) - the bridge reports it
# to the dashboard on its next status cycle / next startup,
# because this script has no bridge key and must never get
# one (self-elevation would drop an env var anyway).
$markerPath = '{Ps(installRoot)}\{UpdateMarkerFileName}'
$lockPath = '{Ps(installRoot)}\bridge-updating.lock'
$rollbackDir = '{Ps(installRoot)}\app-rollback'
$targetVersion = '{Ps(latestVersion)}'
$fromVersion = '{Ps(Program.Version)}'
$commandId = '{Ps(commandId)}'
$startedUtc = (Get-Date).ToUniversalTime().ToString('o')
function Write-UpdateMarker($status, $detail) {{
    try {{
        [ordered]@{{
            target_version = $targetVersion
            from_version = $fromVersion
            command_id = $commandId
            status = $status
            detail = [string]$detail
            started_utc = $startedUtc
            updated_utc = (Get-Date).ToUniversalTime().ToString('o')
        }} | ConvertTo-Json | Set-Content -Path $markerPath -Encoding ASCII
    }} catch {{ }}
}}
function Show-UpdateMessage($text) {{
    # 2026.1211.2153-update-timeout-rollback: NEVER a modal MessageBox - nobody may be at the PC,
    # and an unclicked box hung the updater (and its lock)
    # forever. Log + marker are the report; dashboard shows it.
    Write-Host $text
    try {{ Add-Content -Path ('{Ps(installRoot)}\bridge-update.log') -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $text) }} catch {{ }}
}}
function Touch-UpdateLock {{
    try {{ (Get-Item $lockPath).LastWriteTime = Get-Date }} catch {{ }}
}}
function Invoke-Bounded($file, $argList, $timeoutSec) {{
    # Run a child with a hard timeout, touching the update
    # lock every 15s so the watchdog can tell a live update
    # from a hung one. On timeout kill the whole tree and
    # return 124. Never blocks forever.
    try {{
        $proc = Start-Process -FilePath $file -ArgumentList $argList -PassThru -NoNewWindow
        # 2026.1211.2319-invoke-bounded-exitcode: cache the process
        # handle NOW, while the child is alive. Without it, a child
        # that exits during the 5s sleep below (the --backup-log
        # copy of a small log) leaves $proc.ExitCode $null in
        # Windows PowerShell 5.1 - and $null -ne 0 aborted every
        # update from 2026.1211.2208-supervisor-core with
        # 'pre-update backup failed (exit code )'.
        $null = $proc.Handle
    }} catch {{ return 127 }}
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    while (-not $proc.HasExited) {{
        if ((Get-Date) -gt $deadline) {{
            Write-Host ('Step timed out after ' + $timeoutSec + 's: ' + $file + ' - killing it.')
            & taskkill.exe /PID $proc.Id /T /F 2>$null | Out-Null
            return 124
        }}
        Touch-UpdateLock
        Start-Sleep -Seconds 5
        $proc.Refresh()
    }}
    # WaitForExit() is what populates ExitCode; HasExited polling
    # alone can leave it $null (see Handle cache above). A still-
    # null code is reported as 127, never passed through as empty.
    $proc.WaitForExit()
    if ($null -eq $proc.ExitCode) {{ return 127 }}
    return [int]$proc.ExitCode
}}
function Get-BoundedVersion($exe) {{
    # --version with a 30s cap via a temp output file.
    $outFile = Join-Path $env:TEMP 'c3d-bridge-version.txt'
    Remove-Item $outFile -Force -ErrorAction SilentlyContinue
    try {{
        $proc = Start-Process -FilePath $exe -ArgumentList '--version' -PassThru -NoNewWindow -RedirectStandardOutput $outFile
    }} catch {{ return '' }}
    if (-not $proc.WaitForExit(30000)) {{
        & taskkill.exe /PID $proc.Id /T /F 2>$null | Out-Null
        return ''
    }}
    if (Test-Path $outFile) {{ return (Get-Content $outFile -Raw).Trim() }}
    return ''
}}
function Restart-BridgeTask {{
    Start-ScheduledTask -TaskName 'C3D Print Bridge' -ErrorAction SilentlyContinue
}}
function Stop-BridgeProcesses {{
    # End the task first so nothing relaunches the bridge
    # mid-rollback, then kill any survivor. The update lock
    # already holds the watchdog off.
    & schtasks.exe /End /TN 'C3D Print Bridge' 2>$null | Out-Null
    for ($round = 0; $round -lt 3; $round++) {{
        Get-Process C3DBridge -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        for ($i = 0; $i -lt 10; $i++) {{
            if (-not (Get-Process C3DBridge -ErrorAction SilentlyContinue)) {{ return $true }}
            Start-Sleep -Seconds 1
        }}
    }}
    return (-not (Get-Process C3DBridge -ErrorAction SilentlyContinue))
}}
function Test-IsLink($path) {{
    $item = Get-Item $path -Force -ErrorAction SilentlyContinue
    return ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)
}}
function Remove-LinkOnly($path) {{
    # Delete a junction/symlink itself, never its target.
    # Remove-Item -Recurse on a junction can walk into the
    # target slot in Windows PowerShell 5.1.
    [IO.Directory]::Delete($path, $false)
}}
function Remove-DirSafe($path) {{
    # Best-effort delete that unlinks reparse points first
    # (shared state symlinks must never be followed) and
    # renames aside instead of failing when a file is in
    # use. Returns $true when the path is gone or renamed
    # out of the way.
    if (-not (Test-Path $path)) {{ return $true }}
    if (Test-IsLink $path) {{ Remove-LinkOnly $path; return $true }}
    try {{
        Get-ChildItem $path -Force -Recurse -ErrorAction SilentlyContinue |
            Where-Object {{ ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }} |
            ForEach-Object {{
                if ($_.PSIsContainer) {{ [IO.Directory]::Delete($_.FullName, $false) }}
                else {{ [IO.File]::Delete($_.FullName) }}
            }}
    }} catch {{ }}
    try {{ Remove-Item $path -Recurse -Force -ErrorAction Stop; return $true }} catch {{ }}
    # In use: rename aside (allowed for a running exe's
    # folder where delete is not) and leave cleanup for a
    # later pass. Never fail the update over cleanup.
    $aside = $path + '.aside-' + (Get-Date -Format 'yyyyMMddHHmmss')
    try {{ Move-Item $path $aside -Force -ErrorAction Stop; return $true }} catch {{ return $false }}
}}
function Restore-AppRollback($appPath, $backupPath) {{
    # Rollback by SWITCH, never by deleting the in-use app
    # (2026.1212.0830-canonical-version-verify; Dec 12 2026
    # rollback died on 'app is in use' and left a failed
    # marker on a healthy bridge). Junction: drop the link
    # only. Real dir: rename it aside. Then move the
    # backup into place as the real app dir.
    if (-not (Stop-BridgeProcesses)) {{
        throw 'the failed bridge would not stop for rollback'
    }}
    if (Test-Path $appPath) {{
        if (Test-IsLink $appPath) {{
            Remove-LinkOnly $appPath
        }} elseif (-not (Remove-DirSafe $appPath)) {{
            throw 'the failed app folder is in use and could not be renamed aside'
        }}
    }}
    Move-Item $backupPath $appPath -Force
    # Keep A/B state honest: app is a real dir again.
    try {{
        $statePath = '{Ps(installRoot)}\update-state.json'
        if (Test-Path $statePath) {{
            $state = Get-Content $statePath -Raw | ConvertFrom-Json
            $state.active_slot = 'app'
            $state.active_version = '{Ps(Program.Version)}'
            $state | ConvertTo-Json | Set-Content -Path $statePath -Encoding ASCII
        }}
    }} catch {{ }}
}}
# 2026.1204.1795-watchdog: tell the watchdog an update is
# running - it must not restart the bridge mid-install. The
# installer creates the same lock and removes it at its end;
# this copy covers the download window before the installer
# starts. Removed on every outcome path below.
New-Item -ItemType File -Force -Path $lockPath | Out-Null
Write-UpdateMarker 'installing' 'Update to {Ps(versionLabel)} started.'
Write-Host 'C3D Print Bridge updater - updating to {Ps(versionLabel)}...'
try {{
    # QUEUE-CLEARING (2026.1206.1803, item 3): back up the
    # diagnostic evidence BEFORE stopping the bridge - the
    # 08:01 Dec 6 update wiped bridge.log and the failed-slices
    # folders, destroying the only record of two 04:01 Bambu
    # Studio access-violation crashes. The backup runs while the
    # bridge is still alive (its own --backup-log).
    # NON-BLOCKING (2026.1211.2249-backup-nonblocking): a backup
    # failure used to ABORT the update - and since the failure
    # (exact-size verify vs the live appending log) was
    # deterministic, every retry aborted at the same step and
    # the bridge could never update again. Evidence is worth
    # copying, never worth stranding the farm on an old build:
    # warn loudly, note it in the marker detail, and CONTINUE.
    # Cap is 60s (was 120s) so a hung backup cannot stall the
    # update either; the installer re-attempts best-effort.
    Write-Host 'Backing up bridge.log and failed slices before the update...'
    $backupNote = ''
    $backupExit = Invoke-Bounded '{Ps(appDir)}\C3DBridge.exe' @('--backup-log') 60
    if ($backupExit -ne 0) {{
        $backupNote = ' Pre-update log backup failed/timed out (exit code ' + $backupExit + ') - update continued anyway (backup is non-blocking).'
        Show-UpdateMessage ('WARNING:' + $backupNote)
    }}
    # DOWNLOAD + VERIFY BEFORE STOPPING THE BRIDGE
    # (2026.1211.1540): the dashboard zip is downloaded and
    # its SHA-256/size checked here, while the old bridge is
    # still intact. Any failure in this block aborts with
    # the old bridge untouched.
{sourceStep}
    if (-not (Test-Path '{Ps(sourceDir)}\src\C3DBridge\C3DBridge.csproj')) {{
        throw 'the update source is incomplete: project file not found in {Ps(sourceDir)}'
    }}
    if (-not (Test-Path '{Ps(installer)}')) {{
        throw 'the update source is incomplete: installer not found in {Ps(sourceDir)}'
    }}
}} catch {{
    $abortDetail = $_.Exception.Message
    Write-UpdateMarker 'failed' ('Update aborted before install: ' + $abortDetail)
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
    Restart-BridgeTask
    Show-UpdateMessage ('Bridge update aborted before install: ' + $abortDetail + '. The old bridge was NOT touched and is starting again. Try Get updates again, or reinstall with the normal install command.')
    exit 1
}}
# Download verified - only now stop the bridge.
Start-Sleep -Seconds 3
if (-not (Stop-BridgeProcesses)) {{
    Write-UpdateMarker 'failed' 'Update aborted: the running bridge would not stop, so nothing was installed.'
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
    Show-UpdateMessage 'Bridge update aborted: the running bridge would not stop, so nothing was installed. The old bridge is still running. Try Get updates again.'
    exit 1
}}
# FAILURE ROLLBACK (2026.1211.1540): copy the whole app dir
# aside before the installer touches it. If the new version
# does not verify, this copy is restored and the scheduled
# task restarted, so a bad build never strands the farm.
try {{
    if (Test-Path $rollbackDir) {{ [void](Remove-DirSafe $rollbackDir) }}
    New-Item -ItemType Directory -Path $rollbackDir | Out-Null
    Copy-Item '{Ps(appDir)}\*' $rollbackDir -Recurse -Force
}} catch {{
    $backupDetail = $_.Exception.Message
    Write-UpdateMarker 'failed' ('Update aborted: the pre-install app backup failed: ' + $backupDetail)
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
    Restart-BridgeTask
    Show-UpdateMessage ('Bridge update aborted: the pre-install backup of the current bridge failed (' + $backupDetail + '). The old bridge was NOT touched and is starting again.')
    exit 1
}}
Write-Host 'Running the installer in place ({Ps(installRoot)}) - your config and key are preserved...'
$installerExit = Invoke-Bounded 'powershell.exe' @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', '{Ps(installer)}', '-InstallDir', '{Ps(installRoot)}', '-SourceDir', '{Ps(sourceDir)}', '-FromUpdate') 480
$ver = Get-BoundedVersion '{Ps(installRoot)}\app\C3DBridge.exe'
if ($installerExit -eq 0 -and $ver -match '{versionMatch}') {{
    Write-UpdateMarker 'succeeded' ('Bridge updated to ' + $ver + '.' + $backupNote)
    [void](Remove-DirSafe $rollbackDir)
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
    Restart-BridgeTask
    Show-UpdateMessage {successText}
    exit 0
}}
# Version verify failed - roll the app dir back.
$failDetail = 'installer exit code ' + $installerExit + '; installed program reports ' + $ver + '; expected {Ps(versionLabel)}'
try {{
    Restore-AppRollback '{Ps(appDir)}' $rollbackDir
    $oldVer = Get-BoundedVersion '{Ps(appDir)}\C3DBridge.exe'
    if ($oldVer -notmatch '{fromVersionMatch}') {{
        throw ('the restored program reports ' + $oldVer)
    }}
    Write-UpdateMarker 'rolled_back' ('Update did not verify (' + $failDetail + '); rolled back to ' + $oldVer + '.')
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
    Restart-BridgeTask
    Show-UpdateMessage ('Bridge update did not verify (' + $failDetail + '). The previous bridge (' + $oldVer + ') was restored and is starting now. Your config and key were preserved. Try Get updates again, or reinstall with the normal install command.')
    exit 1
}} catch {{
    $rollbackDetail = $_.Exception.Message
    Write-UpdateMarker 'failed' ('Update did not verify (' + $failDetail + ') and rollback failed: ' + $rollbackDetail + '. App backup kept at ' + $rollbackDir + '.')
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
    Restart-BridgeTask
    Show-UpdateMessage ('Bridge update did not verify (' + $failDetail + ') and the rollback also failed (' + $rollbackDetail + '). The previous bridge backup is kept at ' + $rollbackDir + ' - restore it over the app folder, then start the C3D Print Bridge task.')
    exit 1
}}
";
    }
}
