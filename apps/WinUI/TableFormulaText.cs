namespace Rhwp.WinUI;

/// <summary>계산식 창의 글. 형식은 엔진이 받는 <c>%g</c>·<c>%.2f</c> 꼴이고, 쉼표는 뒤에 붙인다.</summary>
internal static class TableFormulaText
{
    internal const int FormulaBytes = 1024;

    internal static readonly (string Label, string Value)[] Functions =
    [
        ("SUM - 합계", "SUM"), ("AVERAGE - 평균", "AVERAGE"), ("PRODUCT - 곱", "PRODUCT"), ("MIN - 최솟값", "MIN"),
        ("MAX - 최댓값", "MAX"), ("COUNT - 개수", "COUNT"), ("ABS - 절댓값", "ABS"), ("SQRT - 제곱근", "SQRT"),
        ("ROUND - 반올림", "ROUND"), ("CEILING - 올림", "CEILING"), ("FLOOR - 내림", "FLOOR"), ("TRUNC - 자르기", "TRUNC"),
        ("MOD - 나머지", "MOD"), ("IF - 조건", "IF"), ("INT - 정수", "INT"), ("SIGN - 부호", "SIGN"),
        ("EXP - e의 거듭제곱", "EXP"), ("LN - 자연로그", "LN"), ("LOG - 상용로그", "LOG"), ("SIN - 사인", "SIN"),
        ("COS - 코사인", "COS"), ("TAN - 탄젠트", "TAN"),
    ];
    internal static readonly (string Label, string Value)[] Ranges =
    [
        ("위쪽 (above)", "above"), ("왼쪽 (left)", "left"), ("아래쪽 (below)", "below"), ("오른쪽 (right)", "right"),
    ];
    internal static readonly (string Label, string Value)[] Formats =
    [
        ("기본 형식", "%g"), ("정수", "%.0f"), ("소수 1자리", "%.1f"), ("소수 2자리", "%.2f"),
    ];

    internal static string Format(int choice, bool thousands) =>
        Formats[Math.Clamp(choice, 0, Formats.Length - 1)].Value + (thousands ? "," : "");

    internal static (int Choice, bool Thousands) ReadFormat(string format)
    {
        bool thousands = format.EndsWith(',');
        string plain = format.TrimEnd(',');
        int choice = Array.FindIndex(Formats, item => item.Value == plain);
        return (Math.Max(0, choice), thousands);
    }

    /// <summary>고른 함수를 식에 넣는다. 빈 식이면 등호부터 쓰고, 커서는 괄호 안에 둔다.</summary>
    internal static (string Text, int Caret) InsertFunction(string formula, int start, int length, string function)
    {
        string prefix = formula.Trim().Length == 0 ? "=" : "";
        return Insert(prefix.Length > 0 ? "" : formula, start, length, prefix + function + "()", 1);
    }

    internal static (string Text, int Caret) InsertRange(string formula, int start, int length, string range) =>
        Insert(formula, start, length, range, 0);

    private static (string Text, int Caret) Insert(string formula, int start, int length, string added, int back)
    {
        start = Math.Clamp(start, 0, formula.Length);
        length = Math.Clamp(length, 0, formula.Length - start);
        return (formula.Remove(start, length).Insert(start, added), start + added.Length - back);
    }

    internal static bool Fits(string formula) =>
        formula.Trim().Length > 0 && System.Text.Encoding.UTF8.GetByteCount(formula.Trim()) <= FormulaBytes;
}
