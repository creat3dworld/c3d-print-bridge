// C3D Print Bridge — helper-scripts sync (BRIDGE SCRIPT
// PULL, 2026.1116.0210, CONTRACT.md §T).
//
// The dashboard hosts the canonical helper scripts
// (tools/3mf-to-stl.py, lithophane-mesh.py, blender/*.py).
// This class fetches them (on startup after the first
// successful heartbeat, and whenever a needed script is
// missing at use time) and writes them into the bridge's
// tools/ folder:
//
//   missing or stale (SHA-256 differs) — decode, verify
//     the hash, write atomically (temp file in the same
//     folder, then move over the old one). A hash mismatch
//     is logged and the local file is left untouched.
//   fetch failure (unreachable, 401, 404, unreadable) —
//     the local scripts are NEVER deleted or overwritten:
//     the bridge keeps the last-known-good copy and logs
//     the reason. A missing script still fails honestly
//     at use time when no local copy exists and no fetch
//     succeeds.
//
// Names are allow-listed to the six scripts the bridge
// uses; anything else in the response is ignored. A name
// with '..', an absolute path, or a path outside the
// allow-list is rejected outright — the dashboard is a
// trusted source for scripts, but the bridge never writes
// a file it was not expecting, to a place it was not
// expecting.

namespace C3DBridge;

public sealed class BridgeScriptsSync
{
    private readonly DashboardClient _dashboard;

    /// <summary>SCRIPT VERSIONS (2026.1116.0211, contract
    /// §T.3): the scripts version last successfully
    /// applied (0 = none applied yet — e.g. an older
    /// dashboard that serves no version, or no fetch
    /// has succeeded since startup). The heartbeat
    /// slice_machine block reports it; the before-print
    /// gate compares it with the fresh dashboard
    /// version. Only moves on a successful fetch, so a
    /// failed fetch retries on the next sighting instead
    /// of being forgotten.</summary>
    public int LastAppliedScriptsVersion { get; private set; }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B4c/d): the per-script SHA-256 last applied, keyed by
    /// script name. The dashboard only bumps scripts_version
    /// on activation, so a deploy without an activation cycle
    /// never moves the integer — the per-script hashes are
    /// the real freshness signal. LastSyncStale is true when
    /// a sync was needed and the needed script flag is still
    /// absent afterwards: the caller blocks the job instead
    /// of recording a slice failure. False after a good sync
    /// or when the dashboard is genuinely unreachable
    /// (fail-open: a version check must never stop a print
    /// by itself).</summary>
    public Dictionary<string, string> LastAppliedScriptHashes { get; } = new(StringComparer.Ordinal);
    public bool LastSyncStale { get; private set; }

    /// <summary>The six scripts the bridge uses, as relative
    /// paths under tools/ (contract §T.1). Anything else in
    /// a dashboard response is ignored.</summary>
    public static readonly string[] AllowedScripts =
    {
        "3mf-to-stl.py",
        "lithophane-mesh.py",
        "blender/batch_convert.py",
        "blender/clean_for_print.py",
        "blender/mesh_report.py",
        "blender/product_render.py",
    };

    public BridgeScriptsSync(DashboardClient dashboard)
    {
        _dashboard = dashboard;
    }

    /// <summary>Fetch + apply the dashboard scripts. Returns
    /// (updated, checked): how many scripts were written and
    /// how many were in the response. Never throws — a failed
    /// fetch logs the reason and leaves the local scripts in
    /// place.</summary>
    /// <summary>AUTHORIZED BRIDGES (2026.1203.1790): the
    /// authorization status last logged as a fetch skip
    /// (see DashboardClient.LogAuthorizationGateSkipOnce).</summary>
    private string? _lastGatedStatusLogged;

    public async Task<(int Updated, int Checked)> SyncAsync(CancellationToken ct)
    {
        // AUTHORIZED BRIDGES (2026.1203.1790): the
        // dashboard serves no scripts to a pending or
        // revoked bridge — skip the fetch instead of
        // logging a failure on every version sighting.
        if (_dashboard.IsAuthorizationGated)
        {
            _dashboard.LogAuthorizationGateSkipOnce(ref _lastGatedStatusLogged, "bridge-scripts");
            return (0, 0);
        }
        var (scripts, problem) = await _dashboard.GetBridgeScriptsAsync(ct);
        if (scripts is null)
        {
            Program.Log($"[bridge-scripts] Fetch failed: {problem} Local scripts kept as-is.");
            return (0, 0);
        }
        var updated = 0;
        foreach (var script in scripts)
        {
            if (ApplyScript(script)) updated++;
            if (!string.IsNullOrWhiteSpace(script.Sha256))
                LastAppliedScriptHashes[script.Name] = script.Sha256.Trim().ToLowerInvariant();
        }
        // SCRIPT VERSIONS (2026.1116.0211, contract §T.3):
        // a successful fetch applies the dashboard's
        // scripts version as fetched (the fetch already
        // recorded it in ScriptsVersionSeen). An older
        // dashboard serves no version (0) and advances
        // nothing — the scripts still updated by hash.
        if (_dashboard.ScriptsVersionSeen > 0)
            LastAppliedScriptsVersion = _dashboard.ScriptsVersionSeen;
        Program.Log($"[bridge-scripts] Checked {scripts.Count} script(s) from the dashboard; {updated} written/updated.");
        return (updated, scripts.Count);
    }

    /// <summary>SCRIPT VERSIONS (2026.1116.0211, contract
    /// §T.3): the before-print gate. Called at the start
    /// of a slice / Blender / lithophane job, before any
    /// script is used: a missing script is fetched (as
    /// before); otherwise the dashboard's CURRENT scripts
    /// version is read fresh, and when it is newer than
    /// the version applied here, the scripts are synced
    /// first and the job then runs on the updated
    /// scripts. Never throws and never blocks the job on
    /// a failed version read — when the dashboard cannot
    /// be reached the job proceeds on the local scripts
    /// and the reason is logged (fail-open: a version
    /// check must never stop a print by itself).</summary>
    public async Task EnsureCurrentAsync(CancellationToken ct, string[]? requiredFlags = null)
    {
        foreach (var name in AllowedScripts)
        {
            var local = LocalPath(name);
            if (local is null || !File.Exists(local))
            {
                Program.Log($"[bridge-scripts] '{name}' is missing locally; fetching the dashboard scripts before the job starts.");
                await SyncAsync(ct);
                return;
            }
        }
        var (remote, problem) = await _dashboard.GetMachineConfigAsync(ct);
        if (remote is null)
        {
            Program.Log($"[bridge-scripts] Version check before the job failed ({problem}); proceeding on the local scripts (version {LastAppliedScriptsVersion}).");
            return;
        }
        if (remote.ScriptsVersion <= 0)
        {
            Program.Log("[bridge-scripts] Dashboard reports no scripts version; proceeding on the local scripts.");
            return;
        }
        if (remote.ScriptsVersion > LastAppliedScriptsVersion)
        {
            Program.Log($"[bridge-scripts] Dashboard scripts are v{remote.ScriptsVersion} (this bridge has v{LastAppliedScriptsVersion}); updating before the job starts.");
            await SyncAsync(ct);
            VerifyRequiredFlags(requiredFlags);
            return;
        }
        // B4c: the integer version is not trusted alone — a
        // deploy without an activation cycle never bumps it.
        // Compare the per-script hashes from the envelope:
        // fetch the scripts and let SyncAsync apply any hash
        // that differs, even when the version integer did not
        // move. A failed fetch stays fail-open (LastSyncStale
        // untouched — the job proceeds on local scripts).
        var (envelope, fetchProblem) = await _dashboard.GetBridgeScriptsAsync(ct);
        if (envelope is null)
        {
            Program.Log($"[bridge-scripts] Hash check before the job failed ({fetchProblem}); proceeding on the local scripts (version {LastAppliedScriptsVersion}).");
            return;
        }
        var staleByHash = envelope.Any(sc =>
            !string.IsNullOrWhiteSpace(sc.Sha256)
            && (!LastAppliedScriptHashes.TryGetValue(sc.Name, out var applied)
                || !string.Equals(applied, sc.Sha256.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (staleByHash)
        {
            Program.Log("[bridge-scripts] A script hash differs from the dashboard envelope (version integer unchanged); updating before the job starts.");
            await SyncAsync(ct);
            VerifyRequiredFlags(requiredFlags);
            return;
        }
        LastSyncStale = false;
        Program.Log($"[bridge-scripts] Scripts are current (v{LastAppliedScriptsVersion}) before the job starts.");
    }

    /// <summary>B4d: after a sync, verify the flags the job
    /// needs exist in the local script text. When they do not,
    /// the sync failed to deliver them — mark the run stale so
    /// the caller blocks the job with "bridge scripts are
    /// stale — update pending" instead of slicing on a script
    /// that cannot do the job.</summary>
    public void VerifyRequiredFlags(string[]? requiredFlags, string scriptName = "3mf-to-stl.py")
    {
        LastSyncStale = false;
        if (requiredFlags is null || requiredFlags.Length == 0) return;
        var local = LocalPath(scriptName);
        if (local is null || !File.Exists(local))
        {
            LastSyncStale = true;
            Program.Log($"[bridge-scripts] Bridge scripts are stale — update pending: '{scriptName}' is missing after the sync.");
            return;
        }
        var missing = SliceEngine.ScriptMissingFlags(local, requiredFlags);
        if (missing.Count > 0)
        {
            LastSyncStale = true;
            Program.Log($"[bridge-scripts] Bridge scripts are stale — update pending: '{scriptName}' still lacks {string.Join(", ", missing)} after the sync.");
        }
    }

    /// <summary>Ensure one script exists locally, fetching
    /// from the dashboard first when it is missing. Used at
    /// the missing-script sites (slice, blender, lithophane)
    /// so a wiped tools/ folder heals itself on the next job
    /// instead of failing it. Returns true when the script
    /// exists locally afterwards.</summary>
    public async Task<bool> EnsureScriptAsync(string relativeName, CancellationToken ct)
    {
        var local = LocalPath(relativeName);
        if (local is null) return false;
        if (File.Exists(local)) return true;
        Program.Log($"[bridge-scripts] '{relativeName}' is missing locally; fetching the dashboard scripts.");
        await SyncAsync(ct);
        return File.Exists(local);
    }

    private bool ApplyScript(BridgeScript script)
    {
        var local = LocalPath(script.Name);
        if (local is null)
        {
            Program.Log($"[bridge-scripts] Ignoring a script with an unexpected name from the dashboard: '{script.Name}'.");
            return false;
        }
        if (string.IsNullOrWhiteSpace(script.ContentBase64) || string.IsNullOrWhiteSpace(script.Sha256))
        {
            Program.Log($"[bridge-scripts] Ignoring '{script.Name}': the dashboard sent no content or no hash.");
            return false;
        }
        byte[] bytes;
        try { bytes = Convert.FromBase64String(script.ContentBase64); }
        catch
        {
            Program.Log($"[bridge-scripts] Ignoring '{script.Name}': the dashboard content is not valid base64.");
            return false;
        }
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(hash, script.Sha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
        {
            Program.Log($"[bridge-scripts] Hash mismatch for '{script.Name}' (dashboard said {script.Sha256}, content hashes to {hash}); local copy kept.");
            return false;
        }
        if (File.Exists(local))
        {
            var existing = File.ReadAllBytes(local);
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(existing)).ToLowerInvariant() == hash)
                return false; // already current
        }
        var dir = Path.GetDirectoryName(local);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = local + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, local, overwrite: true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            Program.Log($"[bridge-scripts] Could not write '{script.Name}': {ex.Message} Local copy kept.");
            return false;
        }
        Program.Log($"[bridge-scripts] Updated '{script.Name}' from the dashboard (sha256 {hash[..12]}...).");
        return true;
    }

    /// <summary>The local path for a script name, or null
    /// when the name is not one of the six allow-listed
    /// scripts (anything else is never written).</summary>
    public static string? LocalPath(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var norm = name!.Trim().Replace('\\', '/');
        if (!AllowedScripts.Contains(norm, StringComparer.Ordinal)) return null;
        return Path.Combine(Config.AppDir, "tools", norm.Replace('/', Path.DirectorySeparatorChar));
    }
}
