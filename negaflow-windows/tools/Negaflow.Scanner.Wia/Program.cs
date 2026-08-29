using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAPS2.Images;
using NAPS2.Images.Gdi;
using NAPS2.Scan;
using NAPS2.Scan.Exceptions;

internal static class Program
{
    private const string WiaFormatTiff = "{B96B3CB1-0728-11D3-9D7B-0000F81EF32E}";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [STAThread]
    private static int Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.SetError(new StreamWriter(
            Console.OpenStandardError(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        });

        try
        {
            if (args is ["detect"])
            {
                Console.WriteLine(JsonSerializer.Serialize(new DetectResponse(EnumerateDevices()), Json));
                return 0;
            }

            if (args is ["capabilities", _])
            {
                Console.WriteLine(JsonSerializer.Serialize(CapabilitiesFor(args[1]), Json));
                return 0;
            }

            if (args is ["scan", _])
            {
                return Scan(args[1]);
            }

            Console.Error.WriteLine("usage: detect | capabilities <device-id> | scan <device-id>");
            return 2;
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException)
        {
            Console.Error.WriteLine(CleanMessage(error));
            return 1;
        }
    }

    private static List<DeviceResponse> EnumerateDevices()
    {
        dynamic manager = CreateDeviceManager();
        var devices = new List<DeviceResponse>();
        foreach (dynamic info in manager.DeviceInfos)
        {
            if ((int)info.Type != 1)
            {
                continue;
            }

            string id = (string)info.DeviceID;
            string name = Property(info, "Name") ?? Property(info, "Description") ?? id;
            string vendor = Property(info, "Manufacturer") ?? "WIA";
            string model = Property(info, "Description") ?? name;
            string? pnp = Property(info, "PnP ID String");

            devices.Add(new DeviceResponse(
                id,
                name,
                vendor,
                model,
                "wia",
                UsbPart(pnp, "VID_"),
                UsbPart(pnp, "PID_"),
                SerialFromPnp(pnp),
                "wia-enumerated",
                Property(info, "Driver Version")));
        }

        return devices;
    }

    private static CapabilitiesResponse CapabilitiesFor(string deviceId)
    {
        DeviceIdentity identity = ResolveDeviceIdentity(deviceId);
        bool opticFilm135i = identity.IsOpticFilm135i;
        return new CapabilitiesResponse(
            [600, 1200, 1800, 2400, 3600, 7200],
            ["color", "gray"],
            [8],
            SupportsPreview: false,
            SupportsTransparency: true,
            SupportsInfrared: opticFilm135i,
            SupportsMultiExposure: false,
            SupportsScanArea: true,
            SupportsPositionedScanArea: true,
            ["tiff"],
            CapabilityToken: "wia-opticfilm-135-v2",
            MinScanAreaWidthMM: 1.0,
            MinScanAreaHeightMM: 1.0,
            MinScanAreaOriginXMM: 0.0,
            MinScanAreaOriginYMM: 0.0,
            MaxScanAreaWidthMM: 36.0,
            MaxScanAreaHeightMM: 24.0,
            MaxScanAreaOriginXMM: 0.0,
            MaxScanAreaOriginYMM: 0.0,
            ScanAreaUnit: "millimeter",
            BrightnessRange: new OptionRangeResponse(-100.0, 100.0, 1.0),
            ContrastRange: new OptionRangeResponse(-100.0, 100.0, 1.0),
            HardwareExposureRange: null,
            ScanOriginXRange: new OptionRangeResponse(0.0, 36.0, 0.1),
            ScanOriginYRange: new OptionRangeResponse(0.0, 24.0, 0.1),
            ScanWidthRange: new OptionRangeResponse(1.0, 36.0, 0.1),
            ScanHeightRange: new OptionRangeResponse(1.0, 24.0, 0.1));
    }

    private static DeviceIdentity ResolveDeviceIdentity(string deviceId)
    {
        string? name = null;
        string? model = null;
        string? pnp = null;
        try
        {
            dynamic manager = CreateDeviceManager();
            foreach (dynamic info in manager.DeviceInfos)
            {
                if ((int)info.Type != 1 ||
                    !string.Equals((string)info.DeviceID, deviceId, StringComparison.Ordinal))
                {
                    continue;
                }

                name = Property(info, "Name");
                model = Property(info, "Description");
                pnp = Property(info, "PnP ID String");
                break;
            }
        }
        catch
        {
            // Capabilities can still be returned from the opaque device id if WIA
            // metadata is temporarily unavailable.
        }

        string joined = string.Join(
            " ",
            new[] { deviceId, name, model, pnp }.Where(value => !string.IsNullOrWhiteSpace(value)));
        bool opticFilm135i =
            joined.Contains("PID_1436", StringComparison.OrdinalIgnoreCase) ||
            joined.Contains("OpticFilm 135i", StringComparison.OrdinalIgnoreCase) ||
            joined.Contains("Film Scanner(A81)", StringComparison.OrdinalIgnoreCase) ||
            joined.Contains("A81", StringComparison.OrdinalIgnoreCase);
        return new DeviceIdentity(name, model, pnp, opticFilm135i);
    }

    private static int Scan(string deviceId)
    {
        ScanRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<ScanRequest>(
                Console.In.ReadToEnd().TrimStart('\uFEFF'),
                Json) ?? throw new InvalidOperationException("Missing scan request.");
            ScanCore(deviceId, request);
            return 0;
        }
        catch (Exception error) when (request is not null && error is
            COMException or IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or NotSupportedException)
        {
            WriteError(request, 99, WithScannerOwnerHint(CleanMessage(error)));
            return 0;
        }
    }

    private static void ScanCore(string deviceId, ScanRequest request)
    {
        if (!string.Equals(request.DeviceId, deviceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Requested device does not match the scan command.");
        }
        if (request.Preview)
        {
            throw new NotSupportedException("WIA preview is not supported by this local plugin yet.");
        }
        if (request.Infrared)
        {
            throw new NotSupportedException("WIA infrared channel capture is not supported by this local plugin yet.");
        }
        if (!request.OutputRawTiff)
        {
            throw new NotSupportedException("The local WIA plugin only writes TIFF scans.");
        }

        string outputPath = Path.GetFullPath(request.OutputPath);
        string? outputDirectory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new InvalidOperationException("Output path has no parent directory.");
        }
        Directory.CreateDirectory(outputDirectory);

        WriteProgress(request, 1, 0.05);
        ScanWithNaps2Async(deviceId, request, outputPath).GetAwaiter().GetResult();
        WriteProgress(request, 3, 0.92);

        (int width, int height, int pixelDepth) = ReadTiffMetadata(outputPath);
        int actualBitDepth = PerSampleDepth(pixelDepth, request.ColorMode);
        if (width <= 0 || height <= 0 || actualBitDepth != request.BitDepth)
        {
            TryDelete(outputPath);
            WriteError(
                request,
                4,
                $"WIA returned {width}x{height} at {pixelDepth} bits per pixel; requested {request.BitDepth}-bit {request.ColorMode}.");
            return;
        }

        WriteResult(request, 4, outputPath, width, height);
    }

    private static async Task ScanWithNaps2Async(string deviceId, ScanRequest request, string outputPath)
    {
        ScanDriverKind preferred = RequestedScanDriverKind();
        DeviceIdentity identity = ResolveDeviceIdentity(deviceId);
        if (preferred != ScanDriverKind.Wia && identity.IsOpticFilm135i)
        {
            try
            {
                await ScanWithDriverAsync(
                    Driver.Twain,
                    deviceId,
                    request,
                    outputPath,
                    matchWiaDeviceId: false);
                return;
            }
            catch (InvalidOperationException error) when (
                preferred == ScanDriverKind.Auto &&
                IsMissingTwainSource(error))
            {
                throw new InvalidOperationException(OpticFilmScanApiRequiredMessage(), error);
            }
            catch (Exception error) when (preferred == ScanDriverKind.Auto && IsRetryableScanFailure(error))
            {
                TryDelete(outputPath);
            }
        }

        if (preferred == ScanDriverKind.Twain)
        {
            throw new InvalidOperationException(OpticFilmScanApiRequiredMessage());
        }

        await ScanWithDriverAsync(
            Driver.Wia,
            deviceId,
            request,
            outputPath,
            matchWiaDeviceId: true);
    }

    private static async Task ScanWithDriverAsync(
        Driver driver,
        string deviceId,
        ScanRequest request,
        string outputPath,
        bool matchWiaDeviceId)
    {
        using var context = new ScanningContext(new GdiImageContext());
        if (driver == Driver.Twain)
        {
            context.SetUpWin32Worker();
        }

        var controller = new ScanController(context) { PropagateErrors = true };
        List<ScanDevice> devices = await controller.GetDeviceList(driver);
        ScanDevice device = SelectScanDevice(devices, deviceId, matchWiaDeviceId)
            ?? throw new InvalidOperationException($"Requested {driver} scanner was not detected.");

        int count;
        try
        {
            count = await ScanOnceAsync(
                controller,
                CreateScanOptions(driver, device, request, relaxedHolderOptions: false),
                outputPath);
        }
        catch (Exception firstError) when (IsRetryableScanFailure(firstError))
        {
            TryDelete(outputPath);
            try
            {
                count = await ScanOnceAsync(
                    controller,
                    CreateScanOptions(driver, device, request, relaxedHolderOptions: true),
                    outputPath);
            }
            catch (Exception secondError) when (IsRetryableScanFailure(secondError))
            {
                throw FriendlyScanException(secondError, retriedWithRelaxedOptions: true);
            }
        }

        if (count == 0 || !File.Exists(outputPath))
        {
            throw new InvalidOperationException($"The {driver} driver finished without returning a scanned frame.");
        }
    }

    private static ScanDevice? SelectScanDevice(
        IReadOnlyList<ScanDevice> devices,
        string wiaDeviceId,
        bool matchWiaDeviceId)
    {
        if (matchWiaDeviceId)
        {
            return devices.FirstOrDefault(candidate =>
                string.Equals(candidate.ID, wiaDeviceId, StringComparison.Ordinal));
        }

        return devices.FirstOrDefault(IsOpticFilmTwainDevice) ??
               devices.FirstOrDefault(candidate =>
                   ContainsAny(candidate.Name, ["OpticFilm", "Film Scanner", "Plustek", "A81", "135i"])) ??
               devices.FirstOrDefault();
    }

    private static bool IsOpticFilmTwainDevice(ScanDevice device) =>
        ContainsAny(device.Name, ["OpticFilm 135i", "Film Scanner(A81)", "A81", "135i"]);

    private static bool ContainsAny(string? text, IReadOnlyList<string> needles) =>
        !string.IsNullOrWhiteSpace(text) &&
        needles.Any(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private static bool IsMissingTwainSource(Exception error) =>
        error.Message.Contains("Requested Twain scanner was not detected", StringComparison.OrdinalIgnoreCase);

    private static string OpticFilmScanApiRequiredMessage() =>
        "Plustek OpticFilm 135i is detected through WIA, but its standard TWAIN source is not registered. " +
        "The bundled Plustek app uses ScanAPI instead, so Negaflow needs the OpticFilm ScanAPI bridge before this scanner can move from Negaflow.";

    private static ScanOptions CreateScanOptions(
        Driver driver,
        ScanDevice device,
        ScanRequest request,
        bool relaxedHolderOptions)
    {
        var options = new ScanOptions
        {
            Driver = driver,
            Device = device,
            PaperSource = RequestedPaperSource(driver, relaxedHolderOptions),
            Dpi = request.ResolutionDpi,
            BitDepth = string.Equals(request.ColorMode, "gray", StringComparison.Ordinal)
                ? BitDepth.Grayscale
                : BitDepth.Color,
            UseNativeUI = EnvFlag("NEGAFLOW_WIA_NATIVE_UI"),
            MaxQuality = true,
        };
        if (driver == Driver.Wia)
        {
            options.WiaOptions = new WiaOptions
            {
                WiaApiVersion = RequestedWiaApiVersion(),
                OffsetWidth = !EnvFlag("NEGAFLOW_WIA_NO_OFFSET_WIDTH"),
            };
        }

        if (driver == Driver.Wia && !relaxedHolderOptions && !EnvFlag("NEGAFLOW_WIA_NO_PAGE_SIZE"))
        {
            options.PageSize = new PageSize(
                (decimal)(request.ScanArea?.WidthMm ?? 36.0),
                (decimal)(request.ScanArea?.HeightMm ?? 24.0),
                PageSizeUnit.Millimetre);
        }

        return options;
    }

    private static async Task<int> ScanOnceAsync(
        ScanController controller,
        ScanOptions options,
        string outputPath)
    {
        int count = 0;
        await foreach (ProcessedImage image in controller.Scan(
                           options,
                           CancellationToken.None))
        {
            image.Save(outputPath, ImageFileFormat.Tiff);
            image.Dispose();
            count++;
            break;
        }

        return count;
    }

    private static bool IsRetryableScanFailure(Exception error) =>
        error is DeviceFeederEmptyException or ScanDriverException or COMException;

    private static Exception FriendlyScanException(Exception error, bool retriedWithRelaxedOptions)
    {
        string message = error switch
        {
            DeviceFeederEmptyException =>
                "The OpticFilm driver reports that the film holder is empty or not ready. " +
                "Insert/seat the 135 holder and try again.",
            ScanDriverException scanDriverError =>
                $"NAPS2 WIA scan failed: {scanDriverError.Message}",
            _ => CleanMessage(error),
        };
        if (retriedWithRelaxedOptions)
        {
            message += " Retried with automatic holder settings, but the driver still did not return a frame.";
        }

        return new InvalidOperationException(WithScannerOwnerHint(message), error);
    }

    private static PaperSource RequestedPaperSource(Driver driver, bool relaxedHolderOptions)
    {
        string? configured = Environment.GetEnvironmentVariable(
            driver == Driver.Twain ? "NEGAFLOW_TWAIN_PAPER_SOURCE" : "NEGAFLOW_WIA_PAPER_SOURCE");
        if (!string.IsNullOrWhiteSpace(configured) &&
            Enum.TryParse(configured, ignoreCase: true, out PaperSource parsed))
        {
            return parsed;
        }

        return relaxedHolderOptions ? PaperSource.Auto : PaperSource.Flatbed;
    }

    private static ScanDriverKind RequestedScanDriverKind()
    {
        string? configured = Environment.GetEnvironmentVariable("NEGAFLOW_SCAN_DRIVER");
        return configured?.ToLowerInvariant() switch
        {
            "twain" => ScanDriverKind.Twain,
            "wia" => ScanDriverKind.Wia,
            _ => ScanDriverKind.Auto,
        };
    }

    private static WiaApiVersion RequestedWiaApiVersion()
    {
        string? configured = Environment.GetEnvironmentVariable("NEGAFLOW_WIA_API_VERSION");
        if (!string.IsNullOrWhiteSpace(configured) &&
            Enum.TryParse(configured, ignoreCase: true, out WiaApiVersion parsed))
        {
            return parsed;
        }

        return WiaApiVersion.Wia20;
    }

    private static bool EnvFlag(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static dynamic CreateDeviceManager()
    {
        Type type = Type.GetTypeFromProgID("WIA.DeviceManager")
            ?? throw new NotSupportedException("WIA.DeviceManager is not available.");
        return Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Could not create WIA.DeviceManager.");
    }

    private static dynamic FindDeviceInfo(string deviceId)
    {
        dynamic manager = CreateDeviceManager();
        foreach (dynamic info in manager.DeviceInfos)
        {
            if ((int)info.Type == 1 &&
                string.Equals((string)info.DeviceID, deviceId, StringComparison.Ordinal))
            {
                return info;
            }
        }

        throw new InvalidOperationException("Requested WIA scanner was not detected.");
    }

    private static void ApplyRequestedOptions(dynamic item, ScanRequest request)
    {
        const int wiaIpaDataType = 4103;
        const int wiaIpaDepth = 4104;
        const int wiaIpaFormat = 4106;
        const int wiaIpsXres = 6147;
        const int wiaIpsYres = 6148;
        const int wiaIpsXpos = 6149;
        const int wiaIpsYpos = 6150;
        const int wiaIpsXextent = 6151;
        const int wiaIpsYextent = 6152;
        const int wiaIpsBrightness = 6154;
        const int wiaIpsContrast = 6155;

        int samples = string.Equals(request.ColorMode, "color", StringComparison.Ordinal) ? 3 : 1;
        SetProperty(item, wiaIpaFormat, WiaFormatTiff);
        SetProperty(item, wiaIpaDataType, samples == 3 ? 3 : 2);
        SetProperty(item, wiaIpaDepth, request.BitDepth * samples);
        SetProperty(item, wiaIpsXres, request.ResolutionDpi);
        SetProperty(item, wiaIpsYres, request.ResolutionDpi);
        if (request.ScanArea is { } area)
        {
            SetProperty(item, wiaIpsXpos, MillimetersToPixels(area.OriginXmm, request.ResolutionDpi));
            SetProperty(item, wiaIpsYpos, MillimetersToPixels(area.OriginYmm, request.ResolutionDpi));
            SetProperty(item, wiaIpsXextent, Math.Max(1, MillimetersToPixels(area.WidthMm, request.ResolutionDpi)));
            SetProperty(item, wiaIpsYextent, Math.Max(1, MillimetersToPixels(area.HeightMm, request.ResolutionDpi)));
        }
        if (request.BrightnessAdjustment is { } brightness)
        {
            SetProperty(item, wiaIpsBrightness, (int)Math.Round(brightness));
        }
        if (request.ContrastAdjustment is { } contrast)
        {
            SetProperty(item, wiaIpsContrast, (int)Math.Round(contrast));
        }
    }

    private static void SetProperty(dynamic item, int propertyId, object value)
    {
        foreach (dynamic property in item.Properties)
        {
            if ((int)property.PropertyID != propertyId)
            {
                continue;
            }

            try
            {
                property.Value = value;
            }
            catch
            {
                // Some WIA drivers expose read-only or range-limited properties. The transfer
                // result is validated after scanning, so unsupported requests fail explicitly.
            }
            return;
        }
    }

    private static (int Width, int Height, int PixelDepth) ReadTiffMetadata(string path)
    {
        Type type = Type.GetTypeFromProgID("WIA.ImageFile")
            ?? throw new NotSupportedException("WIA.ImageFile is not available.");
        dynamic image = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Could not create WIA.ImageFile.");
        image.LoadFile(path);
        return (
            ReadIntProperty(image, "Width"),
            ReadIntProperty(image, "Height"),
            ReadIntProperty(image, "PixelDepth"));
    }

    private static int ReadIntProperty(dynamic value, string propertyName)
    {
        try
        {
            object property = value.GetType().InvokeMember(
                propertyName,
                System.Reflection.BindingFlags.GetProperty,
                null,
                value,
                null);
            return Convert.ToInt32(property);
        }
        catch
        {
            return 0;
        }
    }

    private static int MillimetersToPixels(double millimeters, int dpi) =>
        (int)Math.Round(millimeters / 25.4 * dpi);

    private static int PerSampleDepth(int pixelDepth, string colorMode)
    {
        int samples = string.Equals(colorMode, "color", StringComparison.Ordinal) ? 3 : 1;
        return samples == 0 || pixelDepth <= 0 ? 0 : pixelDepth / samples;
    }

    private static void WriteProgress(ScanRequest request, ulong sequence, double fraction) =>
        Console.WriteLine(JsonSerializer.Serialize(
            new ScanProgressEvent(
                "progress",
                2,
                request.RequestId,
                sequence,
                fraction),
            Json));

    private static void WriteError(ScanRequest request, ulong sequence, string message) =>
        Console.WriteLine(JsonSerializer.Serialize(
            new ScanErrorEvent(
                "error",
                2,
                request.RequestId,
                sequence,
                message),
            Json));

    private static void WriteResult(
        ScanRequest request,
        ulong sequence,
        string outputPath,
        int width,
        int height) =>
        Console.WriteLine(JsonSerializer.Serialize(
            new ScanResultEvent(
                "result",
                2,
                request.RequestId,
                sequence,
                outputPath,
                width,
                height,
                request.ResolutionDpi,
                request.BitDepth,
                null,
                request.Infrared,
                new AppliedScanOptions(
                    request.DeviceId,
                    request.ResolutionDpi,
                    request.BitDepth,
                    request.ColorMode,
                    request.FilmType,
                    request.ScanArea,
                    request.Infrared,
                    request.MultiExposure,
                    request.HardwareExposureTime,
                    request.BrightnessAdjustment,
                    request.ContrastAdjustment,
                    request.OutputRawTiff)),
            Json));

    private static string CleanMessage(Exception error)
    {
        string message = error is COMException com
            ? $"WIA error 0x{com.HResult:X8}: {com.Message}"
            : error.Message;
        return string.IsNullOrWhiteSpace(message)
            ? error.GetType().Name
            : message.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string WithScannerOwnerHint(string message)
    {
        string[] owners = RunningScannerApplications();
        if (owners.Length == 0 ||
            message.Contains("Close ", StringComparison.OrdinalIgnoreCase))
        {
            return message;
        }

        return $"{message} Close {string.Join(", ", owners)} before scanning with Negaflow.";
    }

    private static string[] RunningScannerApplications()
    {
        string[] names = ["OpticFilm", "VueScan"];
        try
        {
            return names
                .Where(name => Process.GetProcessesByName(name).Length > 0)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string? Property(dynamic info, string name)
    {
        foreach (dynamic property in info.Properties)
        {
            if (string.Equals((string)property.Name, name, StringComparison.Ordinal))
            {
                object? value = property.Value;
                return value?.ToString();
            }
        }

        return null;
    }

    private static string? UsbPart(string? pnp, string marker)
    {
        if (string.IsNullOrWhiteSpace(pnp))
        {
            return null;
        }

        int start = pnp.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0 || pnp.Length < start + marker.Length + 4)
        {
            return null;
        }

        return pnp.Substring(start + marker.Length, 4).ToUpperInvariant();
    }

    private static string? SerialFromPnp(string? pnp)
    {
        if (string.IsNullOrWhiteSpace(pnp))
        {
            return null;
        }

        string[] parts = pnp.Split(['#', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? parts[2] : null;
    }

    private sealed record DetectResponse(List<DeviceResponse> Devices);

    private sealed record DeviceIdentity(
        string? Name,
        string? Model,
        string? Pnp,
        bool IsOpticFilm135i);

    private enum ScanDriverKind
    {
        Auto,
        Twain,
        Wia,
    }

    private sealed record DeviceResponse(
        string Id,
        string DisplayName,
        string Vendor,
        string Model,
        string? ConnectionType,
        string? UsbVendorId,
        string? UsbProductId,
        string? SerialNumber,
        string? VerifiedStatus,
        string? DriverVersion);

    private sealed record OptionRangeResponse(double Minimum, double Maximum, double Step);

    private sealed record CapabilitiesResponse(
        [property: JsonPropertyName("resolutionsDPI")] List<int> ResolutionsDPI,
        List<string> Modes,
        List<int> BitDepths,
        bool SupportsPreview,
        bool SupportsTransparency,
        bool SupportsInfrared,
        bool SupportsMultiExposure,
        bool SupportsScanArea,
        bool SupportsPositionedScanArea,
        List<string> OutputFormats,
        string CapabilityToken,
        [property: JsonPropertyName("minScanAreaWidthMM")] double MinScanAreaWidthMM,
        [property: JsonPropertyName("minScanAreaHeightMM")] double MinScanAreaHeightMM,
        [property: JsonPropertyName("minScanAreaOriginXMM")] double MinScanAreaOriginXMM,
        [property: JsonPropertyName("minScanAreaOriginYMM")] double MinScanAreaOriginYMM,
        [property: JsonPropertyName("maxScanAreaWidthMM")] double MaxScanAreaWidthMM,
        [property: JsonPropertyName("maxScanAreaHeightMM")] double MaxScanAreaHeightMM,
        [property: JsonPropertyName("maxScanAreaOriginXMM")] double MaxScanAreaOriginXMM,
        [property: JsonPropertyName("maxScanAreaOriginYMM")] double MaxScanAreaOriginYMM,
        string ScanAreaUnit,
        OptionRangeResponse? BrightnessRange,
        OptionRangeResponse? ContrastRange,
        OptionRangeResponse? HardwareExposureRange,
        OptionRangeResponse ScanOriginXRange,
        OptionRangeResponse ScanOriginYRange,
        OptionRangeResponse ScanWidthRange,
        OptionRangeResponse ScanHeightRange);

    private sealed record ScanArea(
        [property: JsonPropertyName("originXMM")] double OriginXmm,
        [property: JsonPropertyName("originYMM")] double OriginYmm,
        [property: JsonPropertyName("widthMM")] double WidthMm,
        [property: JsonPropertyName("heightMM")] double HeightMm);

    private sealed record ScanRequest(
        [property: JsonPropertyName("requestID")] Guid RequestId,
        [property: JsonPropertyName("deviceID")] string DeviceId,
        [property: JsonPropertyName("resolutionDPI")] int ResolutionDpi,
        int BitDepth,
        string ColorMode,
        string FilmType,
        bool Preview,
        bool MultiExposure,
        bool Infrared,
        double? BrightnessAdjustment,
        double? ContrastAdjustment,
        ScanArea? ScanArea,
        int? HardwareExposureTime,
        [property: JsonPropertyName("outputRawTIFF")] bool OutputRawTiff,
        string? CapabilityToken,
        string OutputPath);

    private sealed record ScanProgressEvent(
        string Type,
        int ProtocolVersion,
        [property: JsonPropertyName("requestID")] Guid RequestId,
        ulong Sequence,
        double Fraction);

    private sealed record ScanErrorEvent(
        string Type,
        int ProtocolVersion,
        [property: JsonPropertyName("requestID")] Guid RequestId,
        ulong Sequence,
        string Message);

    private sealed record ScanResultEvent(
        string Type,
        int ProtocolVersion,
        [property: JsonPropertyName("requestID")] Guid RequestId,
        ulong Sequence,
        string Path,
        int Width,
        int Height,
        [property: JsonPropertyName("resolutionDPI")] int ResolutionDpi,
        int BitDepth,
        string? IrPath,
        bool HasInfrared,
        AppliedScanOptions AppliedOptions);

    private sealed record AppliedScanOptions(
        [property: JsonPropertyName("deviceID")] string DeviceId,
        [property: JsonPropertyName("resolutionDPI")] int ResolutionDpi,
        int BitDepth,
        string ColorMode,
        string FilmType,
        ScanArea? ScanArea,
        bool Infrared,
        bool MultiExposure,
        int? HardwareExposureTime,
        double? BrightnessAdjustment,
        double? ContrastAdjustment,
        [property: JsonPropertyName("outputRawTIFF")] bool OutputRawTiff);
}
