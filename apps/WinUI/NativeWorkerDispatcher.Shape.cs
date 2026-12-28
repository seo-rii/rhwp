using System.Text.Json;

namespace Rhwp.WinUI;

internal enum NativeDrawingShape
{
    Rectangle, Ellipse, Line, TextBox, Triangle, Diamond, Pentagon, Hexagon, Arc,
    ConnectorStraight, ConnectorStraightArrow, ConnectorStroke, ConnectorStrokeArrow, ConnectorArc, ConnectorArcArrow,
}
internal sealed record NativeShapeLimits(int MinimumSize, int MaximumSize, bool AllKinds = false)
{
    private static readonly (NativeDrawingShape Kind, string Label)[] Kinds =
    [
        (NativeDrawingShape.Rectangle, "직사각형"), (NativeDrawingShape.Ellipse, "타원"), (NativeDrawingShape.Line, "선"),
        (NativeDrawingShape.TextBox, "글상자"), (NativeDrawingShape.Triangle, "삼각형"), (NativeDrawingShape.Diamond, "마름모"),
        (NativeDrawingShape.Pentagon, "오각형"), (NativeDrawingShape.Hexagon, "육각형"), (NativeDrawingShape.Arc, "호"),
        (NativeDrawingShape.ConnectorStraight, "직선 연결선"), (NativeDrawingShape.ConnectorStraightArrow, "직선 화살표 연결선"),
        (NativeDrawingShape.ConnectorStroke, "꺾인 연결선"), (NativeDrawingShape.ConnectorStrokeArrow, "꺾인 화살표 연결선"),
        (NativeDrawingShape.ConnectorArc, "곡선 연결선"), (NativeDrawingShape.ConnectorArcArrow, "곡선 화살표 연결선"),
    ];

    /// <summary>이 엔진으로 넣을 수 있는 도형. 예전 엔진은 앞의 셋만 안다.</summary>
    public IEnumerable<(NativeDrawingShape Kind, string Label)> Choices => AllKinds ? Kinds : Kinds.Take(3);
}

internal sealed partial class NativeWorkerDispatcher
{
    private static NativeShapeLimits? ReadShapeLimits(JsonElement capabilities)
    {
        if (!HasCapability(capabilities, "insertShape"))
            return null;

        var limits = new NativeShapeLimits(capabilities.GetProperty("minShapeSize").GetInt32(),
            capabilities.GetProperty("maxShapeSize").GetInt32(), HasCapability(capabilities, "shapeKinds"));
        if (limits.MinimumSize < 1 || limits.MinimumSize > limits.MaximumSize)
            throw new InvalidDataException("Native 도형 크기 제한이 올바르지 않습니다.");

        return limits;
    }

    public Task<EditResult> InsertDrawingShapeAsync(DocumentTarget expected, NativeDrawingShape shape, int width,
        int height, CancellationToken cancellation) => Dispatch(token =>
        {
            string name = JsonNamingPolicy.CamelCase.ConvertName(shape.ToString());
            return AdoptEditOutcome(expected,
                SubmitEditCommand(expected, new { command = "insertShape", shape = name, width, height }, token));
        }, cancellation);
}
