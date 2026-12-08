// printer-complete-bed-clear-harness — tests for the
// 2026.1207.2256-bed-clear-printer-complete bridge build
// (dashboard staged 1946).
//
// Marlena's rule (Dec 7, 2026): most jobs are never
// marked Collected. Tapping Complete on the PRINTER's
// own touchscreen must mark the job done AND clear the
// bed — no dashboard step, no manual step. The bridge
// watches each printer's native completion word across
// live polls (PrinterCompleteAck) and confirms the bed
// the moment the transition is observed.
//
// Pins, against the REAL bridge code:
//   * PrinterCompleteAck.Detect — the transition table:
//     U1 complete -> standby = printer_complete;
//     complete -> printing = print_started; every other
//     U1 word (complete -> complete, printing ->
//     standby, bare standby, empty prev/cur, complete ->
//     failed / cancelled / error) = no signal.
//     Bambu FINISH -> IDLE = printer_complete; FINISH ->
//     RUNNING = print_started; FINISH -> FINISH, bare
//     IDLE, FINISH -> FAILED / PAUSED = no signal.
//     Unknown kind / empty kind = no signal.
//     Case- and whitespace-insensitive.
//   * SnapmakerAdapter bed-clean state machine (the new
//     IBedCleanState on the U1): starts "unknown";
//     MarkPrintFinished -> awaiting_confirm and keeps
//     the ORIGINAL finish time on re-mark;
//     MarkBedCleanConfirmed("printer_complete") ->
//     confirmed + source printer_complete;
//     MarkPrintStarted() -> confirmed + print_started;
//     a bogus source stores ""; "bed_clean_control"
//     stores "" on the U1 (no such control exists);
//     no 30-minute auto-release word is accepted there.
//   * BambuAdapter: "printer_complete" is now a named
//     source (confirmed + source stored); the three old
//     sources still store; a bogus source still stores "".
//   * Both adapters implement IBedCleanState.
//   * PrinterStatus wire shape: bed_clean_state /
//     bed_clean_confirmed_unix / bed_clean_confirmed_by
//     serialize with the printer_complete source.
//   * Wiring pins (source reads): FarmPoller calls
//     DetectPrinterCompleteAcks(statuses) every tick and
//     marks U1 finishes at the stop / tray-cancel /
//     finish / error branches and U1 starts at the
//     print-confirmed-started branch; the dispatch
//     bed-clean hold stays Bambu-only; the re-check
//     cadence stays Bambu-only (the U1 never enters it);
//     SnapmakerAdapter surfaces its bed-clean fields on
//     the status return.
//   * Program.Version is the build string.
//
// What this harness does NOT prove: the live Moonraker
// read itself (GetStatusAsync against a real U1), the
// live MQTT read (a real Bambu), the status-push
// delivery to the dashboard, or the dashboard's
// hold-clear/pass writer — those are the dashboard
// verify script's checks and the post-deploy live
// verification. No harness can fake a printer
// answering Moonraker/MQTT. The Bambu FINISH -> IDLE
// transition itself is UNVERIFIED live (the repo's own
// notes say gcode_state only resets when a new print
// starts): the detector is implemented exactly as the
// U1's and simply never fires if Bambu never produces
// the transition.
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/printer-complete-bed-clear-harness/printer-complete-bed-clear-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network.

using System.Text.Json;
using C3DBridge;
using C3DBridge.Printers;

internal static class PrinterCompleteBedClearHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> _failures = new();

    private static void Check(bool ok, string name)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS {name}"); }
        else { _fail++; _failures.Add(name); Console.WriteLine($"  FAIL {name}"); }
    }

    private static string Detect(string? prev, string? cur, string kind) =>
        PrinterCompleteAck.Detect(prev, cur, kind).Source ?? "";

    private static SnapmakerAdapter U1() =>
        new(new PrinterConfig { Name = "U1", Type = "snapmaker", Ip = "10.0.0.231" });

    private static BambuAdapter P2S() =>
        new(new PrinterConfig { Name = "P2S", Type = "bambu", Ip = "10.0.0.127", Serial = "22E8AJ5C0900458" });

    private static string ReadSource(string rel) =>
        File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "C3DBridge", rel));

    public static int Main()
    {
        Console.WriteLine("printer-complete-bed-clear harness (bridge 2026.1207.2256-bed-clear-printer-complete)");

        // ---- Detector: U1 transitions --------------------------------------
        Check(Detect("complete", "standby", "snapmaker") == "printer_complete",
            "U1 complete -> standby = printer_complete (operator tapped Complete)");
        Check(Detect("complete", "printing", "snapmaker") == "print_started",
            "U1 complete -> printing = print_started (new print started)");
        Check(Detect("Complete", "STANDBY", "snapmaker") == "printer_complete",
            "U1 detector is case-insensitive (Complete -> STANDBY)");
        Check(Detect(" complete ", " standby ", "snapmaker") == "printer_complete",
            "U1 detector trims whitespace");
        Check(Detect("complete", "complete", "snapmaker") == "",
            "U1 complete -> complete = no signal (still sitting on the bed)");
        Check(Detect("printing", "standby", "snapmaker") == "",
            "U1 printing -> standby = no signal (no finish was observed)");
        Check(Detect("standby", "standby", "snapmaker") == "",
            "U1 bare standby = no signal (proves nothing on its own)");
        Check(Detect("", "standby", "snapmaker") == "",
            "U1 unobserved previous word = no signal");
        Check(Detect("complete", "", "snapmaker") == "",
            "U1 unobserved current word = no signal");
        Check(Detect(null, "standby", "snapmaker") == "",
            "U1 null previous word = no signal");
        Check(Detect("complete", "failed", "snapmaker") == "",
            "U1 complete -> failed = no signal (a failed print's remains may still be on the bed)");
        Check(Detect("complete", "cancelled", "snapmaker") == "",
            "U1 complete -> cancelled = no signal");
        Check(Detect("complete", "error", "snapmaker") == "",
            "U1 complete -> error = no signal");

        // ---- Detector: Bambu transitions -----------------------------------
        Check(Detect("FINISH", "IDLE", "bambu") == "printer_complete",
            "Bambu FINISH -> IDLE = printer_complete (operator tapped Complete)");
        Check(Detect("FINISH", "RUNNING", "bambu") == "print_started",
            "Bambu FINISH -> RUNNING = print_started (new print started)");
        Check(Detect("finish", "idle", "bambu") == "printer_complete",
            "Bambu detector is case-insensitive (finish -> idle)");
        Check(Detect("FINISH", "FINISH", "bambu") == "",
            "Bambu FINISH -> FINISH = no signal (still sitting on the bed)");
        Check(Detect("IDLE", "IDLE", "bambu") == "",
            "Bambu bare IDLE = no signal (proves nothing on its own)");
        Check(Detect("", "IDLE", "bambu") == "",
            "Bambu unobserved previous word = no signal");
        Check(Detect("FINISH", "FAILED", "bambu") == "",
            "Bambu FINISH -> FAILED = no signal");
        Check(Detect("FINISH", "PAUSED", "bambu") == "",
            "Bambu FINISH -> PAUSED = no signal");
        Check(Detect("FINISH", "IDLE", "generic") == "",
            "unknown printer kind = no signal");
        Check(Detect("FINISH", "IDLE", "") == "",
            "empty printer kind = no signal");

        // ---- U1 adapter state machine --------------------------------------
        var u1 = U1();
        Check(u1.BedCleanState == "unknown", "U1 starts unknown (no finished print seen since bridge start)");
        u1.MarkPrintFinished();
        Check(u1.BedCleanState == "awaiting_confirm", "U1 MarkPrintFinished -> awaiting_confirm");
        var firstAwaiting = u1.BedCleanAwaitingSinceUtc;
        u1.MarkPrintFinished();
        Check(u1.BedCleanState == "awaiting_confirm" && u1.BedCleanAwaitingSinceUtc == firstAwaiting,
            "U1 re-mark while awaiting keeps the ORIGINAL finish time");
        u1.MarkBedCleanConfirmed("printer_complete");
        Check(u1.BedCleanState == "confirmed" && u1.BedCleanConfirmedBy == "printer_complete",
            "U1 MarkBedCleanConfirmed(printer_complete) -> confirmed + source printer_complete");
        Check(u1.BedCleanConfirmedUnix is not null && u1.BedCleanConfirmedUnix > 0,
            "U1 confirmed time is a real unix timestamp");

        var u1b = U1();
        u1b.MarkPrintFinished();
        u1b.MarkPrintStarted();
        Check(u1b.BedCleanState == "confirmed" && u1b.BedCleanConfirmedBy == "print_started",
            "U1 MarkPrintStarted() -> confirmed + print_started");
        var u1c = U1();
        u1c.MarkPrintFinished();
        u1c.MarkBedCleanConfirmed("bogus");
        Check(u1c.BedCleanState == "confirmed" && u1c.BedCleanConfirmedBy == "",
            "U1 bogus confirm source stores \"\" (never an invented signal)");
        var u1d = U1();
        u1d.MarkPrintFinished();
        u1d.MarkBedCleanConfirmed("bed_clean_control");
        Check(u1d.BedCleanConfirmedBy == "",
            "U1 bed_clean_control stores \"\" (no such control exists on the U1)");
        var u1e = U1();
        u1e.MarkPrintFinished();
        u1e.MarkBedCleanConfirmed("auto_release_30min");
        Check(u1e.BedCleanConfirmedBy == "",
            "U1 auto_release_30min stores \"\" (no 30-minute bound on the U1)");

        // ---- Bambu adapter: printer_complete is now a named source --------
        var p2s = P2S();
        p2s.MarkPrintFinished();
        p2s.MarkBedCleanConfirmed("printer_complete");
        Check(p2s.BedCleanState == "confirmed" && p2s.BedCleanConfirmedBy == "printer_complete",
            "Bambu MarkBedCleanConfirmed(printer_complete) -> confirmed + source printer_complete");
        var p2sb = P2S();
        p2sb.MarkPrintFinished();
        p2sb.MarkBedCleanConfirmed("bed_clean_control");
        Check(p2sb.BedCleanConfirmedBy == "bed_clean_control",
            "Bambu bed_clean_control still stores");
        var p2sc = P2S();
        p2sc.MarkPrintFinished();
        p2sc.MarkBedCleanConfirmed("print_started");
        Check(p2sc.BedCleanConfirmedBy == "print_started",
            "Bambu print_started still stores");
        var p2sd = P2S();
        p2sd.MarkPrintFinished();
        p2sd.MarkBedCleanConfirmed("auto_release_30min");
        Check(p2sd.BedCleanConfirmedBy == "auto_release_30min",
            "Bambu auto_release_30min still stores");
        var p2se = P2S();
        p2se.MarkPrintFinished();
        p2se.MarkBedCleanConfirmed("bogus");
        Check(p2se.BedCleanConfirmedBy == "",
            "Bambu bogus confirm source still stores \"\"");

        // ---- Interface + wire shape -----------------------------------------
        Check(U1() is IBedCleanState && P2S() is IBedCleanState,
            "both adapters implement IBedCleanState");
        var wire = JsonSerializer.Serialize(new PrinterStatus
        {
            Name = "U1", Type = "snapmaker", Ip = "10.0.0.231",
            BedCleanState = "confirmed", BedCleanConfirmedUnix = 1796610000,
            BedCleanConfirmedBy = "printer_complete",
        });
        Check(wire.Contains("\"bed_clean_state\":\"confirmed\"")
            && wire.Contains("\"bed_clean_confirmed_unix\":1796610000")
            && wire.Contains("\"bed_clean_confirmed_by\":\"printer_complete\""),
            "PrinterStatus wire shape carries bed_clean_* with printer_complete source");

        // ---- Wiring pins (source reads) --------------------------------------
        var poller = ReadSource("FarmPoller.cs");
        Check(poller.Contains("DetectPrinterCompleteAcks(statuses);"),
            "FarmPoller calls DetectPrinterCompleteAcks every tick");
        Check(poller.Contains("else if (adapter is SnapmakerAdapter snapStop)")
            && poller.Contains("else if (active.Adapter is SnapmakerAdapter snapStop)")
            && poller.Contains("else if (active.Adapter is SnapmakerAdapter snapFin)")
            && poller.Contains("else if (active.Adapter is SnapmakerAdapter snapErr)"),
            "FarmPoller marks U1 finishes at the stop / tray-cancel / finish / error branches");
        Check(poller.Contains("else if (active.Adapter is SnapmakerAdapter snapStart)"),
            "FarmPoller marks U1 starts at the print-confirmed-started branch");
        Check(poller.Contains("if (adapter is BambuAdapter bambuHold)"),
            "dispatch bed-clean hold stays Bambu-only");
        var snap = ReadSource(Path.Combine("Printers", "SnapmakerAdapter.cs"));
        Check(snap.Contains("BedCleanState = _bedCleanState,")
            && snap.Contains("BedCleanConfirmedUnix = BedCleanConfirmedUnix,")
            && snap.Contains("BedCleanConfirmedBy = _bedCleanConfirmedBy,"),
            "SnapmakerAdapter surfaces its bed-clean fields on the status return");
        var recheck = ReadSource("BedClearRecheck.cs");
        Check(!recheck.Contains("SnapmakerAdapter") && recheck.Contains("BambuAdapter"),
            "re-check cadence stays Bambu-only (the U1 never enters it)");
        Check(Program.Version == "2026.1207.2256-bed-clear-printer-complete",
            "Program.Version is 2026.1207.2256-bed-clear-printer-complete");

        Console.WriteLine($"printer-complete-bed-clear: {_pass} passed, {_fail} failed");
        if (_fail > 0)
        {
            Console.WriteLine("FAILURES:");
            foreach (var f in _failures) Console.WriteLine($"  - {f}");
        }
        return _fail == 0 ? 0 : 1;
    }
}
