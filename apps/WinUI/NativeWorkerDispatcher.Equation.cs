using System.Text.Json;

namespace Rhwp.WinUI;

internal sealed record NativeEquationLimits(int ScriptBytes, int MinimumSize, int MaximumSize, bool SupportsColor,
    bool SupportsInline = false);

internal sealed record NativeEquationAddress(uint Section, uint Paragraph, uint Control);
internal sealed record NativeEquationProperties(string? Script, uint FontSize);
internal sealed record NativeEquationObject(NativeEquationAddress Address, CaretBounds Bounds, bool Editable,
    NativeEquationProperties Properties);

internal sealed partial class NativeWorkerDispatcher
{
    internal bool EquationPropertiesAvailable { get; private set; }

    internal Task<EditResult> UpdateEquationAsync(DocumentTarget expected, NativeEquationAddress address,
        string script, int fontSize, CancellationToken cancellation) => Dispatch(token =>
            AdoptEditOutcome(expected, SubmitEditCommand(expected,
                new { command = "updateEquationObject", equation = address, properties = new { script, fontSize } }, token)), cancellation);

    private static NativeEquationLimits? ReadEquationLimits(JsonElement capabilities)
    {
        if (!HasCapability(capabilities, "insertEquation"))
            return null;

        var limits = new NativeEquationLimits(capabilities.GetProperty("maxEquationScriptBytes").GetInt32(),
            capabilities.GetProperty("minEquationFontSize").GetInt32(),
            capabilities.GetProperty("maxEquationFontSize").GetInt32(), HasCapability(capabilities, "equationColor"),
            HasCapability(capabilities, "inlineEquation"));
        if (limits.ScriptBytes < 1 || limits.MinimumSize < 1 || limits.MinimumSize > limits.MaximumSize)
            throw new InvalidDataException("Native 수식 입력 제한이 올바르지 않습니다.");

        return limits;
    }

    /// <summary>inline이면 수식을 문장 안에 넣는다. 아니면 수식만 든 문단을 새로 만든다.</summary>
    public Task<EditResult> InsertEquationAsync(DocumentTarget expected, string script, int fontSize, uint? color,
        CancellationToken cancellation, bool inline = false) =>
        Dispatch(token => AdoptEditOutcome(expected, SubmitEditCommand(expected, inline
            ? new { command = "insertEquation", script, fontSize, color, inline }
            : EquationCommand(script, fontSize, color), token)), cancellation);

    public Task<PageFrame?> RenderEquationPreviewAsync(string script, int fontSize, uint? color, double deviceScale,
        CancellationToken cancellation) =>
        Dispatch(token => RenderEquationPreview(script, fontSize, color, deviceScale, token), cancellation);

    private static object EquationCommand(string script, int fontSize, uint? color) =>
        color is uint value
            ? new { command = "insertEquation", script, fontSize, color = value }
            : new { command = "insertEquation", script, fontSize };

    private PageFrame? RenderEquationPreview(string script, int fontSize, uint? color, double deviceScale,
        CancellationToken cancellation)
    {
        // Insert into a separate blank document so the preview uses the same
        // equation and Skia rendering path without touching the live edit session.
        ulong previewWorker = CreateWorker();
        try
        {
            var opened = Read<NativeDocumentInfo>(Submit(previewWorker, new { op = "new" },
                cancellation, interactive: true).GetProperty("info"));
            var position = new TextPosition(0, 0, 0, []);
            var selection = new TextSelection(position, position);
            Submit(previewWorker, new { op = "beginEdit", target = opened.Target, selection },
                cancellation, interactive: true);
            JsonElement inserted = Submit(previewWorker, new
            {
                op = "executeCommand", target = opened.Target,
                command = EquationCommand(script, fontSize, color),
            }, cancellation, interactive: true);
            EditOutcome outcome = Read<EditOutcome>(inserted.GetProperty("outcome"));
            var edited = new DocumentTarget(opened.DocumentId, outcome.Revision);
            PageInfo page = ReadPage(previewWorker, edited, opened.FontGeneration, 0, opened.PageCount, cancellation);
            PageViewport viewport = PageViewport.Visible(page, 0, 0, page.Width, page.Height, 1, deviceScale)
                ?? throw new InvalidDataException("수식 미리보기 영역이 올바르지 않습니다.");
            return CropEquationPreview(Render(previewWorker, page, viewport, cancellation), cancellation);
        }
        finally
        {
            CloseWorker(previewWorker);
        }
    }

    private static PageFrame? CropEquationPreview(PageFrame frame, CancellationToken cancellation)
    {
        // The scratch page is white and the equation is its only content.
        // Keep the native raster scale while removing the blank page margins.
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        int left = width, top = height, right = -1, bottom = -1;
        byte[] bgra = frame.Bgra;
        for (int y = 0; y < height; y++)
        {
            cancellation.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int offset = (width * y + x) * 4;
                if (bgra[offset + 3] == 0 ||
                    (bgra[offset] == 255 && bgra[offset + 1] == 255 && bgra[offset + 2] == 255))
                    continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = y;
            }
        }

        if (right < left)
            return null;

        int croppedWidth = right - left + 1;
        int croppedHeight = bottom - top + 1;
        var pixels = new byte[croppedWidth * croppedHeight * 4];
        for (int y = 0; y < croppedHeight; y++)
            Buffer.BlockCopy(bgra, (width * (top + y) + left) * 4, pixels, y * croppedWidth * 4, croppedWidth * 4);

        return new PageFrame(croppedWidth, croppedHeight, 0, 0, frame.DeviceScale, pixels);
    }
}
