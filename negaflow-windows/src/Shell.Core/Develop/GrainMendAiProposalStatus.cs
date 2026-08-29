using Negaflow.Interop;

namespace Negaflow.Shell;

internal sealed record GrainMendAiProposalStatus(
    GrainMendDetectionResult? Detection,
    object Trace)
{
    public static GrainMendAiProposalStatus Skipped() =>
        new(null, new { enabled = false });

    public static GrainMendAiProposalStatus Replaced(
        GrainMendDetectionResult detection,
        long elapsedMilliseconds) =>
        new(detection, new
        {
            enabled = true,
            outcome = "replaced",
            elapsedMilliseconds,
            detection.Width,
            detection.Height,
            detection.AcceptedPixels,
            componentCount = detection.Defects.Count,
        });

    public static GrainMendAiProposalStatus Fallback(
        string reason,
        long elapsedMilliseconds) =>
        new(null, new
        {
            enabled = true,
            outcome = "fallback",
            reason,
            elapsedMilliseconds,
        });
}
