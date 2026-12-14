// C3D Print Bridge — printer wake / stale-status auto-recovery
// (2026.1126.1768-wake-stale-recovery, Marlena Nov 26 2026).
//
// THE INCIDENT: a job for the P2S showed "Held: Ready — Assigned
// printer P2S is not live-reporting (Printer is error, not idle.)
// — AutoPrint cannot dispatch this job. AMS confirmed — ready to
// start." There was no error on the printer: it had stopped
// live-reporting (asleep / stale MQTT feed), so the bridge still
// showed the old ERROR from the print cancelled that morning
// (HMS 0C00-0100-0002-001B, 0500-0300-0002-0013). The dispatch
// gate refused the job silently and never re-probed the printer,
// so the job sat and the printer sat idle.
//
// What this does, when FarmPoller asks it at the dispatch gate
// (and ONLY there — never on a timer, never from the status
// loop): try once to wake the printer and re-check, in order —
//   1. Light wake (no motion): turn the chamber/cavity light
//      ON (never off, never a toggle — a wake must never
//      darken the chamber; see WakeLightAsync), then fetch a
//      fresh status. Idle with no fault → the job may proceed.
//   2. Bed jog (motion, narrow gate): only if the light wake
//      produced NO fresh report at all AND the printer's
//      last-known state was confirmed "idle" AND no farm job is
//      active on it: jog the bed 1 mm down and back up, then
//      fetch a fresh status. NEVER jog on an error, a print, an
//      unknown state, or an active job.
//   3. Latch clear (Bambu only): only if a fresh report shows
//      the printer in error AND the fault signature is EXACTLY
//      the same as before the wake (no new fault) AND no farm
//      job is active on it: clear the error latch, then fetch a
//      fresh status. If the error comes back, it is a REAL fault
//      and the job stays held.
//   4. Otherwise hold, with a reason naming what was tried.
//
// Safety: the wake never starts a print, never slices, never
// uploads, never changes a job or config. A deferred Bambu
// printer (owned by another bridge) is never woken. Attempts
// are throttled to one per 10 minutes per printer, so a held
// job never hammers a sleeping printer. Every attempt + outcome
// is logged; the hold reason travels to the dashboard on the
// job's "wake" hold key.

using C3DBridge.Printers;

namespace C3DBridge;

/// <summary>Outcome of one wake attempt. Dispatchable is true
/// only when a fresh report (fetched AFTER the wake) shows the
/// printer idle with no fault — the caller then proceeds with
/// the normal dispatch gates on FreshStatus. HoldReason is the
/// dashboard hold text when Dispatchable is false.</summary>
public sealed record WakeOutcome
{
    public bool Attempted { get; init; }
    public bool Throttled { get; init; }
    public string Methods { get; init; } = "";
    public bool FreshReport { get; init; }
    public string FreshState { get; init; } = "";
    public bool ErrorCleared { get; init; }
    public bool Dispatchable { get; init; }
    public string Reason { get; init; } = "";
    public string HoldReason { get; init; } = "";
    public PrinterStatus? FreshStatus { get; init; }
}

/// <summary>Printer wake / stale-status auto-recovery
/// (2026.1126.1768). Owned by FarmPoller; single-threaded (the
/// farm poll is sequential), so the per-printer throttle state
/// below needs no locking.</summary>
public sealed class PrinterWake
{
    /// <summary>A live report older than this is stale: the
    /// status interval is 30 s, so 2 minutes is 4 missed polls.
    /// Used only for the log / hold wording, never to decide
    /// whether to attempt a wake — the dispatch gate already
    /// decided that by finding the printer not idle.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _throttleInterval;

    /// <summary>The bed-jog lines, down first: G91 (relative),
    /// G1 Z1 (bed down 1 mm — the bed can always move down),
    /// G1 Z-1 (bed back up 1 mm, exactly where it was), G90
    /// (absolute again). A Bambu sends one line per gcode_line
    /// publish; the U1 sends the lines joined as one script.
    /// Marlena asked for "up 1 and down 1"; the order here is
    /// down-then-up so the bed can never be driven into the
    /// nozzle from Z=0, and the printer re-homes Z at the next
    /// print start, so a 1 mm offset is irrelevant either way.
    /// Internal static so the harness pins the exact lines.</summary>
    internal static IReadOnlyList<string> BedJogLines { get; } =
        new[] { "G91", "G1 Z1 F300", "G1 Z-1 F300", "G90" };

    private readonly Dictionary<string, DateTime> _lastAttemptUtc = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>throttleInterval: minimum gap between wake
    /// attempts on the same printer. Default 10 minutes (same
    /// window as the mqtt_push_silent report and the
    /// light-ensure throttle). The harness passes a short
    /// interval so the throttle can be exercised without
    /// waiting.</summary>
    public PrinterWake(TimeSpan? throttleInterval = null)
    {
        _throttleInterval = throttleInterval ?? TimeSpan.FromMinutes(10);
    }

    /// <summary>Attempt one wake for a dispatch: the printer's
    /// last-known status (lastKnown, null when the bridge has
    /// no status for it at all) is not idle, and a job is
    /// waiting to start on it. hasActiveJob: a farm job this
    /// bridge started is still active on this printer (the bed
    /// jog and the latch clear both refuse when one is).
    /// A printer that is PRINTING or PAUSED is never woken at
    /// all (2026.1204-light-wake): it is provably alive and
    /// busy, and the light wake would turn its chamber light
    /// off mid-print. Returns a WakeOutcome: Dispatchable only on a fresh
    /// idle report with no fault. Never throws: a failed
    /// command is a held outcome, not an exception.</summary>
    public async Task<WakeOutcome> TryWakeForDispatchAsync(IPrinterAdapter adapter, PrinterStatus? lastKnown, bool hasActiveJob, CancellationToken ct)
    {
        var name = adapter.Name;
        // A deferred Bambu printer is owned by another bridge:
        // never send it a command — standing aside is the rule.
        if (adapter is BambuAdapter deferred && deferred.Deferred)
            return new WakeOutcome
            {
                Attempted = false,
                Reason = $"Printer '{name}' is deferred to the dashboard-assigned owner — standing aside; no wake sent.",
                HoldReason = $"[farm] Printer '{name}' is deferred to the dashboard-assigned owner — standing aside; no wake sent, job left queued.",
            };

        // 2026.1204-light-wake (Dec 4, 21:20 EST): a printer
        // that is actively PRINTING (or paused mid-print) is
        // never woken. The wake exists for a stale/asleep
        // printer — idle with a latched error, or not
        // reporting at all. A printing printer is provably
        // alive and busy; the light wake toggles its chamber
        // light (see WakeLightAsync), so waking it turns
        // the light off mid-print — exactly the P2S symptom
        // Dec 4 (light on, print starts, light turns off;
        // manual on, off again within 10 minutes, while a
        // queued P2S job kept the dispatch gate attempting
        // wakes). The job simply holds as busy; no wake
        // budget is consumed (this returns before the
        // throttle stamp below).
        var lastState = (lastKnown?.State ?? "").Trim().ToLowerInvariant();
        if (lastState is "printing" or "paused")
            return new WakeOutcome
            {
                Attempted = false,
                Reason = $"Printer '{name}' is {lastState} — a printing printer is never woken; no wake sent.",
                HoldReason = $"[farm] Printer '{name}' is {lastState} — the printer is busy, so no wake was attempted; job left queued.",
            };

        var now = DateTime.UtcNow;
        // 2026.1213.1620-wake-live-ip-latch-clear: idle/error
        // WITH a fault and no active job is latch-clear
        // eligible; dashboard recovery cycles every ~120s,
        // so the 10-minute wake throttle left the P2S HMS
        // latch held through attempt 7. Latch-clear wakes
        // throttle at 90s; all other wakes keep the interval.
        var latchEligible = !hasActiveJob && HasFault(lastKnown)
            && lastState is "idle" or "error";
        var effectiveThrottle = latchEligible && _throttleInterval > TimeSpan.FromSeconds(90)
            ? TimeSpan.FromSeconds(90) : _throttleInterval;
        if (_lastAttemptUtc.TryGetValue(name, out var last) && now - last < effectiveThrottle)
        {
            var ago = Math.Max(0, (int)(now - last).TotalMinutes);
            return new WakeOutcome
            {
                Attempted = false,
                Throttled = true,
                Reason = $"Wake for '{name}' throttled (last attempt {ago} min ago; one attempt per {effectiveThrottle.TotalMinutes:0.#} min).",
                HoldReason = $"[farm] Printer '{name}' is not live-reporting; a wake was already attempted {ago} min ago (one attempt per {effectiveThrottle.TotalMinutes:0.#} min). Job left queued.",
            };
        }
        _lastAttemptUtc[name] = now;

        var methods = new List<string>();
        var beforeState = lastKnown?.State ?? "unknown";
        var beforeFault = FaultSignature(lastKnown);
        var lastLive = adapter.LastLiveReportUtc;
        var staleNote = lastLive == DateTime.MinValue
            ? "never reported live"
            : (now - lastLive) >= StaleAfter
                ? $"last live report {(int)(now - lastLive).TotalMinutes} min ago (stale)"
                : $"last live report {(int)(now - lastLive).TotalSeconds} s ago";
        Program.Log($"[wake] Printer '{name}' is not live-idle (state {beforeState}, {staleNote}) — attempting wake (light first).");

        WakeOutcome Ok(PrinterStatus freshStatus, bool errorCleared, string reason) => new()
        {
            Attempted = true,
            Methods = string.Join("+", methods),
            FreshReport = true,
            FreshState = freshStatus.State,
            ErrorCleared = errorCleared,
            Dispatchable = true,
            Reason = reason,
            FreshStatus = freshStatus,
        };
        WakeOutcome Hold(bool freshReport, string freshState, string holdReason) => new()
        {
            Attempted = true,
            Methods = string.Join("+", methods),
            FreshReport = freshReport,
            FreshState = freshState,
            Dispatchable = false,
            Reason = holdReason,
            HoldReason = holdReason,
        };

        // 1. Light wake (no motion), then a fresh status.
        var (lightOk, lightReason) = await adapter.WakeLightAsync(ct);
        methods.Add("light");
        Program.Log(lightOk
            ? $"[wake] Light wake sent to '{name}'."
            : $"[wake] Light wake to '{name}' failed: {lightReason}");
        var fresh = await adapter.GetStatusAsync(ct);
        if (IsIdleClear(fresh))
            return Ok(fresh, false, $"[wake] '{name}' answered the light wake with a fresh idle report — the stale error is gone, dispatch may proceed.");

        if (!IsLive(fresh))
        {
            // 2. Bed jog — ONLY when the light drew no fresh
            // report at all, the printer's last-known state was
            // confirmed idle, and no farm job is active on it.
            // Never on an error, a print, an unknown state, or
            // an active job: the bed must not move under a print.
            if (!string.Equals(beforeState, "idle", StringComparison.OrdinalIgnoreCase) || hasActiveJob)
                return Hold(false, fresh.State, $"[farm] Wake to '{name}' (light) drew no fresh report, and the bed jog was refused: last-known state was '{beforeState}'{(hasActiveJob ? " and a farm job is active on this printer" : "")}. Job left queued.");
            var (jogOk, jogReason) = await adapter.JogBedAsync(ct);
            methods.Add("bed-jog");
            if (!jogOk)
                return Hold(false, fresh.State, $"[farm] Wake to '{name}': light drew no fresh report and the bed jog failed ({jogReason}). Job left queued.");
            var freshJog = await adapter.GetStatusAsync(ct);
            if (IsIdleClear(freshJog))
                return Ok(freshJog, false, $"[wake] '{name}' answered the bed jog with a fresh idle report — dispatch may proceed.");
            return Hold(IsLive(freshJog), freshJog.State, $"[farm] Wake to '{name}' (light + bed jog) drew no fresh idle report (state {freshJog.State}). Job left queued.");
        }

        // A fresh report arrived.
        if (string.Equals(fresh.State, "printing", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fresh.State, "paused", StringComparison.OrdinalIgnoreCase))
            return Hold(true, fresh.State, $"[farm] Wake to '{name}' (light) got a fresh report: the printer is {fresh.State}. Job left queued.");

        if (string.Equals(fresh.State, "error", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(fresh.State, "idle", StringComparison.OrdinalIgnoreCase) && HasFault(fresh)))
        {
            // 3. Latch clear — ONLY for an unchanged fault (the
            // printer is not actively faulting with something
            // new) and no active job. A real fault re-raises
            // after the clear, and the job stays held.
            if (hasActiveJob)
                return Hold(true, fresh.State, $"[farm] Wake to '{name}' (light) got a fresh report: the printer reports an error ({FaultSignature(fresh)}), but a farm job is active on it — latch clear refused. Job left queued.");
            if (!SameFaultSignature(fresh, beforeFault))
                return Hold(true, fresh.State, $"[farm] Wake to '{name}' (light) got a fresh report: the printer reports a NEW fault ({FaultSignature(fresh)}; was {beforeFault}) — a real fault, latch clear refused. Job left queued.");
            var (clearOk, clearReason) = await adapter.ClearLatchedErrorAsync(ct);
            methods.Add("clear-error");
            if (!clearOk)
                return Hold(true, fresh.State, $"[farm] Wake to '{name}' (light) got a fresh report: the printer reports the same error ({beforeFault}), but the latch clear failed ({clearReason}). Job left queued.");
            var freshClear = await adapter.GetStatusAsync(ct);
            // 2026.1213.1620: the first read after clear can
            // be the broker retained pre-clear report. Re-read
            // (and re-clear once) before declaring REAL fault.
            for (var reread = 0; reread < 2 && !IsIdleClear(freshClear)
                 && SameFaultSignature(freshClear, beforeFault); reread++)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                if (reread == 0) await adapter.ClearLatchedErrorAsync(ct);
                freshClear = await adapter.GetStatusAsync(ct);
            }
            if (IsIdleClear(freshClear))
                return Ok(freshClear, true, $"[wake] '{name}' answered the latch clear with a fresh idle report — the stale error latch is cleared, dispatch may proceed.");
            if (string.Equals(freshClear.State, "error", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(freshClear.State, "idle", StringComparison.OrdinalIgnoreCase) && HasFault(freshClear)))
                return Hold(true, freshClear.State, $"[farm] Wake to '{name}' (light + latch clear): the error came back after the clear ({FaultSignature(freshClear)}) — a REAL fault. Job left queued.");
            return Hold(IsLive(freshClear), freshClear.State, $"[farm] Wake to '{name}' (light + latch clear) drew no fresh idle report (state {freshClear.State}). Job left queued.");
        }

        return Hold(true, fresh.State, $"[farm] Wake to '{name}' (light) got a fresh report with an unexpected state '{fresh.State}'. Job left queued.");
    }

    /// <summary>Idle with no fault: the only state a dispatch
    /// may proceed on. An idle report that still carries a
    /// print_error or HMS codes is a latched error, not a
    /// clear printer — it goes to the latch-clear step, never
    /// straight to dispatch.</summary>
    internal static bool IsIdleClear(PrinterStatus? s) =>
        s is not null &&
        string.Equals(s.State, "idle", StringComparison.OrdinalIgnoreCase) &&
        (!HasFault(s) || C3DBridge.Printers.BambuAdapter.IsTerminalCancelled(s));

    /// <summary>A fresh report arrived (any state except
    /// offline). Offline means the adapter could not reach
    /// the printer at all — no report, not a state.</summary>
    internal static bool IsLive(PrinterStatus? s) =>
        s is not null && !string.Equals(s.State, "offline", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the status carries any fault: a
    /// nonzero print_error or any full HMS code.</summary>
    // 2026.1213.1940-warning-hms-start-clear: HMS severity
    // 0002/0003 is warning/notification (e.g. P2S
    // 0C00-0100-0002-001B camera warning, print_error=0,
    // idle). Treating it as latched fault held dispatch
    // forever: clean_print_error does not remove a warning
    // the printer keeps reporting, so wake never reached
    // idle-clear. Only print_error or severity-0001 HMS
    // blocks. Warning is dismissed pre-start in FarmPoller.
    internal static bool HasFault(PrinterStatus? s) =>
        s is not null && (s.PrintError != 0 || (s.HmsFullCodes is { Count: > 0 }
            && s.HmsFullCodes.Any(c => c.Split('-') is { Length: 4 } parts && parts[2] == "0001")));
    internal static bool HasWarningHms(PrinterStatus? s) =>
        s is not null && s.PrintError == 0 && s.HmsFullCodes is { Count: > 0 }
        && s.HmsFullCodes.Any(c => c.Split('-') is { Length: 4 } parts && parts[2] != "0001");

    /// <summary>Canonical fault signature for the
    /// unchanged-fault check: print_error in hex + the full
    /// HMS codes, sorted, or "none" when the printer reports
    /// no fault. A null status (no status at all) is also
    /// "none" — so a fresh fault after no status never counts
    /// as "unchanged" and never gets a latch clear.</summary>
    internal static string FaultSignature(PrinterStatus? s)
    {
        if (s is null || (s.PrintError == 0 && s.HmsFullCodes is not { Count: > 0 }))
            return "none";
        var codes = s.HmsFullCodes is { Count: > 0 }
            ? string.Join(",", s.HmsFullCodes.OrderBy(c => c, StringComparer.Ordinal))
            : "";
        return $"print_error=0x{s.PrintError:X8}" + (codes.Length > 0 ? $";{codes}" : "");
    }

    /// <summary>Whether the fresh report's fault signature is
    /// exactly the signature recorded before the wake. A
    /// changed signature means the printer is actively
    /// faulting with something new — never clear it.</summary>
    internal static bool SameFaultSignature(PrinterStatus fresh, string beforeFault) =>
        string.Equals(FaultSignature(fresh), beforeFault, StringComparison.Ordinal);
}
