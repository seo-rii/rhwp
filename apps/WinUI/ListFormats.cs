using System.Text;

namespace Rhwp.WinUI;

/// <summary>문단 번호와 글머리표의 본보기와 미리보기 글.</summary>
internal static class ListFormats
{
    internal const int Levels = 7;

    /// <summary>번호 모양 이름과 엔진의 코드.</summary>
    internal static readonly (string Label, byte Code)[] NumberShapes =
    [
        ("1, 2, 3", 0), ("①, ②, ③", 1), ("I, II, III", 2), ("i, ii, iii", 3), ("A, B, C", 4), ("a, b, c", 5),
        ("Ⓐ, Ⓑ, Ⓒ", 6), ("ⓐ, ⓑ, ⓒ", 7), ("가, 나, 다", 8), ("㉮, ㉯, ㉰", 9), ("ㄱ, ㄴ, ㄷ", 10), ("㉠, ㉡, ㉢", 11),
        ("일, 이, 삼", 12), ("一, 二, 三", 13), ("㊀, ㊁, ㊂", 14), ("갑, 을, 병", 15), ("甲, 乙, 丙", 16),
    ];

    /// <summary>자주 쓰는 번호 목록. 각 줄이 한 수준이다.</summary>
    internal static readonly (string Format, byte Code)[][] Presets =
    [
        [("^1.", 0), ("^2.", 8), ("^3)", 0), ("^4)", 8), ("(^5)", 0), ("(^6)", 8), ("^7", 1)],
        [("^1.", 0), ("^2.", 0), ("^3.", 0), ("^4.", 0), ("^5.", 0), ("^6.", 0), ("^7.", 0)],
        [("^1.", 2), ("^2.", 4), ("^3.", 0), ("^4.", 5), ("(^5)", 0), ("(^6)", 5), ("^7", 1)],
        [("제^1장", 0), ("제^2절", 0), ("^3.", 0), ("^4.", 8), ("^5)", 0), ("^6)", 8), ("(^7)", 0)],
        [("^1", 13), ("^2", 13), ("^3", 13), ("^4", 13), ("^5", 13), ("^6", 13), ("^7", 13)],
        [("^1", 1), ("^2", 1), ("^3", 1), ("^4", 1), ("^5", 1), ("^6", 1), ("^7", 1)],
    ];

    /// <summary>보여 줄 글머리표와 문서에 저장할 글자. 한컴은 그림 글꼴의 자리를 저장한다.</summary>
    internal static readonly (string Shown, string Stored)[] Bullets =
    [
        ("●", "\uF06C"), ("•", "\uF09F"), ("■", "\uF06E"), ("▪", "\uF0A7"), ("◆", "\uF075"), ("⬥", "\uF077"),
        ("▶", "\u25B6"), ("◯", "\u25EF"), ("□", "\u25A1"), ("◇", "\u25C7"), ("▷", "\u25B7"), ("◉", "\uF0A4"),
        ("☑", "\uF0FE"), ("✓", "\uF0FC"), ("★", "\uF0AB"), ("❖", "\uF076"), ("☞", "\uF046"), ("❍", "\u274D"),
    ];

    internal static NativeNumberingLevel[] FromPreset(int index) =>
        [.. Presets[index].Select(level => new NativeNumberingLevel(level.Format, level.Code, 1, 0,
            UseInstWidth: true, AutoIndent: true, WidthAdjust: 0, TextOffset: 50))];

    /// <summary>한 수준의 첫 번호를 글로 쓴다. 앞 수준 번호가 들어갈 자리도 채운다.</summary>
    internal static string Sample(IReadOnlyList<NativeNumberingLevel> levels, int level)
    {
        string format = levels[level].Format;
        var text = new StringBuilder();
        for (int at = 0; at < format.Length; at++)
        {
            if (format[at] == '^' && at + 1 < format.Length && format[at + 1] is >= '1' and <= '9')
            {
                int from = format[++at] - '1';
                if (from < levels.Count)
                    text.Append(Number(levels[from].NumberFormat, Math.Max(1, levels[from].Start)));
            }
            else text.Append(format[at]);
        }
        return text.ToString();
    }

    internal static string Summary(IReadOnlyList<NativeNumberingLevel> levels) =>
        string.Join("  ", Enumerable.Range(0, Math.Min(Levels, levels.Count)).Select(level => Sample(levels, level)));

    internal static string Number(byte code, uint number) => code switch
    {
        1 => Circled(number, 0x2460, 20),
        2 => Roman(number),
        3 => Roman(number).ToLowerInvariant(),
        4 => Letter(number, 'A'),
        5 => Letter(number, 'a'),
        6 => Circled(number, 0x24B6, 26),
        7 => Circled(number, 0x24D0, 26),
        8 => Pick(number, "가나다라마바사아자차카타파하"),
        9 => Circled(number, 0x326E, 14),
        10 => Pick(number, "ㄱㄴㄷㄹㅁㅂㅅㅇㅈㅊㅋㅌㅍㅎ"),
        11 => Circled(number, 0x3260, 14),
        12 => Pick(number, "일이삼사오육칠팔구십"),
        13 => Pick(number, "一二三四五六七八九十"),
        14 => Circled(number, 0x3280, 10),
        15 => Pick(number, "갑을병정무기경신임계"),
        16 => Pick(number, "甲乙丙丁戊己庚辛壬癸"),
        _ => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static string Circled(uint number, int first, uint count) =>
        number >= 1 && number <= count ? ((char)(first + number - 1)).ToString() : Number(0, number);

    private static string Pick(uint number, string letters) =>
        number >= 1 && number <= letters.Length ? letters[(int)number - 1].ToString() : Number(0, number);

    private static string Letter(uint number, char first) =>
        number is >= 1 and <= 26 ? ((char)(first + number - 1)).ToString() : Number(0, number);

    private static string Roman(uint number)
    {
        if (number is 0 or > 3999)
            return Number(0, number);
        (uint Value, string Text)[] parts =
            [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"),
             (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var text = new StringBuilder();
        foreach (var (value, letters) in parts)
            for (; number >= value; number -= value)
                text.Append(letters);
        return text.ToString();
    }
}
