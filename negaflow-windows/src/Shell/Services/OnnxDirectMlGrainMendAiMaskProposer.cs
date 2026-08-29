using System.Collections.Concurrent;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Negaflow.Catalog;
using Negaflow.Interop;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Negaflow.Shell;

internal sealed class OnnxDirectMlGrainMendAiMaskProposer : IGrainMendAiMaskProposer
{
    private const string EnableEnvironmentVariable = "NEGAFLOW_GRAIN_MEND_AI";
    private const string ModelEnvironmentVariable = "NEGAFLOW_GRAIN_MEND_AI_MODEL";
    private const string InputEnvironmentVariable = "NEGAFLOW_GRAIN_MEND_AI_INPUT";
    private const string LayoutEnvironmentVariable = "NEGAFLOW_GRAIN_MEND_AI_LAYOUT";
    private const string LongEdgeEnvironmentVariable = "NEGAFLOW_GRAIN_MEND_AI_LONG_EDGE";
    private const string ThresholdEnvironmentVariable = "NEGAFLOW_GRAIN_MEND_AI_THRESHOLD";
    private const string DeviceEnvironmentVariable = "NEGAFLOW_GRAIN_MEND_AI_DEVICE";
    private const uint DefaultLongEdge = 1024U;
    private const uint MinimumLongEdge = 256U;
    private const uint MaximumLongEdge = 2048U;
    private static readonly ConcurrentDictionary<string, CachedSession> Sessions = new(
        StringComparer.OrdinalIgnoreCase);

    public bool IsEnabled =>
        string.Equals(
            Environment.GetEnvironmentVariable(EnableEnvironmentVariable),
            "1",
            StringComparison.Ordinal) &&
        ModelPath() is { Length: > 0 } path &&
        File.Exists(path);

    public async Task<GrainMendDetectionResult?> TryProposeAsync(
        GrainMendAiProposalContext context,
        DevelopRun? run = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsEnabled || run is { IsCancelRequested: true } ||
            ModelPath() is not { Length: > 0 } modelPath)
        {
            return null;
        }

        CachedSession cached = Sessions.GetOrAdd(
            modelPath,
            static path => new CachedSession(path, DirectMlDeviceId()));
        string inputName = InputName(cached.Session);
        ModelInputShape shape = InputShape(cached.Session, inputName);
        ModelInput input = await ReadInputAsync(context, shape).ConfigureAwait(false);
        if (input.Pixels.Length == 0 || run is { IsCancelRequested: true })
        {
            return null;
        }

        DenseTensor<float> tensor = BuildTensor(input, shape.Layout);
        byte[]? mask;
        uint maskWidth;
        uint maskHeight;
        lock (cached.Gate)
        {
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs =
                cached.Session.Run([NamedOnnxValue.CreateFromTensor(inputName, tensor)]);
            mask = ExtractMask(outputs, out maskWidth, out maskHeight);
        }
        if (mask is null || maskWidth == 0U || maskHeight == 0U)
        {
            return null;
        }

        return ManagedGrainMendReviewProposal.CreateDetection(
            context.NativeDetection.Result,
            mask,
            maskWidth,
            maskHeight,
            input.SourceWidth,
            input.SourceHeight,
            input.RoiX,
            input.RoiY,
            input.RoiWidth,
            input.RoiHeight,
            Threshold(),
            context.NativeDetection.AutomaticFalsePositiveRisk);
    }

    private static string? ModelPath() =>
        Environment.GetEnvironmentVariable(ModelEnvironmentVariable);

    private static string InputName(InferenceSession session)
    {
        string? configured = Environment.GetEnvironmentVariable(InputEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }
        return session.InputMetadata.Keys.First();
    }

    private static ModelInputShape InputShape(InferenceSession session, string inputName)
    {
        NodeMetadata metadata = session.InputMetadata[inputName];
        int[] dimensions = metadata.Dimensions;
        ModelTensorLayout layout = string.Equals(
            Environment.GetEnvironmentVariable(LayoutEnvironmentVariable),
            "NHWC",
            StringComparison.OrdinalIgnoreCase)
            ? ModelTensorLayout.Nhwc
            : ModelTensorLayout.Nchw;
        uint? fixedHeight = null;
        uint? fixedWidth = null;
        if (dimensions.Length == 4)
        {
            int heightIndex = layout == ModelTensorLayout.Nhwc ? 1 : 2;
            int widthIndex = layout == ModelTensorLayout.Nhwc ? 2 : 3;
            if (dimensions[heightIndex] > 0 && dimensions[widthIndex] > 0)
            {
                fixedHeight = checked((uint)dimensions[heightIndex]);
                fixedWidth = checked((uint)dimensions[widthIndex]);
            }
        }
        return new ModelInputShape(layout, fixedWidth, fixedHeight);
    }

    private static DenseTensor<float> BuildTensor(ModelInput input, ModelTensorLayout layout)
    {
        int width = checked((int)input.Width);
        int height = checked((int)input.Height);
        if (layout == ModelTensorLayout.Nhwc)
        {
            DenseTensor<float> tensor = new([1, height, width, 3]);
            for (int index = 0; index < width * height; ++index)
            {
                int at = index * 4;
                int y = index / width;
                int x = index % width;
                tensor[0, y, x, 0] = input.Pixels[at + 2] / 255.0f;
                tensor[0, y, x, 1] = input.Pixels[at + 1] / 255.0f;
                tensor[0, y, x, 2] = input.Pixels[at] / 255.0f;
            }
            return tensor;
        }

        DenseTensor<float> nchwTensor = new([1, 3, height, width]);
        for (int index = 0; index < width * height; ++index)
        {
            int at = index * 4;
            int y = index / width;
            int x = index % width;
            nchwTensor[0, 0, y, x] = input.Pixels[at + 2] / 255.0f;
            nchwTensor[0, 1, y, x] = input.Pixels[at + 1] / 255.0f;
            nchwTensor[0, 2, y, x] = input.Pixels[at] / 255.0f;
        }
        return nchwTensor;
    }

    private static async Task<ModelInput> ReadInputAsync(
        GrainMendAiProposalContext context,
        ModelInputShape shape)
    {
        StorageFile file = await StorageFile.GetFileFromPathAsync(context.Frame.SourcePath);
        using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        uint sourceWidth = decoder.PixelWidth;
        uint sourceHeight = decoder.PixelHeight;
        if (sourceWidth <= 2U || sourceHeight <= 2U)
        {
            return ModelInput.Empty;
        }

        PixelRoi roi = PixelRoi.From(context.RawRoi, sourceWidth, sourceHeight);
        uint outputWidth = shape.FixedWidth ?? roi.Width;
        uint outputHeight = shape.FixedHeight ?? roi.Height;
        if (shape.FixedWidth is null || shape.FixedHeight is null)
        {
            uint longEdge = Math.Max(outputWidth, outputHeight);
            uint targetLongEdge = TargetLongEdge();
            if (longEdge > targetLongEdge)
            {
                double scale = (double)targetLongEdge / longEdge;
                outputWidth = Math.Max(1U, (uint)Math.Round(outputWidth * scale));
                outputHeight = Math.Max(1U, (uint)Math.Round(outputHeight * scale));
            }
        }

        PixelDataProvider pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            new BitmapTransform
            {
                Bounds = new BitmapBounds
                {
                    X = roi.X,
                    Y = roi.Y,
                    Width = roi.Width,
                    Height = roi.Height,
                },
                ScaledWidth = outputWidth,
                ScaledHeight = outputHeight,
                InterpolationMode = BitmapInterpolationMode.Fant,
            },
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        return new ModelInput(
            pixels.DetachPixelData(),
            outputWidth,
            outputHeight,
            sourceWidth,
            sourceHeight,
            roi.X,
            roi.Y,
            roi.Width,
            roi.Height);
    }

    private static byte[]? ExtractMask(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs,
        out uint width,
        out uint height)
    {
        DisposableNamedOnnxValue output = outputs.First();
        if (output.Value is Tensor<float> floats)
        {
            return ExtractTensor(floats, ScoreToByte, out width, out height);
        }
        if (output.Value is Tensor<byte> bytes)
        {
            return ExtractTensor(bytes, value => value, out width, out height);
        }
        if (output.Value is Tensor<int> integers)
        {
            return ExtractTensor(integers, value => (byte)Math.Clamp(value, 0, 255),
                out width, out height);
        }
        if (output.Value is Tensor<long> longs)
        {
            return ExtractTensor(longs, value => (byte)Math.Clamp(value, 0L, 255L),
                out width, out height);
        }
        width = 0U;
        height = 0U;
        return null;
    }

    private static byte[]? ExtractTensor<T>(
        Tensor<T> tensor,
        Func<T, byte> convert,
        out uint width,
        out uint height)
    {
        int[] dims = tensor.Dimensions.ToArray();
        if (!TryResolveOutputShape(dims, out int channel, out int resolvedWidth,
                out int resolvedHeight, out Func<int, int, int, int> offset))
        {
            width = 0U;
            height = 0U;
            return null;
        }
        T[] buffer = tensor.ToArray();
        byte[] mask = new byte[checked(resolvedWidth * resolvedHeight)];
        for (int y = 0; y < resolvedHeight; ++y)
        {
            for (int x = 0; x < resolvedWidth; ++x)
            {
                mask[(y * resolvedWidth) + x] = convert(buffer[offset(channel, x, y)]);
            }
        }
        width = checked((uint)resolvedWidth);
        height = checked((uint)resolvedHeight);
        return mask;
    }

    private static bool TryResolveOutputShape(
        int[] dims,
        out int channel,
        out int width,
        out int height,
        out Func<int, int, int, int> offset)
    {
        channel = 0;
        width = 0;
        height = 0;
        offset = static (_, _, _) => 0;
        if (dims.Length == 2 && dims[0] > 0 && dims[1] > 0)
        {
            height = dims[0];
            width = dims[1];
            int resolvedWidth = width;
            offset = (_, x, y) => (y * resolvedWidth) + x;
            return true;
        }
        if (dims.Length == 3 && dims[1] > 0 && dims[2] > 0)
        {
            int channels = dims[0];
            channel = channels > 1 ? 1 : 0;
            height = dims[1];
            width = dims[2];
            int resolvedHeight = height;
            int resolvedWidth = width;
            offset = (c, x, y) => ((c * resolvedHeight) + y) * resolvedWidth + x;
            return true;
        }
        if (dims.Length == 4 && dims[0] == 1 && dims[2] > 0 && dims[3] > 0 &&
            dims[1] is > 0 and <= 4)
        {
            int channels = dims[1];
            channel = channels > 1 ? 1 : 0;
            height = dims[2];
            width = dims[3];
            int resolvedHeight = height;
            int resolvedWidth = width;
            offset = (c, x, y) => ((c * resolvedHeight) + y) * resolvedWidth + x;
            return true;
        }
        if (dims.Length == 4 && dims[0] == 1 && dims[1] > 0 && dims[2] > 0 &&
            dims[3] is > 0 and <= 4)
        {
            int channels = dims[3];
            channel = channels > 1 ? 1 : 0;
            height = dims[1];
            width = dims[2];
            int resolvedWidth = width;
            offset = (c, x, y) => ((y * resolvedWidth) + x) * channels + c;
            return true;
        }
        return false;
    }

    private static byte ScoreToByte(float value)
    {
        double score = value is >= 0.0f and <= 1.0f
            ? value
            : 1.0 / (1.0 + Math.Exp(-value));
        return (byte)Math.Clamp((int)Math.Round(score * 255.0), 0, 255);
    }

    private static uint TargetLongEdge() =>
        uint.TryParse(Environment.GetEnvironmentVariable(LongEdgeEnvironmentVariable), out uint value)
            ? Math.Clamp(value, MinimumLongEdge, MaximumLongEdge)
            : DefaultLongEdge;

    private static double Threshold() =>
        double.TryParse(
            Environment.GetEnvironmentVariable(ThresholdEnvironmentVariable),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double threshold) && double.IsFinite(threshold)
            ? Math.Clamp(threshold, 0.0, 1.0)
            : 0.5;

    private static int DirectMlDeviceId() =>
        int.TryParse(
            Environment.GetEnvironmentVariable(DeviceEnvironmentVariable),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out int deviceId) && deviceId >= 0
            ? deviceId
            : 0;

    private sealed class CachedSession
    {
        public CachedSession(string modelPath, int deviceId)
        {
            SessionOptions options = new()
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            };
            options.EnableMemoryPattern = false;
            options.AppendExecutionProvider_DML(deviceId);
            Session = new InferenceSession(modelPath, options);
        }

        public object Gate { get; } = new();

        public InferenceSession Session { get; }
    }

    private readonly record struct PixelRoi(uint X, uint Y, uint Width, uint Height)
    {
        public static PixelRoi From(DefectRect rawRoi, uint sourceWidth, uint sourceHeight)
        {
            double x0 = Math.Clamp(rawRoi.X, 0.0, 1.0);
            double y0 = Math.Clamp(rawRoi.Y, 0.0, 1.0);
            double x1 = Math.Clamp(rawRoi.X + rawRoi.Width, x0, 1.0);
            double y1 = Math.Clamp(rawRoi.Y + rawRoi.Height, y0, 1.0);
            uint left = Math.Min(sourceWidth - 1U, (uint)Math.Floor(x0 * sourceWidth));
            uint top = Math.Min(sourceHeight - 1U, (uint)Math.Floor(y0 * sourceHeight));
            uint right = Math.Clamp((uint)Math.Ceiling(x1 * sourceWidth), left + 1U, sourceWidth);
            uint bottom = Math.Clamp((uint)Math.Ceiling(y1 * sourceHeight), top + 1U, sourceHeight);
            return new PixelRoi(left, top, right - left, bottom - top);
        }
    }

    private sealed record ModelInput(
        byte[] Pixels,
        uint Width,
        uint Height,
        uint SourceWidth,
        uint SourceHeight,
        uint RoiX,
        uint RoiY,
        uint RoiWidth,
        uint RoiHeight)
    {
        public static ModelInput Empty { get; } =
            new([], 0U, 0U, 0U, 0U, 0U, 0U, 0U, 0U);
    }

    private readonly record struct ModelInputShape(
        ModelTensorLayout Layout,
        uint? FixedWidth,
        uint? FixedHeight);

    private enum ModelTensorLayout
    {
        Nchw,
        Nhwc,
    }
}
