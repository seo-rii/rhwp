using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rhwp.WinUI;

internal sealed class WindowsPrintJob : IDisposable
{
    private const uint LocalAndConnectedPrinters = 0x00000002 | 0x00000004;
    private const uint PrinterInfoLevel = 4;
    private const uint ModeOutput = 2;
    private const uint ModePrompt = 4;
    private const uint ModeInput = 8;
    private const int DialogOk = 1;
    private const int DialogCancel = 2;
    private const int ErrorInsufficientBuffer = 122;

    private const int HorzRes = 8;
    private const int VertRes = 10;
    private const int LogPixelsX = 88;
    private const int LogPixelsY = 90;
    private const int PhysicalWidth = 110;
    private const int PhysicalHeight = 111;
    private const int PhysicalOffsetX = 112;
    private const int PhysicalOffsetY = 113;
    private const int Halftone = 4;
    private const uint SrcCopy = 0x00CC0020;
    private const int ErrorCancelled = 1223;
    private const int SpUserAbort = -3;
    private const double PageUnitsPerInch = 96;
    private const double MaxRasterDpi = 300;

    private readonly PrinterDevice device;
    private readonly byte[]? driverSettings;

    private WindowsPrintJob(string name, PrinterDevice device, byte[]? driverSettings, PaperSize paper)
    {
        Name = name;
        this.device = device;
        this.driverSettings = driverSettings;
        Paper = paper;
    }

    public string Name { get; }
    public PaperSize Paper { get; }

    public static string[] ListPrinters()
    {
        bool empty = EnumPrintersW(LocalAndConnectedPrinters, null, PrinterInfoLevel, 0, 0,
            out uint required, out _);
        if (empty)
            return [];
        if (Marshal.GetLastPInvokeError() != ErrorInsufficientBuffer || required == 0)
            throw new Win32Exception();

        nint buffer = Marshal.AllocHGlobal(checked((int)required));
        try
        {
            if (!EnumPrintersW(LocalAndConnectedPrinters, null, PrinterInfoLevel, buffer, required,
                    out _, out uint count))
                throw new Win32Exception();

            int stride = Marshal.SizeOf<PrinterInfo>();
            var names = new List<string>();
            for (int index = 0; index < count; index++)
            {
                var info = Marshal.PtrToStructure<PrinterInfo>(buffer + checked(index * stride));
                if (Marshal.PtrToStringUni(info.Name) is { Length: > 0 } name)
                    names.Add(name);
            }

            uint length = 0;
            GetDefaultPrinterW(null, ref length);
            string? defaultName = null;
            if (length > 0)
            {
                var name = new StringBuilder(checked((int)length));
                if (GetDefaultPrinterW(name, ref length))
                    defaultName = name.ToString();
            }

            return names.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(name => StringComparer.OrdinalIgnoreCase.Equals(name, defaultName))
                .ThenBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static WindowsPrintJob Open(string name, byte[]? settings)
    {
        var device = new PrinterDevice(CreateDCW("WINSPOOL", name, null, settings));
        try
        {
            if (device.IsInvalid)
                throw new Win32Exception();
            int dpiX = GetDeviceCaps(device, LogPixelsX);
            int dpiY = GetDeviceCaps(device, LogPixelsY);
            int printableWidth = GetDeviceCaps(device, HorzRes);
            int printableHeight = GetDeviceCaps(device, VertRes);
            if (dpiX <= 0 || dpiY <= 0 || printableWidth <= 0 || printableHeight <= 0)
                throw new InvalidOperationException("프린터에서 인쇄 가능 영역을 확인할 수 없습니다.");

            int offsetX = Math.Max(0, GetDeviceCaps(device, PhysicalOffsetX));
            int offsetY = Math.Max(0, GetDeviceCaps(device, PhysicalOffsetY));
            var paper = new PaperSize(dpiX, dpiY,
                Math.Max(GetDeviceCaps(device, PhysicalWidth), checked(printableWidth + offsetX)),
                Math.Max(GetDeviceCaps(device, PhysicalHeight), checked(printableHeight + offsetY)),
                printableWidth, printableHeight, offsetX, offsetY);
            return new WindowsPrintJob(name, device, settings, paper);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public byte[]? ChoosePreferences(nint owner)
    {
        if (!OpenPrinterW(Name, out PrinterHandle printer, 0))
        {
            int error = Marshal.GetLastPInvokeError();
            printer?.Dispose();
            throw new Win32Exception(error);
        }

        using (printer)
        {
            int size = DocumentPropertiesW(owner, printer, Name, null, null, 0);
            if (size <= 0)
                throw new InvalidOperationException("프린터 속성을 읽을 수 없습니다.");

            var settings = new byte[size];
            int result = DocumentPropertiesW(owner, printer, Name, settings, driverSettings,
                ModeOutput | ModePrompt | (driverSettings is null ? 0 : ModeInput));
            return result switch
            {
                DialogOk => settings,
                DialogCancel => null,
                _ => throw new InvalidOperationException("프린터 속성을 열 수 없습니다."),
            };
        }
    }

    public static async Task<RenderedPage> RenderPageAsync(NativeWorkerDispatcher worker, PageInfo current,
        uint number, PaperSize? printerPaper, CancellationToken token)
    {
        PageInfo page = await worker.GetPageAsync(current, number - 1, token).ConfigureAwait(false);
        PaperSize paper = printerPaper ?? PaperSize.FromPage(page);
        double fit = Math.Min(1, Math.Min(paper.PrintableWidth * PageUnitsPerInch / paper.DpiX / page.Width,
            paper.PrintableHeight * PageUnitsPerInch / paper.DpiY / page.Height));
        int width = Math.Clamp((int)Math.Round(page.Width * fit * paper.DpiX / PageUnitsPerInch),
            1, paper.PrintableWidth);
        int height = Math.Clamp((int)Math.Round(page.Height * fit * paper.DpiY / PageUnitsPerInch),
            1, paper.PrintableHeight);
        int x = Math.Clamp((paper.Width - width) / 2 - paper.OffsetX, 0, paper.PrintableWidth - width);
        int y = Math.Clamp((paper.Height - height) / 2 - paper.OffsetY, 0, paper.PrintableHeight - height);

        double scale = Math.Min(Math.Min(MaxRasterDpi, Math.Max(paper.DpiX, paper.DpiY) * fit) / PageUnitsPerInch,
            (PageViewport.MaxRasterDimension - 2) / Math.Max(page.Width, page.Height));
        var viewport = new PageViewport(new RenderRegion(0, 0, page.Width, page.Height), scale, 1);
        PageFrame frame = await worker.RenderAsync(page, viewport, token).ConfigureAwait(false);
        return new RenderedPage(paper, frame, x, y, width, height);
    }

    public void Print(NativeWorkerDispatcher worker, PageInfo current, PageRange[] ranges,
        string title, CancellationToken token, Action<uint, uint> reportPages)
    {
        token.ThrowIfCancellationRequested();
        uint totalPages = checked((uint)ranges.Sum(range => (long)range.To - range.From + 1));
        uint completedPages = 0;
        var doc = new DocInfo { Size = Marshal.SizeOf<DocInfo>(), Name = title };
        AbortProcedure shouldContinue = (_, _) => token.IsCancellationRequested ? 0 : 1;
        bool started = false;
        try
        {
            Check(SetAbortProc(device, shouldContinue), "인쇄 취소 처리 설정", token);
            Check(StartDocW(device, ref doc), "인쇄 시작", token);
            started = true;
            reportPages(completedPages, totalPages);
            foreach (PageRange range in ranges)
            {
                for (ulong number = range.From; number <= range.To; number++)
                {
                    token.ThrowIfCancellationRequested();
                    RenderedPage page = RenderPageAsync(worker, current, (uint)number, Paper, token)
                        .GetAwaiter().GetResult();
                    SpoolPage(page, token);
                    reportPages(++completedPages, totalPages);
                }
            }

            token.ThrowIfCancellationRequested();
            Check(EndDoc(device), "인쇄 완료", token);
            started = false;
        }
        finally
        {
            if (started)
                AbortDoc(device);
            GC.KeepAlive(shouldContinue);
        }
    }

    private void SpoolPage(RenderedPage page, CancellationToken token)
    {
        PageFrame frame = page.Frame;
        // The worker returns top-down premultiplied BGRA. BI_RGB ignores alpha,
        // so composite any transparent pixels onto the white paper first.
        byte[] pixels = frame.Bgra;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int white = 255 - pixels[i + 3];
            if (white == 0)
                continue;
            pixels[i] = (byte)(pixels[i] + white);
            pixels[i + 1] = (byte)(pixels[i + 1] + white);
            pixels[i + 2] = (byte)(pixels[i + 2] + white);
            pixels[i + 3] = 255;
        }

        var bitmap = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = frame.PixelWidth,
            Height = -frame.PixelHeight,
            Planes = 1,
            BitCount = 32,
        };
        token.ThrowIfCancellationRequested();
        Check(StartPage(device), "인쇄 쪽 시작", token);
        if (SetStretchBltMode(device, Halftone) != 0)
            SetBrushOrgEx(device, 0, 0, 0);
        Check(StretchDIBits(device, page.X, page.Y, page.Width, page.Height, 0, 0, frame.PixelWidth, frame.PixelHeight,
            pixels, ref bitmap, 0, SrcCopy), "인쇄 쪽 그리기", token);
        Check(EndPage(device), "인쇄 쪽 완료", token);
    }

    private static void Check(int result, string operation, CancellationToken token)
    {
        if (result > 0)
            return;
        int error = Marshal.GetLastPInvokeError();
        token.ThrowIfCancellationRequested();
        if (error == ErrorCancelled || result == SpUserAbort)
            throw new OperationCanceledException();
        throw new Win32Exception(error, $"{operation} 단계에서 Windows 인쇄 오류가 발생했습니다. ({result}, {error})");
    }

    public void Dispose() => device.Dispose();

    internal readonly record struct PageRange(uint From, uint To)
    {
        public const int MaxRanges = 32;

        public bool Contains(uint number) => number >= From && number <= To;

        public static PageRange[] Parse(string text, uint pageCount)
        {
            string[] parts = text.Split(',');
            if (parts.Length > MaxRanges)
                return [];

            var ranges = new List<PageRange>(parts.Length);
            foreach (string part in parts)
            {
                string[] bounds = part.Split('-');
                if (bounds.Length > 2 || !ParseNumber(bounds[0], out uint first))
                    return [];
                uint last = first;
                if (bounds.Length == 2 && !ParseNumber(bounds[1], out last))
                    return [];
                if (first == 0 || last < first || last > pageCount)
                    return [];
                ranges.Add(new(first, last));
            }

            ranges.Sort((left, right) => left.From.CompareTo(right.From));
            var merged = new List<PageRange>(ranges.Count);
            foreach (PageRange range in ranges)
            {
                if (merged.Count > 0 && range.From <= (ulong)merged[^1].To + 1)
                    merged[^1] = new(merged[^1].From, Math.Max(merged[^1].To, range.To));
                else
                    merged.Add(range);
            }

            return merged.ToArray();
        }

        private static bool ParseNumber(string text, out uint number) =>
            uint.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    internal readonly record struct PaperSize(int DpiX, int DpiY, int Width, int Height,
        int PrintableWidth, int PrintableHeight, int OffsetX, int OffsetY)
    {
        public double WidthInches => (double)Width / DpiX;
        public double HeightInches => (double)Height / DpiY;

        public static PaperSize FromPage(PageInfo page)
        {
            int width = Math.Max(1, (int)Math.Ceiling(page.Width));
            int height = Math.Max(1, (int)Math.Ceiling(page.Height));
            return new PaperSize((int)PageUnitsPerInch, (int)PageUnitsPerInch, width, height, width, height, 0, 0);
        }
    }

    internal sealed record RenderedPage(PaperSize Paper, PageFrame Frame, int X, int Y, int Width, int Height);

    private sealed class PrinterDevice : SafeHandleZeroOrMinusOneIsInvalid
    {
        public PrinterDevice(nint handle) : base(ownsHandle: true) => SetHandle(handle);

        protected override bool ReleaseHandle() => DeleteDC(handle);
    }

    private sealed class PrinterHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public PrinterHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle() => ClosePrinter(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo
    {
        public nint Name;
        public nint Server;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo
    {
        public int Size;
        public string Name;
        public nint Output;
        public nint DataType;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint ImageSize;
        public int XPixelsPerMeter;
        public int YPixelsPerMeter;
        public uint ColorsUsed;
        public uint ImportantColors;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int AbortProcedure(nint device, int error);

    [DllImport("winspool.drv", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumPrintersW(uint flags, string? name, uint level, nint buffer,
        uint size, out uint required, out uint count);

    [DllImport("winspool.drv", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDefaultPrinterW(StringBuilder? name, ref uint size);

    [DllImport("winspool.drv", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenPrinterW(string name, out PrinterHandle printer, nint defaults);

    [DllImport("winspool.drv", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClosePrinter(nint printer);

    [DllImport("winspool.drv", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int DocumentPropertiesW(nint owner, PrinterHandle printer, string name,
        [Out] byte[]? output, [In] byte[]? input, uint mode);

    [DllImport("gdi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDCW(string driver, string name, string? port, [In] byte[]? settings);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint device);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetDeviceCaps(PrinterDevice device, int index);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int SetAbortProc(PrinterDevice device, AbortProcedure procedure);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int StartDocW(PrinterDevice device, ref DocInfo info);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int StartPage(PrinterDevice device);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int SetStretchBltMode(PrinterDevice device, int mode);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int SetBrushOrgEx(PrinterDevice device, int x, int y, nint previous);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int StretchDIBits(PrinterDevice device, int x, int y, int width, int height,
        int sourceX, int sourceY, int sourceWidth, int sourceHeight, [In] byte[] pixels,
        ref BitmapInfoHeader bitmap, uint usage, uint operation);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int EndPage(PrinterDevice device);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int EndDoc(PrinterDevice device);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int AbortDoc(PrinterDevice device);
}
