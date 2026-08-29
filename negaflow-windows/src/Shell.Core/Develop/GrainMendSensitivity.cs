using Negaflow.Interop;

namespace Negaflow.Shell;

/// <summary>
/// Maps the GrainMend slider (0.7...6.0) into detector sensitivity.
/// Higher values affect discovery only; accepted region masks stay native and deterministic.
/// </summary>
public static class GrainMendSensitivity
{
    public const double Minimum = 0.7;
    public const double Maximum = 6.0;
    public const double AutomaticDefault = 3.35;
    public const double GuidedDefault = Maximum;
    public const double Default = GuidedDefault;

    public static double Clamp(double value) =>
        ClampFor(value, automatic: false);

    public static double ClampFor(double value, bool automatic) =>
        !double.IsFinite(value)
            ? DefaultFor(automatic)
            : Math.Clamp(value, Minimum, Maximum);

    public static double DefaultFor(bool automatic) =>
        automatic ? AutomaticDefault : GuidedDefault;

    public static GrainMendDetectionOptions ToDetectionOptions(
        double sliderValue,
        bool automatic,
        bool detectMicroSpecks = true)
    {
        double normalized = (Clamp(sliderValue) - Minimum) / (Maximum - Minimum);
        return new GrainMendDetectionOptions(
            normalized,
            Math.Min(1.0, normalized + 0.1),
            0.6,
            automatic,
            detectMicroSpecks);
    }
}
