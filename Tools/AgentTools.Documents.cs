using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Render a Markdown (.md) or HTML (.html/.htm) file inside the sandbox into a styled HTML report or a publication-grade PDF (e.g., to attach with SendEmail). Output format is determined by outputPath extension (.pdf or .html/.htm). Relative image paths like 'captures/snap.jpg' inside Markdown or HTML are embedded automatically in PDFs.")]
    public string RenderDocument(
        [Description("Sandbox-relative path to the source .md, .markdown, .html, or .htm file (no 'sandbox/' prefix, e.g. 'reports/daily.md').")] string sourcePath,
        [Description("Sandbox-relative output path ending in '.pdf', '.html', or '.htm' (no 'sandbox/' prefix, e.g. 'reports/daily.pdf').")] string outputPath,
        [Description("Optional document title used for the HTML <title> when rendering Markdown.")] string title = "",
        [Description("Visual theme for Markdown rendering: 'light' (default, clean print paper) or 'dark'.")] string theme = "light",
        [Description("Set true for landscape page orientation when rendering PDF (default false = portrait).")] bool landscape = false,
        [Description("Overwrite outputPath if it already exists (default true).")] bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        return _documents.RenderDocument(sourcePath, outputPath, title, theme, landscape, overwrite, cancellationToken);
    }
}
