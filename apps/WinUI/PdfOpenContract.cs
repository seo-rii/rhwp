using System.Text.Json;

namespace Rhwp.WinUI;

internal enum PdfOpenLayout { Fidelity, Editable }

internal static class PdfOpenContract
{
    public const string NotPdfMessage = "PDF 파일이 아닙니다. HWP·HWPX 문서는 열기에서 선택하세요.";

    private static readonly (string Code, string Reason)[] failures =
    [
        ("PDF_TEXT_UNSUPPORTED", "이 PDF의 글자 그리기 방식은 아직 지원하지 않습니다."),
        ("PDF_PASSWORD", "암호가 걸린 PDF는 열 수 없습니다."),
        ("PDF_ENCRYPTION_UNSUPPORTED", "지원하지 않는 방식으로 암호화된 PDF입니다."),
        ("PDF_RESOURCE", "PDF가 가져오기 한도를 넘습니다."),
        ("PDF_PARSE_FAILED", "손상되었거나 올바르지 않은 PDF입니다."),
        ("PDF_INVALID_INPUT", "손상되었거나 올바르지 않은 PDF입니다."),
        ("_UNSUPPORTED", "이 PDF에는 아직 지원하지 않는 내용이 있습니다."),
    ];

    // The file name is only a hint. An HWP-named PDF must still open as a
    // PDF, and must never become the path a plain save replaces.
    public static bool IsPdf(ReadOnlySpan<byte> contents) => contents.StartsWith("%PDF-"u8);

    public static string WireName(PdfOpenLayout layout) =>
        layout == PdfOpenLayout.Editable ? "editable" : "fidelity";

    public static string Label(PdfOpenLayout layout) =>
        layout == PdfOpenLayout.Editable ? "PDF 편집용" : "PDF 원래 배치";

    public static bool Supports(JsonElement capabilities, PdfOpenLayout layout)
    {
        if (!capabilities.TryGetProperty("pdfImportLayouts", out JsonElement layouts) ||
            layouts.ValueKind != JsonValueKind.Array)
            return false;

        string name = WireName(layout);
        foreach (JsonElement item in layouts.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() == name)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Chooses the option sent with <c>workerOpen</c>. A library that predates
    /// the option still opens a PDF by detecting the format, so ordinary
    /// opening falls back to that; the editing request has no fallback.
    /// </summary>
    public static PdfOpenLayout? Select(JsonElement capabilities, bool editable)
    {
        if (!editable)
            return Supports(capabilities, PdfOpenLayout.Fidelity) ? PdfOpenLayout.Fidelity : null;
        if (!Supports(capabilities, PdfOpenLayout.Editable))
            throw new NotSupportedException("이 Native 라이브러리는 PDF 편집용 열기를 지원하지 않습니다.");
        return PdfOpenLayout.Editable;
    }

    public static string Explain(string message)
    {
        foreach ((string code, string reason) in failures)
        {
            if (message.Contains(code, StringComparison.Ordinal))
                return $"{reason} ({message})";
        }
        return message;
    }

    public static string PageLimitMessage(uint pageCount, int maxPages) =>
        $"PDF는 한 번에 최대 {maxPages}쪽까지 내보낼 수 있습니다. {pageCount}쪽 문서는 저장하지 않았습니다.";

    public static string ByteLimitMessage(int maxOutputBytes) =>
        $"PDF 출력이 한도({maxOutputBytes / (1024 * 1024)} MiB)를 넘어 저장하지 않았습니다.";
}
