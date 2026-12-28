namespace Rhwp.WinUI;

internal sealed record NativeCharacterMetricsValue(NativeFormattingValue<int> Ratio,
    NativeFormattingValue<int> Spacing, NativeFormattingValue<int> RelativeSize, NativeFormattingValue<int> Offset);

internal sealed record CharacterMetricChanges(int? Ratio = null, int? Spacing = null,
    int? RelativeSize = null, int? Offset = null);

internal sealed partial class NativeWorkerDispatcher
{
    public Task<EditResult> SetCharacterMetricsAsync(DocumentTarget expected, CharacterMetricChanges[] metricSlots,
        CancellationToken cancellation, CellFormatTarget? cells = null) =>
        ApplyFormattingCommand(expected, new { command = "formatCharacters", metricSlots }, cancellation, cells);
}
