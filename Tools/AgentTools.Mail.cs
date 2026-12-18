using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Fetch and pop waiting emails from Kestrel's POP3 mailbox. Untrusted senders and messages flagged by Kestrel's two-layer spam/security firewall (header/bulk checks + isolated 1-shot LLM bouncer) are automatically hard-deleted before entering context or saving attachments; attachments from allowed emails are saved under inbox_attachments/ (dangerous executable/script extensions are skipped). Check 'remainingOnServer' and 'heldForRetryCount' in the result and call again if more messages remain.")]
    public string FetchInbox(
        [Description("Maximum number of POP3 messages to fetch in this batch (1-50, default 10).")] int maxMessages = 10,
        CancellationToken cancellationToken = default)
    {
        return _mail.FetchInbox(maxMessages, cancellationToken);
    }

    [Description("Send an email via SMTP from Kestrel's mailbox to one or more allowed recipients (subject to allowed_destination_addresses in system/mail_credentials.toml). Use plain-text 'body' for quick alerts or peer agent messages, and optionally add 'htmlBody' or 'htmlBodyFile' for nicely formatted human-facing HTML reports.")]
    public string SendEmail(
        [Description("Destination email address (or comma-separated addresses).")] string to,
        [Description("Email subject line.")] string subject,
        [Description("Plain-text email body (optional if htmlBody or htmlBodyFile is provided, in which case a plain-text fallback is auto-generated).")] string body = "",
        [Description("Optional inline HTML email body for formatted human-facing reports (multipart/alternative). Leave empty if using htmlBodyFile or sending plain text.")] string htmlBody = "",
        [Description("Optional sandbox-relative path to an .html file (no 'sandbox/' prefix, e.g. 'reports/summary.html') to send as the HTML email body. Leave empty if passing inline htmlBody.")] string htmlBodyFile = "",
        [Description("Optional sandbox-relative path (no 'sandbox/' prefix, e.g. 'captures/snap.jpg' or 'report.md') to attach.")] string attachmentPath = "",
        [Description("Optional Message-ID header of the email being replied to (for email threading).")] string inReplyTo = "",
        [Description("Set true to mark the email with urgent priority.")] bool urgent = false)
    {
        return _mail.SendEmail(
            to,
            subject,
            body,
            string.IsNullOrWhiteSpace(attachmentPath) ? null : attachmentPath,
            string.IsNullOrWhiteSpace(inReplyTo) ? null : inReplyTo,
            urgent,
            string.IsNullOrWhiteSpace(htmlBody) ? null : htmlBody,
            string.IsNullOrWhiteSpace(htmlBodyFile) ? null : htmlBodyFile);
    }
}
