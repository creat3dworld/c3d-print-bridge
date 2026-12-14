// C3D Print Bridge — printer registry (routing only).
//
// The dashboard assigns every job to a printer BY NAME. This
// registry resolves that name to the adapter that can reach it.
// An unknown name is an error reported to the dashboard — the
// bridge NEVER substitutes another printer, never picks the "best"
// printer, and never reorders anything. Printer-picking is the
// dashboard's job, not this relay's.

using C3DBridge.Printers;

namespace C3DBridge;

public sealed class PrinterRegistry
{
    private readonly object _gate = new();
    private Dictionary<string, IPrinterAdapter> _byName;
    private Dictionary<string, IPrinterAdapter> _bySerial;

    public PrinterRegistry(IEnumerable<PrinterConfig> printers)
    {
        _byName = Build(printers);
        _bySerial = BuildSerialIndex(_byName.Values);
    }

    /// <summary>2026.1213.1740-p2s-identity-serial-merge: identity merge by serial.
    /// One physical printer had TWO config entries — real
    /// name 'P2S' at live 10.0.0.127 and IP-as-name
    /// '10.0.0.125' at the stale address — so two adapters
    /// polled, status flip-flopped, and FTPS targeted the
    /// stale-name adapter. Canonicalize: same real serial
    /// = one entry (real name beats IP-as-name, then a
    /// stored access code; blanks filled from the purged
    /// twin, its IP kept as second address), and a lone
    /// IP-named Bambu entry renames to its serial-proven
    /// model name (22E… = P2S, 20P… = X2D — same verified
    /// prefixes as BambuAdapter.ModelFromSerial) unless
    /// that name is already taken by another serial.
    /// Placeholder serials never merge. Returns the
    /// canonical list; changed=true when anything merged
    /// or renamed so Config.Load can persist the purge.</summary>
    public static List<PrinterConfig> Canonicalize(IEnumerable<PrinterConfig> printers, out bool changed)
    {
        changed = false;
        var list = printers.ToList();
        static string SerialKey(PrinterConfig p)
        {
            var s = (p.Serial ?? "").Trim().ToLowerInvariant();
            return s is "" or "not reported" or "unknown" or "none" or "your_printer_serial" ? "" : s;
        }
        static bool NameIsIp(string? n) => System.Net.IPAddress.TryParse((n ?? "").Trim(), out _);
        static string ModelName(string serial) =>
            serial.StartsWith("22e", StringComparison.Ordinal) ? "P2S" :
            serial.StartsWith("20p", StringComparison.Ordinal) ? "X2D" : "";
        static int Score(PrinterConfig p) =>
            (!NameIsIp(p.Name) && !string.IsNullOrWhiteSpace(p.Name) ? 8 : 0)
            + (!string.IsNullOrWhiteSpace(p.AccessCode) ? 2 : 0)
            + (!string.IsNullOrWhiteSpace(p.SecondAddress) ? 1 : 0);
        // 2026.1213.1850-identity-deterministic-raw-push: raw config capture (name@ip/second,
        // serial presence only — never codes) + blank-serial
        // IP-as-name twin merge. Serial grouping alone never
        // saw a twin with no serial: it kept polling as the
        // stale identity and its raw status row alternated
        // with the real one in every push.
        // 2026.1213.1903-owner-only-identity: name the pushing source
        // (pid, exe dir, config path, user) beside raw config
        // so a duplicate copy is identifiable from its log.
        Program.Log($"[identity] Source pid={Environment.ProcessId} user={Environment.UserName} exe={AppContext.BaseDirectory} config={Config.ConfigPath}");
        Program.Log("[identity] Raw config: " + string.Join(", ", list.Select(p =>
            $"'{p.Name}'@{p.Ip} second={p.SecondAddress ?? "-"} serial={(SerialKey(p).Length > 0 ? "yes" : "no")}")));
        var serialEntries = list.Where(p => SerialKey(p).Length > 0).ToList();
        if (serialEntries.Count > 0)
        {
            var kept = new List<PrinterConfig>();
            foreach (var e in list)
            {
                if (SerialKey(e).Length > 0 || !NameIsIp(e.Name)) { kept.Add(e); continue; }
                var match = serialEntries.FirstOrDefault(k =>
                    new[] { k.Ip, k.SecondAddress ?? "" }.Any(a =>
                        string.Equals(a.Trim(), e.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.Trim(), e.Ip.Trim(), StringComparison.OrdinalIgnoreCase)));
                if (match is null) { kept.Add(e); continue; }
                changed = true;
                Program.Log($"[identity] Purging blank-serial IP-named duplicate '{e.Name}' at {e.Ip} — matches '{match.Name}' by old/second/live address.");
                var idx = kept.IndexOf(match);
                var merged = match with
                {
                    AccessCode = string.IsNullOrWhiteSpace(match.AccessCode) ? e.AccessCode : match.AccessCode,
                    Mac = string.IsNullOrWhiteSpace(match.Mac) ? e.Mac : match.Mac,
                    SecondAddress = !string.IsNullOrWhiteSpace(match.SecondAddress) ? match.SecondAddress
                        : (!string.Equals(e.Name.Trim(), match.Ip.Trim(), StringComparison.OrdinalIgnoreCase) ? e.Name.Trim() : match.SecondAddress),
                };
                if (idx >= 0) kept[idx] = merged;
                serialEntries[serialEntries.IndexOf(match)] = merged;
                FtpsHealth.ClearForIdentityChange("serial:" + (match.Serial ?? "").Trim());
            }
            list = kept;
        }
        var outList = new List<PrinterConfig>();
        foreach (var group in list.GroupBy(SerialKey))
        {
            if (group.Key.Length == 0) { outList.AddRange(group); continue; }
            var entries = group.ToList();
            var keep = entries.OrderByDescending(Score).First();
            foreach (var twin in entries.Where(e => !ReferenceEquals(e, keep)))
            {
                changed = true;
                Program.Log($"[identity] Purging stale duplicate printer '{twin.Name}' at {twin.Ip} — same serial as '{keep.Name}' at {keep.Ip}; identity merges by serial.");
                // 2026.1213.1830-identity-sticky-live-ip: promote healed live IP.
                // Keep-entry at stale address (its IP == purged
                // twin's IP-as-name) must not stay primary with
                // live address demoted to second — that flip
                // retargeted FTPS/HMS each push. Twin's healed
                // IP becomes primary, stale stays fallback, and
                // stale-identity FTPS failures clear.
                var promote = NameIsIp(twin.Name)
                    && string.Equals(keep.Ip.Trim(), twin.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(twin.Ip.Trim(), keep.Ip.Trim(), StringComparison.OrdinalIgnoreCase);
                if (promote)
                {
                    Program.Log($"[identity] Promoting healed live address {twin.Ip.Trim()} to primary for '{keep.Name}' (stale {keep.Ip.Trim()} kept as fallback).");
                    keep = keep with { Ip = twin.Ip.Trim(), SecondAddress = keep.Ip.Trim() };
                    FtpsHealth.ClearForIdentityChange("serial:" + (keep.Serial ?? "").Trim());
                }
                keep = keep with
                {
                    AccessCode = string.IsNullOrWhiteSpace(keep.AccessCode) ? twin.AccessCode : keep.AccessCode,
                    Mac = string.IsNullOrWhiteSpace(keep.Mac) ? twin.Mac : keep.Mac,
                    SecondAddress = !string.IsNullOrWhiteSpace(keep.SecondAddress)
                        && !string.Equals(keep.SecondAddress.Trim(), keep.Ip.Trim(), StringComparison.OrdinalIgnoreCase) ? keep.SecondAddress
                        : (!string.Equals(twin.Ip.Trim(), keep.Ip.Trim(), StringComparison.OrdinalIgnoreCase) ? twin.Ip.Trim()
                            : (!string.Equals((twin.SecondAddress ?? "").Trim(), keep.Ip.Trim(), StringComparison.OrdinalIgnoreCase) ? twin.SecondAddress : null)),
                };
            }
            if (NameIsIp(keep.Name))
            {
                var model = ModelName(group.Key);
                if (model.Length > 0 && !list.Any(p => SerialKey(p) != group.Key
                        && string.Equals(p.Name.Trim(), model, StringComparison.OrdinalIgnoreCase)))
                {
                    Program.Log($"[identity] Renaming IP-named printer '{keep.Name}' at {keep.Ip} to '{model}' (serial-proven model name).");
                    keep = keep with { Name = model, SecondAddress = string.IsNullOrWhiteSpace(keep.SecondAddress) && !string.Equals(keep.Name.Trim(), keep.Ip.Trim(), StringComparison.OrdinalIgnoreCase) ? keep.Name.Trim() : keep.SecondAddress };
                    changed = true;
                }
            }
            outList.Add(keep);
        }
        return outList;
    }

    private static Dictionary<string, IPrinterAdapter> Build(IEnumerable<PrinterConfig> printers)
    {
        var byName = new Dictionary<string, IPrinterAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Canonicalize(printers, out _))
        {
            IPrinterAdapter adapter = p.Type switch
            {
                "bambu" => new BambuAdapter(p),
                "snapmaker" => new SnapmakerAdapter(p),
                _ => new GenericAdapter(p),
            };
            byName[p.Name] = adapter;
        }
        return byName;
    }

    public IReadOnlyList<IPrinterAdapter> All
    {
        get { lock (_gate) { return _byName.Values.ToList(); } }
    }

    public IPrinterAdapter? Find(string name)
    {
        lock (_gate)
        {
            if (_byName.TryGetValue(name, out var adapter)) return adapter;
            // 2026.1213.1646-live-ip-authoritative: normalized name identity —
            // dashboard 'Bambu P2S' / 'Bambu Lab P2S' must
            // resolve the adapter configured as 'P2S' (and
            // vice versa). Exact match above always wins;
            // normalized match only when UNIQUE.
            var key = NameKey(name);
            if (key.Length == 0) return null;
            var hits = _byName.Values.Where(a => NameKey(a.Name) == key).ToList();
            return hits.Count == 1 ? hits[0] : null;
        }
    }

    /// <summary>2026.1213.1646-live-ip-authoritative: dashboard printer_name_key
    /// twin — alnum only, brand prefix stripped.</summary>
    internal static string NameKey(string? name)
    {
        var k = new string((name ?? "").Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        foreach (var brand in new[] { "bambulab", "bambu", "snapmaker", "lab" })
        {
            if (k.StartsWith(brand, StringComparison.Ordinal) && k.Length > brand.Length)
            { k = k.Substring(brand.Length); break; }
        }
        return k;
    }

    /// <summary>2026.1213.1646-live-ip-authoritative: resolve by ANY address the
    /// adapter is known at — configured, live-proved,
    /// dashboard-recorded, or second address. A job
    /// carrying the stale configured address still finds
    /// its printer after the config primary was promoted
    /// to the live address (and vice versa).</summary>
    public IPrinterAdapter? FindByAddress(string? ip)
    {
        var host = (ip ?? "").Trim();
        if (host.Length == 0) return null;
        lock (_gate)
        {
            return _byName.Values.FirstOrDefault(a =>
                string.Equals(a.Ip, host, StringComparison.OrdinalIgnoreCase)
                || (a.LiveIp is not null && string.Equals(a.LiveIp, host, StringComparison.OrdinalIgnoreCase))
                || (a is BambuAdapter b && ((b.RecordedIp is not null && string.Equals(b.RecordedIp, host, StringComparison.OrdinalIgnoreCase))
                    || (b.SecondAddress is not null && string.Equals(b.SecondAddress, host, StringComparison.OrdinalIgnoreCase))))
                || (a is SnapmakerAdapter sn && sn.SecondAddress is not null && string.Equals(sn.SecondAddress, host, StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>2026.1206.1811-serial-matching: the
    /// normalization Worker.NormSerial uses for the
    /// access-code-verify match (Worker.cs:444, :954) —
    /// trim + lowercase. The serial index is keyed on
    /// this form, so a dashboard serial matches
    /// regardless of case or surrounding whitespace.</summary>
    internal static string NormSerialKey(string? serial) => (serial ?? "").Trim().ToLowerInvariant();

    /// <summary>2026.1206.1811-serial-matching: index the
    /// registry by the adapters' SerialKey, so a control
    /// can resolve by serial when the dashboard's name for
    /// the printer does not match the bridge-config name
    /// (the U1, configured as its IP "10.0.0.231", whose
    /// serial-key is the learned Moonraker hostname
    /// "lava"). Adapters whose SerialKey is empty are
    /// SKIPPED — an empty key must never match anything
    /// (an unlearned U1 hostname + empty config serial
    /// matches no serial). On a serial collision the first
    /// adapter wins; the bridge never substitutes, so a
    /// duplicate serial is a config error, not a reason
    /// to pick the later printer.</summary>
    private static Dictionary<string, IPrinterAdapter> BuildSerialIndex(IEnumerable<IPrinterAdapter> adapters)
    {
        var bySerial = new Dictionary<string, IPrinterAdapter>(StringComparer.OrdinalIgnoreCase);
        foreach (var adapter in adapters)
        {
            var serial = NormSerialKey(adapter.SerialKey);
            if (serial.Length == 0) continue;
            if (!bySerial.ContainsKey(serial)) bySerial[serial] = adapter;
        }
        return bySerial;
    }

    /// <summary>2026.1206.1811-serial-matching: the adapter
    /// whose SerialKey matches, normalized. Null for an
    /// empty serial and for an unknown serial — never a
    /// substitution.</summary>
    public IPrinterAdapter? FindBySerial(string serial)
    {
        var key = NormSerialKey(serial);
        if (key.Length == 0) return null;
        lock (_gate) { return _bySerial.TryGetValue(key, out var adapter) ? adapter : null; }
    }

    /// <summary>AUTO-START BUILD — swap the whole adapter
    /// set for a reloaded config (IP-change auto-detection
    /// only). The Worker keeps polling by printer NAME, and
    /// the statuses dictionary is keyed by name, so a rebuild
    /// never orphans a live printer row. Never called for
    /// any other reason.
    ///
    /// 2026.1129.1777-access-code-persist — CORRECTS the old
    /// claim that adapters are stateless: a BambuAdapter DOES
    /// hold runtime state, its adopted LAN access code (and
    /// whether the printer last refused it). A rebuild that
    /// dropped it threw the working code away on every move
    /// detection and second-address sync (the Nov 29 P2S
    /// outage). Reload therefore snapshots each Bambu
    /// adapter's runtime code + denial flag by NAME before
    /// the rebuild and re-applies it after, with one guard:
    /// when the rebuilt adapter's disk code is a DIFFERENT
    /// non-empty value than the one the old adapter was
    /// built with, the disk changed deliberately (an owner
    /// edit, or a proven code persisted since) and the new
    /// disk value stands. A rebuilt disk code that is empty
    /// or unchanged from the old build keeps the runtime
    /// code. ReloadGeneration counts rebuilds so the Worker
    /// can force a dashboard re-fetch on the tick after one.</summary>
    public long ReloadGeneration { get; private set; }

    public void Reload(IEnumerable<PrinterConfig> printers)
    {
        Dictionary<string, (string ConfigCode, string RuntimeCode, bool AuthDenied, string? LiveIp, string? RecordedIp)> saved;
        Dictionary<string, (string ConfigCode, string RuntimeCode, bool AuthDenied, string? LiveIp, string? RecordedIp)> savedBySerial;
        lock (_gate)
        {
            saved = _byName.Values.OfType<BambuAdapter>().ToDictionary(
                a => a.Name,
                a => (a.ConfigAccessCode, a.CurrentAccessCode, a.LastAuthDenied, a.LiveIp, a.RecordedIp),
                StringComparer.OrdinalIgnoreCase);
            // 2026.1213.1740-p2s-identity-serial-merge: identity rename ('10.0.0.125' -> P2S)
            // must not orphan runtime code/live address.
            savedBySerial = _byName.Values.OfType<BambuAdapter>()
                .Where(a => NormSerialKey(a.SerialKey).Length > 0)
                .GroupBy(a => NormSerialKey(a.SerialKey))
                .ToDictionary(g => g.Key, g => { var a = g.First(); return (a.ConfigAccessCode, a.CurrentAccessCode, a.LastAuthDenied, a.LiveIp, a.RecordedIp); },
                    StringComparer.OrdinalIgnoreCase);
        }
        var rebuilt = Build(printers);
        foreach (var adapter in rebuilt.Values.OfType<BambuAdapter>())
        {
            if (!saved.TryGetValue(adapter.Name, out var prior)
                && !savedBySerial.TryGetValue(NormSerialKey(adapter.SerialKey), out prior)) continue;
            // 2026.1213.1540: live/recorded address survives
            // the rebuild too (see RestoreLiveAddress) — a
            // rebuilt adapter must not revert FTPS to a stale
            // configured IP.
            adapter.RestoreLiveAddress(prior.LiveIp, prior.RecordedIp);
            if (string.IsNullOrEmpty(prior.RuntimeCode)) continue;
            var diskCode = adapter.CurrentAccessCode;
            if (string.IsNullOrEmpty(diskCode) || string.Equals(diskCode, prior.ConfigCode, StringComparison.Ordinal))
                adapter.RestoreAdoptedCode(prior.RuntimeCode, prior.AuthDenied);
            // Else the disk code changed since this adapter was built:
            // the new disk value stands (see the doc comment).
        }
        lock (_gate) { _byName = rebuilt; _bySerial = BuildSerialIndex(rebuilt.Values); ReloadGeneration++; }
    }
}
