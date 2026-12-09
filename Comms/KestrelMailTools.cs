using System.IO;
using System.Text.Json;
using Kestrel.Config;
using Kestrel.Memory;
using Kestrel.Telemetry;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MimeKit;

namespace Kestrel.Comms;

public sealed class KestrelMailTools
{
    private readonly MailOptions _cfg;
    private readonly AgentProfileOptions _agent;
    private readonly SandboxFileSystem _fs;
    private readonly ITelemetryBus _bus;

    public KestrelMailTools(LoadedConfig config, SandboxFileSystem fs, ITelemetryBus bus)
    {
        _cfg = config.Options.Comms.Mail;
        _agent = config.Options.Agents.FirstOrDefault() ?? new AgentProfileOptions();
        _fs = fs;
        _bus = bus;
    }

    public string SendEmail(
        string to,
        string subject,
        string body,
        string? attachmentPath = null,
        string? inReplyTo = null,
        bool urgent = false)
    {
        const string tool = "KestrelMailTools.SendEmail";
        var sw = ToolTrace.Call(_bus, tool, new { to, subject, urgent, attachmentPath, inReplyTo });
        try
        {
            var msg = new MimeMessage();
            msg.From.Add(new MailboxAddress(_agent.Callsign, _agent.Email));
            msg.To.Add(MailboxAddress.Parse(to.Trim()));
            msg.Subject = subject;

            if (!string.IsNullOrWhiteSpace(inReplyTo)) msg.InReplyTo = inReplyTo;
            if (urgent)
            {
                msg.Priority = MessagePriority.Urgent;
                msg.Headers.Add("X-Kestrel-Urgent", "true");
            }

            var builder = new BodyBuilder { TextBody = body };
            if (!string.IsNullOrWhiteSpace(attachmentPath))
            {
                var fullPath = _fs.ResolveSafePath(attachmentPath);
                if (!File.Exists(fullPath))
                {
                    var missing = $"ERR_ATTACHMENT_MISSING: {attachmentPath}";
                    ToolTrace.Result(_bus, tool, sw, missing);
                    return missing;
                }
                if (new FileInfo(fullPath).Length > _cfg.MaxAttachmentMb * 1024L * 1024L)
                {
                    var oversized = $"ERR_ATTACHMENT_EXCEEDS_{_cfg.MaxAttachmentMb}MB";
                    ToolTrace.Result(_bus, tool, sw, oversized);
                    return oversized;
                }
                builder.Attachments.Add(fullPath);
            }

            msg.Body = builder.ToMessageBody();

            using var smtp = new SmtpClient();
            smtp.Connect(_cfg.SmtpHost, _cfg.SmtpPort, _cfg.SmtpUseSsl);
            var pass = Environment.GetEnvironmentVariable(_agent.PasswordEnv);
            if (!string.IsNullOrEmpty(pass)) smtp.Authenticate(_agent.Email, pass);
            smtp.Send(msg);
            smtp.Disconnect(true);

            _bus.Emit("MAIL_TRAFFIC", new { dir = "TX", from = _agent.Email, to, subject, urgent, attachment = attachmentPath });
            var result = $"SMTP_DISPATCHED [{msg.MessageId}] -> {to}";
            ToolTrace.Result(_bus, tool, sw, result);
            return result;
        }
        catch (Exception ex)
        {
            ToolTrace.Error(_bus, tool, sw, ex);
            throw;
        }
    }

    public string FetchInbox(int maxMessages = 10)
    {
        const string tool = "KestrelMailTools.FetchInbox";
        var sw = ToolTrace.Call(_bus, tool, new { maxMessages });
        try
        {
            var results = new List<object>();
            using var pop = new Pop3Client();
            pop.Connect(_cfg.Pop3Host, _cfg.Pop3Port, _cfg.Pop3UseSsl);
            var pass = Environment.GetEnvironmentVariable(_agent.PasswordEnv);
            if (!string.IsNullOrEmpty(pass)) pop.Authenticate(_agent.Email, pass);

            int count = Math.Min(pop.Count, maxMessages);
            for (int i = 0; i < count; i++)
            {
                var msg = pop.GetMessage(i);
                string? savedRel = null;

                var part = msg.Attachments.OfType<MimePart>().FirstOrDefault();
                if (part != null)
                {
                    var safeName = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Path.GetFileName(part.FileName ?? "payload.bin")}";
                    savedRel = $"inbox_attachments/{safeName}";
                    using var stream = File.Create(_fs.ResolveSafePath(savedRel));
                    part.Content.DecodeTo(stream);
                }

                var item = new
                {
                    messageId = msg.MessageId,
                    inReplyTo = msg.InReplyTo,
                    from = msg.From.ToString(),
                    subject = msg.Subject,
                    urgent = msg.Headers["X-Kestrel-Urgent"] == "true" || msg.Priority == MessagePriority.Urgent,
                    body = msg.TextBody ?? string.Empty,
                    attachment = savedRel
                };
                results.Add(item);
                _bus.Emit("MAIL_TRAFFIC", new { dir = "RX", from = item.from, to = _agent.Email, subject = item.subject, urgent = item.urgent, attachment = savedRel });

                if (_cfg.DeleteFromServerOnFetch) pop.DeleteMessage(i);
            }

            pop.Disconnect(true);
            var result = JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true });
            ToolTrace.Result(_bus, tool, sw, new { messages = results.Count, length = result.Length });
            return result;
        }
        catch (Exception ex)
        {
            ToolTrace.Error(_bus, tool, sw, ex);
            throw;
        }
    }
}
