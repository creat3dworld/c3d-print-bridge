// u1-rfid-hardening-harness — unit tests for the C3D bridge
// U1 stale-RFID hardening build (2026.1206.1808-u1-rfid-
// hardening, Marlena Dec 6, 2026).
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/u1-rfid-hardening-harness/u1-rfid-hardening-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network:
// every test runs on local fixture bytes. ParseU1Filament is
// internal static, reached by reflection like the other
// harnesses; Safety / AutoRemap / ToolheadCorrections /
// PreSendVerifier are public static, called directly.
//
// LIVE CASE (Dec 6, 13:10 — power cycle did NOT clear it):
// U1 "lava" 10.0.0.231, T0 PETG Black, T1 PETG dark green
// (#1B5E20), T2 RED generic PLA (no tag), T3 WHITE RFID PLA
// SnapSpeed — the printer reported T2 as "PLA SnapSpeed
// White", T3's spool. The tests pin:
//   (a) the duplicate detector marks the untagged slot stale
//       (material/color cleared, stale=true) and keeps the
//       tagged slot;
//   (b) a stale slot never matches at send-time remap
//       (LiveHeadForJob / LiveTraysFromSlots / Remap /
//       PreSendVerifier refuse or skip it);
//   (c) a correction overrides the report (T2 red) and feeds
//       matching;
//   (d) clearing the correction (empty list on the next
//       fetch) returns to the report;
//   (f) correction write-through (Refinement 1): the
//       FORCE=1 script shape, the operator control
//       unchanged (no FORCE), the live write against a
//       stub Moonraker, and the once-per-episode tracker;
//   (g) Refinement 2: a tagless slot whose value NO other
//       slot claims is a genuine tagless spool — left
//       alone;
//   (h) Refinement 3: the report carries a fresh
//       per-read timestamp (ams.observed_unix);
//   (i) clear-on-unrefreshed-load (Marlena Dec 6 13:37):
//       a load that produces no fresh read ends up
//       cleared, a reload with a changed value is
//       accepted, a tagged reload keeps its value, a
//       steady-state tagless channel keeps reporting,
//       and a power-cycle recheck clears every
//       unrefreshed channel (it replaces the earlier
//       boot rule, which was limited to already-stale
//       channels — see (j));
//   (j) power-cycle RFID recheck (Marlena Dec 6 13:47):
//       a simulated power cycle with a stale stored
//       value + tagless spool clears it, a cycle with a
//       valid tag refreshes to the tag, a cycle
//       mid-print runs NO recheck, and two cycles in a
//       row run the recheck once each time.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using C3DBridge;
using C3DBridge.Printers;

internal static class U1RfidHardeningHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> Failures = new();

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine($"  PASS {name}");
        }
        else
        {
            _fail++;
            Failures.Add(name);
            Console.WriteLine($"  FAIL {name} {detail}");
        }
    }

    private static void Section(string title) => Console.WriteLine($"\n## {title}");

    private static async Task<int> Main()
    {
        var work = Path.Combine(Path.GetTempPath(), "u1-rfid-harness-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            await RunAsync(work);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* best effort */ }
        }
        Console.WriteLine($"\n{_pass} passed, {_fail} failed.");
        if (_fail > 0)
        {
            Console.WriteLine("Failures:");
            foreach (var f in Failures) Console.WriteLine($"  - {f}");
        }
        return _fail == 0 ? 0 : 1;
    }

    // ---------- live-case fixtures ----------

    // print_task_config for the live Dec 6 U1: T0 PETG Black,
    // T1 PETG dark green, T2 PLA SnapSpeed white (the stale
    // read — physically red generic PLA), T3 PLA SnapSpeed
    // white (the white RFID spool). filament_detect info is
    // built by DetectJson below (tag presence per channel).
    private static string PtcJson() => PtcJson(
        new[] { "PETG", "PETG", "PLA", "PLA" },
        new[] { "NONE", "NONE", "SnapSpeed", "SnapSpeed" },
        new[] { "000000FF", "1B5E20FF", "E2DEDBFF", "E2DEDBFF" },
        new[] { true, true, true, true });

    // Generalized print_task_config builder (the load-clear
    // tests vary exist flags and colours per poll).
    private static string PtcJson(string[] types, string[] subs, string[] colors, bool[] exists) =>
        JsonSerializer.Serialize(new
        {
            filament_type = types,
            filament_sub_type = subs,
            filament_vendor = new[] { "NONE", "NONE", "NONE", "Snapmaker" },
            filament_color_rgba = colors,
            filament_exist = exists,
        });

    // filament_detect.info: one entry per channel; tagged =
    // MAIN_TYPE carries the type + RGB_1 matches the ptc hex
    // (else the per-channel cross-check fires a different
    // disagreement). Untagged = MAIN_TYPE "NONE".
    private static string DetectJson(bool t0Tagged, bool t1Tagged, bool t2Tagged, bool t3Tagged) =>
        DetectJson(
            new[] { t0Tagged, t1Tagged, t2Tagged, t3Tagged },
            new[] { "PETG", "PETG", "PLA", "PLA" },
            new[] { "000000", "1B5E20", "E2DEDB", "E2DEDB" });

    // Generalized filament_detect builder (the load-clear
    // tests vary tag presence and type/colour per channel).
    private static string DetectJson(bool[] tagged, string[] types, string[] hexes)
    {
        object Entry(bool isTagged, string type, string hex) =>
            isTagged
                ? new { MAIN_TYPE = type, RGB_1 = Convert.ToInt32(hex, 16) }
                : new { MAIN_TYPE = "NONE", RGB_1 = 0 };
        return JsonSerializer.Serialize(new
        {
            info = new[]
            {
                Entry(tagged[0], types[0], hexes[0]),
                Entry(tagged[1], types[1], hexes[1]),
                Entry(tagged[2], types[2], hexes[2]),
                Entry(tagged[3], types[3], hexes[3]),
            },
        });
    }

    private static (AmsState State, string? Disagreement) Parse(string ptcJson, string fdJson)
    {
        var method = typeof(SnapmakerAdapter).GetMethod("ParseU1Filament",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        using var ptcDoc = JsonDocument.Parse(ptcJson);
        using var fdDoc = JsonDocument.Parse(fdJson);
        var result = ((AmsState, string?))method.Invoke(null,
            new object?[] { ptcDoc.RootElement, fdDoc.RootElement })!;
        return result;
    }

    // The printer's stored per-channel values (before the
    // duplicate detector), via ExtractU1RawChannels
    // (internal static). Returned as object: the caller
    // passes it straight into ApplyRule, never inspects
    // it. Null when the reply is malformed.
    private static object? RawChannels(string ptcJson, string fdJson)
    {
        var method = typeof(SnapmakerAdapter).GetMethod("ExtractU1RawChannels",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        using var ptcDoc = JsonDocument.Parse(ptcJson);
        using var fdDoc = JsonDocument.Parse(fdJson);
        return method.Invoke(null,
            new object?[] { ptcDoc.RootElement, fdDoc.RootElement });
    }

    private static SnapmakerAdapter NewAdapter() => new(new PrinterConfig
    {
        Name = "lava", Type = "snapmaker", Ip = "10.0.0.231",
    });

    // One filament poll through the real adapter path:
    // parse (duplicate detector) + load-clear rule (the
    // adapter's per-channel previous state). recheckRan
    // stands in for a power-cycle RFID recheck that ran
    // on this poll (QueryFilamentAsync runs it once per
    // offline→online transition, idle only).
    private static AmsState Poll(SnapmakerAdapter adapter, string ptcJson, string fdJson, bool recheckRan)
    {
        var (state, _) = Parse(ptcJson, fdJson);
        var raw = RawChannels(ptcJson, fdJson);
        var method = typeof(SnapmakerAdapter).GetMethod("ApplyLoadClearRule",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (AmsState)method.Invoke(adapter,
            new object?[] { state, raw, recheckRan })!;
    }

    private static string BuildScript(int tray, string type, string rgba, bool force)
    {
        var method = typeof(SnapmakerAdapter).GetMethod("BuildFilamentRecordScript",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (string)method.Invoke(null,
            new object?[] { tray, type, rgba, force })!;
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var at = 0;
        while ((at = haystack.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += needle.Length;
        }
        return count;
    }

    // Minimal stub Moonraker (same TcpListener pattern as
    // the farm-firmware harness, plus a request body):
    // captures POST /printer/gcode/script bodies and
    // answers 200 {"result":"ok"} to everything. No auth:
    // AddAuthAsync returns true immediately when the
    // adapter has no Paxx credentials configured.
    private sealed class StubMoonraker : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private Task? _acceptLoop;
        public int Port { get; }
        public List<string> Scripts { get; } = new();
        public int ScriptHits;
        // Canned filament objects for the power-cycle
        // recheck tests: when set, GET
        // /printer/objects/query?print_task_config&...
        // answers with these print_task_config /
        // filament_detect bodies.
        public string? PtcJson { get; set; }
        public string? FdJson { get; set; }

        public StubMoonraker()
        {
            _listener = new TcpListener(IPAddress.IPv6Any, 0);
            _listener.Server.DualMode = true;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                using var stream = client.GetStream();
                var bytes = new List<byte>();
                var buf = new byte[8192];
                var headerEnd = -1;
                var contentLength = 0;
                while (true)
                {
                    var n = await stream.ReadAsync(buf, _cts.Token);
                    if (n == 0) return;
                    bytes.AddRange(buf.AsSpan(0, n).ToArray());
                    if (headerEnd < 0)
                    {
                        var head = Encoding.ASCII.GetString(bytes.ToArray());
                        headerEnd = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (headerEnd >= 0)
                        {
                            foreach (var line in head[..headerEnd].Split("\r\n"))
                            {
                                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                    int.TryParse(line["Content-Length:".Length..].Trim(), out var cl))
                                    contentLength = cl;
                            }
                        }
                    }
                    if (headerEnd >= 0 && bytes.Count >= headerEnd + 4 + contentLength) break;
                    if (bytes.Count > 65536) return;
                }
                var full = Encoding.ASCII.GetString(bytes.ToArray());
                var requestLine = full.Split("\r\n", StringSplitOptions.None)[0];
                var path = requestLine.Split(' ').ElementAtOrDefault(1) ?? "";
                var bodyStart = headerEnd + 4;
                var body = full[bodyStart..Math.Min(full.Length, bodyStart + contentLength)];
                if (path.Contains("/printer/gcode/script", StringComparison.Ordinal))
                {
                    ScriptHits++;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("script", out var s))
                            Scripts.Add(s.GetString() ?? "");
                    }
                    catch { Scripts.Add(body); }
                }
                var resp = PtcJson is not null && path.Contains("print_task_config", StringComparison.Ordinal)
                    ? Encoding.UTF8.GetBytes(
                        "{\"result\":{\"status\":{\"print_task_config\":" + PtcJson +
                        ",\"filament_detect\":" + (FdJson ?? "{}") + "}}}")
                    : Encoding.UTF8.GetBytes("{\"result\":\"ok\"}");
                var headBytes = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                    resp.Length + "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headBytes, _cts.Token);
                await stream.WriteAsync(resp, _cts.Token);
            }
            catch
            {
                // A stub failure is a test failure only if an
                // assertion observes it (missing hit / wrong
                // value), never a crash.
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private static PrinterStatus LiveStatus(AmsState ams) => new()
    {
        Name = "lava",
        Type = "U1",
        Ip = "10.0.0.231",
        Serial = "lava",
        State = "idle",
        Ams = ams,
    };

    private static AmsSlot SlotOf(AmsState state, string slot) =>
        state.Slots.First(s => s.Slot == slot);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // ---------- run ----------

    private static async Task RunAsync(string work)
    {
        // Live case: T2 untagged, T3 tagged (the Dec 6 state).
        var (liveState, liveDisagreement) = Parse(PtcJson(),
            DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true));

        Section("(a) duplicate detector marks the untagged slot stale");
        Check("live case parses 4 slots",
            liveState.Slots.Count == 4, $"slots: {liveState.Slots.Count}");
        var t2 = SlotOf(liveState, "2");
        var t3 = SlotOf(liveState, "3");
        Check("T2 (untagged) is stale", t2.Stale);
        Check("T2 material cleared to empty", t2.Material == "", $"material: '{t2.Material}'");
        Check("T2 color cleared to empty", t2.Color == "", $"color: '{t2.Color}'");
        Check("T2 stays in the Slots list (displayable, not dropped)",
            liveState.Slots.Any(s => s.Slot == "2"));
        Check("T3 (tagged) keeps its claim: PLA SnapSpeed",
            t3.Material == "PLA SnapSpeed", $"material: '{t3.Material}'");
        Check("T3 (tagged) keeps its claim: white E2DEDB",
            t3.Color == "E2DEDB", $"color: '{t3.Color}'");
        Check("T3 is not stale", !t3.Stale);
        Check("T0 PETG Black untouched",
            SlotOf(liveState, "0") is { Material: "PETG", Color: "000000", Stale: false });
        Check("T1 PETG dark green untouched",
            SlotOf(liveState, "1") is { Material: "PETG", Color: "1B5E20", Stale: false });
        Check("a disagreement is reported",
            liveDisagreement is not null, "disagreement was null");
        Check("disagreement keeps the marker phrase 'one spool cannot be in two toolheads'",
            liveDisagreement is not null && liveDisagreement.Contains("one spool cannot be in two toolheads"),
            liveDisagreement ?? "");
        Check("disagreement names both toolheads (slot 3 + slot 4)",
            liveDisagreement is not null && liveDisagreement.Contains("slot 3") && liveDisagreement.Contains("slot 4"),
            liveDisagreement ?? "");
        Check("disagreement names the spool (PLA SnapSpeed White)",
            liveDisagreement is not null && liveDisagreement.Contains("PLA SnapSpeed"),
            liveDisagreement ?? "");
        Check("disagreement says the read is stale",
            liveDisagreement is not null && liveDisagreement.Contains("stale"),
            liveDisagreement ?? "");
        Check("disagreement points at the printer-card correction as the fix",
            liveDisagreement is not null && liveDisagreement.Contains("printer card"),
            liveDisagreement ?? "");
        Check("disagreement NEVER advises a power cycle",
            liveDisagreement is null || !liveDisagreement.Contains("ower-cycle", StringComparison.OrdinalIgnoreCase),
            liveDisagreement ?? "");
        Check("Detail names the stale slot as filament-unknown, not as white",
            liveState.Detail.Contains("slot 3 (stale RFID read — filament unknown)"),
            liveState.Detail);
        Check("stale slot serializes with \"stale\":true on the wire shape",
            JsonSerializer.Serialize(t2).Contains("\"stale\":true"),
            JsonSerializer.Serialize(t2));
        Check("tagged slot serializes with \"stale\":false",
            JsonSerializer.Serialize(t3).Contains("\"stale\":false"),
            JsonSerializer.Serialize(t3));

        Section("(b) a stale slot never matches at send-time remap");
        var live = LiveStatus(liveState);
        Check("LiveHeadForJob PLA White finds the tagged T3 (slot 3)",
            Safety.LiveHeadForJob("PLA", "White", live) == 3);
        Check("LiveHeadForJob PLA Red finds NO head (stale T2 is not red-white)",
            Safety.LiveHeadForJob("PLA", "Red", live) is null);
        Check("LiveHeadForJob PLA E2DEDB finds T3",
            Safety.LiveHeadForJob("PLA", "E2DEDB", live) == 3);
        Check("LiveHeadForJob PETG Black still finds T0",
            Safety.LiveHeadForJob("PETG", "Black", live) == 0);
        Check("LiveHeadForJob PETG Green still finds T1 (dark green)",
            Safety.LiveHeadForJob("PETG", "Green", live) == 1);
        var trays = AutoRemap.LiveTraysFromSlots(liveState.Slots);
        Check("LiveTraysFromSlots drops the stale tray 2",
            trays.All(t => t.Tray != 2) && trays.Count == 3,
            $"trays: {string.Join(",", trays.Select(t => t.Tray))}");
        Check("LiveTraysFromSlots keeps tray 3",
            trays.Any(t => t.Tray == 3));
        var remapWhite = AutoRemap.Remap(
            new[] { new AutoRemap.PlateFilament("PLA", "White") },
            new[] { 0 }, null, trays);
        Check("Remap PLA White maps to tray 3",
            remapWhite.Ok && remapWhite.TrayMap is not null && remapWhite.TrayMap[0] == 3,
            remapWhite.MissingDetail ?? remapWhite.Detail);
        var remapRed = AutoRemap.Remap(
            new[] { new AutoRemap.PlateFilament("PLA", "Red") },
            new[] { 0 }, null, trays);
        Check("Remap PLA Red fails (no live tray holds red)",
            !remapRed.Ok, remapRed.Detail);
        Check("Remap PLA Red hold names the missing filament",
            remapRed.MissingDetail is not null && remapRed.MissingDetail.Contains("PLA Red"),
            remapRed.MissingDetail ?? "");

        // Pre-send verifier: a send pinned to the stale tray
        // refuses naming the conflict; the tagged tray passes.
        var redGcodePath = Path.Combine(work, "red-pla.gcode");
        await File.WriteAllTextAsync(redGcodePath,
            "; BambuStudio 02.09.01.70\n" +
            "; printer_model = Bambu Lab P2S\n" +
            "; filament_colour = #DE4343\n" +
            "; filament_type = PLA\n" +
            "; filament_ids = GFA01\n" +
            "; filament_map = 1\n" +
            "; physical_extruder_map = 1,0\n" +
            "; total filament weight [g] = 21.00\n" +
            "; total layer number = 100\n" +
            "; EXECUTABLE_BLOCK_START\n" +
            "G28\n" +
            "; EXECUTABLE_BLOCK_END\n");
        var (pkgOk, redPlate, _, pkgErr) = BambuPlatePackager.PackageForPrint(
            redGcodePath, Path.Combine(work, "red-pla.plate"), 1, "P2S", false, "PLA", "Red PLA test");
        Check("fixture: red PLA G-code packages", pkgOk && redPlate is not null, pkgErr ?? "");
        if (redPlate is not null)
        {
            var vStale = PreSendVerifier.Verify(redPlate, false, 2, "PLA", "Red", live);
            Check("verifier refuses a send pinned to stale tray 2 (tray-stale)",
                !vStale.Ok && vStale.ReasonCode == "tray-stale",
                $"{vStale.ReasonCode}: {vStale.Reason}");
            Check("verifier stale refusal names the conflict + the printer-card fix",
                vStale.Reason.Contains("one spool cannot be in two toolheads") &&
                vStale.Reason.Contains("printer card"),
                vStale.Reason);
            var vTagged = PreSendVerifier.Verify(redPlate, false, 3, "PLA", "White", live);
            Check("verifier passes a send on the tagged tray 3 (white)",
                vTagged.Ok, $"{vTagged.ReasonCode}: {vTagged.Reason}");
            var vMulti = PreSendVerifier.Verify(redPlate, false, null, "PLA", "Red", live,
                trayMap: new int?[] { 2 });
            Check("verifier refuses a multi-tray send pinned to stale tray 2 (tray-stale)",
                !vMulti.Ok && vMulti.ReasonCode == "tray-stale",
                $"{vMulti.ReasonCode}: {vMulti.Reason}");
        }

        Section("(c) a correction overrides the report (T2 red) and feeds matching");
        var correction = new ToolheadCorrection
        {
            Printer = "10.0.0.231",
            Slot = "2",
            Material = "PLA",
            Color = "Red",
            SetBy = "Marlena",
            SetAt = 1765555555,
        };
        var corrections = new List<ToolheadCorrection> { correction };
        var corrected = ToolheadCorrections.ApplyCorrections(live, corrections);
        var cT2 = SlotOf(corrected.Ams, "2");
        Check("corrected T2 reports PLA", cT2.Material == "PLA", $"material: '{cT2.Material}'");
        Check("corrected T2 color is the canonical hex for Red (DE4343)",
            cT2.Color == "DE4343", $"color: '{cT2.Color}'");
        Check("corrected T2 is not stale", !cT2.Stale);
        Check("corrected T2 is flagged corrected", cT2.Corrected);
        Check("corrected T2 serializes with \"corrected\":true",
            JsonSerializer.Serialize(cT2).Contains("\"corrected\":true"),
            JsonSerializer.Serialize(cT2));
        Check("correction leaves T3 untouched (still white, not corrected)",
            SlotOf(corrected.Ams, "3") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Corrected: false });
        Check("LiveHeadForJob PLA Red finds corrected T2 (slot 2)",
            Safety.LiveHeadForJob("PLA", "Red", corrected) == 2);
        Check("LiveHeadForJob PLA White still finds T3 after correction",
            Safety.LiveHeadForJob("PLA", "White", corrected) == 3);
        var correctedTrays = AutoRemap.LiveTraysFromSlots(corrected.Ams.Slots);
        var remapCorrected = AutoRemap.Remap(
            new[] { new AutoRemap.PlateFilament("PLA", "Red") },
            new[] { 0 }, null, correctedTrays);
        Check("Remap PLA Red maps to tray 2 once corrected",
            remapCorrected.Ok && remapCorrected.TrayMap is not null && remapCorrected.TrayMap[0] == 2,
            remapCorrected.MissingDetail ?? remapCorrected.Detail);
        if (redPlate is not null)
        {
            var vCorrected = PreSendVerifier.Verify(redPlate, false, 2, "PLA", "Red", corrected);
            Check("verifier passes a send on corrected tray 2 (red)",
                vCorrected.Ok, $"{vCorrected.ReasonCode}: {vCorrected.Reason}");
        }

        Section("(c2) correction matching: serial first, then IP; colour names");
        Check("ResolveColor maps Red to the canonical hex DE4343",
            ToolheadCorrections.ResolveColor("Red") == "DE4343");
        Check("ResolveColor maps White to FFFFFF",
            ToolheadCorrections.ResolveColor("White") == "FFFFFF");
        Check("ResolveColor keeps an unmapped colour name verbatim (never invents a hex)",
            ToolheadCorrections.ResolveColor("Dark Green") == "Dark Green");
        Check("ResolveColor maps Blue to 0A2989",
            ToolheadCorrections.ResolveColor("Blue") == "0A2989");
        var serialFirst = new List<ToolheadCorrection>
        {
            new() { Printer = "10.0.0.231", Slot = "2", Material = "PLA", Color = "Blue" },
            new() { Printer = "lava", Slot = "2", Material = "PLA", Color = "Red" },
        };
        Check("serial match beats an IP match (lava = Red, not the IP Blue)",
            ToolheadCorrections.FindCorrection(serialFirst, "lava", "10.0.0.231", "2")?.Color == "Red");
        Check("IP match applies when the serial does not match",
            ToolheadCorrections.FindCorrection(serialFirst, "other-serial", "10.0.0.231", "2")?.Color == "Blue");
        Check("no match for a different printer (neither serial nor IP)",
            ToolheadCorrections.FindCorrection(serialFirst, "other-serial", "10.0.0.99", "2") is null);
        Check("no match for a different slot",
            ToolheadCorrections.FindCorrection(serialFirst, "lava", "10.0.0.231", "1") is null);
        Check("a correction with blank material AND blank colour never matches",
            ToolheadCorrections.FindCorrection(
                new List<ToolheadCorrection> { new() { Printer = "lava", Slot = "2", Material = "", Color = "" } },
                "lava", "10.0.0.231", "2") is null);
        var unmapped = ToolheadCorrections.ApplyCorrections(live,
            new List<ToolheadCorrection>
            {
                new() { Printer = "lava", Slot = "2", Material = "PETG", Color = "Dark Green" },
            });
        Check("unmapped correction colour stays verbatim on the slot (Dark Green)",
            SlotOf(unmapped.Ams, "2").Color == "Dark Green",
            $"color: '{SlotOf(unmapped.Ams, "2").Color}'");

        Section("(c3) machine-config carries toolhead_corrections (exact wire names)");
        var configJson = """
            {"machine_id":"m1","machine_config_version":5,
             "toolhead_corrections":[{"printer":"lava","slot":"2","material":"PLA","color":"Red","set_by":"Marlena","set_at":1765555555}]}
            """;
        var config = JsonSerializer.Deserialize<MachineConfig>(configJson, JsonOptions)!;
        Check("machine-config deserializes one correction",
            config.ToolheadCorrections.Count == 1);
        var wire = config.ToolheadCorrections[0];
        Check("correction wire fields round-trip exactly",
            wire.Printer == "lava" && wire.Slot == "2" && wire.Material == "PLA" &&
            wire.Color == "Red" && wire.SetBy == "Marlena" && wire.SetAt == 1765555555);
        var wireJson = JsonSerializer.Serialize(correction);
        Check("correction serializes with the exact contract property names",
            wireJson.Contains("\"printer\"") && wireJson.Contains("\"slot\"") &&
            wireJson.Contains("\"material\"") && wireJson.Contains("\"color\"") &&
            wireJson.Contains("\"set_by\"") && wireJson.Contains("\"set_at\""),
            wireJson);

        Section("(c4) single-slot aggregate follows a correction");
        var singleLive = new PrinterStatus
        {
            Name = "lava",
            Type = "U1",
            Ip = "10.0.0.231",
            Serial = "lava",
            State = "idle",
            Ams = new AmsState
            {
                Known = true,
                Material = "PLA",
                Color = "E2DEDB",
                Slots = new List<AmsSlot> { new() { Slot = "0", Material = "PLA", Color = "E2DEDB" } },
            },
        };
        var singleCorrected = ToolheadCorrections.ApplyCorrections(singleLive,
            new List<ToolheadCorrection>
            {
                new() { Printer = "lava", Slot = "0", Material = "PLA", Color = "Red" },
            });
        Check("single-slot Ams aggregate colour follows the correction (DE4343)",
            singleCorrected.Ams.Color == "DE4343", $"color: '{singleCorrected.Ams.Color}'");
        Check("single-slot correction is flagged on the slot",
            singleCorrected.Ams.Slots[0].Corrected);

        Section("(d) clearing the correction (empty list on the next fetch) returns to the report");
        Check("empty correction list returns the SAME status object (no copy, no change)",
            ReferenceEquals(ToolheadCorrections.ApplyCorrections(live, new List<ToolheadCorrection>()), live));
        Check("correction for another printer returns the SAME status object",
            ReferenceEquals(ToolheadCorrections.ApplyCorrections(live,
                new List<ToolheadCorrection>
                {
                    new() { Printer = "10.0.0.99", Slot = "2", Material = "PLA", Color = "Red" },
                }), live));
        var (freshState, _) = Parse(PtcJson(),
            DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true));
        var backToReport = ToolheadCorrections.ApplyCorrections(LiveStatus(freshState), new List<ToolheadCorrection>());
        Check("after the clear, the next fetch's report is stale again (T2 blank + stale)",
            SlotOf(backToReport.Ams, "2") is { Material: "", Color: "", Stale: true });
        Check("after the clear, LiveHeadForJob PLA Red finds no head again",
            Safety.LiveHeadForJob("PLA", "Red", backToReport) is null);
        Check("applying corrections is a pure function of the passed list (no static cache)",
            ToolheadCorrections.ApplyCorrections(live, corrections).Ams.Slots[2].Corrected &&
            ToolheadCorrections.ApplyCorrections(live, new List<ToolheadCorrection>()).Ams.Slots[2].Stale);

        Section("(e) NEGATIVE controls: genuine duplicates are NOT marked stale");
        var (bothTaggedState, bothTaggedDisagreement) = Parse(PtcJson(),
            DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: true, t3Tagged: true));
        Check("two TAGGED same-filament heads: no disagreement",
            bothTaggedDisagreement is null, bothTaggedDisagreement ?? "");
        Check("two TAGGED same-filament heads: T2 keeps its values, not stale",
            SlotOf(bothTaggedState, "2") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false });
        Check("two TAGGED same-filament heads: T3 keeps its values, not stale",
            SlotOf(bothTaggedState, "3") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false });
        var (bothUntaggedState, bothUntaggedDisagreement) = Parse(PtcJson(),
            DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: false));
        Check("two UNTAGGED same-filament heads: no disagreement",
            bothUntaggedDisagreement is null, bothUntaggedDisagreement ?? "");
        Check("two UNTAGGED same-filament heads: T2 keeps its values, not stale",
            SlotOf(bothUntaggedState, "2") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false });
        Check("two UNTAGGED same-filament heads: T3 keeps its values, not stale",
            SlotOf(bothUntaggedState, "3") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false });

        Section("(e2) the tag wins, not the slot order (reversed roles)");
        var (reversedState, reversedDisagreement) = Parse(PtcJson(),
            DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: true, t3Tagged: false));
        Check("reversed roles: T3 (untagged) is stale, T2 (tagged) keeps the claim",
            SlotOf(reversedState, "3") is { Material: "", Color: "", Stale: true } &&
            SlotOf(reversedState, "2") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false });
        Check("reversed roles: disagreement names slot 4 as the stale one, slot 3 as tagged",
            reversedDisagreement is not null &&
            reversedDisagreement.Contains("slot 4 (no RFID tag)") &&
            reversedDisagreement.Contains("slot 3 (RFID-tagged)"),
            reversedDisagreement ?? "");

        Section("(f) correction write-through: FORCE=1 into the printer's own record (Refinement 1)");
        Check("record script without force is the legacy shape (no FORCE)",
            BuildScript(0, "PLA", "E2DEDBFF", false) ==
            "SET_PRINT_FILAMENT_CONFIG CONFIG_EXTRUDER=0 FILAMENT_TYPE=PLA FILAMENT_COLOR_RGBA=E2DEDBFF");
        Check("record script with force appends FORCE=1 (the Paxx UI shape)",
            BuildScript(2, "PLA", "DE4343FF", true) ==
            "SET_PRINT_FILAMENT_CONFIG CONFIG_EXTRUDER=2 FILAMENT_TYPE=PLA FILAMENT_COLOR_RGBA=DE4343FF FORCE=1");
        var writeAdapter = NewAdapter();
        var (wBadSlot, wBadSlotReason) = await writeAdapter.WriteToolheadCorrectionAsync(5,
            new ToolheadCorrection { Printer = "10.0.0.231", Slot = "5", Material = "PLA", Color = "Red" },
            CancellationToken.None);
        Check("correction write refuses a slot outside 0-3 (no network)",
            !wBadSlot && wBadSlotReason.Contains("no toolhead"), wBadSlotReason);
        var (wBadMaterial, wBadMaterialReason) = await writeAdapter.WriteToolheadCorrectionAsync(2,
            new ToolheadCorrection { Printer = "10.0.0.231", Slot = "2", Material = "", Color = "Red" },
            CancellationToken.None);
        Check("correction write refuses a blank material (no network)",
            !wBadMaterial, wBadMaterialReason);
        var (wBadColor, wBadColorReason) = await writeAdapter.WriteToolheadCorrectionAsync(2,
            new ToolheadCorrection { Printer = "10.0.0.231", Slot = "2", Material = "PLA", Color = "Dark Green" },
            CancellationToken.None);
        Check("correction write refuses a colour with no hex (never guessed)",
            !wBadColor && wBadColorReason.Contains("no hex"), wBadColorReason);
        var (wNull, wNullReason) = await writeAdapter.WriteToolheadCorrectionAsync(2, null!, CancellationToken.None);
        Check("correction write refuses a null correction (no network)",
            !wNull, wNullReason);
        using (var stub = new StubMoonraker())
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stubAdapter = new SnapmakerAdapter(new PrinterConfig
            {
                Name = "lava", Type = "snapmaker", Ip = "localhost", Port = stub.Port,
            });
            var (wOk, wReason) = await stubAdapter.WriteToolheadCorrectionAsync(2,
                new ToolheadCorrection { Printer = "10.0.0.231", Slot = "2", Material = "PLA", Color = "Red" },
                cts.Token);
            Check("correction write sends to stub Moonraker (2xx)",
                wOk, wReason);
            Check("correction write sends SET_PRINT_FILAMENT_CONFIG with FORCE=1",
                stub.Scripts.Count == 1 && stub.Scripts[0] ==
                "SET_PRINT_FILAMENT_CONFIG CONFIG_EXTRUDER=2 FILAMENT_TYPE=PLA FILAMENT_COLOR_RGBA=DE4343FF FORCE=1",
                stub.Scripts.Count > 0 ? stub.Scripts[0] : "(no script captured)");
            var (mOk, mReason) = await stubAdapter.SetFilamentRecordAsync(2, "PLA", "DE4343", cts.Token);
            Check("operator set_filament_record still sends (2xx)",
                mOk, mReason);
            Check("operator set_filament_record does NOT send FORCE=1 (unchanged behaviour)",
                stub.Scripts.Count == 2 && !stub.Scripts[1].Contains("FORCE"),
                stub.Scripts.Count > 1 ? stub.Scripts[1] : "(no second script)");
        }

        Section("(f2) write-through episodes: once per disagreement, never per poll");
        typeof(CorrectionWriteThrough).GetMethod("ResetForTest",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        var wtKey = CorrectionWriteThrough.PrinterKey("lava", "10.0.0.231");
        var wtCorr = new ToolheadCorrection { Printer = "10.0.0.231", Slot = "2", Material = "PLA", Color = "Red" };
        var wtCorrWhite = new ToolheadCorrection { Printer = "10.0.0.231", Slot = "2", Material = "PLA", Color = "White" };
        Check("printer key prefers the serial over the IP",
            wtKey == "serial:lava", wtKey);
        Check("printer key is empty with neither serial nor IP",
            CorrectionWriteThrough.PrinterKey("", "") == "");
        Check("raw white disagrees with a Red correction",
            CorrectionWriteThrough.Disagrees("PLA", "E2DEDB", wtCorr));
        Check("raw red agrees with a Red correction (hex resolves to the name)",
            !CorrectionWriteThrough.Disagrees("PLA", "DE4343", wtCorr));
        Check("raw white agrees with a White correction",
            !CorrectionWriteThrough.Disagrees("PLA", "E2DEDB", wtCorrWhite));
        Check("a blank raw side (stale slot) always disagrees",
            CorrectionWriteThrough.Disagrees("", "", wtCorr));
        Check("no correction means no disagreement",
            !CorrectionWriteThrough.Disagrees("PLA", "E2DEDB", null));
        Check("first disagreeing raw: write",
            CorrectionWriteThrough.ShouldWrite(wtKey, "2", "PLA", "E2DEDB", wtCorr));
        CorrectionWriteThrough.RecordWrite(wtKey, "2", "PLA", "E2DEDB");
        Check("same raw again: no write (once per episode)",
            !CorrectionWriteThrough.ShouldWrite(wtKey, "2", "PLA", "E2DEDB", wtCorr));
        Check("raw changes to a different disagreeing value: write again (new episode)",
            CorrectionWriteThrough.ShouldWrite(wtKey, "2", "PETG", "000000", wtCorr));
        CorrectionWriteThrough.RecordWrite(wtKey, "2", "PETG", "000000");
        Check("that raw again: no write",
            !CorrectionWriteThrough.ShouldWrite(wtKey, "2", "PETG", "000000", wtCorr));
        Check("raw becomes agreeing: no write, and the episode closes",
            !CorrectionWriteThrough.ShouldWrite(wtKey, "2", "PLA", "DE4343", wtCorr));
        Check("the old disagreeing raw after an agreeing interlude: write again (fresh episode)",
            CorrectionWriteThrough.ShouldWrite(wtKey, "2", "PLA", "E2DEDB", wtCorr));
        Check("a printer with no identity never writes",
            !CorrectionWriteThrough.ShouldWrite("", "2", "PLA", "E2DEDB", wtCorr));
        Check("no correction never writes",
            !CorrectionWriteThrough.ShouldWrite(wtKey, "2", "PLA", "E2DEDB", null));

        Section("(g) Refinement 2: a tagless slot NO other slot claims is left alone");
        var redUnclaimedPtc = PtcJson(
            new[] { "PETG", "PETG", "PLA", "PLA" },
            new[] { "NONE", "NONE", "NONE", "SnapSpeed" },
            new[] { "000000FF", "1B5E20FF", "FF0000FF", "E2DEDBFF" },
            new[] { true, true, true, true });
        var redUnclaimedFd = DetectJson(
            new[] { true, true, false, true },
            new[] { "PETG", "PETG", "PLA", "PLA" },
            new[] { "000000", "1B5E20", "FF0000", "E2DEDB" });
        var (unclaimedState, unclaimedDisagreement) = Parse(redUnclaimedPtc, redUnclaimedFd);
        Check("tagless red with no other claimant: no disagreement",
            unclaimedDisagreement is null, unclaimedDisagreement ?? "");
        Check("tagless red with no other claimant: T2 keeps PLA/FF0000, not stale",
            SlotOf(unclaimedState, "2") is { Material: "PLA", Color: "FF0000", Stale: false });

        Section("(h) Refinement 3: the report carries a fresh per-read timestamp");
        Check("AmsObservedUnix is set on the live parse",
            liveState.AmsObservedUnix > 0, $"observed: {liveState.AmsObservedUnix}");
        Check("AmsObservedUnix is the parse time (within 60 s of now)",
            Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - liveState.AmsObservedUnix) <= 60,
            $"observed: {liveState.AmsObservedUnix}, now: {DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");

        Section("(i) clear-on-unrefreshed-load (Marlena Dec 6 13:37)");
        string RedPtc(bool t2Exist) => PtcJson(
            new[] { "PETG", "PETG", "PLA", "PLA" },
            new[] { "NONE", "NONE", "NONE", "SnapSpeed" },
            new[] { "000000FF", "1B5E20FF", "FF0000FF", "E2DEDBFF" },
            new[] { true, true, t2Exist, true });
        string RedFd() => DetectJson(
            new[] { true, true, false, true },
            new[] { "PETG", "PETG", "PLA", "PLA" },
            new[] { "000000", "1B5E20", "FF0000", "E2DEDB" });
        Check("malformed print_task_config: no raw channels (rule does not run)",
            RawChannels("{}", RedFd()) is null);
        var allAbsentRaw = RawChannels(
            PtcJson(
                new[] { "PETG", "PETG", "PLA", "PLA" },
                new[] { "NONE", "NONE", "SnapSpeed", "SnapSpeed" },
                new[] { "000000FF", "1B5E20FF", "E2DEDBFF", "E2DEDBFF" },
                new[] { false, false, false, false }),
            RedFd());
        Check("well-formed reply with nothing loaded: raw channels empty, not null",
            allAbsentRaw is not null &&
            ((System.Collections.IEnumerable)allAbsentRaw).Cast<object>().Count() == 0);

        // (a) a load that produces no fresh read ends up cleared, not holding its previous value.
        var loadAdapter = NewAdapter();
        var loadPoll1 = Poll(loadAdapter, RedPtc(true), RedFd(), recheckRan: false);
        Check("(a) first poll never clears: T2 reports its red spool",
            SlotOf(loadPoll1, "2") is { Material: "PLA", Color: "FF0000", Stale: false });
        var loadPoll2 = Poll(loadAdapter, RedPtc(false), RedFd(), recheckRan: false);
        Check("(a) unload: T2 disappears from the slots",
            !loadPoll2.Slots.Any(s => s.Slot == "2"));
        var loadPoll3 = Poll(loadAdapter, RedPtc(true), RedFd(), recheckRan: false);
        Check("(a) reload with the same stored value, no tag: T2 cleared (material/color empty, stale)",
            SlotOf(loadPoll3, "2") is { Material: "", Color: "", Stale: true });
        Check("(a) reload with the same stored value: Detail names the clear",
            loadPoll3.Detail.Contains("slot 3: no tag read on load — stored value cleared, not kept"),
            loadPoll3.Detail);

        // (b) a previously-stale value is EMPTY after one unload/reload with no tag.
        // T3 changes spool on the reload (PETG black), so no duplicate fires — only the load rule can clear T2.
        var staleAdapter = NewAdapter();
        var stalePoll1 = Poll(staleAdapter, PtcJson(), DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true), recheckRan: false);
        Check("(b) live case: T2 stale on the first poll (duplicate)",
            SlotOf(stalePoll1, "2") is { Material: "", Color: "", Stale: true });
        var stalePoll2 = Poll(staleAdapter,
            PtcJson(
                new[] { "PETG", "PETG", "PLA", "PLA" },
                new[] { "NONE", "NONE", "SnapSpeed", "SnapSpeed" },
                new[] { "000000FF", "1B5E20FF", "E2DEDBFF", "E2DEDBFF" },
                new[] { true, true, false, true }),
            DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true), recheckRan: false);
        Check("(b) unload: T2 disappears from the slots",
            !stalePoll2.Slots.Any(s => s.Slot == "2"));
        var stalePoll3 = Poll(staleAdapter,
            PtcJson(
                new[] { "PETG", "PETG", "PLA", "PETG" },
                new[] { "NONE", "NONE", "SnapSpeed", "NONE" },
                new[] { "000000FF", "1B5E20FF", "E2DEDBFF", "000000FF" },
                new[] { true, true, true, true }),
            DetectJson(
                new[] { true, true, false, true },
                new[] { "PETG", "PETG", "PLA", "PETG" },
                new[] { "000000", "1B5E20", "E2DEDB", "000000" }),
            recheckRan: false);
        Check("(b) reload, no tag, same stored white, T3 now black: T2 EMPTY (no duplicate to blame)",
            SlotOf(stalePoll3, "2") is { Material: "", Color: "", Stale: true });
        Check("(b) reload: Detail names the load clear, not a duplicate",
            stalePoll3.Detail.Contains("slot 3: no tag read on load — stored value cleared, not kept"),
            stalePoll3.Detail);
        Check("(b) reload: T3 reports its new black spool, not stale",
            SlotOf(stalePoll3, "3") is { Material: "PETG", Color: "000000", Stale: false });

        // (c) a reload with a CHANGED value (fresh operator set) is accepted, not cleared.
        var freshAdapter = NewAdapter();
        _ = Poll(freshAdapter, RedPtc(true), RedFd(), recheckRan: false);
        _ = Poll(freshAdapter, RedPtc(false), RedFd(), recheckRan: false);
        var freshPoll3 = Poll(freshAdapter,
            PtcJson(
                new[] { "PETG", "PETG", "PLA", "PLA" },
                new[] { "NONE", "NONE", "NONE", "SnapSpeed" },
                new[] { "000000FF", "1B5E20FF", "00FF00FF", "E2DEDBFF" },
                new[] { true, true, true, true }),
            RedFd(), recheckRan: false);
        Check("(c) reload with a changed value: T2 reports the new green spool, not stale",
            SlotOf(freshPoll3, "2") is { Material: "PLA", Color: "00FF00", Stale: false });
        Check("(c) reload with a changed value: Detail names no clear",
            !freshPoll3.Detail.Contains("cleared, not kept"),
            freshPoll3.Detail);

        // (d) NEGATIVE: a tagged reload keeps its value; a steady-state tagless channel keeps reporting.
        var taggedAdapter = NewAdapter();
        var taggedFd = DetectJson(
            new[] { true, true, true, true },
            new[] { "PETG", "PETG", "PLA", "PLA" },
            new[] { "000000", "1B5E20", "FF0000", "E2DEDB" });
        var taggedPoll1 = Poll(taggedAdapter, RedPtc(true), taggedFd, recheckRan: false);
        Check("(d) tagged reload (1/3): T2 reports its tagged red spool",
            SlotOf(taggedPoll1, "2") is { Material: "PLA", Color: "FF0000", Stale: false });
        _ = Poll(taggedAdapter, RedPtc(false), taggedFd, recheckRan: false);
        var taggedPoll3 = Poll(taggedAdapter, RedPtc(true), taggedFd, recheckRan: false);
        Check("(d) tagged reload (3/3): same value, tagged — kept, not cleared",
            SlotOf(taggedPoll3, "2") is { Material: "PLA", Color: "FF0000", Stale: false });
        var steadyAdapter = NewAdapter();
        var steadyPoll1 = Poll(steadyAdapter, RedPtc(true), RedFd(), recheckRan: false);
        var steadyPoll2 = Poll(steadyAdapter, RedPtc(true), RedFd(), recheckRan: false);
        var steadyPoll3 = Poll(steadyAdapter, RedPtc(true), RedFd(), recheckRan: false);
        Check("(d) steady state, no load event: T2 keeps reporting red across ordinary polls",
            SlotOf(steadyPoll1, "2") is { Material: "PLA", Color: "FF0000", Stale: false } &&
            SlotOf(steadyPoll2, "2") is { Material: "PLA", Color: "FF0000", Stale: false } &&
            SlotOf(steadyPoll3, "2") is { Material: "PLA", Color: "FF0000", Stale: false });
        Check("(d) steady state: Detail names no clear on any poll",
            !steadyPoll1.Detail.Contains("cleared, not kept") &&
            !steadyPoll2.Detail.Contains("cleared, not kept") &&
            !steadyPoll3.Detail.Contains("cleared, not kept"));

        // (e) power-cycle recheck: the recheck's fresh read clears unrefreshed channels; tagged channels are never cleared.
        var bootAdapter = NewAdapter();
        var bootPoll1 = Poll(bootAdapter, PtcJson(), DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true), recheckRan: false);
        Check("(e) boot (1/3): T2 stale on the first poll (duplicate)",
            SlotOf(bootPoll1, "2") is { Material: "", Color: "", Stale: true });
        var bootPoll2 = Poll(bootAdapter, PtcJson(), DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true), recheckRan: true);
        Check("(e) recheck (2/3): power-cycle recheck names the stale clear",
            bootPoll2.Detail.Contains("slot 3: no tag read on power-cycle recheck — stored value cleared, not kept"),
            bootPoll2.Detail);
        Check("(e) recheck (2/3): T2 stays cleared",
            SlotOf(bootPoll2, "2") is { Material: "", Color: "", Stale: true });
        var bootPoll3 = Poll(bootAdapter, PtcJson(), DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true), recheckRan: false);
        Check("(e) recheck (3/3): the rule does not fire again on a steady poll (Detail is rebuilt per poll)",
            CountOccurrences(bootPoll3.Detail, "power-cycle recheck") == 0,
            bootPoll3.Detail);
        Check("(e) recheck (3/3): T2 stays cleared — by the duplicate detector, not a second recheck",
            SlotOf(bootPoll3, "2") is { Material: "", Color: "", Stale: true });
        var goodAdapter = NewAdapter();
        var goodPoll1 = Poll(goodAdapter, PtcJson(), DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: true, t3Tagged: true), recheckRan: false);
        Check("(e) good standing (1/2): both-tagged T2 reports white, not stale",
            SlotOf(goodPoll1, "2") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false });
        var goodPoll2 = Poll(goodAdapter, PtcJson(), DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: true, t3Tagged: true), recheckRan: true);
        Check("(e) good standing (2/2): a recheck never clears a tagged channel in good standing",
            SlotOf(goodPoll2, "2") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false } &&
            !goodPoll2.Detail.Contains("cleared, not kept"),
            goodPoll2.Detail);
        var bootChangedAdapter = NewAdapter();
        _ = Poll(bootChangedAdapter, PtcJson(), DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true), recheckRan: false);
        var bootChangedPoll2 = Poll(bootChangedAdapter, RedPtc(true), RedFd(), recheckRan: true);
        Check("(e) stale channel with a CHANGED value on boot: accepted (fresh operator set), not stale",
            SlotOf(bootChangedPoll2, "2") is { Material: "PLA", Color: "FF0000", Stale: false });

        Section("(j) power-cycle RFID recheck (Marlena Dec 6 13:47)");
        // (j-a) a recheck clears a NON-stale untagged channel — the composition change: the old
        // boot rule (already-stale only) would have left this red spool reporting.
        var recheckAdapter = NewAdapter();
        var recheckPoll1 = Poll(recheckAdapter, RedPtc(true), RedFd(), recheckRan: false);
        Check("(j-a) steady red tagless spool reports before the cycle",
            SlotOf(recheckPoll1, "2") is { Material: "PLA", Color: "FF0000", Stale: false });
        var recheckPoll2 = Poll(recheckAdapter, RedPtc(true), RedFd(), recheckRan: true);
        Check("(j-a) power-cycle recheck clears the unrefreshed red value (not stale before)",
            SlotOf(recheckPoll2, "2") is { Material: "", Color: "", Stale: true });
        Check("(j-a) power-cycle recheck names the clear in Detail",
            recheckPoll2.Detail.Contains("slot 3: no tag read on power-cycle recheck — stored value cleared, not kept"),
            recheckPoll2.Detail);
        // (j-b) a recheck with a valid tag refreshes to the tag.
        var tagRefreshAdapter = NewAdapter();
        _ = Poll(tagRefreshAdapter, RedPtc(true), RedFd(), recheckRan: false);
        var tagRefreshPoll2 = Poll(tagRefreshAdapter, PtcJson(),
            DetectJson(
                new[] { true, true, true, true },
                new[] { "PETG", "PETG", "PLA", "PLA" },
                new[] { "000000", "1B5E20", "E2DEDB", "E2DEDB" }),
            recheckRan: true);
        Check("(j-b) power-cycle recheck refreshes to the tag (white, tagged)",
            SlotOf(tagRefreshPoll2, "2") is { Material: "PLA SnapSpeed", Color: "E2DEDB", Stale: false });
        Check("(j-b) recheck with a tag: Detail names no clear",
            !tagRefreshPoll2.Detail.Contains("cleared, not kept"),
            tagRefreshPoll2.Detail);

        // (j-c)/(j-d): the trigger + idle gate + once-per-session, through the real
        // QueryFilamentAsync against a stub Moonraker serving the live fixture objects.
        using (var stub = new StubMoonraker())
        {
            stub.PtcJson = PtcJson();
            stub.FdJson = DetectJson(t0Tagged: true, t1Tagged: true, t2Tagged: false, t3Tagged: true);
            var stubAdapter = new SnapmakerAdapter(new PrinterConfig
            {
                Name = "lava", Type = "snapmaker", Ip = "localhost", Port = stub.Port,
            });
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            void SetOffline() =>
                typeof(SnapmakerAdapter).GetMethod("Offline", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(stubAdapter, new object?[] { "test offline" });
            void ExpireCache() =>
                typeof(SnapmakerAdapter).GetField("_filamentCacheAt", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(stubAdapter, DateTime.MinValue);
            int Updates() => stub.Scripts.Count(s => s.StartsWith("FILAMENT_DT_UPDATE", StringComparison.Ordinal));

            // (j-c) power cycle mid-print: NO recheck runs.
            SetOffline();
            var midPrintState = await stubAdapter.QueryFilamentAsync(cts.Token, "printing");
            Check("(j-c) mid-print reconnect: no FILAMENT_DT_UPDATE is sent",
                Updates() == 0, $"updates sent: {Updates()}");
            Check("(j-c) mid-print reconnect: no recheck sentence in Detail",
                !midPrintState.Detail.Contains("power-cycle recheck"),
                midPrintState.Detail);
            Check("(j-c) mid-print reconnect: the stale slot is still reported stale (duplicate detector, not the recheck)",
                midPrintState.Slots.Any(s => s.Slot == "2" && s is { Material: "", Color: "", Stale: true }));

            // (j-d) two power cycles in a row: the recheck runs once each time, not repeatedly.
            SetOffline();
            ExpireCache();
            var cycle1State = await stubAdapter.QueryFilamentAsync(cts.Token, "idle");
            Check("(j-d) first power cycle (idle): one FILAMENT_DT_UPDATE per loaded channel (4)",
                Updates() == 4, $"updates sent: {Updates()}");
            Check("(j-d) first power cycle: the recheck clears the stale value in Detail",
                cycle1State.Detail.Contains("power-cycle recheck"),
                cycle1State.Detail);
            Check("(j-d) first power cycle: CHANNEL is the 0-based tool index (CHANNEL=2 is T2)",
                stub.Scripts.Any(s => s == "FILAMENT_DT_UPDATE CHANNEL=2") &&
                stub.Scripts.Any(s => s == "FILAMENT_DT_UPDATE CHANNEL=0"),
                string.Join(" | ", stub.Scripts));
            ExpireCache();
            _ = await stubAdapter.QueryFilamentAsync(cts.Token, "idle");
            Check("(j-d) same session, fresh poll, no new offline: no second recheck",
                Updates() == 4, $"updates sent: {Updates()}");
            SetOffline();
            ExpireCache();
            _ = await stubAdapter.QueryFilamentAsync(cts.Token, "idle");
            Check("(j-d) second power cycle: the recheck runs once again (8 total)",
                Updates() == 8, $"updates sent: {Updates()}");
        }
    }
}
