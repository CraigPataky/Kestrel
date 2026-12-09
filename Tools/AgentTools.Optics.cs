using Microsoft.Extensions.AI;
using System.ComponentModel;
using System.IO;
using System.Windows.Documents;


namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Capture and save a JPG snapshot from the active camera feed into the 'captures' folder and return its relative path (e.g. 'captures/capture_20261208_220236_882.jpg').")]
    public string CaptureSnapshot()
        => _optics.CaptureSnapshot();

    [Description("Inspect an image file inside the sandbox (such as a captured camera snapshot) and answer a question about what is visible in it.")]
    public string InspectImage(
        [Description("Relative path inside the sandbox(do not prefix with 'sandbox/', e.g. 'captures/capture_20261208_220236_882.jpg').")] string relativePath,
        [Description("Specific question or instruction for analyzing the image.")] string question = "Describe everything you see in this image in detail, including objects, text, labels, and surroundings.",
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return "ERR_IMAGE_PATH_EMPTY";

        var fullPath = _fs.ResolveSafePath(relativePath);
        if (!File.Exists(fullPath))
            return $"ERR_IMAGE_NOT_FOUND: {relativePath}";

        var bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length == 0)
            return $"ERR_IMAGE_EMPTY: {relativePath}";

        var client = _plannerFactory.GetClient();
        if (client is null)
            return "ERR_VISION_CLIENT_UNAVAILABLE";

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
        var description = response.Text?.Trim();
        return string.IsNullOrWhiteSpace(description)
            ? "ERR_VISION_EMPTY_RESPONSE"
            : description;
    }
}
