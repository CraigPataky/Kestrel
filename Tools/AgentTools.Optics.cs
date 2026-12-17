using System.ComponentModel;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenCvSharp;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    private static readonly HashSet<string> EditableImageOutputExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp"
    };

    [Description("Capture and save a JPG snapshot from the active camera feed into the 'captures' folder and return its relative path (e.g. 'captures/capture_20261208_220236_882.jpg').")]
    public string CaptureSnapshot()
        => _optics.CaptureSnapshot();

    [Description("Inspect an image file inside the sandbox (such as a captured camera snapshot) and answer a question about what is visible in it.")]
    public string InspectImage(
        [Description("Relative path inside the sandbox (do not prefix with 'sandbox/', e.g. 'captures/capture_20261208_220236_882.jpg').")] string relativePath,
        [Description("Specific question or instruction for analyzing the image.")] string question = "Describe everything you see in this image in detail, including objects, text, labels, and surroundings.",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return "ERR_IMAGE_PATH_EMPTY";

        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        if (_fs.IsRestrictedSecretPath(relativePath))
            return $"ERR_RESTRICTED_SECRET_FILE: {relativePath}";

        var fullPath = _fs.ResolveSafePath(relativePath);
        if (!File.Exists(fullPath))
            return $"ERR_IMAGE_NOT_FOUND: {relativePath}";

        var bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length == 0)
            return $"ERR_IMAGE_EMPTY: {relativePath}";

        var client = _plannerFactory.GetClient();
        if (client is null)
            return "ERR_VISION_CLIENT_UNAVAILABLE";

        string? dimensionHeader = null;
        try
        {
            using var probe = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
            if (!probe.Empty())
                dimensionHeader = $"[Image: {relativePath.Replace('\\', '/')} | {probe.Width}x{probe.Height} px]";
        }
        catch
        {
        }

        var mimeType = System.IO.Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/jpeg"
        };

        var prompt = string.IsNullOrWhiteSpace(question)
            ? "Describe everything you see in this image in detail, including objects, text, and surroundings."
            : question.Trim();

        List<ChatMessage> messages =
        [
            new ChatMessage(ChatRole.System, "You are a precise visual inspection sensor. Describe only what is directly visible in the provided image, including any readable text, labels, objects, and positions."),
            new ChatMessage(ChatRole.User,
            [
                new TextContent(prompt),
                new DataContent(bytes, mimeType)
            ])
        ];

        var response = client.GetResponseAsync(messages, cancellationToken: cancellationToken).GetAwaiter().GetResult();
        _tokens.Record("InspectImage", response.Usage, isMainContext: false);
        var description = response.Text?.Trim();
        if (string.IsNullOrWhiteSpace(description))
            return "ERR_VISION_EMPTY_RESPONSE";

        return dimensionHeader is null
            ? description
            : $"{dimensionHeader}\n{description}";
    }

    [Description("Crop and/or solidly redact (blank out) regions of a sandbox image (JPG, PNG, WEBP, BMP) and save the edited result to outputPath. Redaction boxes are applied in source-image coordinates BEFORE cropping so all coordinates can come from one InspectImage pass.")]
    public string EditImage(
        [Description("Sandbox-relative source image path (no 'sandbox/' prefix, e.g. 'captures/snap.jpg').")] string sourcePath,
        [Description("Sandbox-relative output image path ending in .jpg, .jpeg, .png, .webp, or .bmp (e.g. 'reports/bench_clean.jpg').")] string outputPath,
        [Description("Optional JSON crop rectangle: '{\"x\":0.1,\"y\":0.2,\"width\":0.6,\"height\":0.5}' (also accepts 'w'/'h'). Leave empty to keep full frame.")] string cropBoxJson = "",
        [Description("Optional JSON array of rectangles to solidly blank out before cropping: '[{\"x\":0.65,\"y\":0.05,\"width\":0.25,\"height\":0.12}]'.")] string redactBoxesJson = "",
        [Description("Coordinate unit for cropBoxJson and redactBoxesJson: 'normalized' (default, 0.0-1.0 fractions of source width/height) or 'pixels'.")] string coordinateUnit = "normalized",
        [Description("Solid fill color for redacted boxes: 'white' (default), 'black', or any '#RRGGBB' / '#RGB' hex color (e.g. '#0F172A' to match a background).")] string redactColor = "white",
        [Description("Overwrite outputPath if it already exists (default true).")] bool overwrite = true)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return "ERR_IMAGE_PATH_EMPTY: Provide sourcePath.";

        if (string.IsNullOrWhiteSpace(outputPath))
            return "ERR_OUTPUT_PATH_EMPTY: Provide outputPath.";

        if (!_fs.IsAllowed(sourcePath))
            return $"ERR_PATH_NOT_ALLOWED: {sourcePath}";

        if (_fs.IsRestrictedSecretPath(sourcePath))
            return $"ERR_RESTRICTED_SECRET_FILE: {sourcePath}";

        if (!_fs.IsAllowed(outputPath))
            return $"ERR_PATH_NOT_ALLOWED: {outputPath}";

        if (_fs.IsSystemPath(outputPath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {outputPath}";

        var outExt = System.IO.Path.GetExtension(outputPath.Trim());
        if (!EditableImageOutputExtensions.Contains(outExt))
            return $"ERR_UNSUPPORTED_IMAGE_OUTPUT: '{outputPath}' must end with .jpg, .jpeg, .png, .webp, or .bmp.";

        var hasCrop = !string.IsNullOrWhiteSpace(cropBoxJson);
        var hasRedact = !string.IsNullOrWhiteSpace(redactBoxesJson);
        if (!hasCrop && !hasRedact)
            return "ERR_IMAGE_NO_OPERATIONS: Provide cropBoxJson, redactBoxesJson, or both.";

        var unit = string.IsNullOrWhiteSpace(coordinateUnit) ? "normalized" : coordinateUnit.Trim().ToLowerInvariant();
        if (unit is not ("normalized" or "pixels"))
            return $"ERR_INVALID_COORDINATE_UNIT: '{coordinateUnit}' must be 'normalized' or 'pixels'.";

        if (!TryParseRedactColor(redactColor, out var red, out var green, out var blue, out var fillName, out var colorError))
            return colorError;

        var fullSource = _fs.ResolveSafePath(sourcePath);
        if (!File.Exists(fullSource))
            return $"ERR_IMAGE_NOT_FOUND: {sourcePath}";

        var fullOutput = _fs.ResolveSafePath(outputPath);
        if (File.Exists(fullOutput) && !overwrite)
            return $"ERR_FILE_EXISTS: {outputPath} already exists. Set overwrite=true to replace it.";

        var sourceBytes = File.ReadAllBytes(fullSource);
        if (sourceBytes.Length == 0)
            return $"ERR_IMAGE_EMPTY: {sourcePath}";

        using var srcMat = Cv2.ImDecode(sourceBytes, ImreadModes.Unchanged);
        if (srcMat.Empty())
            return $"ERR_IMAGE_DECODE_FAILED: Could not decode '{sourcePath}' as a supported image.";

        int srcWidth = srcMat.Width;
        int srcHeight = srcMat.Height;
        bool normalized = unit == "normalized";

        var redactRects = new List<Rect>();
        if (hasRedact)
        {
            if (!TryParseRedactArray(redactBoxesJson, srcWidth, srcHeight, normalized, out redactRects, out var redactError))
                return redactError;
        }

        Rect? cropRect = null;
        if (hasCrop)
        {
            if (!TryParseSingleRect(cropBoxJson, "cropBoxJson", srcWidth, srcHeight, normalized, out var parsedCrop, out var cropError))
                return cropError;
            cropRect = parsedCrop;
        }

        var fillScalar = srcMat.Channels() == 1
            ? new Scalar(Math.Clamp((int)Math.Round(0.299 * red + 0.587 * green + 0.114 * blue), 0, 255))
            : new Scalar(blue, green, red, 255);

        foreach (var rect in redactRects)
        {
            Cv2.Rectangle(srcMat, rect, fillScalar, thickness: -1);
        }

        using var outputMat = cropRect.HasValue
            ? new Mat(srcMat, cropRect.Value)
            : srcMat.Clone();

        var encodeExt = outExt.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            ? ".jpg"
            : outExt.ToLowerInvariant();

        if (!Cv2.ImEncode(encodeExt, outputMat, out var encodedBytes) || encodedBytes.Length == 0)
            return $"ERR_IMAGE_ENCODE_FAILED: Could not encode '{outputPath}'.";

        var outDir = System.IO.Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrWhiteSpace(outDir))
            Directory.CreateDirectory(outDir);

        var tempOut = fullOutput + ".kestrel_tmp";
        try
        {
            File.WriteAllBytes(tempOut, encodedBytes);
            File.Move(tempOut, fullOutput, overwrite: true);
        }
        catch (Exception ex)
        {
            TryDeleteImageTempQuietly(tempOut);
            return $"ERR_IMAGE_SAVE_FAILED: {ex.Message}";
        }

        return JsonSerializer.Serialize(new
        {
            sourcePath = sourcePath.Trim().Replace('\\', '/'),
            outputPath = outputPath.Trim().Replace('\\', '/'),
            coordinateUnit = unit,
            sourceWidth = srcWidth,
            sourceHeight = srcHeight,
            outputWidth = outputMat.Width,
            outputHeight = outputMat.Height,
            cropped = cropRect.HasValue,
            redactedBoxesCount = redactRects.Count,
            redactColor = redactRects.Count > 0 ? fillName : null,
            bytesWritten = encodedBytes.Length
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static bool TryParseRedactArray(
        string json,
        int imgWidth,
        int imgHeight,
        bool normalized,
        out List<Rect> rects,
        out string error)
    {
        rects = [];
        error = string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "ERR_INVALID_REDACT_BOXES: redactBoxesJson must be a JSON array of rectangle objects.";
                return false;
            }

            int idx = 0;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!TryParseRectElement(item, $"redactBoxesJson[{idx}]", imgWidth, imgHeight, normalized, out var rect, out error))
                    return false;

                rects.Add(rect);
                idx++;
            }

            if (rects.Count == 0)
            {
                error = "ERR_INVALID_REDACT_BOXES: redactBoxesJson array was empty.";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"ERR_INVALID_REDACT_BOXES: {ex.Message}";
            return false;
        }
    }

    private static bool TryParseSingleRect(
        string json,
        string fieldName,
        int imgWidth,
        int imgHeight,
        bool normalized,
        out Rect rect,
        out string error)
    {
        rect = default;
        error = string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return TryParseRectElement(doc.RootElement, fieldName, imgWidth, imgHeight, normalized, out rect, out error);
        }
        catch (JsonException ex)
        {
            error = $"ERR_INVALID_RECTANGLE [{fieldName}]: {ex.Message}";
            return false;
        }
    }

    private static bool TryParseRectElement(
        JsonElement el,
        string fieldName,
        int imgWidth,
        int imgHeight,
        bool normalized,
        out Rect rect,
        out string error)
    {
        rect = default;
        error = string.Empty;

        if (el.ValueKind != JsonValueKind.Object)
        {
            error = $"ERR_INVALID_RECTANGLE [{fieldName}]: Expected JSON object with x, y, width, height.";
            return false;
        }

        if (!TryReadDouble(el, ["x", "left"], out var x) ||
            !TryReadDouble(el, ["y", "top"], out var y) ||
            !TryReadDouble(el, ["width", "w"], out var w) ||
            !TryReadDouble(el, ["height", "h"], out var h))
        {
            error = $"ERR_INVALID_RECTANGLE [{fieldName}]: Must include numeric 'x', 'y', 'width' (or 'w'), and 'height' (or 'h').";
            return false;
        }

        if (double.IsNaN(x) || double.IsInfinity(x) ||
            double.IsNaN(y) || double.IsInfinity(y) ||
            double.IsNaN(w) || double.IsInfinity(w) ||
            double.IsNaN(h) || double.IsInfinity(h))
        {
            error = $"ERR_INVALID_RECTANGLE [{fieldName}]: Coordinates must be finite numbers.";
            return false;
        }

        if (w <= 0 || h <= 0)
        {
            error = $"ERR_INVALID_RECTANGLE [{fieldName}]: width and height must be positive.";
            return false;
        }

        double px = normalized ? x * imgWidth : x;
        double py = normalized ? y * imgHeight : y;
        double pw = normalized ? w * imgWidth : w;
        double ph = normalized ? h * imgHeight : h;

        int x1 = Math.Clamp((int)Math.Round(px), 0, imgWidth);
        int y1 = Math.Clamp((int)Math.Round(py), 0, imgHeight);
        int x2 = Math.Clamp((int)Math.Round(px + pw), 0, imgWidth);
        int y2 = Math.Clamp((int)Math.Round(py + ph), 0, imgHeight);

        if (x2 <= x1 || y2 <= y1)
        {
            error = $"ERR_RECTANGLE_OUT_OF_BOUNDS [{fieldName}]: Rectangle does not overlap the {imgWidth}x{imgHeight} image.";
            return false;
        }

        rect = new Rect(x1, y1, x2 - x1, y2 - y1);
        return true;
    }

    private static bool TryReadDouble(JsonElement obj, string[] names, out double value)
    {
        foreach (var name in names)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Number &&
                    prop.Value.TryGetDouble(out value))
                {
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    private static bool TryParseRedactColor(
        string? rawColor,
        out byte r,
        out byte g,
        out byte b,
        out string normalizedColor,
        out string error)
    {
        r = 255;
        g = 255;
        b = 255;
        normalizedColor = "white";
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawColor))
            return true;

        var trimmed = rawColor.Trim();
        if (trimmed.Equals("white", StringComparison.OrdinalIgnoreCase))
            return true;

        if (trimmed.Equals("black", StringComparison.OrdinalIgnoreCase))
        {
            r = 0;
            g = 0;
            b = 0;
            normalizedColor = "black";
            return true;
        }

        if (trimmed.StartsWith('#'))
        {
            var hex = trimmed[1..];
            if (hex.Length == 3 &&
                TryParseHexNibble(hex[0], out var rNib) &&
                TryParseHexNibble(hex[1], out var gNib) &&
                TryParseHexNibble(hex[2], out var bNib))
            {
                r = (byte)((rNib << 4) | rNib);
                g = (byte)((gNib << 4) | gNib);
                b = (byte)((bNib << 4) | bNib);
                normalizedColor = $"#{r:X2}{g:X2}{b:X2}";
                return true;
            }

            if (hex.Length == 6 &&
                byte.TryParse(hex.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out r) &&
                byte.TryParse(hex.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out g) &&
                byte.TryParse(hex.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out b))
            {
                normalizedColor = $"#{r:X2}{g:X2}{b:X2}";
                return true;
            }
        }

        error = $"ERR_INVALID_REDACT_COLOR: '{rawColor}' must be 'white', 'black', or a hex color like '#FFFFFF' or '#0F172A'.";
        return false;
    }

    private static bool TryParseHexNibble(char ch, out int value)
    {
        if (ch is >= '0' and <= '9')
        {
            value = ch - '0';
            return true;
        }

        if (ch is >= 'a' and <= 'f')
        {
            value = ch - 'a' + 10;
            return true;
        }

        if (ch is >= 'A' and <= 'F')
        {
            value = ch - 'A' + 10;
            return true;
        }

        value = 0;
        return false;
    }

    private static void TryDeleteImageTempQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
