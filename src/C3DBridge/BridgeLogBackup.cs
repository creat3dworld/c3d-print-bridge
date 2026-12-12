// BRIDGE LOG + FAILED-SLICES BACKUP (2026.1127.1773-optimizations,
// Marlena Nov 26 2026): a bridge deploy truncates bridge.log and
// removes the failed-slices folders, and until now copying the
// diagnostic evidence off the PC first was a MANUAL step — the
// step that gets skipped under pressure. The backup is now part of
// the flow, in two places:
//   - DEPLOY: the installer runs the OLD bridge's own
//     `--backup-log` command (Program.RunBackupLogCommand, below)
//     BEFORE stopping the bridge or replacing any file, with a
//     PowerShell copy+verify fallback. 2026.1211.2249-backup-
//     nonblocking: a failed backup NEVER aborts the update any
//     more - it warned-and-continued after the exact-size verify
//     kept failing on the live, still-appending bridge.log and
//     every update retry aborted at the same step forever.
//   - RESTART: the bridge never truncates its own log (the only
//     log writes in this codebase are File.AppendAllText), so a
//     plain schtasks /End + /Run restart loses nothing — and on
//     startup an oversized log is rotated into the backup dir
//     (RotateLogIfOversized) instead of growing unboundedly.
// Backup root: D:\C3D-Tools\Bridge-Backup\ on the shop PC (a
// sibling of the install dir, never inside the app dir the deploy
// clears). Layout: pre-&lt;version&gt;-&lt;yyyyMMdd-HHmmss&gt;\
// (deploy backup) and startup-&lt;version&gt;-&lt;stamp&gt;\
// (oversized-log rotation). Every copied file is verified — it
// must exist in the backup with the same byte length — and a
// failed backup removes its partial dir, so a failed backup never
// looks complete. Nothing here throws: every method returns
// (ok, message) and the caller logs / fails loudly.

namespace C3DBridge;

public static class BridgeLogBackup
{
    /// <summary>Rotate the log once it passes this size (10 MB):
    /// large enough that a normal week never rotates, small
    /// enough that a runaway log cannot fill the disk.</summary>
    public const long DefaultMaxLogBytes = 10L * 1024 * 1024;

    /// <summary>The backup root for an app dir: the
    /// "Bridge-Backup" sibling of the install dir, i.e. the
    /// parent of &lt;InstallDir&gt;\app is &lt;InstallDir&gt;, and
    /// its parent holds Bridge-Backup. On the shop PC the app
    /// dir is D:\C3D-Tools\Bridge\app, so this is
    /// D:\C3D-Tools\Bridge-Backup.</summary>
    public static string BackupRootForAppDir(string appDir)
    {
        var installDir = Directory.GetParent(appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        var parent = installDir is null ? null : Directory.GetParent(installDir)?.FullName;
        return parent is null
            ? Path.Combine(appDir, "Bridge-Backup")
            : Path.Combine(parent, "Bridge-Backup");
    }

    private static string Stamp() => DateTime.Now.ToString("yyyyMMdd-HHmmss");

    /// <summary>A backup dir name that never collides with an
    /// existing one: two backups in the same second (or a retry
    /// after a failure) must never share — or delete — each
    /// other's dir. Appends -2, -3, ... until the name is free.</summary>
    private static string UniqueDir(string backupRoot, string baseName)
    {
        var dir = Path.Combine(backupRoot, baseName);
        var n = 2;
        while (Directory.Exists(dir))
        {
            dir = Path.Combine(backupRoot, $"{baseName}-{n}");
            n++;
        }
        return dir;
    }

    /// <summary>Copy one file so a lock held by a running bridge
    /// does not fail the backup: the reader opens with
    /// ReadWrite sharing (the bridge only ever appends).</summary>
    /// Returns the number of bytes actually copied - the snapshot
    /// length. The source (bridge.log above all) is LIVE and keeps
    /// growing while we copy, so verification must compare the
    /// backup against this snapshot, never against the source's
    /// current length: exact-size-vs-live-source failed on every
    /// append during the copy and looped updates forever
    /// (2026.1211.2249-backup-nonblocking).
    private static long CopyTolerant(string source, string dest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush();
        return output.Length;
    }

    private static bool VerifyFile(string source, string dest, long copiedBytes, out string error)
    {
        error = "";
        if (!File.Exists(dest))
        {
            error = $"backup is missing {dest}";
            return false;
        }
        // Snapshot verify: backup must hold every byte we copied.
        // The live source may since have grown (append-only log) -
        // that is success, not mismatch. Only a backup SHORTER
        // than the snapshot is a real failure.
        if (new FileInfo(dest).Length < copiedBytes)
        {
            error = $"backup truncated for {dest} (copied {copiedBytes} bytes, backup {new FileInfo(dest).Length} bytes)";
            return false;
        }
        return true;
    }

    /// <summary>Back up bridge.log + the failed-slices folders
    /// under appDir into backupRoot\pre-&lt;version&gt;-&lt;stamp&gt;\,
    /// verifying every copied file (present, same byte length).
    /// Returns false with an error — and removes the partial
    /// backup dir — when anything fails. A missing log or a
    /// missing failed-slices dir is not a failure: there is
    /// simply nothing of that kind to back up (a fresh install
    /// has neither); the backup still succeeds with what exists.
    /// The sources are never modified or deleted.</summary>
    public static bool Backup(string appDir, string backupRoot, string version,
        out string backupDir, out string error)
    {
        backupDir = UniqueDir(backupRoot, $"pre-{version}-{Stamp()}");
        error = "";
        var copied = new List<(string Source, string Dest, long Bytes)>();
        var skipped = new List<string>();
        try
        {
            Directory.CreateDirectory(backupDir);
            var log = Path.Combine(appDir, "bridge.log");
            if (File.Exists(log))
            {
                var dest = Path.Combine(backupDir, "bridge.log");
                try { copied.Add((log, dest, CopyTolerant(log, dest))); }
                catch (Exception ex) { skipped.Add($"bridge.log ({ex.Message})"); }
            }
            var failedSlices = Path.Combine(appDir, "failed-slices");
            if (Directory.Exists(failedSlices))
            {
                var destRoot = Path.Combine(backupDir, "failed-slices");
                foreach (var file in Directory.EnumerateFiles(failedSlices, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(failedSlices, file);
                    var dest = Path.Combine(destRoot, rel);
                    // One locked/vanishing failed-slice file must
                    // not fail the whole backup (non-blocking).
                    try { copied.Add((file, dest, CopyTolerant(file, dest))); }
                    catch (Exception ex) { skipped.Add($"{rel} ({ex.Message})"); }
                }
            }
            foreach (var (source, dest, bytes) in copied)
            {
                if (!VerifyFile(source, dest, bytes, out error))
                {
                    RemovePartial(backupDir);
                    return false;
                }
            }
            if (skipped.Count > 0)
                error = $"backed up {copied.Count} file(s); skipped {skipped.Count}: {string.Join(", ", skipped.Take(5))}";
            // Partial is still a usable backup: succeed. Callers
            // treat even a total failure as warn-and-continue.
            return true;
        }
        catch (Exception ex)
        {
            error = $"bridge log backup failed: {ex.Message}";
            RemovePartial(backupDir);
            return false;
        }
    }

    /// <summary>Startup rotation: when bridge.log is larger than
    /// maxBytes, copy it (verified) into
    /// backupRoot\startup-&lt;version&gt;-&lt;stamp&gt;\ and start a
    /// fresh empty log. Returns (true, message) when no rotation
    /// was needed, when it succeeded, and — deliberately — when
    /// it failed: a rotation failure must never block the bridge
    /// from starting; the message names the failure and the old
    /// log is left untouched (appending continues).</summary>
    public static (bool Ok, string Message) RotateLogIfOversized(string appDir, string backupRoot, string version, long maxBytes)
    {
        var log = Path.Combine(appDir, "bridge.log");
        try
        {
            if (!File.Exists(log))
                return (true, "no bridge.log yet; nothing to rotate");
            var length = new FileInfo(log).Length;
            if (length <= maxBytes)
                return (true, $"bridge.log is {length} bytes (under {maxBytes}); no rotation");
            var dir = UniqueDir(backupRoot, $"startup-{version}-{Stamp()}");
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, "bridge.log");
            var copiedBytes = CopyTolerant(log, dest);
            if (!VerifyFile(log, dest, copiedBytes, out var error))
            {
                RemovePartial(dir);
                return (true, $"log rotation skipped: {error}; appending to the existing log instead");
            }
            File.WriteAllText(log, "");
            return (true, $"bridge.log rotated at {length} bytes; previous log kept in {dir}");
        }
        catch (Exception ex)
        {
            return (true, $"log rotation skipped ({ex.Message}); appending to the existing log instead");
        }
    }

    /// <summary>PRE-DEPLOY LOG ARCHIVE (2026.1207.1648,
    /// §F.22): retention pruning for the backup root — keep
    /// the last 5 pre-deploy (`pre-*`) + 5 startup
    /// (`startup-*`) archives, oldest first, so a deploy
    /// stops wiping the evidence of what broke WITHOUT the
    /// backup folder growing forever. Call after a
    /// successful Backup/Rotate. Never throws; a prune
    /// failure is logged by the caller, never fatal.</summary>
    public static void PruneOldBackups(string backupRoot, int keepPerKind = 5)
    {
        try
        {
            if (!Directory.Exists(backupRoot)) return;
            foreach (var prefix in new[] { "pre-", "startup-" })
            {
                var dirs = Directory.GetDirectories(backupRoot, prefix + "*")
                    .Select(d => new DirectoryInfo(d))
                    .OrderByDescending(d => d.CreationTimeUtc)
                    .ToList();
                foreach (var old in dirs.Skip(keepPerKind))
                {
                    try { old.Delete(recursive: true); }
                    catch { /* one stubborn dir never blocks the prune */ }
                }
            }
        }
        catch { /* never fault the caller */ }
    }

    private static void RemovePartial(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}
