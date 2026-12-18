using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kestrel.Config;
using Kestrel.Memory;
using Kestrel.Telemetry;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MimeKit;

namespace Kestrel.Comms;

public sealed class KestrelMailTools
{
    private const int MaxBodyCharsPerMessage = 6_000;
    private const int MaxTotalFetchChars = 16_000;
    private const int NetworkTimeoutMs = 20_000;

    private static readonly Regex HtmlScriptStyleRegex = new(
        @"<(script|style|noscript|svg)\b[^>]*>[\s\S]*?</\1>|<!--[\s\S]*?-->",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlBlockBreakRegex = new(
        @"</?(p|div|li|tr|h[1-6]|section|article|header|footer|blockquote|pre|hr|br)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private static readonly Regex MultiBlankLinesRegex = new(
        @"\n{3,}",
        RegexOptions.Compiled);

    private readonly MailCredentialsStore _store;
    private readonly SandboxFileSystem _fs;
    private readonly MailSecurityFilter _securityFilter;
    private readonly ITelemetryBus _bus;
    private readonly object _popGate = new();

    public KestrelMailTools(
        LoadedConfig config,
        SandboxFileSystem fs,
        MailSecurityFilter securityFilter,
        ITelemetryBus bus)
    {
        _fs = fs;
        _securityFilter = securityFilter;
        _bus = bus;
        _store = new MailCredentialsStore(fs, config);
    }

    public TimeSpan GetPollInterval()
    {
        var settings = _store.Load();
        return TimeSpan.FromMinutes(Math.Clamp(settings.PollIntervalMinutes, 0.25, 1440.0));
    }

    public bool IsSleepPollingEnabled()
    {
        var settings = _store.Load();
        return settings.WakeOnMail && settings.IsConfiguredForPop3(out _);
    }

    /// <summary>
    /// Non-destructive POP3 check used strictly while the agent is sleeping.
    /// Does not pop or delete messages; only reports whether any message is waiting.
    /// </summary>
    public MailPeekResult PeekInboxCount()
    {
        var settings = _store.Load();
        if (!settings.IsConfiguredForPop3(out var err))
            return new MailPeekResult(Checked: false, MessageCount: 0, Detail: err);

        lock (_popGate)
        {
            try
            {
                using var pop = new Pop3Client { Timeout = NetworkTimeoutMs };
                pop.Connect(settings.Pop3Host, settings.Pop3Port, settings.GetPop3Security());
                if (settings.HasUsablePassword())
                    pop.Authenticate(settings.EffectiveUsername, settings.Password);

                int count = pop.Count;
                pop.Disconnect(true);

                var pollInterval = TimeSpan.FromMinutes(Math.Clamp(settings.PollIntervalMinutes, 0.25, 1440.0));
                var nowUtc = DateTimeOffset.UtcNow;
                _bus.Emit("MAIL_POLL", new
                {
                    host = settings.Pop3Host,
                    waiting = count,
                    pollIntervalMinutes = Math.Round(pollInterval.TotalMinutes, 2),
                    nextPollUtc = count > 0 ? (DateTimeOffset?)null : nowUtc + pollInterval,
                    utc = nowUtc
                });

                return new MailPeekResult(
                    Checked: true,
                    MessageCount: count,
                    Detail: count > 0 ? $"{count} message(s) waiting" : "empty");
            }
            catch (Exception ex)
            {
                var pollInterval = TimeSpan.FromMinutes(Math.Clamp(settings.PollIntervalMinutes, 0.25, 1440.0));
                var nowUtc = DateTimeOffset.UtcNow;
                _bus.Emit("MAIL_POLL", new
                {
                    host = settings.Pop3Host,
                    error = ex.Message,
                    pollIntervalMinutes = Math.Round(pollInterval.TotalMinutes, 2),
                    nextPollUtc = nowUtc + pollInterval,
                    utc = nowUtc
                });

                return new MailPeekResult(Checked: false, MessageCount: 0, Detail: ex.Message);
            }
        }
    }

    public object GetEnvironmentSummary()
    {
        var settings = _store.Load();
        var popConfigured = settings.IsConfiguredForPop3(out _);
        var smtpConfigured = settings.IsConfiguredForSmtp(out _);

        return new
        {
            enabled = settings.Enabled,
            email = settings.Enabled ? settings.Email : null,
            pop3Configured = popConfigured,
            smtpConfigured = smtpConfigured,
            pollIntervalMinutes = settings.PollIntervalMinutes,
            wakeOnMail = settings.WakeOnMail,
            deleteFromServerOnFetch = settings.DeleteFromServerOnFetch,
            spamFilterEnabled = settings.SpamFilterEnabled,
            llmFilterEnabled = settings.LlmFilterEnabled,
            failClosed = settings.FailClosed,
            trustedSourcePolicy = settings.HasAnyTrustedSource
                ? "ANY_ADDRESS"
                : $"{settings.TrustedSourceAddresses.Count} allowed sender(s)",
            allowedDestinationPolicy = settings.HasAnyAllowedDestination
                ? "ANY_ADDRESS"
                : $"{settings.AllowedDestinationAddresses.Count} allowed recipient(s)"
        };
    }

    public string SendEmail(
        string to,
        string subject,
        string body = "",
        string? attachmentPath = null,
        string? inReplyTo = null,
        bool urgent = false,
        string? htmlBody = null,
        string? htmlBodyFile = null)
    {
        var settings = _store.Load();
        if (!settings.IsConfiguredForSmtp(out var configError))
            return configError;

        if (string.IsNullOrWhiteSpace(to))
            return "ERR_MAIL_NO_RECIPIENT: Provide one or more destination email addresses.";

        if (!InternetAddressList.TryParse(to.Trim(), out var parsedList) || parsedList.Mailboxes.Count() == 0)
            return $"ERR_MAIL_INVALID_RECIPIENT: Could not parse recipient address '{to}'.";

        var recipients = parsedList.Mailboxes.ToList();
        if (!settings.IsAllowedDestination(recipients, out var blockedRecipient))
            return $"ERR_DESTINATION_NOT_ALLOWED: Recipient '{blockedRecipient}' is not listed in allowed_destination_addresses.";

        var hasInlineHtml = !string.IsNullOrWhiteSpace(htmlBody);
        var hasHtmlFile = !string.IsNullOrWhiteSpace(htmlBodyFile);
        if (hasInlineHtml && hasHtmlFile)
            return "ERR_MAIL_AMBIGUOUS_HTML_BODY: Provide either inline 'htmlBody' OR 'htmlBodyFile', not both.";

        string? resolvedHtml = null;
        if (hasInlineHtml)
        {
            resolvedHtml = htmlBody;
        }
        else if (hasHtmlFile)
        {
            var cleanHtmlPath = htmlBodyFile!.Trim();
            if (!_fs.IsAllowed(cleanHtmlPath))
                return $"ERR_PATH_NOT_ALLOWED: {htmlBodyFile}";

            if (_fs.IsRestrictedSecretPath(cleanHtmlPath))
                return $"ERR_RESTRICTED_SECRET_FILE: {htmlBodyFile} cannot be sent.";

            var fullHtmlPath = _fs.ResolveSafePath(cleanHtmlPath);
            if (!File.Exists(fullHtmlPath))
                return $"ERR_HTML_BODY_FILE_MISSING: {htmlBodyFile}";

            var maxHtmlBytes = Math.Min(settings.MaxAttachmentMb * 1024L * 1024L, 2L * 1024 * 1024);
            if (new FileInfo(fullHtmlPath).Length > maxHtmlBytes)
                return $"ERR_HTML_BODY_TOO_LARGE: {htmlBodyFile} exceeds {maxHtmlBytes / (1024 * 1024)} MB limit.";

            var htmlBytes = File.ReadAllBytes(fullHtmlPath);
            int checkLen = Math.Min(htmlBytes.Length, 512);
            for (int i = 0; i < checkLen; i++)
            {
                if (htmlBytes[i] == 0)
                    return $"ERR_HTML_BODY_BINARY: {htmlBodyFile} appears to be a binary file; pass it via 'attachmentPath' instead.";
            }

            resolvedHtml = System.Text.Encoding.UTF8.GetString(htmlBytes);
        }

        if (string.IsNullOrWhiteSpace(body) && string.IsNullOrWhiteSpace(resolvedHtml))
            return "ERR_MAIL_EMPTY_BODY: Provide 'body' (plain text), 'htmlBody', or 'htmlBodyFile'.";

        try
        {
            var msg = new MimeMessage();
            msg.From.Add(new MailboxAddress(settings.Callsign, settings.Email.Trim()));
            msg.To.AddRange(recipients);
            msg.Subject = subject ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(inReplyTo))
                msg.InReplyTo = inReplyTo.Trim();

            if (urgent)
            {
                msg.Priority = MessagePriority.Urgent;
                msg.Headers.Add("X-Kestrel-Urgent", "true");
            }

            var resolvedText = !string.IsNullOrWhiteSpace(body)
                ? body
                : ConvertHtmlToReadableText(resolvedHtml!);

            var builder = new BodyBuilder
            {
                TextBody = resolvedText
            };

            if (!string.IsNullOrWhiteSpace(resolvedHtml))
                builder.HtmlBody = resolvedHtml;

            string? cleanAttachment = null;

            if (!string.IsNullOrWhiteSpace(attachmentPath))
            {
                cleanAttachment = attachmentPath.Trim();
                if (!_fs.IsAllowed(cleanAttachment))
                    return $"ERR_PATH_NOT_ALLOWED: {attachmentPath}";

                if (_fs.IsRestrictedSecretPath(cleanAttachment))
                    return $"ERR_RESTRICTED_SECRET_FILE: {attachmentPath} cannot be attached.";

                var fullPath = _fs.ResolveSafePath(cleanAttachment);
                if (!File.Exists(fullPath))
                    return $"ERR_ATTACHMENT_MISSING: {attachmentPath}";

                var maxBytes = settings.MaxAttachmentMb * 1024L * 1024L;
                if (new FileInfo(fullPath).Length > maxBytes)
                    return $"ERR_ATTACHMENT_EXCEEDS_{settings.MaxAttachmentMb}MB";

                builder.Attachments.Add(fullPath);
            }

            msg.Body = builder.ToMessageBody();

            using var smtp = new SmtpClient { Timeout = NetworkTimeoutMs };
            smtp.Connect(settings.SmtpHost, settings.SmtpPort, settings.GetSmtpSecurity());
            if (settings.HasUsablePassword())
                smtp.Authenticate(settings.EffectiveUsername, settings.Password);

            smtp.Send(msg);
            smtp.Disconnect(true);

            var toSummary = string.Join(", ", recipients.Select(r => r.Address));
            _bus.Emit("MAIL_TRAFFIC", new
            {
                dir = "TX",
                from = settings.Email,
                to = toSummary,
                subject = Clip(msg.Subject, 140),
                urgent,
                html = !string.IsNullOrWhiteSpace(resolvedHtml),
                attachment = cleanAttachment
            });

            return $"SMTP_DISPATCHED [{msg.MessageId}] -> {toSummary}";
        }
        catch (Exception ex)
        {
            return $"ERR_SMTP_FAILED: {ex.Message}";
        }
    }

    public string FetchInbox(int maxMessages = 10, CancellationToken cancellationToken = default)
    {
        var settings = _store.Load();
        if (!settings.IsConfiguredForPop3(out var configError))
            return configError;

        var limit = Math.Clamp(maxMessages, 1, 50);

        lock (_popGate)
        {
            try
            {
                var results = new List<object>();
                int blockedUntrustedCount = 0;
                int blockedSecurityCount = 0;
                int heldForRetryCount = 0;
                int deletedCount = 0;
                int totalOnServer;
                int remainingChars = MaxTotalFetchChars;
                bool truncatedOutput = false;

                using var pop = new Pop3Client { Timeout = NetworkTimeoutMs };
                pop.Connect(settings.Pop3Host, settings.Pop3Port, settings.GetPop3Security(), cancellationToken);
                if (settings.HasUsablePassword())
                    pop.Authenticate(settings.EffectiveUsername, settings.Password, cancellationToken);

                totalOnServer = pop.Count;
                int toInspect = Math.Min(totalOnServer, limit);

                for (int i = 0; i < toInspect; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var msg = pop.GetMessage(i, cancellationToken);
                    var fromStr = msg.From.ToString();
                    var subjectStr = msg.Subject ?? string.Empty;

                    if (!settings.IsTrustedSource(msg))
                    {
                        blockedUntrustedCount++;
                        pop.DeleteMessage(i, cancellationToken);
                        deletedCount++;
                        _bus.Emit("MAIL_TRAFFIC", new
                        {
                            dir = "RX_BLOCKED",
                            from = fromStr,
                            to = settings.Email,
                            subject = Clip(subjectStr, 140) ?? "(no subject)",
                            reason = "UNTRUSTED_SOURCE"
                        });
                        continue;
                    }

                    // Screen ALL senders (including trusted) through Layer 1 + Layer 2 BEFORE saving any attachments
                    var screen = _securityFilter.ScreenMessage(msg, settings, cancellationToken);
                    if (screen.Verdict == MailVerdict.HardDelete)
                    {
                        blockedSecurityCount++;
                        pop.DeleteMessage(i, cancellationToken);
                        deletedCount++;
                        _bus.Emit("MAIL_TRAFFIC", new
                        {
                            dir = "RX_BLOCKED",
                            from = fromStr,
                            to = settings.Email,
                            subject = Clip(subjectStr, 140) ?? "(no subject)",
                            reason = screen.ReasonCode,
                            detail = Clip(screen.Detail, 180),
                            categories = screen.Categories,
                            confidence = screen.Confidence
                        });
                        continue;
                    }

                    if (screen.Verdict == MailVerdict.HoldRetry)
                    {
                        heldForRetryCount++;
                        _bus.Emit("MAIL_TRAFFIC", new
                        {
                            dir = "RX_BLOCKED",
                            from = fromStr,
                            to = settings.Email,
                            subject = Clip(subjectStr, 140) ?? "(no subject)",
                            reason = screen.ReasonCode,
                            detail = Clip(screen.Detail, 180),
                            heldOnServer = true
                        });
                        continue;
                    }

                    var savedAttachments = SaveAttachments(msg, settings);
                    var clippedBody = ClipBodyForContext(
                        screen.SanitizedBody,
                        Math.Min(MaxBodyCharsPerMessage, Math.Max(400, remainingChars)),
                        out var wasClipped);
                    if (wasClipped)
                        truncatedOutput = true;

                    remainingChars = Math.Max(0, remainingChars - clippedBody.Length);

                    var urgent = msg.Headers["X-Kestrel-Urgent"] == "true" || msg.Priority == MessagePriority.Urgent;

                    results.Add(new
                    {
                        messageId = msg.MessageId,
                        inReplyTo = msg.InReplyTo,
                        date = msg.Date.ToString("O"),
                        from = fromStr,
                        replyTo = msg.ReplyTo.ToString(),
                        to = msg.To.ToString(),
                        subject = subjectStr,
                        urgent,
                        body = clippedBody,
                        attachments = savedAttachments
                    });

                    _bus.Emit("MAIL_TRAFFIC", new
                    {
                        dir = "RX",
                        from = fromStr,
                        to = settings.Email,
                        subject = Clip(subjectStr, 140) ?? "(no subject)",
                        urgent,
                        attachments = savedAttachments
                    });

                    if (settings.DeleteFromServerOnFetch)
                    {
                        pop.DeleteMessage(i, cancellationToken);
                        deletedCount++;
                    }
                }

                pop.Disconnect(true, cancellationToken);

                int remainingOnServer = Math.Max(0, totalOnServer - deletedCount);

                return JsonSerializer.Serialize(new
                {
                    fetchedCount = results.Count,
                    blockedUntrustedCount,
                    blockedSecurityCount,
                    heldForRetryCount,
                    totalOnServerBeforeFetch = totalOnServer,
                    remainingOnServer,
                    truncatedOutput,
                    messages = results
                }, new JsonSerializerOptions { WriteIndented = true });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"ERR_POP3_FAILED: {ex.Message}";
            }
        }
    }

    private List<string> SaveAttachments(MimeMessage msg, MailCredentialsSettings settings)
    {
        var saved = new List<string>();
        var maxBytes = settings.MaxAttachmentMb * 1024L * 1024L;
        var invalidChars = System.IO.Path.GetInvalidFileNameChars();

        foreach (var part in msg.Attachments.OfType<MimePart>())
        {
            var rawName = System.IO.Path.GetFileName(part.FileName ?? "attachment.bin");
            if (string.IsNullOrWhiteSpace(rawName))
                rawName = "attachment.bin";

            var sanitizedChars = rawName
                .Select(c => invalidChars.Contains(c) || c == ':' ? '_' : c)
                .ToArray();
            var sanitized = new string(sanitizedChars).Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(sanitized))
                sanitized = "attachment.bin";

            if (settings.SpamFilterEnabled && settings.IsBlockedAttachmentExtension(sanitized))
            {
                saved.Add($"[SKIPPED_BLOCKED_EXT:{sanitized}]");
                continue;
            }

            var uniqueName = $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{sanitized}";
            var relPath = $"inbox_attachments/{uniqueName}";

            if (!_fs.IsAllowed(relPath))
                continue;

            if (part.Content is null)
                continue;

            var fullPath = _fs.ResolveSafePath(relPath);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
            var tempPath = fullPath + ".kestrel_tmp";

            try
            {
                using (var fs = File.Create(tempPath))
                {
                    part.Content.DecodeTo(fs);
                }

                var len = new FileInfo(tempPath).Length;
                if (len > maxBytes)
                {
                    TryDeleteQuietly(tempPath);
                    saved.Add($"[SKIPPED_OVERSIZED:{sanitized} ({len} bytes)]");
                    continue;
                }

                File.Move(tempPath, fullPath, overwrite: true);
                saved.Add(relPath);
            }
            catch
            {
                TryDeleteQuietly(tempPath);
            }
        }

        return saved;
    }

    private static string ConvertHtmlToReadableText(string html)
    {
        var cleaned = HtmlScriptStyleRegex.Replace(html, " ");
        cleaned = HtmlBlockBreakRegex.Replace(cleaned, "\n");
        cleaned = HtmlTagRegex.Replace(cleaned, " ");
        cleaned = WebUtility.HtmlDecode(cleaned);

        var lines = cleaned
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(line => Regex.Replace(line, @"[ \t]+", " ").Trim());

        var joined = string.Join("\n", lines);
        return MultiBlankLinesRegex.Replace(joined, "\n\n").Trim();
    }

    private static string ClipBodyForContext(string body, int maxChars, out bool clipped)
    {
        if (body.Length <= maxChars)
        {
            clipped = false;
            return body;
        }

        clipped = true;
        return body[..maxChars] + $"\n...[TRUNCATED email body at {maxChars} chars]";
    }

    private static string? Clip(string? text, int maxLen)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        return text.Length <= maxLen ? text : text[..maxLen] + "...";
    }

    private static void TryDeleteQuietly(string path)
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

public sealed record MailPeekResult(bool Checked, int MessageCount, string Detail);
