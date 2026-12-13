// C3D Print Bridge — Bambu .gcode.3mf plate packager
// (2026.1117.1920-gcode3mf-package).
//
// THE BUG IT FIXES: a Bambu Studio CLI slice produces only plain
// plate_N.gcode (+ result.json). The bridge used to report that
// plain G-code to the dashboard, and at print time
// BambuAdapter.RepairPlateFileName just renamed it to
// ".gcode.3mf" — a plain G-code file wearing a 3MF name. A real
// .gcode.3mf is a ZIP carrying Metadata/project_settings.config
// (filament_map / physical_extruder_map), and
// BambuAdapter.ReadNozzleMapping opens the plate as a ZIP to read
// it. On plain G-code the ZIP open throws InvalidDataException
// ("End of Central Directory record could not be found"), the
// mapping comes back null, and StartPrint is REFUSED on the
// dual-nozzle X2D. Same failure for every bridge-sliced Bambu
// plate (Blink, Flexifier Bread, Ryobi Compact Router); farm
// success rate 11.5% (3 finished, 23 failed). A genuinely
// packaged plate printed fine on Nov 10, 2026.
//
// WHY PACKAGING HAPPENS AT PRINT TIME, NOT AT SLICE TIME: the
// dashboard's slice-report endpoint re-verifies the reported
// bytes with is_gcode_text and REJECTS anything that does not
// read as G-code (400 c3d_slice_not_gcode) — a packaged ZIP
// starts with PK magic, so reporting the ZIP as the slice would
// be refused and nothing would attach. The dashboard therefore
// keeps storing plain G-code slices (unchanged), and the bridge
// packages the file at dispatch, after download and before
// upload, in FarmPoller.TryStartFarmJobAsync. That also fixes
// every slice ALREADY stored on the dashboard, not just future
// ones. No dashboard change is needed, and no dashboard code
// was touched for this fix.
//
// WHAT A PACKAGED PLATE CONTAINS (copied from real Bambu Studio
// .gcode.3mf plates that printed on the X2D, e.g.
// Ryobi-Router-X2D-PETG.gcode.3mf, Nov 10, 2026 — the entry
// set and the wrapper files below are verbatim from those
// plates, not invented):
//   [Content_Types].xml, _rels/.rels,
//   Metadata/plate_1.gcode, Metadata/plate_1.gcode.md5,
//   Metadata/plate_1.json, Metadata/slice_info.config,
//   Metadata/project_settings.config
// All entry names use FORWARD slashes, written with
// ZipArchive.CreateEntry — Windows ZipFile.CreateFromDirectory
// stores backslashes (Metadata\project_settings.config), which
// the bridge's GetEntry("Metadata/project_settings.config")
// forward-slash lookup cannot find (proven on 3d1PC, Nov 17).
//
// INTERNAL NAMES ARE ALWAYS plate_1.*: the bridge's start path
// (BambuAdapter.StartPrintAsync) and ReadPlateMetadata both
// address "Metadata/plate_1.gcode" unconditionally, so the
// packaged plate normalizes its internal entries to plate_1
// whatever plate was sliced. The job's real plate number is
// kept in the file NAME and in slice_info.config's index.
// The thumbnail (Metadata/plate_1.png) is omitted: Bambu
// Studio writes no thumbnail into the G-code, and at dispatch
// time the slicer's output folder is long gone, so there is no
// honest thumbnail source. The printer prints fine without a
// preview image; the dashboard library entry keeps its own.
// The 3D model (3D/3dmodel.model) and Auxiliaries photos are
// likewise omitted — they are plater data, not print data.
//
// VALUES ARE DERIVED, NEVER INVENTED: filament_map and
// physical_extruder_map come from the G-code header
// ("; filament_map = 1,1,1,1", "; physical_extruder_map = 1,0")
// when present; the physical map falls back to the printer
// ([1,0] dual-nozzle X2D, [0] single-nozzle P2S — both verified
// against real Bambu Studio plates). printer_model comes from
// the header ("; printer_model = Bambu Lab X2D") or the
// printer's configured name. Times, weights and layer counts
// come from the header/footer lines Bambu Studio writes.
// Anything that cannot be derived is omitted, never guessed.

using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace C3DBridge;

/// <summary>Packages a plain Bambu G-code file into a real
/// .gcode.3mf plate ZIP. Pure file logic: no dashboard calls,
/// no printer calls, never throws (failures come back as
/// Error strings so the caller can hold the job honestly).
/// </summary>
public static class BambuPlatePackager
{
    /// <summary>Package the downloaded sliced file for a Bambu
    /// print. Returns (Ok, PackagedPath, AlreadyPackaged,
    /// Error). When the file is already a packaged plate,
    /// PackagedPath is null and AlreadyPackaged is true — the
    /// caller keeps using the original path. When packaging
    /// succeeds, PackagedPath is the plate to upload and start.
    /// When Ok is false, Error says why and nothing was
    /// written. Never throws.</summary>
    public static (bool Ok, string? PackagedPath, bool AlreadyPackaged, string? Error) PackageForPrint(
        string gcodePath, string outputPath, int plate, string printerName, bool dualNozzle,
        string? material, string? jobTitle)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gcodePath) || !File.Exists(gcodePath))
                return (false, null, false, "Sliced G-code file does not exist on the shop PC.");
            if (new FileInfo(gcodePath).Length < 100)
                return (false, null, false, "Sliced G-code file is empty or too small to be a real slice.");
            if (string.IsNullOrWhiteSpace(outputPath))
                return (false, null, false, "No output path for the packaged plate.");

            var sourcePath = gcodePath;
            string? extractedTemp = null;
            try
            {
                // Already a packaged plate? A real plate carries
                // both the plate G-code and the project settings.
                // Use it as-is — re-packaging a good plate would
                // only risk losing data.
                var (isZip, hasGcode, hasConfig) = InspectZip(gcodePath);
                if (isZip && hasGcode && hasConfig)
                    return (true, null, true, null);
                if (isZip && hasGcode && !hasConfig)
                {
                    // A ZIP with a plate G-code but no project
                    // settings: extract the G-code and package
                    // it properly instead of refusing.
                    extractedTemp = outputPath + ".extracted.gcode";
                    if (!TryExtractPlateGcode(gcodePath, extractedTemp))
                        return (false, null, false, "File is a ZIP with a plate G-code but no project settings, and the G-code could not be extracted.");
                    sourcePath = extractedTemp;
                }
                else if (isZip)
                {
                    // A ZIP with no plate G-code (e.g. a raw 3MF
                    // model): not a sliced plate. Refuse rather
                    // than package the wrong thing.
                    return (false, null, false, "File is a ZIP archive, not sliced G-code — it carries no plate G-code to package.");
                }

                var header = ParseGcodeHeader(sourcePath);
                var filamentCount = Math.Max(1, header.Colours.Count);
                var filamentMap = BuildFilamentMap(header, filamentCount);
                var physicalMap = BuildPhysicalMap(header, dualNozzle);
                var printerModel = ResolvePrinterModel(header, printerName);
                var firstExtruder = filamentMap[0] - 1;

                var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                using (var outStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(outStream, ZipArchiveMode.Create))
                {
                    AddText(zip, "[Content_Types].xml", ContentTypesXml, CompressionLevel.NoCompression);
                    AddText(zip, "Metadata/plate_1.json", BuildPlateJson(firstExtruder), CompressionLevel.NoCompression);
                    AddText(zip, "Metadata/project_settings.config",
                        BuildProjectSettings(filamentMap, physicalMap, printerModel), CompressionLevel.NoCompression);
                    var md5 = ComputeMd5Hex(sourcePath);
                    AddText(zip, "Metadata/plate_1.gcode.md5", md5, CompressionLevel.NoCompression);
                    AddFile(zip, "Metadata/plate_1.gcode", sourcePath, CompressionLevel.Optimal);
                    AddText(zip, "Metadata/slice_info.config",
                        BuildSliceInfo(plate, header, filamentMap, printerModel, dualNozzle, material, jobTitle),
                        CompressionLevel.NoCompression);
                    AddText(zip, "_rels/.rels", EmptyRelsXml, CompressionLevel.NoCompression);
                }
                return (true, outputPath, false, null);
            }
            finally
            {
                if (extractedTemp is not null)
                {
                    try { if (File.Exists(extractedTemp)) File.Delete(extractedTemp); } catch { /* best effort */ }
                }
            }
        }
        catch (Exception ex)
        {
            return (false, null, false, $"Packaging failed: {ex.Message}");
        }
    }

    // -- ZIP inspection -------------------------------------------------

    /// <summary>FARM REWRITE (2026.1117.2136, B2/B4): is this
    /// file a REAL .gcode.3mf plate — a ZIP carrying
    /// Metadata/plate_1.gcode AND Metadata/project_settings.config
    /// with readable filament_map + physical_extruder_map? A
    /// plain G-code file renamed to .gcode.3mf fails here
    /// (that was the Blink failure). Pure file logic, never
    /// throws; Error names the first failing check. Used by
    /// the pre-send verifier (B2) and by the slice poller's
    /// Bambu Studio --export-3mf validation (B4).</summary>
    public static bool IsValidPlate(string path, out string? error)
    {
        error = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                error = "Plate file does not exist.";
                return false;
            }
            using var fs = File.OpenRead(path);
            var magic = new byte[2];
            if (fs.Read(magic, 0, 2) < 2 || magic[0] != (byte)'P' || magic[1] != (byte)'K')
            {
                error = "File is not a ZIP archive (no PK magic) — it is plain G-code wearing a .gcode.3mf name, not a packaged plate.";
                return false;
            }
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            if (zip.GetEntry("Metadata/plate_1.gcode") is null)
            {
                error = "ZIP archive carries no Metadata/plate_1.gcode — not a sliced plate.";
                return false;
            }
            var configEntry = zip.GetEntry("Metadata/project_settings.config");
            if (configEntry is null)
            {
                error = "Plate carries no Metadata/project_settings.config — the nozzle mapping cannot be read.";
                return false;
            }
            var (filamentMap, physicalMap, mapError) = ReadPlateMaps(configEntry);
            if (mapError is not null)
            {
                error = mapError;
                return false;
            }
            if (filamentMap.Length == 0 || physicalMap.Length == 0)
            {
                error = "project_settings.config carries an empty filament_map or physical_extruder_map.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"Plate could not be read as a ZIP archive ({ex.GetType().Name}: {ex.Message}).";
            return false;
        }
    }

    /// <summary>FARM REWRITE (2026.1117.2136, B2): read the
    /// filament_map + physical_extruder_map out of a plate's
    /// project_settings.config entry. Returns (maps, error);
    /// Error is non-null when the config is missing, malformed,
    /// or carries an unreadable map. Accepts Bambu's string
    /// arrays (["1","1"]) and plain int arrays alike.</summary>
    public static (int[] FilamentMap, int[] PhysicalMap, string? Error) TryReadPlateMaps(string platePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(platePath) || !File.Exists(platePath))
                return (Array.Empty<int>(), Array.Empty<int>(), "Plate file does not exist.");
            using var zip = ZipFile.OpenRead(platePath);
            var configEntry = zip.GetEntry("Metadata/project_settings.config")
                ?? zip.GetEntry("project_settings.config");
            if (configEntry is null)
                return (Array.Empty<int>(), Array.Empty<int>(), "Plate carries no project_settings.config — the nozzle mapping cannot be read.");
            return ReadPlateMaps(configEntry);
        }
        catch (Exception ex)
        {
            return (Array.Empty<int>(), Array.Empty<int>(), $"Plate config could not be read ({ex.GetType().Name}: {ex.Message}).");
        }
    }

    /// <summary>BAMBU PLATE REMAP (2026.1129.1778-remap-before-
    /// verify): used filament positions from a plate's
    /// Metadata/plate_1.json filament_ids — the same read as
    /// the pre-send verifier (distinct, >= 0). Empty when the
    /// plate cannot be read or carries no ids (the caller
    /// then falls back to the tool route, never a guess).
    /// Never throws.</summary>
    public static int[] TryReadUsedPositions(string platePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(platePath) || !File.Exists(platePath))
                return Array.Empty<int>();
            using var zip = ZipFile.OpenRead(platePath);
            return PreSendVerifier.ReadUsedPositions(zip);
        }
        catch
        {
            return Array.Empty<int>();
        }
    }

    /// <summary>Read a plate's slice totals from
    /// Metadata/slice_info.config — the slicer's own
    /// "weight" (grams) and "prediction" (seconds) metadata
    /// (2026.1119.0710-resume-filament, CONTRACT.md §C.1).
    /// Works on freshly packaged AND already-packaged plates
    /// (the ZIP is opened read-only). Never throws: a
    /// missing/unreadable entry or an unparsable value
    /// leaves that total null, and a non-ZIP file returns
    /// (null, null). The values are slicer estimates, never
    /// measured use.</summary>
    public static (double? WeightGrams, double? Minutes) TryReadPlateTotals(string platePath)
    {
        try
        {
            if (!File.Exists(platePath))
                return (null, null);
            using var zip = ZipFile.OpenRead(platePath);
            var entry = zip.GetEntry("Metadata/slice_info.config")
                ?? zip.GetEntry("slice_info.config");
            if (entry is null)
                return (null, null);
            using var reader = new StreamReader(entry.Open());
            var doc = XDocument.Parse(reader.ReadToEnd());
            double? weight = null, minutes = null;
            foreach (var el in doc.Descendants("metadata"))
            {
                var key = el.Attribute("key")?.Value;
                var value = el.Attribute("value")?.Value;
                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                    continue;
                if (key == "weight" && weight is null &&
                    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var w))
                    weight = w;
                else if (key == "prediction" && minutes is null &&
                    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
                    minutes = s / 60.0;
            }
            return (weight, minutes);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>BAMBU PLATE REMAP (2026.1129.1778-remap-before-
    /// verify): one remap outcome. Ok + RemappedPath is a
    /// verified remapped plate at a TEMP path (never the
    /// stored slice); AlreadyCorrect means the plate already
    /// declares the main nozzle (no file written, not a
    /// failure); otherwise Error says why and nothing was
    /// written. RemappedDecl is the re-parse of the remapped
    /// plate's G-code, for the caller's file_parsed report.
    /// Detail is the log line on success.</summary>
    public sealed record PlateRemapResult(bool Ok, string? RemappedPath, bool AlreadyCorrect,
        string? Error, string Detail, GcodeDeclaration? RemappedDecl);

    /// <summary>BAMBU PLATE REMAP (2026.1129.1778-remap-before-
    /// verify): remap an aux-sliced Bambu plate onto the MAIN
    /// nozzle (tool T0 / logical extruder 1) and repackage it
    /// into a valid plate at `outputPath` (a TEMP file —
    /// never the stored slice; the caller deletes it after
    /// the send). The AMS feeds the main nozzle only, so the
    /// target is always T0; a plate with no live head for the
    /// job's material+color never reaches this method (the
    /// caller proves the live head first) and is never
    /// remapped onto the aux nozzle.
    ///
    /// Everything the plate records about its nozzle is
    /// rewritten consistently, or the remap refuses:
    /// (1) the embedded G-code — bare T commands old→T0 and
    /// the header filament_map entries at the USED positions
    /// set to 1 (GcodeToolRemap.RemapBambuPlateGcodeAsync);
    /// (2) project_settings.config filament_map, same entries
    /// set to "1" (StartPrint derives nozzle_mapping from
    /// this — leaving it would send the print to the aux
    /// nozzle even with remapped G-code);
    /// (3) Metadata/plate_1.gcode.md5, recomputed over the
    /// remapped G-code (the printer validates it);
    /// (4) plate_1.json first_extruder, when it names the old
    /// tool; (5) slice_info.config filament_maps, same
    /// entries set to 1; (6) filament_sequence.json
    /// nozzle_sequence entries naming the old tool. The
    /// per-entry rewrites in (4)–(6) are best-effort
    /// metadata: an entry that does not parse is left
    /// byte-identical and never fails the remap. Every other
    /// ZIP entry is copied byte-for-byte, in order.
    ///
    /// The result is VERIFIED before it is returned: the new
    /// plate must pass IsValidPlate, its config maps must
    /// read the used positions onto logical 1, and its
    /// embedded G-code must re-parse to the single tool T0
    /// with a matching md5. Anything else deletes the output
    /// and returns Error. Never throws.</summary>
    public static async Task<PlateRemapResult> TryRemapPlateToMainNozzleAsync(
        string platePath, string outputPath, string? jobMaterial, string? jobColor,
        double? liveNozzleMm, CancellationToken ct)
    {
        string? extractedGcode = null;
        string? remappedGcode = null;
        string? verifyGcode = null;
        try
        {
            if (string.IsNullOrWhiteSpace(platePath) || !File.Exists(platePath))
                return new PlateRemapResult(false, null, false, "Plate file does not exist on the shop PC.", "", null);
            if (string.IsNullOrWhiteSpace(outputPath))
                return new PlateRemapResult(false, null, false, "No output path for the remapped plate.", "", null);
            if (string.Equals(Path.GetFullPath(platePath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                return new PlateRemapResult(false, null, false, "Remapped plate output path must differ from the source plate (the stored slice is never overwritten).", "", null);

            int[] usedPositions;
            int[] configMap, physicalMap;
            string? configText;
            using (var zip = ZipFile.OpenRead(platePath))
            {
                var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
                if (gcodeEntry is null)
                    return new PlateRemapResult(false, null, false, "Plate ZIP carries no Metadata/plate_1.gcode — not a sliced plate.", "", null);
                var configEntry = zip.GetEntry("Metadata/project_settings.config")
                    ?? zip.GetEntry("project_settings.config");
                if (configEntry is null)
                    return new PlateRemapResult(false, null, false, "Plate carries no project_settings.config — the nozzle mapping cannot be read.", "", null);
                var (fMap, pMap, mapError) = ReadPlateMaps(configEntry);
                if (mapError is not null)
                    return new PlateRemapResult(false, null, false, mapError, "", null);
                if (fMap.Length == 0 || pMap.Length == 0)
                    return new PlateRemapResult(false, null, false, "project_settings.config carries an empty filament_map or physical_extruder_map.", "", null);
                configMap = fMap;
                physicalMap = pMap;
                using (var reader = new StreamReader(configEntry.Open()))
                    configText = await reader.ReadToEndAsync(ct);
                usedPositions = PreSendVerifier.ReadUsedPositions(zip);
                extractedGcode = outputPath + ".gcode";
                gcodeEntry.ExtractToFile(extractedGcode, overwrite: true);
            }

            var decl = await GcodeFileParser.ParseAsync(extractedGcode, ct);
            if (!GcodeToolRemap.TryPlanBambuPlate(decl, usedPositions, decl.FilamentMap,
                    configMap, physicalMap, jobMaterial, jobColor, liveNozzleMm,
                    out var mapping, out var planReason))
            {
                if (string.Equals(planReason, GcodeToolRemap.AlreadyCorrectReason, StringComparison.Ordinal))
                    return new PlateRemapResult(true, null, true, null, "Plate already declares the main nozzle; no remap needed.", decl);
                return new PlateRemapResult(false, null, false, planReason, "", null);
            }
            var oldTool = mapping.Keys.First();
            remappedGcode = outputPath + ".remapped.gcode";
            var rewritten = await GcodeToolRemap.RemapBambuPlateGcodeAsync(extractedGcode, remappedGcode,
                mapping, usedPositions, GcodeToolRemap.BambuMainLogical, ct);
            if (rewritten == 0)
                return new PlateRemapResult(false, null, false,
                    GcodeToolRemap.RefusalPrefix + "remap rewrote nothing in the plate G-code.", "", null);
            if (!await GcodeToolRemap.VerifyRemappedAsync(remappedGcode, GcodeToolRemap.BambuMainTool, ct))
                return new PlateRemapResult(false, null, false,
                    GcodeToolRemap.RefusalPrefix + "remapped plate G-code does not verify as the single tool T0.", "", null);
            var remappedDecl = await GcodeFileParser.ParseAsync(remappedGcode, ct);
            if (!remappedDecl.ParseOk)
                return new PlateRemapResult(false, null, false,
                    GcodeToolRemap.RefusalPrefix + "remapped plate G-code could not be re-parsed.", "", null);

            var newConfigText = RewriteConfigFilamentMap(configText, usedPositions, GcodeToolRemap.BambuMainLogical);
            if (newConfigText is null)
                return new PlateRemapResult(false, null, false,
                    GcodeToolRemap.RefusalPrefix + "project_settings.config filament_map could not be rewritten.", "", null);
            var newMd5 = ComputeMd5Hex(remappedGcode);

            var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmpOutput = outputPath + ".tmp";
            try
            {
                using (var source = ZipFile.OpenRead(platePath))
                using (var outStream = new FileStream(tmpOutput, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(outStream, ZipArchiveMode.Create))
                {
                    var md5Written = false;
                    foreach (var entry in source.Entries)
                    {
                        var name = entry.FullName;
                        if (string.Equals(name, "Metadata/plate_1.gcode", StringComparison.OrdinalIgnoreCase))
                        {
                            AddFile(zip, name, remappedGcode, CompressionLevel.Optimal);
                        }
                        else if (string.Equals(name, "Metadata/plate_1.gcode.md5", StringComparison.OrdinalIgnoreCase))
                        {
                            AddText(zip, name, newMd5, CompressionLevel.NoCompression);
                            md5Written = true;
                        }
                        else if (string.Equals(name, "Metadata/project_settings.config", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, "project_settings.config", StringComparison.OrdinalIgnoreCase))
                        {
                            AddText(zip, name, newConfigText, CompressionLevel.NoCompression);
                        }
                        else if (string.Equals(name, "Metadata/plate_1.json", StringComparison.OrdinalIgnoreCase))
                        {
                            AddText(zip, name, RewritePlateJsonFirstExtruder(ReadEntryText(entry), oldTool, GcodeToolRemap.BambuMainTool), CompressionLevel.NoCompression);
                        }
                        else if (string.Equals(name, "Metadata/slice_info.config", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, "slice_info.config", StringComparison.OrdinalIgnoreCase))
                        {
                            AddText(zip, name, RewriteSliceInfoFilamentMaps(ReadEntryText(entry), usedPositions, GcodeToolRemap.BambuMainLogical), CompressionLevel.NoCompression);
                        }
                        else if (string.Equals(name, "Metadata/filament_sequence.json", StringComparison.OrdinalIgnoreCase))
                        {
                            AddText(zip, name, RewriteFilamentSequenceNozzles(ReadEntryText(entry), oldTool, GcodeToolRemap.BambuMainTool), CompressionLevel.NoCompression);
                        }
                        else
                        {
                            var copy = zip.CreateEntry(name, CompressionLevel.Optimal);
                            using var dest = copy.Open();
                            using var src = entry.Open();
                            await src.CopyToAsync(dest, ct);
                        }
                    }
                    if (!md5Written)
                        AddText(zip, "Metadata/plate_1.gcode.md5", newMd5, CompressionLevel.NoCompression);
                }
                File.Move(tmpOutput, outputPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpOutput)) File.Delete(tmpOutput); } catch { /* best effort */ }
            }

            // VERIFY THE ARTIFACT: a valid plate, the used
            // positions on logical 1, the embedded G-code
            // re-parsing to the single tool T0, and the md5
            // entry matching the bytes in the ZIP. Anything
            // else deletes the output and refuses.
            if (!IsValidPlate(outputPath, out var validError))
            {
                Cleanup(outputPath);
                return new PlateRemapResult(false, null, false, GcodeToolRemap.RefusalPrefix + $"remapped plate failed validation ({validError})", "", null);
            }
            var (newFMap, _, newMapError) = TryReadPlateMaps(outputPath);
            if (newMapError is not null || usedPositions.Any(p => p < 0 || p >= newFMap.Length || newFMap[p] != GcodeToolRemap.BambuMainLogical))
            {
                Cleanup(outputPath);
                return new PlateRemapResult(false, null, false,
                    GcodeToolRemap.RefusalPrefix + "remapped plate config does not read the used positions onto nozzle 1 (main).", "", null);
            }
            verifyGcode = outputPath + ".verify.gcode";
            string? zipMd5;
            using (var zip = ZipFile.OpenRead(outputPath))
            {
                var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
                if (gcodeEntry is null)
                {
                    Cleanup(outputPath);
                    return new PlateRemapResult(false, null, false,
                        GcodeToolRemap.RefusalPrefix + "remapped plate carries no Metadata/plate_1.gcode.", "", null);
                }
                gcodeEntry.ExtractToFile(verifyGcode, overwrite: true);
                var md5Entry = zip.GetEntry("Metadata/plate_1.gcode.md5");
                zipMd5 = md5Entry is null ? null : ReadEntryText(md5Entry).Trim();
            }
            if (!string.Equals(zipMd5, newMd5, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ComputeMd5Hex(verifyGcode), newMd5, StringComparison.OrdinalIgnoreCase) ||
                !await GcodeToolRemap.VerifyRemappedAsync(verifyGcode, GcodeToolRemap.BambuMainTool, ct))
            {
                Cleanup(outputPath);
                return new PlateRemapResult(false, null, false,
                    GcodeToolRemap.RefusalPrefix + "remapped plate did not verify on re-read (G-code tool or md5 mismatch).", "", null);
            }
            var detail = $"Remapped plate T{oldTool}->T{GcodeToolRemap.BambuMainTool} at dispatch (used positions [{string.Join(",", usedPositions)}] now on nozzle 1/main, {rewritten} G-code lines rewritten); no new slice stored.";
            return new PlateRemapResult(true, outputPath, false, null, detail, remappedDecl);
        }
        catch (Exception ex)
        {
            try { if (!string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath)) File.Delete(outputPath); } catch { /* best effort */ }
            return new PlateRemapResult(false, null, false, $"Plate remap failed: {ex.Message}", "", null);
        }
        finally
        {
            foreach (var tmp in new[] { extractedGcode, remappedGcode, verifyGcode })
            {
                try { if (tmp is not null && File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>SLICE CONFIG COMPLETE (2026.1129.1779-slice-
    /// config-complete): one config-normalization outcome. Ok
    /// + NormalizedPath is a plate at a TEMP path (never the
    /// stored slice) whose project_settings.config is complete;
    /// AlreadyComplete means the plate's config is already
    /// complete (no file written, not a failure); otherwise
    /// Error says why and nothing was written. Detail is the
    /// log line on success. Never throws.</summary>
    public sealed record PlateConfigNormalization(bool Ok, string? NormalizedPath, bool AlreadyComplete,
        string? Error, string Detail);

    /// <summary>SLICE CONFIG COMPLETE (2026.1129.1779-slice-
    /// config-complete): make a plate's project_settings.config
    /// COMPLETE — present, JSON, filament_map covering the
    /// full project filament count, physical_extruder_map with
    /// &gt;= 2 entries for a dual-nozzle printer — derived from
    /// the plate's own embedded G-code header (the
    /// authoritative source), with the SAME derivation
    /// PackageForPrint already uses for plain G-code
    /// (BuildFilamentMap pads with the first value,
    /// BuildPhysicalMap falls back to [1,0] for a dual-nozzle
    /// printer). THE ONE SHARED ROUTINE: the slice service
    /// (SliceEngine) and dispatch (FarmPoller) both call this
    /// — never a second copy that can drift.
    ///
    /// THE BUG (Nov 29, 2026, 22:08 EST): the X2D Echo Spot
    /// job farm_1795995520_8376 (plate1.gcode-245.3mf, a
    /// 5-filament project) was remapped to the main nozzle and
    /// PASSED pre-send verification, then FAILED at StartPrint:
    /// ReadNozzleMapping returned null because the CLI export's
    /// config filament_map (4 entries) is SHORTER than the
    /// project filament count (5). The verifier only checks
    /// USED positions, so it passed while StartPrint — which
    /// validates every position 0..filamentCount-1 — refused.
    /// PackageForPrint returns an already-packaged plate as-is,
    /// so nothing ever completed the config. This routine is
    /// the fix: an already-packaged plate with a short/broken
    /// config is re-packaged from its own header, so the
    /// ALREADY-STORED plate works on retry without a re-slice.
    ///
    /// What is rewritten: ONLY project_settings.config
    /// (filament_map + physical_extruder_map, every other key
    /// preserved) and, when present with the wrong length,
    /// slice_info.config's filament_maps value (the verifier's
    /// check (3) compares its length to the filament count).
    /// The embedded G-code is copied byte-for-byte, so the
    /// plate_1.gcode.md5 entry stays valid. dualNozzle null
    /// derives the printer kind from the plate's own
    /// printer_model (X2D/H2D = dual; unknown = dual, the
    /// strict reading — a single-nozzle plate normalized as
    /// dual still verifies, while a dual plate misread as
    /// single would fail at StartPrint).
    ///
    /// CONVINCE MODE (2026.1129.1779, Marlena Nov 29): the
    /// config written here reflects the AUTO mapping — what
    /// the slicer actually chose based on the colors loaded
    /// — never a forced head. The maps come from the plate's
    /// own header (the slicer's choice); padding only extends
    /// a short header map at UNUSED positions with its first
    /// value, and the used positions always keep the slicer's
    /// choice. When the header carries no map at all and the
    /// config carries none either, this routine FAILS rather
    /// than defaulting to the main nozzle — inventing a head
    /// is not a repair. The dispatch remap (main nozzle
    /// only) is what guarantees the model goes to the fed
    /// head; that is separate from the slice-time auto
    /// mapping and never feeds back into this config.
    ///
    /// FAIL CLOSED: when no usable map can be derived (no
    /// header map AND no usable config map) the routine
    /// returns Error and writes nothing — the caller's
    /// downstream gates (remap, verifier, StartPrint) still
    /// refuse the plate, never a guessed nozzle. A header map
    /// that is itself shorter than the colour count is NOT
    /// repaired here: the config is still completed from it
    /// (same padding rule), but the verifier reads the header
    /// itself and holds the plate — the plate's own records
    /// disagree, and only a re-slice fixes that.</summary>
    public static PlateConfigNormalization TryNormalizePlateConfig(
        string platePath, string outputPath, bool? dualNozzle)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(platePath) || !File.Exists(platePath))
                return new PlateConfigNormalization(false, null, false, "Plate file does not exist on the shop PC.", "");
            if (string.IsNullOrWhiteSpace(outputPath))
                return new PlateConfigNormalization(false, null, false, "No output path for the normalized plate.", "");
            if (string.Equals(Path.GetFullPath(platePath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                return new PlateConfigNormalization(false, null, false, "Normalized plate output path must differ from the source plate (the stored slice is never overwritten).", "");

            GcodeHeader header;
            int[] usedPositions;
            string? configText = null;
            string? configEntryName = null;
            int[] configMap = Array.Empty<int>();
            int[] configPhys = Array.Empty<int>();
            var configUsable = false;
            string? sliceInfoText = null;
            string? sliceInfoEntryName = null;
            using (var zip = ZipFile.OpenRead(platePath))
            {
                var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
                if (gcodeEntry is null)
                    return new PlateConfigNormalization(false, null, false, "Plate ZIP carries no Metadata/plate_1.gcode — not a sliced plate.", "");
                using (var gcodeStream = gcodeEntry.Open())
                    header = ParseGcodeHeader(gcodeStream);
                usedPositions = PreSendVerifier.ReadUsedPositions(zip);
                var configEntry = zip.GetEntry("Metadata/project_settings.config")
                    ?? zip.GetEntry("project_settings.config");
                if (configEntry is not null)
                {
                    configEntryName = configEntry.FullName;
                    using (var reader = new StreamReader(configEntry.Open()))
                        configText = reader.ReadToEnd();
                    var (fMap, pMap, mapError) = ReadPlateMaps(configEntry);
                    if (mapError is null)
                    {
                        configMap = fMap;
                        configPhys = pMap;
                        configUsable = true;
                    }
                }
                var sliceEntry = zip.GetEntry("Metadata/slice_info.config")
                    ?? zip.GetEntry("slice_info.config");
                if (sliceEntry is not null)
                {
                    sliceInfoEntryName = sliceEntry.FullName;
                    using (var reader = new StreamReader(sliceEntry.Open()))
                        sliceInfoText = reader.ReadToEnd();
                }
            }

            // The filament count is the SAME derivation
            // StartPrint uses (BambuAdapter.ReadPlateMetadata):
            // the G-code header's filament_colour count, at
            // least the highest used position + 1. The config's
            // own length is never the count — a short config is
            // the bug being fixed.
            var filamentCount = Math.Max(Math.Max(header.Colours.Count,
                usedPositions.Length == 0 ? 0 : usedPositions.Max() + 1), 1);
            var dual = dualNozzle ?? IsDualNozzleModel(
                string.IsNullOrWhiteSpace(header.PrinterModel) ? ConfigPrinterModel(configText) : header.PrinterModel);

            // Complete maps, derived from the header first.
            var (completeMap, completePhys, deriveError) = DeriveCompleteMaps(
                header, configMap, configPhys, configUsable, filamentCount, dual);
            if (deriveError is not null)
                return new PlateConfigNormalization(false, null, false, deriveError, "");

            // Already complete? The config parses, its
            // filament_map is EXACTLY the filament count (a
            // longer map fails the verifier's check (3) when
            // slice_info is absent), every entry is a nozzle
            // on this printer, the physical map covers the
            // nozzles, and slice_info — when it carries a
            // filament_maps value — agrees on the count.
            var sliceMapsCount = SliceInfoFilamentMapsCount(sliceInfoText);
            if (configUsable
                && configMap.Length == filamentCount
                && configMap.All(n => n >= 1 && n <= 2)
                && configPhys.Length >= (dual ? 2 : 1)
                && configPhys.All(n => n >= 0 && n <= 1)
                && (sliceMapsCount == 0 || sliceMapsCount == filamentCount))
                return new PlateConfigNormalization(true, null, true, null,
                    $"Plate config already complete (filament_map [{string.Join(",", configMap)}], physical_extruder_map [{string.Join(",", configPhys)}]); no rewrite needed.");

            var printerModel = ResolvePrinterModel(header, ConfigPrinterModel(configText) ?? "");
            string newConfigText;
            if (configText is not null && RewriteConfigMaps(configText, completeMap, completePhys) is { } rewritten)
            {
                newConfigText = rewritten;
            }
            else
            {
                // Missing or unparseable config: rebuild it from
                // the header (the packager's own config writer).
                newConfigText = BuildProjectSettings(completeMap, completePhys, printerModel);
                configEntryName = "Metadata/project_settings.config";
            }
            var newSliceInfoText = sliceInfoText is not null && sliceMapsCount > 0 && sliceMapsCount != filamentCount
                ? RewriteSliceInfoFilamentMapsFull(sliceInfoText, completeMap)
                : sliceInfoText;

            var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmpOutput = outputPath + ".tmp";
            try
            {
                using (var source = ZipFile.OpenRead(platePath))
                using (var outStream = new FileStream(tmpOutput, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var zip = new ZipArchive(outStream, ZipArchiveMode.Create))
                {
                    var configWritten = false;
                    var sliceWritten = false;
                    foreach (var entry in source.Entries)
                    {
                        var name = entry.FullName;
                        if (string.Equals(name, "Metadata/project_settings.config", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, "project_settings.config", StringComparison.OrdinalIgnoreCase))
                        {
                            AddText(zip, name, newConfigText, CompressionLevel.NoCompression);
                            configWritten = true;
                        }
                        else if (newSliceInfoText is not null && !ReferenceEquals(newSliceInfoText, sliceInfoText) &&
                            (string.Equals(name, "Metadata/slice_info.config", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(name, "slice_info.config", StringComparison.OrdinalIgnoreCase)))
                        {
                            AddText(zip, name, newSliceInfoText, CompressionLevel.NoCompression);
                            sliceWritten = true;
                        }
                        else
                        {
                            var copy = zip.CreateEntry(name, CompressionLevel.Optimal);
                            using var dest = copy.Open();
                            using var src = entry.Open();
                            src.CopyTo(dest);
                        }
                    }
                    if (!configWritten)
                        AddText(zip, configEntryName ?? "Metadata/project_settings.config", newConfigText, CompressionLevel.NoCompression);
                    if (newSliceInfoText is not null && !ReferenceEquals(newSliceInfoText, sliceInfoText) && !sliceWritten && sliceInfoEntryName is not null)
                        AddText(zip, sliceInfoEntryName, newSliceInfoText, CompressionLevel.NoCompression);
                }
                File.Move(tmpOutput, outputPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpOutput)) File.Delete(tmpOutput); } catch { /* best effort */ }
            }

            // VERIFY THE ARTIFACT: a valid plate whose config
            // reads exactly the complete maps. Anything else
            // deletes the output and refuses.
            if (!IsValidPlate(outputPath, out var validError))
            {
                Cleanup(outputPath);
                return new PlateConfigNormalization(false, null, false,
                    $"Normalized plate failed validation ({validError})", "");
            }
            var (outMap, outPhys, outMapError) = TryReadPlateMaps(outputPath);
            if (outMapError is not null || !outMap.SequenceEqual(completeMap) ||
                !outPhys.SequenceEqual(completePhys))
            {
                Cleanup(outputPath);
                return new PlateConfigNormalization(false, null, false,
                    "Normalized plate config does not read back the complete maps.", "");
            }
            var detail = $"filament_map [{string.Join(",", configMap)}] ({configMap.Length} entries{(configUsable ? "" : " — config was missing/unreadable")}) -> [{string.Join(",", completeMap)}] for a {filamentCount}-filament project, " +
                $"physical_extruder_map [{string.Join(",", completePhys)}]; G-code untouched (md5 unchanged).";
            return new PlateConfigNormalization(true, outputPath, false, null, detail);
        }
        catch (Exception ex)
        {
            try { if (!string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath)) File.Delete(outputPath); } catch { /* best effort */ }
            return new PlateConfigNormalization(false, null, false, $"Plate config normalization failed: {ex.Message}", "");
        }
    }

    /// <summary>Derive the complete maps for a plate from its
    /// G-code header first (the authoritative source), falling
    /// back to the config's own valid entries only when the
    /// header carries no map at all, and to the printer
    /// fallback ([1,0] dual / [0] single) for the physical
    /// map. The filament map is padded to the filament count
    /// with its first value — the same rule BuildFilamentMap
    /// uses for plain G-code packaging. Returns Error (never
    /// a guessed map) when neither source carries a usable
    /// filament map.</summary>
    private static (List<int> FilamentMap, List<int> PhysicalMap, string? Error) DeriveCompleteMaps(
        GcodeHeader header, int[] configMap, int[] configPhys, bool configUsable,
        int filamentCount, bool dualNozzle)
    {
        List<int> filamentMap;
        if (header.FilamentMap.Count > 0)
        {
            filamentMap = BuildFilamentMap(header, filamentCount);
        }
        else if (configUsable && configMap.Length > 0 && configMap.All(n => n >= 1 && n <= 2))
        {
            var first = configMap[0];
            filamentMap = new List<int>();
            for (var i = 0; i < filamentCount; i++)
                filamentMap.Add(i < configMap.Length ? configMap[i] : first);
        }
        else
        {
            return (new List<int>(), new List<int>(),
                "Neither the plate G-code header nor project_settings.config carries a usable filament_map, so the nozzle mapping cannot be determined. Re-slice the plate in Bambu Studio and retry.");
        }
        List<int> physicalMap;
        if (header.PhysicalMap.Count >= 2)
        {
            physicalMap = header.PhysicalMap;
        }
        else if (configUsable && configPhys.Length >= 2 && configPhys.All(n => n >= 0 && n <= 1))
        {
            physicalMap = configPhys.ToList();
        }
        else
        {
            physicalMap = BuildPhysicalMap(header, dualNozzle);
        }
        if (dualNozzle && physicalMap.Count < 2)
            physicalMap = new List<int> { 1, 0 };
        if (!dualNozzle && physicalMap.Count < 1)
            physicalMap = new List<int> { 0 };
        return (filamentMap, physicalMap, null);
    }

    /// <summary>Dual-nozzle printer models (X2D / H2D) from a
    /// printer_model string. Unknown models read as dual —
    /// the strict reading (see TryNormalizePlateConfig).</summary>
    private static bool IsDualNozzleModel(string? printerModel)
    {
        if (string.IsNullOrWhiteSpace(printerModel))
            return true;
        var model = printerModel.Trim();
        if (model.Contains("X2D", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("H2D", StringComparison.OrdinalIgnoreCase))
            return true;
        if (model.Contains("P2S", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("X1C", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("X1E", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("P1S", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("P1P", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("A1", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>Best-effort printer_model read from a
    /// project_settings.config JSON text; null when the text
    /// does not parse or carries no printer_model.</summary>
    private static string? ConfigPrinterModel(string? configText)
    {
        if (string.IsNullOrWhiteSpace(configText))
            return null;
        try
        {
            var root = JsonNode.Parse(configText)?.AsObject();
            if (root is null) return null;
            if (root["printer_model"] is JsonValue v && v.TryGetValue<string>(out var model))
                return model;
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Rewrite a project_settings.config JSON text so
    /// filament_map and physical_extruder_map read the
    /// complete maps (Bambu string arrays, e.g. ["2","1"]).
    /// Every other key is preserved exactly (values only;
    /// formatting is not preserved). Returns null when the
    /// text does not parse — the caller rebuilds the config
    /// from scratch instead of guessing.</summary>
    private static string? RewriteConfigMaps(string json, IReadOnlyList<int> filamentMap, IReadOnlyList<int> physicalMap)
    {
        try
        {
            var root = JsonNode.Parse(json)?.AsObject();
            if (root is null) return null;
            var mapArray = new JsonArray();
            foreach (var n in filamentMap)
                mapArray.Add(n.ToString(CultureInfo.InvariantCulture));
            root["filament_map"] = mapArray;
            var physArray = new JsonArray();
            foreach (var n in physicalMap)
                physArray.Add(n.ToString(CultureInfo.InvariantCulture));
            root["physical_extruder_map"] = physArray;
            return root.ToJsonString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Count the entries in a slice_info.config
    /// filament_maps metadata value (space-separated). 0 when
    /// the text is missing, unparseable, or carries no such
    /// value — the verifier treats 0 the same way (the config
    /// map length becomes the project count).</summary>
    private static int SliceInfoFilamentMapsCount(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return 0;
        var m = Regex.Match(xml, @"filament_maps""\s+value=""([^""]*)""", RegexOptions.IgnoreCase);
        if (!m.Success) return 0;
        return m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    /// <summary>Rewrite a slice_info.config XML text so the
    /// filament_maps metadata value reads the complete map
    /// (space-separated, one entry per project filament).
    /// Unparseable text, or a missing filament_maps element,
    /// is returned unchanged (best-effort metadata — the
    /// verifier falls back to the config length then).</summary>
    private static string RewriteSliceInfoFilamentMapsFull(string xml, IReadOnlyList<int> completeMap)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            foreach (var el in doc.Descendants("metadata"))
            {
                if (!string.Equals(el.Attribute("key")?.Value, "filament_maps", StringComparison.Ordinal))
                    continue;
                el.SetAttributeValue("value", string.Join(" ", completeMap));
                using var sw = new StringWriter();
                doc.Save(sw);
                return sw.ToString();
            }
            return xml;
        }
        catch
        {
            return xml;
        }
    }

    private static void Cleanup(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    /// <summary>Rewrite a project_settings.config JSON text so
    /// the filament_map entries at the used positions read
    /// `targetLogical`. Entry kind is preserved (Bambu writes
    /// string arrays like ["2","1"]; the bridge's own
    /// packager writes the same). Returns null when the text
    /// does not parse or the map cannot be rewritten — the
    /// caller refuses the remap rather than guessing. Every
    /// other key is preserved exactly (values only;
    /// formatting is not preserved).</summary>
    private static string? RewriteConfigFilamentMap(string json, int[] usedPositions, int targetLogical)
    {
        try
        {
            var root = JsonNode.Parse(json)?.AsObject();
            if (root is null) return null;
            if (root["filament_map"] is not JsonArray map) return null;
            foreach (var pos in usedPositions)
            {
                if (pos < 0 || pos >= map.Count) return null;
                var cur = map[pos];
                if (cur is JsonValue v && v.TryGetValue<string>(out _))
                    map[pos] = targetLogical.ToString(CultureInfo.InvariantCulture);
                else if (cur is JsonValue v2 && v2.TryGetValue<int>(out _))
                    map[pos] = targetLogical;
                else
                    return null;
            }
            return root.ToJsonString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Rewrite a plate_1.json text so first_extruder
    /// names the new tool when it named the old one. A text
    /// that does not parse, or carries no numeric
    /// first_extruder, is returned unchanged (best-effort
    /// metadata — never a reason to fail the remap).</summary>
    private static string RewritePlateJsonFirstExtruder(string json, int oldTool, int newTool)
    {
        try
        {
            var root = JsonNode.Parse(json)?.AsObject();
            if (root is null) return json;
            if (root["first_extruder"] is JsonValue v)
            {
                if (v.TryGetValue<int>(out var n) && n == oldTool)
                {
                    root["first_extruder"] = newTool;
                    return root.ToJsonString();
                }
                if (v.TryGetValue<string>(out var s) &&
                    int.TryParse(s, System.Globalization.NumberStyles.Integer, CultureInfo.InvariantCulture, out var sn) && sn == oldTool)
                {
                    root["first_extruder"] = newTool.ToString(CultureInfo.InvariantCulture);
                    return root.ToJsonString();
                }
            }
            return json;
        }
        catch
        {
            return json;
        }
    }

    /// <summary>Rewrite a slice_info.config XML text so the
    /// filament_maps metadata values at the used positions
    /// read `targetLogical` (space-separated, same order).
    /// Unparseable text, or a missing filament_maps element,
    /// is returned unchanged (best-effort metadata).</summary>
    private static string RewriteSliceInfoFilamentMaps(string xml, int[] usedPositions, int targetLogical)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            foreach (var el in doc.Descendants("metadata"))
            {
                if (!string.Equals(el.Attribute("key")?.Value, "filament_maps", StringComparison.Ordinal))
                    continue;
                var value = el.Attribute("value")?.Value;
                if (value is null) return xml;
                var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                var changed = false;
                foreach (var pos in usedPositions)
                {
                    if (pos < 0 || pos >= parts.Count) return xml;
                    if (!int.TryParse(parts[pos], System.Globalization.NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return xml;
                    if (parts[pos] != targetLogical.ToString(CultureInfo.InvariantCulture))
                    {
                        parts[pos] = targetLogical.ToString(CultureInfo.InvariantCulture);
                        changed = true;
                    }
                }
                if (changed)
                    el.SetAttributeValue("value", string.Join(" ", parts));
                using var sw = new StringWriter();
                doc.Save(sw);
                return sw.ToString();
            }
            return xml;
        }
        catch
        {
            return xml;
        }
    }

    /// <summary>Rewrite a filament_sequence.json text so the
    /// plate_1 nozzle_sequence entries naming the old tool
    /// name the new tool. Any other shape is returned
    /// unchanged (best-effort metadata — the sequence and
    /// optimal_assignment entries are left alone; their
    /// semantics are not established here).</summary>
    private static string RewriteFilamentSequenceNozzles(string json, int oldTool, int newTool)
    {
        try
        {
            var root = JsonNode.Parse(json)?.AsObject();
            if (root is null) return json;
            if (root["plate_1"]?.AsObject() is not JsonObject plate) return json;
            if (plate["nozzle_sequence"] is not JsonArray seq) return json;
            var changed = false;
            for (var i = 0; i < seq.Count; i++)
            {
                if (seq[i] is JsonValue v && v.TryGetValue<int>(out var n) && n == oldTool)
                {
                    seq[i] = newTool;
                    changed = true;
                }
            }
            return changed ? root.ToJsonString() : json;
        }
        catch
        {
            return json;
        }
    }

    private static (int[] FilamentMap, int[] PhysicalMap, string? Error) ReadPlateMaps(ZipArchiveEntry configEntry)
    {
        try
        {
            using var reader = new StreamReader(configEntry.Open());
            using var doc = JsonDocument.Parse(reader.ReadToEnd());
            if (!doc.RootElement.TryGetProperty("filament_map", out var mapEl) || mapEl.ValueKind != JsonValueKind.Array)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config carries no readable filament_map.");
            if (!doc.RootElement.TryGetProperty("physical_extruder_map", out var physEl) || physEl.ValueKind != JsonValueKind.Array)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config carries no readable physical_extruder_map.");
            var filamentMap = ParseConfigIntArray(mapEl);
            var physicalMap = ParseConfigIntArray(physEl);
            if (filamentMap is null)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config filament_map has an entry that is neither an int nor an int-valued string.");
            if (physicalMap is null)
                return (Array.Empty<int>(), Array.Empty<int>(), "project_settings.config physical_extruder_map has an entry that is neither an int nor an int-valued string.");
            return (filamentMap, physicalMap, null);
        }
        catch (Exception ex)
        {
            return (Array.Empty<int>(), Array.Empty<int>(), $"project_settings.config could not be parsed ({ex.GetType().Name}: {ex.Message}).");
        }
    }

    private static int[]? ParseConfigIntArray(JsonElement el)
    {
        var list = new List<int>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n))
            {
                list.Add(n);
                continue;
            }
            if (item.ValueKind == JsonValueKind.String &&
                int.TryParse(item.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
            {
                list.Add(s);
                continue;
            }
            return null;
        }
        return list.ToArray();
    }

    private static (bool IsZip, bool HasGcode, bool HasConfig) InspectZip(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var magic = new byte[2];
            if (fs.Read(magic, 0, 2) < 2 || magic[0] != (byte)'P' || magic[1] != (byte)'K')
                return (false, false, false);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            return (true,
                zip.GetEntry("Metadata/plate_1.gcode") is not null,
                zip.GetEntry("Metadata/project_settings.config") is not null);
        }
        catch
        {
            return (false, false, false);
        }
    }

    private static bool TryExtractPlateGcode(string zipPath, string destPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.GetEntry("Metadata/plate_1.gcode");
            if (entry is null) return false;
            entry.ExtractToFile(destPath, overwrite: true);
            return File.Exists(destPath) && new FileInfo(destPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    // -- G-code header --------------------------------------------------

    private sealed class GcodeHeader
    {
        public string? SlicerVersion;
        public int? PredictionSeconds;
        public double? WeightGrams;
        public double? LengthMm;
        public int? TotalLayers;
        public List<string> Colours { get; } = new();
        public List<string> FilamentTypes { get; } = new();
        public List<string> FilamentIds { get; } = new();
        public List<int> FilamentMap { get; } = new();
        public List<int> PhysicalMap { get; } = new();
        public string? NozzleDiameter;
        public string? PrinterModel;
        public bool? SupportEnabled;
        /// <summary>SUPPORT EXCEPTION (2026.1211.0103): the
        /// slicer's support filament index into the filament
        /// list (0-based, the same value
        /// project_settings.config carries — the dashboard's
        /// read_3mf_support_filament reads it as an array
        /// index). Null when the header does not carry it.</summary>
        public int? SupportFilament;
        /// <summary>SUPPORT EXCEPTION (2026.1211.0103): the
        /// per-filament support flags (filament_is_support,
        /// 0/1 in filament order). Empty when the header
        /// does not carry them.</summary>
        public List<int> FilamentIsSupport { get; } = new();
    }

    /// <summary>Read the slicer settings block at the top of a
    /// Bambu/Orca G-code file: lines up to
    /// EXECUTABLE_BLOCK_START, capped at 512 KB so a huge file
    /// is never read in full. Only the keys the plate needs
    /// are kept; everything else is ignored. The stream form
    /// reads the embedded Metadata/plate_1.gcode of an
    /// already-packaged plate (2026.1129.1779-slice-config-
    /// complete); the path form reads a plain G-code file.</summary>
    private static GcodeHeader ParseGcodeHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ParseGcodeHeader(fs);
        }
        catch
        {
            // A header that cannot be read yields defaults —
            // the packager never fails a print for metadata.
            return new GcodeHeader();
        }
    }

    /// <summary>AUTO-REMAP (2026.1203.1792-auto-remap): the
    /// packaged plate's per-position filaments + used
    /// positions — one (material, color) pair per filament
    /// position, in project order, from the embedded G-code
    /// header (filament_type / filament_colour), plus the
    /// used positions (plate_1.json filament_ids). One zip
    /// open, read-only. Returns an empty filament list and
    /// { 0 } used positions when the plate cannot be opened
    /// or declares no filaments — never throws, never
    /// guesses. A position the header does not cover reads
    /// as ("","") — the remap treats it as unknown.</summary>
    internal static (IReadOnlyList<(string Material, string Color)> Filaments, int[] UsedPositions) ReadPlateFilaments(string platePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(platePath);
            var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
            if (gcodeEntry is null)
                return (Array.Empty<(string, string)>(), new[] { 0 });
            using var gcodeStream = gcodeEntry.Open();
            var header = ParseGcodeHeader(gcodeStream);
            var used = PreSendVerifier.ReadUsedPositions(zip);
            var count = Math.Max(header.FilamentTypes.Count, header.Colours.Count);
            var list = new List<(string, string)>();
            for (var i = 0; i < count; i++)
                list.Add((i < header.FilamentTypes.Count ? header.FilamentTypes[i] : "",
                          i < header.Colours.Count ? header.Colours[i] : ""));
            return (list, used);
        }
        catch
        {
            return (Array.Empty<(string, string)>(), new[] { 0 });
        }
    }

    /// <summary>SUPPORT EXCEPTION (2026.1211.0103-tool-remap-
    /// autoslice-queue-filament): the used filament positions
    /// that are the file's support filament — from the
    /// embedded G-code header (support_filament index and/or
    /// filament_is_support flags). Empty when the plate
    /// carries neither, when support is disabled, or when the
    /// plate cannot be read — never throws, never guesses.
    /// The no-mix gate exempts exactly these positions.</summary>
    internal static int[] ReadPlateSupportPositions(string platePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(platePath);
            var gcodeEntry = zip.GetEntry("Metadata/plate_1.gcode");
            if (gcodeEntry is null)
                return Array.Empty<int>();
            using var gcodeStream = gcodeEntry.Open();
            var header = ParseGcodeHeader(gcodeStream);
            var used = PreSendVerifier.ReadUsedPositions(zip);
            var support = new HashSet<int>();
            if (header.SupportFilament is int sup && sup >= 0)
                support.Add(sup);
            for (var i = 0; i < header.FilamentIsSupport.Count; i++)
                if (header.FilamentIsSupport[i] == 1)
                    support.Add(i);
            return used.Where(p => support.Contains(p)).ToArray();
        }
        catch
        {
            return Array.Empty<int>();
        }
    }


    /// <summary>PREVIEW RECOLOUR (2026.1213.0925-colour-
    /// spaghetti-u1-dispatch, completed 2026.1213.1030-
    /// preview-thumb-sku-lookup): make the printer preview
    /// show the colour actually printing. Live Dec 13: a
    /// PETG Black collar previewed green (#00AE42 declared)
    /// because the first version rewrote ONLY
    /// filament_colour (G-code header + project_settings.
    /// config) and copied the rendered preview image
    /// through untouched. Now every preview surface is
    /// recoloured to the job colour per position:
    /// filament_colour header, project_settings.config,
    /// Metadata/plate_N.png / top_N.png (incl. _small;
    /// pick_N.png is an object-id mask and is NEVER
    /// recoloured), and embedded `; thumbnail begin` PNG
    /// blocks in plate_1.gcode — exact pixels first, then
    /// shade/dominant-hue fallback (ThumbnailRenderer.
    /// TryRecolourPng). Temp plate only; md5 refreshed;
    /// verified by re-read. Every skip (no PNG in plate,
    /// no header line, config without filament_colour,
    /// pixels matching nothing) is named in Detail — the
    /// caller logs it; nothing is silent. Never throws.</summary>
    internal static (bool Ok, string? Path, string Detail) TryRecolorPlateColours(
        string platePath, string outputPath, IReadOnlyDictionary<int,string> hexByPosition)
    {
        try {
            if (hexByPosition.Count==0) return (true,null,"preview recolour skipped: no job colour position given");
            using var source = ZipFile.OpenRead(platePath);
            var gcodeEntry = source.GetEntry("Metadata/plate_1.gcode");
            if (gcodeEntry is null) return (false,null,"preview recolour failed: no Metadata/plate_1.gcode in plate");
            string gcode;
            using (var r=new StreamReader(gcodeEntry.Open())) gcode=r.ReadToEnd();
            var notes=new List<string>();
            // Declared colours BEFORE the rewrite — the PNG
            // shade match keys off these, so capture first.
            var declared=new List<string>();
            var headerSeen=false;
            var headerChanged=false;
            gcode = Regex.Replace(gcode, @"(?m)^;\s*filament_colour\s*=.*$", m=>{
                headerSeen=true;
                var vals=m.Value.Split('=',2)[1].Split(';').Select(v=>v.Trim()).ToList();
                if (declared.Count==0) declared.AddRange(vals);
                foreach(var kv in hexByPosition){ while(vals.Count<=kv.Key) vals.Add(kv.Value); if(!vals[kv.Key].Equals(kv.Value,StringComparison.OrdinalIgnoreCase)){vals[kv.Key]=kv.Value; headerChanged=true;} }
                return "; filament_colour = "+string.Join(";",vals);
            }, RegexOptions.None, TimeSpan.FromSeconds(5));
            if (!headerSeen)
                notes.Add("filament_colour header line absent, header not recoloured");
            else if (headerChanged)
                notes.Add("filament_colour "+string.Join(", ",hexByPosition.Select(kv=>
                    $"{(kv.Key<declared.Count?declared[kv.Key]:"(none)")}->{kv.Value}")));
            else
                notes.Add("filament_colour already matches job colour");
            // Pixel map: declared -> job per position. When
            // the header already matches (an earlier dispatch
            // recoloured it but not the PNG), the declared
            // colour is gone from the header — pass null so
            // the dominant-hue shade fallback still fixes a
            // stale green plate_1.png. Same when the header
            // line is absent entirely.
            var pixelMap=new List<(string?,string)>();
            foreach(var kv in hexByPosition)
            {
                var from = kv.Key<declared.Count ? declared[kv.Key] : null;
                pixelMap.Add((from is not null && !from.Equals(kv.Value,StringComparison.OrdinalIgnoreCase) ? from : null, kv.Value));
            }
            var (thumbText, thumbBlocks, _, thumbDetail) =
                ThumbnailRenderer.RecolourEmbeddedThumbnails(gcode, pixelMap);
            if (thumbBlocks>0) gcode=thumbText;
            notes.Add(thumbDetail);
            // Plate preview PNGs, recoloured in memory first
            // so a no-change plate is never rewritten.
            var pngBytes=new Dictionary<string,byte[]>(StringComparer.OrdinalIgnoreCase);
            var pngSeen=false;
            foreach(var entry in source.Entries)
            {
                if (!Regex.IsMatch(entry.FullName, @"^Metadata/(plate|top)_\d+(_small)?\.png$", RegexOptions.IgnoreCase))
                    continue;
                pngSeen=true;
                byte[] original;
                using (var ms=new MemoryStream()) { using var es=entry.Open(); es.CopyTo(ms); original=ms.ToArray(); }
                var result=ThumbnailRenderer.TryRecolourPng(original, pixelMap);
                if (result.Png is not null) pngBytes[entry.FullName]=result.Png;
                notes.Add($"{entry.FullName} {result.Detail}");
            }
            if (!pngSeen)
                notes.Add("plate PNG skipped: no Metadata/plate_1.png/top_1.png in plate (packaged plates carry none; preview comes from filament_colour)");
            var changed=headerChanged || thumbBlocks>0 || pngBytes.Count>0;
            if (!changed)
                return (true,null,"preview recolour: nothing changed — "+string.Join("; ",notes));
            var tmp=outputPath+".tmp";
            using (var outStream=new FileStream(tmp,FileMode.Create,FileAccess.Write,FileShare.None))
            using (var zip=new ZipArchive(outStream,ZipArchiveMode.Create))
            {
                foreach(var entry in source.Entries){
                    var name=entry.FullName;
                    if (name.Equals("Metadata/plate_1.gcode",StringComparison.OrdinalIgnoreCase))
                        AddText(zip,name,gcode,CompressionLevel.Optimal);
                    else if (name.Equals("Metadata/plate_1.gcode.md5",StringComparison.OrdinalIgnoreCase))
                        AddText(zip,name,ComputeMd5HexOfText(gcode),CompressionLevel.NoCompression);
                    else if (pngBytes.TryGetValue(name,out var recolouredPng))
                        AddBytes(zip,name,recolouredPng,CompressionLevel.Optimal);
                    else if (name.EndsWith("project_settings.config",StringComparison.OrdinalIgnoreCase)){
                        string cfg; using(var r=new StreamReader(entry.Open())) cfg=r.ReadToEnd();
                        try{ var node=JsonNode.Parse(cfg) as JsonObject;
                            if(node?["filament_colour"] is JsonArray arr){ foreach(var kv in hexByPosition){ while(arr.Count<=kv.Key) arr.Add(kv.Value); arr[kv.Key]=kv.Value; } cfg=node.ToJsonString(); notes.Add("project_settings.config filament_colour updated"); }
                            else notes.Add("project_settings.config skipped: no filament_colour array");
                        }catch(Exception ex){ notes.Add($"project_settings.config skipped: {ex.Message}"); }
                        AddText(zip,name,cfg,CompressionLevel.NoCompression);
                    } else {
                        var copy=zip.CreateEntry(name,CompressionLevel.Optimal);
                        using var dest=copy.Open(); using var src=entry.Open(); src.CopyTo(dest);
                    }
                }
            }
            File.Move(tmp,outputPath,overwrite:true);
            if (headerSeen)
            {
                var (fils,_)=ReadPlateFilaments(outputPath);
                foreach(var kv in hexByPosition)
                    if(kv.Key>=fils.Count || !fils[kv.Key].Color.Equals(kv.Value,StringComparison.OrdinalIgnoreCase))
                    { try{File.Delete(outputPath);}catch{} return (false,null,"preview recolour verify failed: filament_colour did not re-read as the job colour"); }
            }
            foreach(var kv in pngBytes)
                if (ThumbnailRenderer.PngSize(kv.Value) is null)
                { try{File.Delete(outputPath);}catch{} return (false,null,$"preview recolour verify failed: recoloured {kv.Key} is not a readable PNG"); }
            return (true,outputPath,"preview recoloured to job colour: "+string.Join("; ",notes));
        } catch(Exception ex){ return (false,null,$"preview recolour failed: {ex.Message}"); }
    }
    private static string ComputeMd5HexOfText(string text){
        var bytes=Encoding.UTF8.GetBytes(text);
        return Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    }

    /// <summary>Job colour name -> preview hex. Exact table
    /// first, then the SHADE FALLBACK (2026.1213.1030-
    /// preview-thumb-sku-lookup): shade-qualified names the
    /// shop actually uses ("Dark Green", "Light Blue",
    /// "Matte Black") used to resolve to null and the whole
    /// preview recolour silently skipped. A shade prefix
    /// darkens/lightens the base colour; a base colour word
    /// anywhere in the name ("Sky Blue", "Translucent
    /// Teal") resolves to that base. Preview approximation
    /// only — tray matching keeps its own tables. Null when
    /// nothing resolves; the caller logs that skip.</summary>
    internal static string? HexForColourName(string? name)
    {
        var n=(name??"").Trim().ToLowerInvariant();
        if (n.Length==0) return null;
        if (Regex.IsMatch(n,"^#?[0-9a-f]{6}([0-9a-f]{2})?$"))
            return "#"+n.TrimStart('#')[..6].ToUpperInvariant();
        if (BaseHexForColourName(n) is { } exact) return exact;
        foreach(var (prefix,scale,lighten) in new[]{("dark ",0.6,0.0),("deep ",0.7,0.0),("light ",1.0,0.45),("pale ",1.0,0.55),("bright ",1.15,0.1),("matte ",0.85,0.0),("glossy ",1.0,0.0),("silk ",1.0,0.1)})
        {
            if (!n.StartsWith(prefix,StringComparison.Ordinal)) continue;
            var rest=n[prefix.Length..].Trim();
            var baseHex=BaseHexForColourName(rest) ?? BaseWordHex(rest);
            if (baseHex is not null) return ShadeHex(baseHex,scale,lighten);
        }
        return BaseWordHex(n);
    }
    private static string? BaseWordHex(string n)
    {
        foreach(var word in n.Split(new[]{' ','-','/'},StringSplitOptions.RemoveEmptyEntries))
            if (BaseHexForColourName(word) is { } hex) return hex;
        return null;
    }
    private static string ShadeHex(string hex,double scale,double lighten)
    {
        var r=Convert.ToInt32(hex.Substring(1,2),16);
        var g=Convert.ToInt32(hex.Substring(3,2),16);
        var b=Convert.ToInt32(hex.Substring(5,2),16);
        int Ch(int v)=>Math.Clamp((int)Math.Round(v*scale+(255-v*scale)*lighten),0,255);
        return $"#{Ch(r):X2}{Ch(g):X2}{Ch(b):X2}";
    }
    private static string? BaseHexForColourName(string n) => n switch {
        "black"=>"#000000","white"=>"#FFFFFF","red"=>"#E72F1D","blue"=>"#1E88E5",
        "green"=>"#00AE42","yellow"=>"#F4EE2A","orange"=>"#FF6A13","purple"=>"#5E43B7",
        "pink"=>"#F55A74","grey"=>"#8E9089","gray"=>"#8E9089","brown"=>"#9D432C","gold"=>"#E4BD68",
        "teal"=>"#008080","cyan"=>"#00B7EB","magenta"=>"#D6006D","silver"=>"#C0C0C0",
        "beige"=>"#D9C7A7","cream"=>"#FFF3D6","navy"=>"#0A2989","maroon"=>"#7B1E26",
        "olive"=>"#6B7F3E","lime"=>"#9ACD32","turquoise"=>"#40C4B8","violet"=>"#7A4FA3",
        "indigo"=>"#3F51B5","clear"=>"#E8E8E8","natural"=>"#E8E0CC",
        _=>null
    };

    private static GcodeHeader ParseGcodeHeader(Stream stream)
    {
        var h = new GcodeHeader();
        try
        {
            using var sr = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096);
            long bytesRead = 0;
            string? line;
            while (bytesRead < 512 * 1024 && (line = sr.ReadLine()) is not null)
            {
                bytesRead += line.Length + 1;
                if (line.Contains("EXECUTABLE_BLOCK_START", StringComparison.Ordinal))
                    break;
                if (line.Length < 2 || line[0] != ';')
                    continue;

                var version = Regex.Match(line, @"^;\s*(BambuStudio|OrcaSlicer)\s+(\d+\.\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
                if (version.Success && h.SlicerVersion is null)
                {
                    h.SlicerVersion = version.Groups[2].Value;
                    continue;
                }

                // "; model printing time: 1h 14m 10s; total
                // estimated time: 1h 19m 19s" carries two
                // values on one line — check the total first.
                var total = Regex.Match(line, @"total estimated time:\s*([0-9hms ]+)", RegexOptions.IgnoreCase);
                if (total.Success && h.PredictionSeconds is null)
                    h.PredictionSeconds = ParseDurationSeconds(total.Groups[1].Value);

                var text = line[1..].Trim();
                var sep = text.IndexOf('=');
                var colon = text.IndexOf(':');
                var splitAt = sep >= 0 && (colon < 0 || sep < colon) ? sep : colon;
                if (splitAt < 0)
                    continue;
                var key = text[..splitAt].Trim().ToLowerInvariant();
                var value = text[(splitAt + 1)..].Trim();
                switch (key)
                {
                    case "total filament weight [g]":
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var w)) h.WeightGrams = w;
                        break;
                    case "total filament length [mm]":
                        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var l)) h.LengthMm = l;
                        break;
                    case "total layer number":
                        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layers)) h.TotalLayers = layers;
                        break;
                    case "filament_colour":
                        foreach (var c in value.Split(';'))
                        {
                            var t = c.Trim();
                            if (t.Length > 0) h.Colours.Add(t);
                        }
                        break;
                    case "filament_type":
                        foreach (var t in value.Split(';'))
                        {
                            var s = t.Trim();
                            if (s.Length > 0) h.FilamentTypes.Add(s);
                        }
                        break;
                    case "filament_ids":
                        foreach (var t in value.Split(';'))
                        {
                            var s = t.Trim();
                            if (s.Length > 0) h.FilamentIds.Add(s);
                        }
                        break;
                    case "filament_map":
                        foreach (var t in value.Split(',', ';'))
                        {
                            if (int.TryParse(t.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                                && n >= 1 && n <= 2) h.FilamentMap.Add(n);
                        }
                        break;
                    case "support_filament":
                        // SUPPORT EXCEPTION (2026.1211.0103):
                        // the slicer's support filament index
                        // (0-based, same value as
                        // project_settings.config).
                        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sup)
                            && sup >= 0) h.SupportFilament = sup;
                        break;
                    case "filament_is_support":
                        foreach (var t in value.Split(';'))
                        {
                            if (int.TryParse(t.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f)
                                && (f == 0 || f == 1)) h.FilamentIsSupport.Add(f);
                        }
                        break;
                    case "physical_extruder_map":
                        foreach (var t in value.Split(',', ';'))
                        {
                            if (int.TryParse(t.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                                && n >= 0 && n <= 1) h.PhysicalMap.Add(n);
                        }
                        break;
                    case "nozzle_diameter":
                        h.NozzleDiameter ??= value.Split(',')[0].Trim();
                        break;
                    case "printer_model":
                        h.PrinterModel ??= value;
                        break;
                    case "enable_support":
                        if (value is "1") h.SupportEnabled = true;
                        else if (value is "0") h.SupportEnabled = false;
                        break;
                }
            }
        }
        catch
        {
            // A header that cannot be read yields defaults —
            // the packager never fails a print for metadata.
        }
        return h;
    }

    private static int? ParseDurationSeconds(string text)
    {
        var m = Regex.Match(text.Trim(), @"^(?:(\d+)\s*h\s*)?(?:(\d+)\s*m\s*)?(?:(\d+)\s*s\s*)?$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var total = 0;
        if (m.Groups[1].Success) total += int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 3600;
        if (m.Groups[2].Success) total += int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60;
        if (m.Groups[3].Success) total += int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        return total > 0 ? total : null;
    }

    // -- Map derivation ---------------------------------------------------

    /// <summary>filament_map: the G-code header's own map when
    /// it covers every filament slot (Bambu writes one entry
    /// per slot, e.g. "1,1,1,1"); otherwise pad/truncate to
    /// the slot count with the first parsed value, or "1"
    /// when the header carries no map. Bambu always writes
    /// one entry per slot, and ReadNozzleMapping refuses a
    /// map shorter than the filament count, so the length
    /// matters as much as the values.</summary>
    private static List<int> BuildFilamentMap(GcodeHeader h, int filamentCount)
    {
        var map = new List<int>();
        if (h.FilamentMap.Count > 0)
        {
            var first = h.FilamentMap[0];
            for (var i = 0; i < filamentCount; i++)
                map.Add(i < h.FilamentMap.Count ? h.FilamentMap[i] : first);
        }
        else
        {
            for (var i = 0; i < filamentCount; i++) map.Add(1);
        }
        return map;
    }

    /// <summary>physical_extruder_map: the G-code header's own
    /// map when it is a valid dual-nozzle map (at least two
    /// entries, each 0 or 1 — Bambu Studio writes "1,0" for
    /// the X2D). Otherwise the printer's map: [1,0] for a
    /// dual-nozzle X2D, [0] for a single-nozzle Bambu. Both
    /// fallbacks are verified against real Bambu Studio
    /// plates (X2D plates carry ["1","0"]; P2S plates ["0"]).
    /// </summary>
    private static List<int> BuildPhysicalMap(GcodeHeader h, bool dualNozzle)
    {
        if (h.PhysicalMap.Count >= 2)
            return h.PhysicalMap;
        return dualNozzle ? new List<int> { 1, 0 } : new List<int> { 0 };
    }

    /// <summary>printer_model for project_settings.config: the
    /// slicer header's own model when it names a Bambu printer
    /// ("Bambu Lab X2D"); otherwise the shop's configured
    /// printer name mapped to Bambu's full model name
    /// ("X2D" -> "Bambu Lab X2D"); otherwise the name as-is.
    /// </summary>
    private static string ResolvePrinterModel(GcodeHeader h, string printerName)
    {
        if (!string.IsNullOrWhiteSpace(h.PrinterModel)
            && h.PrinterModel.Trim().StartsWith("Bambu", StringComparison.OrdinalIgnoreCase))
            return h.PrinterModel.Trim();
        var name = (printerName ?? "").Trim();
        if (name.Contains("X2D", StringComparison.OrdinalIgnoreCase)) return "Bambu Lab X2D";
        if (name.Contains("P2S", StringComparison.OrdinalIgnoreCase)) return "Bambu Lab P2S";
        if (name.Contains("X1C", StringComparison.OrdinalIgnoreCase)) return "Bambu Lab X1C";
        if (name.Contains("H2D", StringComparison.OrdinalIgnoreCase)) return "Bambu Lab H2D";
        return string.IsNullOrWhiteSpace(name) ? "Bambu Lab X2D" : name;
    }

    // -- Entry builders ---------------------------------------------------

    private static void AddText(ZipArchive zip, string name, string text, CompressionLevel level)
    {
        var entry = zip.CreateEntry(name, level);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(text);
    }

    private static void AddBytes(ZipArchive zip, string name, byte[] bytes, CompressionLevel level)
    {
        var entry = zip.CreateEntry(name, level);
        using var dest = entry.Open();
        dest.Write(bytes, 0, bytes.Length);
    }

    private static void AddFile(ZipArchive zip, string name, string sourcePath, CompressionLevel level)
    {
        var entry = zip.CreateEntry(name, level);
        using var dest = entry.Open();
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        src.CopyTo(dest);
    }

    private static string ComputeMd5Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var md5 = MD5.Create();
        // Bambu writes the md5 entry in UPPERCASE hex; the
        // bridge's ReadPlateMetadata lowercases before
        // validating, so either case reads — uppercase matches
        // Bambu exactly.
        return Convert.ToHexString(md5.ComputeHash(stream));
    }

    private static string BuildPlateJson(int firstExtruder)
    {
        // FARM REWRITE (2026.1117.2136, B1) — corrected
        // comment: filament_ids are the PROJECT filament slots
        // used on this plate (0-based positions in the slicer
        // project), NOT AMS tray indices. The AMS tray is chosen
        // at start time via ams_mapping (BuildH2Mapping), from
        // the job's own slot — the two numberings must never be
        // confused (that confusion sent the Nov 17 P2S job to
        // tray 0). The bridge only ever packages single-filament
        // jobs, so the used position is always 0 here, matching
        // real Bambu Studio plates (filament_ids [0]).
        // first_extruder is filament_map[0] - 1 (0 = left/first
        // nozzle).
        var doc = new Dictionary<string, object>
        {
            ["filament_ids"] = new[] { 0 },
            ["first_extruder"] = firstExtruder,
            ["version"] = 2,
        };
        return JsonSerializer.Serialize(doc);
    }

    private static string BuildProjectSettings(List<int> filamentMap, List<int> physicalMap, string printerModel)
    {
        // Bambu writes both maps as STRING arrays (e.g.
        // ["1","1","1","1"] / ["1","0"]) and the reader
        // accepts ints or int-valued strings — strings match
        // Bambu exactly. Only the keys ReadNozzleMapping reads
        // are written: the full 90 KB slicer-settings dump in a
        // real plate cannot be reproduced from a G-code file,
        // and the printer executes the G-code, not the dump.
        var doc = new Dictionary<string, object>
        {
            ["filament_map"] = filamentMap.Select(n => n.ToString(CultureInfo.InvariantCulture)).ToArray(),
            ["physical_extruder_map"] = physicalMap.Select(n => n.ToString(CultureInfo.InvariantCulture)).ToArray(),
            ["printer_model"] = printerModel,
        };
        return JsonSerializer.Serialize(doc);
    }

    private static string EscapeXml(string? value)
        => (value ?? "")
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);

    private static string BuildSliceInfo(int plate, GcodeHeader h, List<int> filamentMap,
        string printerModel, bool dualNozzle, string? material, string? jobTitle)
    {
        // Structure copied from a real Bambu Studio plate's
        // slice_info.config. Every value is derived from the
        // G-code header, the job, or the printer; anything
        // that cannot be derived is omitted rather than
        // invented (no fake tray ids, no guessed times).
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<config>\n  <header>\n");
        sb.Append("    <header_item key=\"X-BBL-Client-Type\" value=\"slicer\"/>\n");
        if (!string.IsNullOrWhiteSpace(h.SlicerVersion))
            sb.Append($"    <header_item key=\"X-BBL-Client-Version\" value=\"{EscapeXml(h.SlicerVersion)}\"/>\n");
        sb.Append("  </header>\n  <plate>\n");
        sb.Append($"    <metadata key=\"index\" value=\"{plate}\"/>\n");
        sb.Append($"    <metadata key=\"extruder_type\" value=\"{(dualNozzle ? "0 1" : "0")}\"/>\n");
        sb.Append($"    <metadata key=\"nozzle_volume_type\" value=\"{(dualNozzle ? "0 0" : "0")}\"/>\n");
        if (printerModel.Contains("X2D", StringComparison.OrdinalIgnoreCase))
            sb.Append("    <metadata key=\"printer_model_id\" value=\"N6\"/>\n");
        var nozzle = string.IsNullOrWhiteSpace(h.NozzleDiameter) ? "0.4" : h.NozzleDiameter.Trim();
        var nozzles = dualNozzle ? $"{nozzle},{nozzle}" : nozzle;
        sb.Append($"    <metadata key=\"nozzle_diameters\" value=\"{EscapeXml(nozzles)}\"/>\n");
        sb.Append("    <metadata key=\"timelapse_type\" value=\"0\"/>\n");
        if (h.PredictionSeconds is not null)
            sb.Append($"    <metadata key=\"prediction\" value=\"{h.PredictionSeconds.Value.ToString(CultureInfo.InvariantCulture)}\"/>\n");
        if (h.WeightGrams is not null)
            sb.Append($"    <metadata key=\"weight\" value=\"{h.WeightGrams.Value.ToString("0.##", CultureInfo.InvariantCulture)}\"/>\n");
        sb.Append("    <metadata key=\"pause_count\" value=\"0\"/>\n");
        sb.Append("    <metadata key=\"outside\" value=\"false\"/>\n");
        if (h.SupportEnabled is not null)
            sb.Append($"    <metadata key=\"support_used\" value=\"{(h.SupportEnabled.Value ? "true" : "false")}\"/>\n");
        sb.Append("    <metadata key=\"label_object_enabled\" value=\"false\"/>\n");
        sb.Append("    <metadata key=\"support_material_on_wipe_tower\" value=\"false\"/>\n");
        sb.Append("    <metadata key=\"enable_filament_dynamic_map\" value=\"false\"/>\n");
        sb.Append("    <metadata key=\"has_filament_switcher\" value=\"false\"/>\n");
        sb.Append("    <metadata key=\"multi_nozzle_diameter_mode\" value=\"0\"/>\n");
        sb.Append($"    <metadata key=\"filament_maps\" value=\"{EscapeXml(string.Join(" ", filamentMap))}\"/>\n");
        sb.Append("    <metadata key=\"limit_filament_maps\" value=\"0 0 0 0\"/>\n");
        if (!string.IsNullOrWhiteSpace(jobTitle))
            sb.Append($"    <object name=\"{EscapeXml(jobTitle.Trim())}\" skipped=\"false\" />\n");
        var filamentType = h.FilamentTypes.Count > 0 ? h.FilamentTypes[0] : (material ?? "").Trim();
        var filamentColour = h.Colours.Count > 0 ? h.Colours[0] : "";
        sb.Append("    <filament id=\"1\"");
        // tray_info_idx is the Bambu filament profile id
        // (e.g. GFG99 for PETG) from the header's filament_ids.
        // Anything that does not look like one (OrcaSlicer's
        // obfuscated ids, blanks) is left out, never guessed.
        if (h.FilamentIds.Count > 0 && Regex.IsMatch(h.FilamentIds[0], @"^[A-Z]{3}\d{2}$"))
            sb.Append($" tray_info_idx=\"{EscapeXml(h.FilamentIds[0])}\"");
        if (!string.IsNullOrWhiteSpace(filamentType))
            sb.Append($" type=\"{EscapeXml(filamentType)}\"");
        if (!string.IsNullOrWhiteSpace(filamentColour))
            sb.Append($" color=\"{EscapeXml(filamentColour)}\"");
        if (h.LengthMm is not null)
            sb.Append($" used_m=\"{(h.LengthMm.Value / 1000.0).ToString("0.##", CultureInfo.InvariantCulture)}\"");
        if (h.WeightGrams is not null)
            sb.Append($" used_g=\"{h.WeightGrams.Value.ToString("0.##", CultureInfo.InvariantCulture)}\"");
        sb.Append(" group_id=\"0\"");
        if (double.TryParse(nozzle, NumberStyles.Float, CultureInfo.InvariantCulture, out var nozzleMm))
            sb.Append($" nozzle_diameter=\"{nozzleMm.ToString("0.00", CultureInfo.InvariantCulture)}\"");
        sb.Append(" volume_type=\"Standard\" used_for_object=\"true\" used_for_support=\"false\" directly_used=\"true\"/>\n");
        sb.Append($"    <nozzle id=\"0\" extruder_id=\"{filamentMap[0]}\" nozzle_diameter=\"{EscapeXml(nozzle)}\" volume_type=\"Standard\"/>\n");
        if (h.TotalLayers is not null && h.TotalLayers.Value > 0)
        {
            sb.Append("    <layer_filament_lists>\n");
            sb.Append($"      <layer_filament_list filament_list=\"0\" layer_ranges=\"0 {h.TotalLayers.Value - 1}\" />\n");
            sb.Append("    </layer_filament_lists>\n");
        }
        sb.Append("  </plate>\n</config>\n");
        return sb.ToString();
    }

    // -- Wrapper files (verbatim from real Bambu Studio plates) --------

    /// <summary>[Content_Types].xml from a real Bambu Studio
    /// .gcode.3mf plate (Ryobi-Router-X2D-PETG, Nov 10, 2026),
    /// byte-for-byte.</summary>
    private const string ContentTypesXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">\n" +
        " <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\n" +
        " <Default Extension=\"model\" ContentType=\"application/vnd.ms-package.3dmanufacturing-3dmodel+xml\"/>\n" +
        " <Default Extension=\"png\" ContentType=\"image/png\"/>\n" +
        " <Default Extension=\"gcode\" ContentType=\"text/x.gcode\"/>\n" +
        "</Types>";

    /// <summary>_rels/.rels with no relationships: this plate
    /// carries no 3D model and no thumbnail, so there is
    /// nothing to relate to. An empty Relationships element
    /// is valid OPC; inventing a relationship to a missing
    /// entry would be worse.</summary>
    private const string EmptyRelsXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n" +
        "</Relationships>";
}
