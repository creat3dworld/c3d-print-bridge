// C3D Print Bridge — thermal printer state (2026.1207.1648,
// CONTRACT.md §F.22 / §S.6).
//
// The label printer's live state (online / offline / out of
// paper / paused / error), read from the Windows spooler
// (winspool.drv PRINTER_INFO_2 Status flags) — the same
// source the dashboard's label-printer registry needs for
// its thermal card. Pure P/Invoke, no new references. Never
// throws: any failure reads as "unknown" and the caller
// proceeds (a status check must never block a print). On
// non-Windows the state is always "unknown".

using System.Runtime.InteropServices;

namespace C3DBridge;

public sealed record ThermalPrinterStateResult(string Status, string Detail, bool Found)
{
    public bool IsUsable => Found && Status == "online";
}

public static class ThermalPrinterState
{
    // PRINTER_INFO_2 Status flags (winspool.h).
    private const uint PRINTER_STATUS_PAUSED = 0x00000001;
    private const uint PRINTER_STATUS_ERROR = 0x00000002;
    private const uint PRINTER_STATUS_PENDING_DELETION = 0x00000004;
    private const uint PRINTER_STATUS_PAPER_JAM = 0x00000008;
    private const uint PRINTER_STATUS_PAPER_OUT = 0x00000010;
    private const uint PRINTER_STATUS_MANUAL_FEED = 0x00000020;
    private const uint PRINTER_STATUS_PAPER_PROBLEM = 0x00000040;
    private const uint PRINTER_STATUS_OFFLINE = 0x00000080;
    private const uint PRINTER_STATUS_IO_ACTIVE = 0x00000100;
    private const uint PRINTER_STATUS_BUSY = 0x00000200;
    private const uint PRINTER_STATUS_PRINTING = 0x00000400;
    private const uint PRINTER_STATUS_OUTPUT_BIN_FULL = 0x00000800;
    private const uint PRINTER_STATUS_NOT_AVAILABLE = 0x00001000;
    private const uint PRINTER_STATUS_WAITING = 0x00002000;
    private const uint PRINTER_STATUS_PROCESSING = 0x00004000;
    private const uint PRINTER_STATUS_INITIALIZING = 0x00008000;
    private const uint PRINTER_STATUS_WARMING_UP = 0x00010000;
    private const uint PRINTER_STATUS_TONER_LOW = 0x00020000;
    private const uint PRINTER_STATUS_NO_TONER = 0x00040000;
    private const uint PRINTER_STATUS_PAGE_PUNT = 0x00080000;
    private const uint PRINTER_STATUS_USER_INTERVENTION = 0x00100000;
    private const uint PRINTER_STATUS_OUT_OF_MEMORY = 0x00200000;
    private const uint PRINTER_STATUS_DOOR_OPEN = 0x00400000;
    private const uint PRINTER_STATUS_SERVER_UNKNOWN = 0x00800000;
    private const uint PRINTER_STATUS_POWER_SAVE = 0x01000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PRINTER_INFO_2
    {
        public string pServerName;
        public string pPrinterName;
        public string pShareName;
        public string pPortName;
        public string pDriverName;
        public string pComment;
        public string pLocation;
        public IntPtr pDevMode;
        public string pSepFile;
        public string pPrintProcessor;
        public string pDatatype;
        public string pParameters;
        public IntPtr pSecurityDescriptor;
        public uint Attributes;
        public uint Priority;
        public uint DefaultPriority;
        public uint StartTime;
        public uint UntilTime;
        public uint Status;
        public uint cJobs;
        public uint AveragePPM;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool GetPrinter(IntPtr hPrinter, uint level, IntPtr pPrinter, uint cbBuf, out uint pcbNeeded);

    /// <summary>Read one printer's spooler state. Never
    /// throws: "unknown" on any failure (including
    /// non-Windows). Found=false means the queue does not
    /// exist on this PC at all.</summary>
    public static ThermalPrinterStateResult GetState(string printerName)
    {
        if (string.IsNullOrWhiteSpace(printerName) || !OperatingSystem.IsWindows())
            return new ThermalPrinterStateResult("unknown", "Printer state is not available on this platform.", false);
        IntPtr handle = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(printerName.Trim(), out handle, IntPtr.Zero) || handle == IntPtr.Zero)
                return new ThermalPrinterStateResult("not_found", $"Printer '{printerName}' was not found on this PC.", false);
            if (!GetPrinter(handle, 2, IntPtr.Zero, 0, out var needed) || needed == 0)
                return new ThermalPrinterStateResult("unknown", $"Printer '{printerName}' exists but its status could not be read.", true);
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!GetPrinter(handle, 2, buffer, needed, out _))
                    return new ThermalPrinterStateResult("unknown", $"Printer '{printerName}' exists but its status could not be read.", true);
                var info = Marshal.PtrToStructure<PRINTER_INFO_2>(buffer);
                return FromStatus(info.Status, printerName);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            return new ThermalPrinterStateResult("unknown", $"Printer state check failed: {ex.Message}", false);
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                try { ClosePrinter(handle); } catch { /* best effort */ }
            }
        }
    }

    private static ThermalPrinterStateResult FromStatus(uint status, string printerName)
    {
        var flags = new List<string>();
        void Add(uint flag, string name) { if ((status & flag) != 0) flags.Add(name); }
        Add(PRINTER_STATUS_OFFLINE, "offline");
        Add(PRINTER_STATUS_PAPER_OUT, "paper out");
        Add(PRINTER_STATUS_PAPER_JAM, "paper jam");
        Add(PRINTER_STATUS_PAUSED, "paused");
        Add(PRINTER_STATUS_ERROR, "error");
        Add(PRINTER_STATUS_NOT_AVAILABLE, "not available");
        Add(PRINTER_STATUS_DOOR_OPEN, "door open");
        Add(PRINTER_STATUS_NO_TONER, "no toner");
        Add(PRINTER_STATUS_TONER_LOW, "toner low");
        Add(PRINTER_STATUS_OUT_OF_MEMORY, "out of memory");
        Add(PRINTER_STATUS_USER_INTERVENTION, "needs attention");
        Add(PRINTER_STATUS_SERVER_UNKNOWN, "server unknown");
        Add(PRINTER_STATUS_POWER_SAVE, "power save");
        var detail = flags.Count == 0
            ? $"Printer '{printerName}' is ready."
            : $"Printer '{printerName}': {string.Join(", ", flags)}.";
        // Order matters: paper-out and offline are the states
        // the retry logic and the dashboard card act on; a
        // paused printer is not offline, it is waiting.
        string state;
        if ((status & PRINTER_STATUS_OFFLINE) != 0 || (status & PRINTER_STATUS_NOT_AVAILABLE) != 0 || (status & PRINTER_STATUS_SERVER_UNKNOWN) != 0)
            state = "offline";
        else if ((status & PRINTER_STATUS_PAPER_OUT) != 0)
            state = "out_of_paper";
        else if ((status & PRINTER_STATUS_PAUSED) != 0)
            state = "paused";
        else if ((status & (PRINTER_STATUS_ERROR | PRINTER_STATUS_PAPER_JAM | PRINTER_STATUS_PAPER_PROBLEM | PRINTER_STATUS_DOOR_OPEN | PRINTER_STATUS_NO_TONER | PRINTER_STATUS_OUT_OF_MEMORY | PRINTER_STATUS_USER_INTERVENTION)) != 0)
            state = "error";
        else
            state = "online";
        return new ThermalPrinterStateResult(state, detail, true);
    }
}
