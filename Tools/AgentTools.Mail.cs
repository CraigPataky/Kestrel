using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Fetch and pop waiting emails from Kestrel's POP3 mailbox. Untrusted senders are automatically deleted as spam without entering context; attachments from trusted senders are saved under inbox_attachments/. Check 'remainingOnServer' in the result and call again if more messages remain.")]
    public string FetchInbox(
        [Description("Maximum number of POP3 messages to fetch in this batch (1-50, default 10).")] int maxMessages = 10)
    {
        return _mail.FetchInbox(maxMessages);
    }

    [Description("Send an email via SMTP from Kestrel's mailbox to one or more allowed recipients (subject to allowed_destination_addresses in system/mail_credentials.toml).")]
    public string SendEmail(
        [Description("Destination email address (or comma-separated addresses).")] string to,
        [Description("Email subject line.")] string subject,
        [Description("Plain-text email body.")] string body,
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
            urgent);
    }
}
