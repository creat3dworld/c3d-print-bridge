// C3D Print Bridge — guided first-run setup wizard (Bridge V2b,
// §F.39).
//
// Tray-guided flow, step by step in plain words: pairing (the
// dashboard URL comes from the owner's own dashboard download
// package — bridge-setup.json next to the exe when present — and
// is REQUIRED, never assumed), adding printers (via the network
// scan), and one test step that checks each configured printer
// answers and is ready. A step that cannot complete says why, in
// plain words, and stops instead of guessing.
//
// Two honest limits, stated on the steps themselves:
//  * A scanned Bambu printer still needs its LAN access code
//    typed in Configure before it can connect — the scan cannot
//    learn it, and the wizard never invents one.
//  * The test step verifies the printer answers and is ready; it
//    does not print a test file. The bridge ships no built-in
//    test model, and inventing one would be guessing. The first
//    real print is sent from the dashboard, which is the normal
//    flow.

using System.Text.Json;
using System.Windows.Forms;

namespace C3DBridge;

public sealed class GuidedSetupForm : Form
{
    private GuidedSetupState _state = GuidedSetupFlow.Start();
    private bool _busy;

    private readonly Label _title = new();
    private readonly Label _help = new();
    private readonly Label _status = new();
    private readonly Button _back = new();
    private readonly Button _next = new();

    // Pairing step.
    private readonly Panel _pairingPanel = new();
    private readonly TextBox _dashboardUrl = new();
    private readonly TextBox _pairingCode = new();
    private readonly TextBox _machineName = new();
    private readonly TextBox _pin = new();

    // Printers step.
    private readonly Panel _printersPanel = new();
    private readonly ListBox _foundList = new();
    private readonly Button _scanButton = new();
    private List<DiscoveredPrinter> _discovered = new();
    private bool _printersSaved;

    // Test step.
    private readonly Panel _testPanel = new();
    private readonly Button _testButton = new();
    private bool _testPassed;
    private string _testDetail = "";

    // Done step.
    private readonly Panel _donePanel = new();

    public GuidedSetupForm()
    {
        Text = "C3D Print Bridge — Guided setup";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new System.Drawing.Size(540, 460);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;

        _title.Font = new System.Drawing.Font(_title.Font, System.Drawing.FontStyle.Bold);
        _title.AutoSize = true;
        _title.Location = new System.Drawing.Point(16, 14);
        _help.AutoSize = false;
        _help.Location = new System.Drawing.Point(16, 40);
        _help.Size = new System.Drawing.Size(496, 52);

        // Pairing panel: dashboard URL (required), pairing code,
        // machine name, optional bind PIN.
        BuildPairingPanel();
        BuildPrintersPanel();
        BuildTestPanel();
        _donePanel.Location = new System.Drawing.Point(16, 104);
        _donePanel.Size = new System.Drawing.Size(496, 250);
        var doneText = new Label
        {
            Text = "Setup is done. The bridge will restart with the new settings the next time it starts — or use the tray's Restart option now.\n\nSend your first print from the dashboard. If a printer does not answer, check it is on the same Wi-Fi as this PC and its access code is entered in Configure.",
            AutoSize = false,
            Location = new System.Drawing.Point(0, 0),
            Size = new System.Drawing.Size(496, 120),
        };
        _donePanel.Controls.Add(doneText);

        _status.AutoSize = false;
        _status.Location = new System.Drawing.Point(16, 360);
        _status.Size = new System.Drawing.Size(496, 40);

        _back.Text = "Back";
        _back.Location = new System.Drawing.Point(336, 410);
        _back.Size = new System.Drawing.Size(90, 28);
        _back.Click += (_, _) => { _state = GuidedSetupFlow.Back(_state); SetStatus(""); RenderStep(); };
        _next.Text = "Next";
        _next.Location = new System.Drawing.Point(432, 410);
        _next.Size = new System.Drawing.Size(90, 28);
        _next.Click += async (_, _) => await NextClickedAsync();

        Controls.Add(_title);
        Controls.Add(_help);
        Controls.Add(_pairingPanel);
        Controls.Add(_printersPanel);
        Controls.Add(_testPanel);
        Controls.Add(_donePanel);
        Controls.Add(_status);
        Controls.Add(_back);
        Controls.Add(_next);
        AcceptButton = _next;
        RenderStep();
    }

    private static string? ReadSetupFileDashboardUrl()
    {
        try
        {
            if (!File.Exists(FirstRunProvisioning.SetupPath)) return null;
            var setup = JsonSerializer.Deserialize<FirstRunProvisioning.SetupFile>(File.ReadAllText(FirstRunProvisioning.SetupPath));
            return string.IsNullOrWhiteSpace(setup?.DashboardUrl) ? null : setup.DashboardUrl.Trim();
        }
        catch
        {
            return null;
        }
    }

    private void BuildPairingPanel()
    {
        _pairingPanel.Location = new System.Drawing.Point(16, 104);
        _pairingPanel.Size = new System.Drawing.Size(496, 250);
        var y = 0;
        void AddRow(string labelText, TextBox box, string hint)
        {
            var label = new Label { Text = labelText, AutoSize = true, Location = new System.Drawing.Point(0, y) };
            box.Location = new System.Drawing.Point(0, y + 18);
            box.Size = new System.Drawing.Size(496, 23);
            var hintLabel = new Label { Text = hint, AutoSize = true, Location = new System.Drawing.Point(0, y + 44) };
            _pairingPanel.Controls.Add(label);
            _pairingPanel.Controls.Add(box);
            _pairingPanel.Controls.Add(hintLabel);
            y += 72;
        }
        // Prefill the dashboard URL from the downloaded setup
        // file when it is still present, else from the saved
        // config. The setup file is consumed on first start,
        // so it is usually already gone — the config is the
        // fallback, and a blank box means the owner types it.
        var setupUrl = ReadSetupFileDashboardUrl();
        var (cfg, _) = Config.Load();
        _dashboardUrl.Text = setupUrl ?? cfg?.DashboardBaseUrl ?? "";
        _machineName.Text = cfg?.BridgeName ?? Environment.MachineName;
        AddRow("Dashboard URL (required)", _dashboardUrl, "From your dashboard download package — e.g. https://your-shop.com");
        AddRow("Pairing code", _pairingCode, "From the dashboard, under Authorized Bridges — single-use, expires after 30 minutes.");
        AddRow("This PC's name", _machineName, "Shown on the dashboard so you can tell this bridge apart.");
        AddRow("Bind PIN (only if the dashboard asks for one)", _pin, "The 6-digit code shown on the dashboard — it changes every 90 seconds, so use the one showing now.");
    }

    private void BuildPrintersPanel()
    {
        _printersPanel.Location = new System.Drawing.Point(16, 104);
        _printersPanel.Size = new System.Drawing.Size(496, 250);
        _scanButton.Text = "Scan for printers";
        _scanButton.Location = new System.Drawing.Point(0, 0);
        _scanButton.Size = new System.Drawing.Size(150, 28);
        _scanButton.Click += async (_, _) => await ScanClickedAsync();
        _foundList.Location = new System.Drawing.Point(0, 38);
        _foundList.Size = new System.Drawing.Size(496, 150);
        var hint = new Label
        {
            Text = "Printers found on your network appear here. Pressing Next adds them to the bridge. A Bambu printer still needs its LAN access code typed in Configure before it can connect — the scan cannot learn it.",
            AutoSize = false,
            Location = new System.Drawing.Point(0, 196),
            Size = new System.Drawing.Size(496, 52),
        };
        _printersPanel.Controls.Add(_scanButton);
        _printersPanel.Controls.Add(_foundList);
        _printersPanel.Controls.Add(hint);
    }

    private void BuildTestPanel()
    {
        _testPanel.Location = new System.Drawing.Point(16, 104);
        _testPanel.Size = new System.Drawing.Size(496, 250);
        _testButton.Text = "Check my printers";
        _testButton.Location = new System.Drawing.Point(0, 0);
        _testButton.Size = new System.Drawing.Size(150, 28);
        _testButton.Click += async (_, _) => await TestClickedAsync();
        var hint = new Label
        {
            Text = "This checks each printer answers on the network and is ready to print. It does not print a test file — send your first print from the dashboard once this check passes.",
            AutoSize = false,
            Location = new System.Drawing.Point(0, 38),
            Size = new System.Drawing.Size(496, 52),
        };
        _testPanel.Controls.Add(_testButton);
        _testPanel.Controls.Add(hint);
    }

    private void RenderStep()
    {
        _title.Text = GuidedSetupFlow.StepTitle(_state.Step);
        _help.Text = GuidedSetupFlow.StepHelp(_state.Step);
        _pairingPanel.Visible = _state.Step == GuidedSetupStep.Pairing;
        _printersPanel.Visible = _state.Step == GuidedSetupStep.Printers;
        _testPanel.Visible = _state.Step == GuidedSetupStep.TestPrint;
        _donePanel.Visible = _state.Step == GuidedSetupStep.Done;
        _back.Enabled = _state.Step != GuidedSetupStep.Pairing && !_busy;
        _next.Enabled = !_busy;
        _next.Text = _state.Step switch
        {
            GuidedSetupStep.TestPrint => "Finish setup",
            GuidedSetupStep.Done => "Close",
            _ => "Next",
        };
    }

    private void SetStatus(string text, bool error = false)
    {
        _status.Text = text;
        _status.ForeColor = error
            ? System.Drawing.Color.DarkRed
            : System.Drawing.SystemColors.ControlText;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _back.Enabled = !busy && _state.Step != GuidedSetupStep.Pairing;
        _next.Enabled = !busy;
        _scanButton.Enabled = !busy;
        _testButton.Enabled = !busy;
    }

    private async Task NextClickedAsync()
    {
        if (_busy) return;
        try
        {
            SetBusy(true);
            if (_state.Step == GuidedSetupStep.Done)
            {
                Close();
                return;
            }
            var (ok, error) = _state.Step switch
            {
                GuidedSetupStep.Pairing => await RunPairingStepAsync(),
                GuidedSetupStep.Printers => await RunPrintersStepAsync(),
                GuidedSetupStep.TestPrint => _testPassed
                    ? (true, null)
                    : await RunTestStepAsync(),
                _ => (true, null),
            };
            if (!ok)
            {
                SetStatus(error ?? "That step did not complete.", error: true);
                return;
            }
            // Advance re-validates from the state, so the
            // step's values are written into the state first
            // (the step methods did that). The test step needs
            // its detail string, or Advance refuses to move.
            _state = _state.Step == GuidedSetupStep.TestPrint
                ? GuidedSetupFlow.Advance(_state, _testDetail)
                : GuidedSetupFlow.Advance(_state);
            if (_state.Error is not null)
            {
                SetStatus(_state.Error, error: true);
                return;
            }
            SetStatus("");
            RenderStep();
        }
        catch (Exception ex)
        {
            SetStatus($"Setup stopped: {ex.Message}", error: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<(bool Ok, string? Error)> RunPairingStepAsync()
    {
        var url = _dashboardUrl.Text.Trim();
        var code = _pairingCode.Text.Trim();
        var machine = _machineName.Text.Trim();
        var (valid, error) = GuidedSetupFlow.ValidatePairing(url, code, machine);
        if (!valid) return (false, error);
        SetStatus("Pairing with the dashboard…");
        // The pairing exchange may ask for a bind PIN (it
        // changes every 90 seconds). Route that prompt to a
        // small dialog instead of the console, which does not
        // exist in tray mode — a fresh PIN is asked for on
        // every retry, exactly like the console flow.
        var previousReader = FirstRunProvisioning.PinReader;
        FirstRunProvisioning.PinReader = () => PromptPin();
        try
        {
            var pin = string.IsNullOrWhiteSpace(_pin.Text) ? null : _pin.Text.Trim();
            var rc = await FirstRunProvisioning.RunPairingSetupAsync(code, url, machine, pin);
            if (rc != 0)
                return (false, "Pairing did not complete. Check the dashboard URL and pairing code — codes are single-use and expire after 30 minutes. If the dashboard asked for a bind PIN, use the one showing on the dashboard now (it changes every 90 seconds). Nothing was stored.");
            _state = _state with { DashboardUrl = url, PairingCode = code, MachineName = machine };
            SetStatus("Paired — the bridge key is stored on this PC.");
            return (true, null);
        }
        finally
        {
            FirstRunProvisioning.PinReader = previousReader;
        }
    }

    private string PromptPin()
    {
        using var dialog = new Form
        {
            Text = "Bind PIN",
            StartPosition = FormStartPosition.CenterParent,
            Size = new System.Drawing.Size(320, 150),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
        };
        var label = new Label { Text = "The dashboard asks for a bind PIN (6 digits, changes every 90 seconds). Enter the one showing on the dashboard now:", AutoSize = false, Location = new System.Drawing.Point(12, 10), Size = new System.Drawing.Size(280, 40) };
        var box = new TextBox { Location = new System.Drawing.Point(12, 54), Size = new System.Drawing.Size(280, 23) };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new System.Drawing.Point(136, 88), Size = new System.Drawing.Size(75, 26) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new System.Drawing.Point(217, 88), Size = new System.Drawing.Size(75, 26) };
        dialog.Controls.Add(label);
        dialog.Controls.Add(box);
        dialog.Controls.Add(ok);
        dialog.Controls.Add(cancel);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        return dialog.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : "";
    }

    private async Task ScanClickedAsync()
    {
        if (_busy) return;
        try
        {
            SetBusy(true);
            SetStatus("Scanning the network for printers…");
            var (cfg, _) = Config.Load();
            var dashboard = new DashboardClient(cfg?.DashboardBaseUrl ?? "", cfg?.BridgeName ?? "", Config.ReadKey(), cfg);
            var registry = new PrinterRegistry(cfg?.Printers ?? new List<PrinterConfig>());
            var reconciler = new IpReconciler(dashboard, registry);
            var discovery = new NetworkDiscovery(dashboard, registry, reconciler);
            var (scan, throttled) = await discovery.ScanNowAsync(CancellationToken.None);
            if (scan is null)
            {
                SetStatus(throttled ?? "The scan did not run — try again in a moment.", error: true);
                return;
            }
            _discovered = scan.Discovered.ToList();
            _foundList.Items.Clear();
            foreach (var d in _discovered)
                _foundList.Items.Add($"{d.Name ?? d.Model ?? d.PrinterType} — {d.Ip} ({d.Serial})");
            if (_foundList.Items.Count > 0) _foundList.SelectedIndex = 0;
            SetStatus(_discovered.Count == 0
                ? "No printers found. Check the printers are on and on the same Wi-Fi as this PC, then scan again."
                : $"Found {_discovered.Count} printer(s). Pick the one to test with, then press Next to add them.");
        }
        catch (Exception ex)
        {
            SetStatus($"The scan failed: {ex.Message}", error: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<(bool Ok, string? Error)> RunPrintersStepAsync()
    {
        if (_discovered.Count == 0)
        {
            await ScanClickedAsync();
            if (_discovered.Count == 0)
                return (false, "No printers were found on the network. Check the printers are on and on the same Wi-Fi as this PC, then try the scan again.");
        }
        var (valid, error) = GuidedSetupFlow.ValidatePrinters(_discovered.Count,
            _foundList.SelectedIndex >= 0 && _foundList.SelectedIndex < _discovered.Count
                ? _discovered[_foundList.SelectedIndex].Name ?? _discovered[_foundList.SelectedIndex].Serial
                : null);
        if (!valid) return (false, error);
        if (!_printersSaved)
        {
            var (cfg, loadError) = Config.Load();
            if (cfg is null) return (false, $"Could not read the bridge config ({loadError}) — nothing was added.");
            var added = 0;
            foreach (var d in _discovered)
            {
                var exists = cfg.Printers.Any(p =>
                    (!string.IsNullOrWhiteSpace(p.Serial) && string.Equals(p.Serial, d.Serial, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(p.Ip) && string.Equals(p.Ip, d.Ip, StringComparison.OrdinalIgnoreCase)));
                if (exists) continue;
                cfg.Printers.Add(new PrinterConfig
                {
                    Name = string.IsNullOrWhiteSpace(d.Name) ? (d.Model ?? d.PrinterType) : d.Name!,
                    Type = d.PrinterType,
                    Ip = d.Ip,
                    Serial = d.Serial,
                });
                added++;
            }
            Config.Save(cfg);
            _printersSaved = true;
            SetStatus(added == 0
                ? "Those printers were already in the bridge — nothing new to add."
                : $"Added {added} printer(s) to the bridge. A Bambu printer still needs its LAN access code typed in Configure before it can connect.");
        }
        // Written outside the save-once guard: going Back and
        // pressing Next again must still carry the values, or
        // Advance refuses to move.
        var selected = _foundList.SelectedIndex >= 0 && _foundList.SelectedIndex < _discovered.Count
            ? _discovered[_foundList.SelectedIndex].Name ?? _discovered[_foundList.SelectedIndex].Serial
            : _discovered[0].Name ?? _discovered[0].Serial;
        _state = _state with { PrintersFound = _discovered.Count, SelectedPrinter = selected };
        return (true, null);
    }

    private async Task TestClickedAsync()
    {
        if (_busy) return;
        try
        {
            SetBusy(true);
            SetStatus("Checking each printer…");
            var (ok, error) = await RunTestStepAsync();
            _testPassed = ok;
            SetStatus(ok
                ? "All configured printers answered and are ready. Press Finish setup, then send your first print from the dashboard."
                : error ?? "The check did not pass.", error: !ok);
        }
        catch (Exception ex)
        {
            SetStatus($"The check failed: {ex.Message}", error: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<(bool Ok, string? Error)> RunTestStepAsync()
    {
        var (cfg, loadError) = Config.Load();
        if (cfg is null) return (false, $"Could not read the bridge config ({loadError}).");
        if (cfg.Printers.Count == 0)
            return (false, "No printers are configured yet. Go back and scan for printers first.");
        var registry = new PrinterRegistry(cfg.Printers);
        var failures = new List<string>();
        var readyNames = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var adapter in registry.All)
        {
            try
            {
                var status = await adapter.GetStatusAsync(cts.Token);
                if (string.Equals(status.State, "offline", StringComparison.OrdinalIgnoreCase))
                {
                    failures.Add($"'{adapter.Name}' did not answer ({status.Detail ?? "offline"}). Check it is on and on the same Wi-Fi as this PC.");
                }
                else
                {
                    readyNames.Add($"'{adapter.Name}' ({status.State})");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"'{adapter.Name}' did not answer ({ex.Message}). Check it is on and on the same Wi-Fi as this PC.");
            }
        }
        if (failures.Count > 0)
        {
            _testDetail = "";
            return (false, string.Join(" ", failures));
        }
        _testDetail = $"{readyNames.Count} printer(s) answered and ready: {string.Join(", ", readyNames)}.";
        return (true, null);
    }
}
