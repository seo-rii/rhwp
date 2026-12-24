using System.Text.Json;
using System.Text.Json.Serialization;
using Rhwp.WinUI;

/// <summary>화면에 표시된 첫 쪽을 네이티브 렌더러가 같은 배율로 그린 쪽과 비교한다.</summary>
internal static class PageSharpness
{
    private sealed record Shot(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("percent")] double Percent,
        [property: JsonPropertyName("dpi")] double Dpi,
        [property: JsonPropertyName("width")] int Width,
        [property: JsonPropertyName("height")] int Height,
        [property: JsonPropertyName("raw")] string Raw);

    private sealed record Gray(int Width, int Height, byte[] Pixels)
    {
        internal int At(int x, int y) => Pixels[y * Width + x];
        internal bool Has(int x, int y, int size) => x >= 0 && y >= 0 && x + size <= Width && y + size <= Height;
    }

    private const int Patch = 160;
    private static double Drawn;
    private static int Tiles;

    internal static async Task RunAsync(string document, string shotsPath)
    {
        var shots = JsonSerializer.Deserialize<Shot[]>(File.ReadAllText(shotsPath).TrimStart('\uFEFF'))!;
        var worker = new NativeWorkerDispatcher();
        PageInfo page = (await worker.OpenWithLocationAsync(document, default)).Page;
        while (!page.PageCountComplete)
        {
            await Task.Delay(100);
            page = await worker.RefreshViewportAsync(page, default) ?? page;
        }
        var results = new List<object>();
        foreach (Shot shot in shots)
        {
            Gray screen = ToGray(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(shotsPath)!, shot.Raw)), shot.Width, shot.Height);
            // 상태 표시줄의 배율은 정수 %로 반올림된다. 앱의 단계(키 1.25배, 휠 1.1배)로 만들 수 있는 정확한 배율을 모두 대조한다.
            double scale = 0; Gray sheet = null!; (int X, int Y) shift = default; double best = -1;
            foreach (double zoom in Zooms(shot.Percent))
            {
                Gray drawn = await RenderAsync(worker, page, zoom * shot.Dpi);
                (int, int) found = Locate(screen, drawn);
                double same = Score(screen, drawn, found);
                if (same > best) (best, scale, sheet, shift) = (same, zoom * shot.Dpi, drawn, found);
            }
            var measured = Measure(screen, sheet, shift);
            results.Add(new { shot.Name, shot.Percent, zoom = Math.Round(scale / shot.Dpi * 100, 4), measured.patches, measured.sharpness, measured.same });
            Console.WriteLine($"{shot.Name,-22} {shot.Percent,5}% zoom {scale / shot.Dpi * 100:F3} patches {measured.patches,2} sharpness {measured.sharpness:F3} same {measured.same:F3}");
        }
        Console.WriteLine($"native tiles {Tiles}, {Drawn / Tiles:F2} ms each");
        File.WriteAllText(Path.ChangeExtension(shotsPath, ".result.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        await worker.CloseAsync();
    }

    private static IEnumerable<double> Zooms(double percent)
    {
        var zooms = new List<double> { percent / 100 };
        for (int key = -6; key <= 8; key++)
            for (int wheel = -8; wheel <= 8; wheel++)
            {
                double zoom = Math.Pow(1.25, key) * Math.Pow(1.1, wheel);
                if (Math.Abs(zoom * 100 - percent) <= 0.51 && zooms.All(known => Math.Abs(known / zoom - 1) > 1e-6)) zooms.Add(zoom);
            }
        return zooms;
    }

    // 앱과 같은 512픽셀 타일로 쪽 전체를 그려 잇는다.
    private static async Task<Gray> RenderAsync(NativeWorkerDispatcher worker, PageInfo page, double scale)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sheet = new Gray((int)Math.Ceiling(page.Width * scale), (int)Math.Ceiling(page.Height * scale), []);
        sheet = sheet with { Pixels = new byte[sheet.Width * sheet.Height] };
        foreach (PageTile tile in PageTile.Intersecting(new RenderRegion(0, 0, page.Width, page.Height), scale))
        {
            PageFrame frame = await worker.RenderAsync(page, tile.Viewport(page.Width, page.Height, scale, 1), default);
            Drawn += clock.Elapsed.TotalMilliseconds; Tiles++;
            int left = Math.Max(0, tile.Column * PageTile.Size - PageTile.SamplingBorder), top = Math.Max(0, tile.Row * PageTile.Size - PageTile.SamplingBorder);
            for (int y = 0; y < frame.PixelHeight; y++)
                for (int x = 0; x < frame.PixelWidth; x++)
                    if (left + x < sheet.Width && top + y < sheet.Height)
                        sheet.Pixels[(top + y) * sheet.Width + left + x] = frame.Bgra[(y * frame.PixelWidth + x) * 4 + 1];
            clock.Restart();
        }
        return sheet;
    }

    private static Gray ToGray(byte[] bgra, int width, int height)
    {
        var gray = new byte[width * height];
        for (int i = 0; i < gray.Length; i++) gray[i] = bgra[i * 4 + 1];
        return new Gray(width, height, gray);
    }

    // 배경은 기울기가 없으므로 글자만 남는다.
    private static double[] Profile(Gray image, bool rows, int from, int to)
    {
        var profile = new double[rows ? image.Height : image.Width];
        for (int y = rows ? 1 : Math.Max(1, from); y < (rows ? image.Height : Math.Min(image.Height, to)); y++)
            for (int x = 1; x < image.Width; x++)
                profile[rows ? y : x] += Math.Abs(image.At(x, y) - (rows ? image.At(x - 1, y) : image.At(x, y - 1)));
        return profile;
    }

    private static int BestLag(double[] screen, double[] sheet)
    {
        double best = double.NegativeInfinity; int lag = 0;
        for (int candidate = -screen.Length + 200; candidate < sheet.Length - 200; candidate++)
        {
            double xy = 0, xx = 0, yy = 0;
            int first = Math.Max(0, -candidate), last = Math.Min(screen.Length, sheet.Length - candidate);
            for (int i = first; i < last; i++)
            {
                double a = Math.Sqrt(screen[i]), b = Math.Sqrt(sheet[i + candidate]);
                xy += a * b; xx += a * a; yy += b * b;
            }
            double total = 0; for (int i = 0; i < screen.Length; i++) total += screen[i];
            double score = xy / Math.Sqrt(Math.Max(1, total) * Math.Max(1, yy));
            if (score > best) (best, lag) = (score, candidate);
        }
        return lag;
    }

    // 화면 (x, y)는 쪽 그림 (x + X, y + Y)에 놓인다.
    private static (int X, int Y) Locate(Gray screen, Gray sheet)
    {
        int y = BestLag(Profile(screen, true, 0, 0), Profile(sheet, true, 0, 0));
        int top = Math.Max(0, -y), bottom = Math.Min(screen.Height, sheet.Height - y);
        int x = BestLag(Profile(screen, false, top, bottom), Profile(sheet, false, top + y, bottom + y));
        var patches = Patches(screen, sheet, (x, y)).ToArray();
        if (patches.Length == 0) return (x, y);
        var (cx, cy) = patches[patches.Length / 2];
        var (dx, dy, _) = Refine(screen, sheet, cx, cy, (x, y), 8);
        return (x + dx, y + dy);
    }

    private static IEnumerable<(int X, int Y)> Patches(Gray screen, Gray sheet, (int X, int Y) shift)
    {
        for (int y = 8; y + Patch < screen.Height - 8; y += Patch)
            for (int x = 8; x + Patch < screen.Width - 30; x += Patch)
            {
                if (!sheet.Has(x + shift.X - 10, y + shift.Y - 10, Patch + 20) || x < 10 && shift.X < 0) continue;
                int ink = 0;
                for (int j = 0; j < Patch; j += 2)
                    for (int i = 0; i < Patch; i += 2)
                        if (sheet.At(x + shift.X + i, y + shift.Y + j) < 160) ink++;
                if (ink > Patch * Patch / 4 / 40) yield return (x, y);
            }
    }

    private static double Difference(Gray screen, Gray sheet, int x, int y, int sx, int sy)
    {
        long sum = 0;
        for (int j = 0; j < Patch; j++)
            for (int i = 0; i < Patch; i++)
            {
                int d = screen.At(x + i, y + j) - sheet.At(x + sx + i, y + sy + j);
                sum += d * d;
            }
        return sum;
    }

    private static (int Dx, int Dy, double Error) Refine(Gray screen, Gray sheet, int x, int y, (int X, int Y) shift, int radius)
    {
        (int, int, double) best = (0, 0, double.PositiveInfinity);
        for (int dy = -radius; dy <= radius; dy++)
            for (int dx = -radius; dx <= radius; dx++)
            {
                if (!sheet.Has(x + shift.X + dx, y + shift.Y + dy, Patch)) continue;
                double error = Difference(screen, sheet, x, y, shift.X + dx, shift.Y + dy);
                if (error < best.Item3) best = (dx, dy, error);
            }
        return best;
    }

    private static double Energy(Gray image, int x, int y)
    {
        double sum = 0;
        for (int j = 0; j < Patch - 1; j++)
            for (int i = 0; i < Patch - 1; i++)
            {
                double h = image.At(x + i + 1, y + j) - image.At(x + i, y + j), v = image.At(x + i, y + j + 1) - image.At(x + i, y + j);
                sum += h * h + v * v;
            }
        return sum;
    }

    private static double Score(Gray screen, Gray sheet, (int X, int Y) shift) => Measure(screen, sheet, shift).same;

    private static (int patches, double sharpness, double same) Measure(Gray screen, Gray sheet, (int X, int Y) shift)
    {
        var sharp = new List<double>(); var same = new List<double>();
        foreach (var (x, y) in Patches(screen, sheet, shift))
        {
            var (dx, dy, _) = Refine(screen, sheet, x, y, shift, 6);
            int sx = x + shift.X + dx, sy = y + shift.Y + dy, ink = 0, equal = 0;
            for (int j = 0; j < Patch; j++)
                for (int i = 0; i < Patch; i++)
                {
                    int a = screen.At(x + i, y + j), b = sheet.At(sx + i, sy + j);
                    if (a > 250 && b > 250) continue;
                    ink++;
                    if (Math.Abs(a - b) <= 4) equal++;
                }
            sharp.Add(Energy(screen, x, y) / Energy(sheet, sx, sy));
            same.Add(ink == 0 ? 1 : (double)equal / ink);
        }
        static double Median(List<double> values) { values.Sort(); return values.Count == 0 ? 0 : values[values.Count / 2]; }
        return (sharp.Count, Median(sharp), Median(same));
    }
}
