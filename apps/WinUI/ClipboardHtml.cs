using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Rhwp.WinUI;

/// <summary>다른 프로그램이 클립보드에 둔 HTML을 엔진이 받는 모양으로 다듬는다.</summary>
internal static partial class ClipboardHtml
{
    private const int MaxImageBytes = 12 * 1024 * 1024;

    [GeneratedRegex(@"<img\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImageTag();

    [GeneratedRegex(@"\bsrc\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)'|(?<url>[^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex Source();

    [GeneratedRegex(@"<(?:style|script|head)\b.*?</(?:style|script|head)\s*>|<!--.*?-->|<[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Markup();

    /// <summary>표나 그림이 있어 글 서식만 받는 붙여넣기로는 잃는 것이 있는 HTML.</summary>
    public static bool HasObjects(string html) =>
        html.Contains("<table", StringComparison.OrdinalIgnoreCase) ||
        html.Contains("<img", StringComparison.OrdinalIgnoreCase);

    /// <summary>글은 없고 문서에 넣을 수 없는 주소의 그림만 있는 HTML. 웹 화면에서 그림 하나를 복사하면 이렇다.</summary>
    public static bool IsUnreadableImageOnly(string html)
    {
        MatchCollection images = ImageTag().Matches(html);
        return images.Count != 0 && images.All(tag => !IsDataUrl(SourceOf(tag.Value))) &&
            string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(Markup().Replace(html, " ")).Replace('\u00a0', ' '));
    }

    /// <summary>
    /// 문서 프로그램이 임시 폴더에 풀어 둔 그림 파일을 data URI로 바꾼다. 웹 문서가 다른 폴더의
    /// 파일을 가리켜 문서에 몰래 넣지 못하도록 <paramref name="folder"/> 밖은 읽지 않고, 네트워크 주소도 열지 않는다.
    /// </summary>
    public static string EmbedImages(string html, string folder, int maxBytes)
    {
        long room = maxBytes - Encoding.UTF8.GetByteCount(html);
        return ImageTag().Replace(html, tag =>
        {
            Match source = Source().Match(tag.Value);
            if (!source.Success || ReadImage(source.Groups["url"].Value, folder) is not var (kind, bytes))
                return tag.Value;
            string data = $"src=\"data:image/{kind};base64,{Convert.ToBase64String(bytes)}\"";
            if (data.Length > room)
                return tag.Value;
            room -= data.Length;
            return string.Concat(tag.Value.AsSpan(0, source.Index), data, tag.Value.AsSpan(source.Index + source.Length));
        });
    }

    private static string SourceOf(string tag) => Source().Match(tag) is { Success: true } source
        ? WebUtility.HtmlDecode(source.Groups["url"].Value) : "";

    private static bool IsDataUrl(string url) => url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    private static (string Kind, byte[] Bytes)? ReadImage(string url, string folder)
    {
        if (!Uri.TryCreate(WebUtility.HtmlDecode(url), UriKind.Absolute, out Uri? address) || !address.IsFile || address.IsUnc)
            return null;
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
            var file = new FileInfo(Path.GetFullPath(address.LocalPath));
            if (!file.FullName.StartsWith(root, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !file.Exists || file.LinkTarget is not null || file.Length is <= 0 or > MaxImageBytes)
                return null;
            byte[] bytes = File.ReadAllBytes(file.FullName);
            return KindOf(bytes) is { } kind ? (kind, bytes) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? KindOf(ReadOnlySpan<byte> bytes) =>
        bytes.Length > 8 && bytes[0] == 0x89 && bytes[1..4].SequenceEqual("PNG"u8) ? "png" :
        bytes.Length > 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff ? "jpeg" :
        bytes.StartsWith("GIF8"u8) ? "gif" :
        bytes.StartsWith("BM"u8) ? "bmp" : null;
}
