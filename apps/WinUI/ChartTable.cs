using System.Globalization;

namespace Rhwp.WinUI;

/// <summary>차트 데이터 창의 표. 줄은 항목, 칸은 계열이다.</summary>
internal sealed class ChartTable
{
    private readonly string[] labels;
    private readonly NativeChartSeries[] series;
    private readonly bool labelled;
    /// <summary>캔들은 첫 계열과 끝 계열로 그리므로 두 끝을 지키며 계열을 더하고 뺀다.</summary>
    private readonly bool keepsEnds;

    internal ChartTable(NativeChartData data)
    {
        series = data.Series;
        int rows = series.Length == 0 ? 0 : series.Max(item => item.Values.Length);
        string[] given = data.Labels ?? [];
        labelled = given.Length > 0;
        LabelsEditable = labelled && data is { LabelsShared: true, LabelsMultiLevel: false } && given.Length == rows;
        RowsResizable = (LabelsEditable || !labelled) && !data.LabelsMultiLevel;
        ScatterX = data.Axis == "scatter";
        keepsEnds = data.HasUpDownBars;
        labels = [.. Enumerable.Range(0, rows).Select(row => row < given.Length ? given[row] : $"{row + 1}")];
        Labels = [.. labels];
        Names = [.. series.Select(item => item.Name)];
        Values = [.. series.Select(item => item.Values.ToList())];
    }

    internal List<string> Labels { get; }
    /// <summary>계열 이름. null이면 이름을 넣을 자리가 없는 계열이다.</summary>
    internal List<string?> Names { get; }
    internal List<List<string>> Values { get; }
    internal int Rows => Labels.Count;
    internal int Columns => Names.Count;
    internal bool LabelsEditable { get; }
    internal bool RowsResizable { get; }
    /// <summary>분산형은 항목 이름 자리에 X 값이 온다.</summary>
    internal bool ScatterX { get; }

    internal bool CanRemoveRow => RowsResizable && Rows > 1;
    internal bool CanAddColumn(int after) => !keepsEnds || after < Columns - 1;
    internal bool CanRemoveColumn(int column) => Columns > 1 && (!keepsEnds || (column > 0 && column < Columns - 1));

    internal void AddRow(int after)
    {
        int at = Math.Clamp(after + 1, 0, Rows);
        Labels.Insert(at, ScatterX ? "0" : labelled ? NewName("항목", [.. Labels]) : $"{Rows + 1}");
        foreach (List<string> values in Values)
            values.Insert(Math.Min(at, values.Count), "0");
    }

    internal void RemoveRow(int row)
    {
        Labels.RemoveAt(row);
        foreach (List<string> values in Values.Where(values => row < values.Count))
            values.RemoveAt(row);
    }

    internal void AddColumn(int after)
    {
        int at = Math.Clamp(after + 1, 0, Columns);
        // 새 계열은 차트의 마지막 계열을 본떠 만들므로 이름도 그 계열을 따른다.
        Names.Insert(at, series[^1].Name is null ? null : NewName("계열", Names));
        Values.Insert(at, [.. Enumerable.Repeat("0", Rows)]);
    }

    internal void RemoveColumn(int column)
    {
        Names.RemoveAt(column);
        Values.RemoveAt(column);
    }

    private static string NewName(string prefix, List<string?> taken)
    {
        int number = taken.Count + 1;
        while (taken.Contains($"{prefix} {number}"))
            number++;
        return $"{prefix} {number}";
    }

    internal bool Changed => Rows != labels.Length || Columns != series.Length || !Labels.SequenceEqual(labels) ||
        Names.Where((name, column) => name != series[column].Name).Any() ||
        Values.Where((values, column) => !values.SequenceEqual(series[column].Values)).Any();

    /// <summary>적용할 수 없는 까닭. 문제가 없으면 null이다.</summary>
    internal string? Problem
    {
        get
        {
            if (Values.Any(values => values.Count != Rows))
                return "계열마다 값의 수가 달라 여기서 고칠 수 없습니다.";
            for (int row = 0; row < Rows; row++)
            {
                if (LabelsEditable && (row >= labels.Length || Labels[row] != labels[row]))
                {
                    if (ScatterX && !IsNumber(Labels[row]))
                        return $"{row + 1}번째 X 값에 숫자를 넣으세요.";
                    if (!IsPlainText(Labels[row]))
                        return "항목 이름에는 <, >, &를 쓸 수 없습니다.";
                }
                for (int column = 0; column < Columns; column++)
                {
                    string value = Values[column][row];
                    bool untouched = column < series.Length && row < series[column].Values.Length &&
                        series[column].Values[row] == value;
                    if (!untouched && !IsNumber(value))
                        return $"‘{Names[column] ?? $"{column + 1}번째"}’ 계열의 {row + 1}번째 값에 숫자를 넣으세요.";
                }
            }
            return Names.All(name => IsPlainText(name ?? "")) ? null : "계열 이름에는 <, >, &를 쓸 수 없습니다.";
        }
    }

    /// <summary>엔진에 보낼 표. 고칠 수 없는 항목 이름은 보내지 않고 값만 바꾼다.</summary>
    internal object ToData()
    {
        object[] rows = [.. Names.Select((name, column) => (object)new { name, values = Values[column].ToArray() })];
        return LabelsEditable ? new { labels = Labels.ToArray(), series = rows } : new { series = rows };
    }

    private static bool IsNumber(string text) => text.Length > 0 && !text.Any(char.IsWhiteSpace) &&
        double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out double value) && double.IsFinite(value);

    private static bool IsPlainText(string text) => !text.Any(letter => letter is '<' or '>' or '&' || char.IsControl(letter));
}
