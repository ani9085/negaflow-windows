using Negaflow.Catalog;
using Negaflow.Interop;

namespace Negaflow.Shell;

public sealed record GrainMendAiProposalContext(
    LibraryFrameSnapshot Frame,
    DevelopExportRequest Request,
    DefectRect RawRoi,
    GrainMendDetectionOptions Options,
    GrainMendDetectionResult NativeDetection);

public interface IGrainMendAiMaskProposer
{
    bool IsEnabled { get; }

    Task<GrainMendDetectionResult?> TryProposeAsync(
        GrainMendAiProposalContext context,
        DevelopRun? run = null);
}

public sealed class DisabledGrainMendAiMaskProposer : IGrainMendAiMaskProposer
{
    public static DisabledGrainMendAiMaskProposer Instance { get; } = new();

    public bool IsEnabled => false;

    private DisabledGrainMendAiMaskProposer()
    {
    }

    public Task<GrainMendDetectionResult?> TryProposeAsync(
        GrainMendAiProposalContext context,
        DevelopRun? run = null)
    {
        _ = context;
        _ = run;
        return Task.FromResult<GrainMendDetectionResult?>(null);
    }
}

public sealed class ManagedGrainMendReviewProposal : IGrainMendReviewProposal
{
    private const int Unowned = -1;
    private const int PreviewPointBudgetPerComponent = 800;
    private const int AcceptedRepairContextPixels = 8;

    private readonly byte[] mask;
    private readonly int[] ownerByPixel;
    private bool disposed;

    private ManagedGrainMendReviewProposal(
        byte[] mask,
        int[] ownerByPixel,
        uint width,
        uint height,
        uint sourceWidth,
        uint sourceHeight,
        uint roiX,
        uint roiY,
        uint roiWidth,
        uint roiHeight,
        IReadOnlyList<GrainMendComponent> components)
    {
        this.mask = mask;
        this.ownerByPixel = ownerByPixel;
        Width = width;
        Height = height;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        RoiX = roiX;
        RoiY = roiY;
        RoiWidth = roiWidth;
        RoiHeight = roiHeight;
        Components = components;
    }

    public uint Width { get; }

    public uint Height { get; }

    public uint SourceWidth { get; }

    public uint SourceHeight { get; }

    public uint RoiX { get; }

    public uint RoiY { get; }

    public uint RoiWidth { get; }

    public uint RoiHeight { get; }

    public IReadOnlyList<GrainMendComponent> Components { get; }

    public static GrainMendDetectionResult CreateDetection(
        DevelopExportResult nativeResult,
        ReadOnlySpan<byte> probabilityMask,
        uint width,
        uint height,
        uint sourceWidth,
        uint sourceHeight,
        uint roiX,
        uint roiY,
        uint roiWidth,
        uint roiHeight,
        double threshold,
        bool falsePositiveRisk)
    {
        ArgumentNullException.ThrowIfNull(nativeResult);
        if (width == 0U || height == 0U ||
            sourceWidth <= 2U || sourceHeight <= 2U ||
            roiWidth == 0U || roiHeight == 0U ||
            roiX > sourceWidth || roiY > sourceHeight ||
            roiWidth > sourceWidth - roiX || roiHeight > sourceHeight - roiY ||
            probabilityMask.Length != checked((int)((ulong)width * height)))
        {
            return new GrainMendDetectionResult(nativeResult, 0U, 0U, 0UL, 0UL);
        }

        byte thresholdByte = (byte)Math.Clamp(
            (int)Math.Round(Math.Clamp(threshold, 0.0, 1.0) * 255.0),
            1,
            255);
        byte[] mask = probabilityMask.ToArray();
        int[] ownerByPixel = NewOwnerMap(mask.Length);
        List<GrainMendComponent> components = [];
        ulong acceptedPixels = LabelComponents(mask, ownerByPixel, checked((int)width),
            checked((int)height), thresholdByte, components);
        if (acceptedPixels == 0UL || components.Count == 0)
        {
            return new GrainMendDetectionResult(
                nativeResult,
                width,
                height,
                0UL,
                (ulong)mask.LongLength,
                sourceWidth,
                sourceHeight,
                roiX,
                roiY,
                roiWidth,
                roiHeight,
                AutomaticFalsePositiveRisk: falsePositiveRisk);
        }

        ManagedGrainMendReviewProposal proposal = new(
            mask,
            ownerByPixel,
            width,
            height,
            sourceWidth,
            sourceHeight,
            roiX,
            roiY,
            roiWidth,
            roiHeight,
            components);
        return new GrainMendDetectionResult(
            nativeResult,
            width,
            height,
            acceptedPixels,
            (ulong)mask.LongLength,
            sourceWidth,
            sourceHeight,
            roiX,
            roiY,
            roiWidth,
            roiHeight,
            components,
            falsePositiveRisk,
            acceptedPixels / Math.Max(1.0, (double)width * height),
            proposal);
    }

    public bool TryHit(int x, int y, uint radius, out int componentIndex)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        componentIndex = Owner(x, y);
        if (componentIndex != Unowned)
        {
            return true;
        }
        int searchRadius = checked((int)Math.Min(radius, int.MaxValue));
        for (int ring = 1; ring <= searchRadius; ++ring)
        {
            for (int offsetY = -ring; offsetY <= ring; ++offsetY)
            {
                for (int offsetX = -ring; offsetX <= ring; ++offsetX)
                {
                    if (Math.Max(Math.Abs(offsetX), Math.Abs(offsetY)) != ring)
                    {
                        continue;
                    }
                    componentIndex = Owner(x + offsetX, y + offsetY);
                    if (componentIndex != Unowned)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    public GrainMendAcceptedRegion? BuildAccepted(ReadOnlySpan<byte> excludedComponents)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (excludedComponents.Length != Components.Count)
        {
            throw new ArgumentException(
                "The exclusion array must match the component count.",
                nameof(excludedComponents));
        }

        if (!TryFindIncludedBounds(excludedComponents, out int firstX, out int firstY,
                out int lastX, out int lastY, out ulong includedComponentCount))
        {
            return null;
        }

        int sourceWidth = checked((int)SourceWidth);
        int sourceHeight = checked((int)SourceHeight);
        int roiX = checked((int)RoiX);
        int roiY = checked((int)RoiY);
        int roiWidth = checked((int)RoiWidth);
        int roiHeight = checked((int)RoiHeight);
        int left = Math.Max(
            0,
            roiX + (int)Math.Floor(firstX * (double)roiWidth / Width) -
                AcceptedRepairContextPixels);
        int top = Math.Max(
            0,
            roiY + (int)Math.Floor(firstY * (double)roiHeight / Height) -
                AcceptedRepairContextPixels);
        int right = Math.Min(
            sourceWidth,
            roiX + (int)Math.Ceiling((lastX + 1) * (double)roiWidth / Width) +
                AcceptedRepairContextPixels);
        int bottom = Math.Min(
            sourceHeight,
            roiY + (int)Math.Ceiling((lastY + 1) * (double)roiHeight / Height) +
                AcceptedRepairContextPixels);
        if (right - left <= 2 || bottom - top <= 2)
        {
            return null;
        }

        int storedWidth = right - left;
        int storedHeight = bottom - top;
        byte[] rgba = new byte[checked(storedWidth * storedHeight * 4)];
        for (int y = 0; y < storedHeight; ++y)
        {
            double detectionY = ((top - (double)roiY + y + 0.5) * Height / RoiHeight) - 0.5;
            for (int x = 0; x < storedWidth; ++x)
            {
                double detectionX = ((left - (double)roiX + x + 0.5) * Width / RoiWidth) - 0.5;
                if (!TrySampleIncluded(
                        detectionX,
                        detectionY,
                        excludedComponents,
                        out byte value))
                {
                    continue;
                }
                int target = ((y * storedWidth) + x) * 4;
                rgba[target] = value;
                rgba[target + 1] = value;
                rgba[target + 2] = value;
                rgba[target + 3] = value;
            }
        }

        return new GrainMendAcceptedRegion(
            checked((uint)left),
            checked((uint)top),
            checked((uint)storedWidth),
            checked((uint)storedHeight),
            rgba,
            includedComponentCount);
    }

    public void Dispose() => disposed = true;

    private static int[] NewOwnerMap(int pixelCount)
    {
        int[] owner = new int[pixelCount];
        Array.Fill(owner, Unowned);
        return owner;
    }

    private static ulong LabelComponents(
        byte[] mask,
        int[] ownerByPixel,
        int width,
        int height,
        byte threshold,
        List<GrainMendComponent> components)
    {
        int[] queue = new int[mask.Length];
        ulong acceptedPixels = 0UL;
        for (int index = 0; index < mask.Length; ++index)
        {
            if (ownerByPixel[index] != Unowned || mask[index] < threshold)
            {
                continue;
            }
            int component = components.Count;
            int head = 0;
            int tail = 0;
            ulong area = 0UL;
            ulong confidenceSum = 0UL;
            int minX = width;
            int minY = height;
            int maxX = -1;
            int maxY = -1;
            List<GrainMendPreviewPoint> preview = [];
            ownerByPixel[index] = component;
            queue[tail++] = index;
            while (head < tail)
            {
                int current = queue[head++];
                int x = current % width;
                int y = current / width;
                byte value = mask[current];
                ++area;
                ++acceptedPixels;
                confidenceSum += value;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
                if (preview.Count < PreviewPointBudgetPerComponent)
                {
                    preview.Add(new GrainMendPreviewPoint(checked((uint)x), checked((uint)y)));
                }
                for (int offsetY = -1; offsetY <= 1; ++offsetY)
                {
                    int nextY = y + offsetY;
                    if (nextY < 0 || nextY >= height)
                    {
                        continue;
                    }
                    for (int offsetX = -1; offsetX <= 1; ++offsetX)
                    {
                        int nextX = x + offsetX;
                        if ((offsetX == 0 && offsetY == 0) || nextX < 0 || nextX >= width)
                        {
                            continue;
                        }
                        int next = (nextY * width) + nextX;
                        if (ownerByPixel[next] != Unowned || mask[next] < threshold)
                        {
                            continue;
                        }
                        ownerByPixel[next] = component;
                        queue[tail++] = next;
                    }
                }
            }
            if (area > 0UL)
            {
                components.Add(new GrainMendComponent(
                    GrainMendDefectClass.Dust,
                    confidenceSum / (area * 255.0),
                    area,
                    checked((uint)minX),
                    checked((uint)minY),
                    checked((uint)maxX),
                    checked((uint)maxY),
                    preview));
            }
        }
        return acceptedPixels;
    }

    private int Owner(int x, int y) =>
        x < 0 || y < 0 || x >= Width || y >= Height
            ? Unowned
            : ownerByPixel[(y * checked((int)Width)) + x];

    private bool TryFindIncludedBounds(
        ReadOnlySpan<byte> excludedComponents,
        out int firstX,
        out int firstY,
        out int lastX,
        out int lastY,
        out ulong includedComponentCount)
    {
        firstX = checked((int)Width);
        firstY = checked((int)Height);
        lastX = -1;
        lastY = -1;
        includedComponentCount = 0UL;
        for (int component = 0; component < excludedComponents.Length; ++component)
        {
            if (excludedComponents[component] == 0)
            {
                ++includedComponentCount;
            }
        }
        if (includedComponentCount == 0UL)
        {
            return false;
        }
        int width = checked((int)Width);
        for (int index = 0; index < ownerByPixel.Length; ++index)
        {
            int component = ownerByPixel[index];
            if (component == Unowned || component >= excludedComponents.Length ||
                excludedComponents[component] != 0)
            {
                continue;
            }
            int x = index % width;
            int y = index / width;
            firstX = Math.Min(firstX, x);
            firstY = Math.Min(firstY, y);
            lastX = Math.Max(lastX, x);
            lastY = Math.Max(lastY, y);
        }
        return lastX >= firstX && lastY >= firstY;
    }

    private bool TrySampleIncluded(
        double x,
        double y,
        ReadOnlySpan<byte> excludedComponents,
        out byte value)
    {
        int nearestX = Math.Clamp((int)Math.Round(x), 0, checked((int)Width) - 1);
        int nearestY = Math.Clamp((int)Math.Round(y), 0, checked((int)Height) - 1);
        int index = (nearestY * checked((int)Width)) + nearestX;
        int component = ownerByPixel[index];
        if (component == Unowned || component >= excludedComponents.Length ||
            excludedComponents[component] != 0 || mask[index] == 0)
        {
            value = 0;
            return false;
        }
        value = mask[index];
        return true;
    }
}
