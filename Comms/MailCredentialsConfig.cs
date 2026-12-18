using System.Collections;
using System.Globalization;
using System.IO;
using System.Text;
using Kestrel.Config;
using Kestrel.Memory;
using MailKit.Security;
using MimeKit;
using Tomlyn;
using Tomlyn.Model;

namespace Kestrel.Comms;

public sealed class MailCredentialsSettings
{
    public const string AnyAddressToken = "ANY_ADDRESS";

    public bool Enabled { get; set; }
    public string Callsign { get; set; } = "KESTREL-01";
    public string Email { get; set; } = "kestrel@example.com";
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = "REPLACE_WITH_MAIL_PASSWORD";

    public string Pop3Host { get; set; } = "pop.example.com";
    public int Pop3Port { get; set; } = 995;
    public bool Pop3UseSsl { get; set; } = true;

    public string SmtpHost { get; set; } = "smtp.example.com";
    public int SmtpPort { get; set; } = 587;
    public bool SmtpUseSsl { get; set; } = true;

    public static readonly string[] DefaultBlockedAttachmentExtensions =
    [
        ".exe", ".dll", ".bat", ".cmd", ".ps1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".scr",
        ".hta", ".lnk", ".pif", ".com", ".reg", ".jar", ".iso", ".img"
    ];

    public double PollIntervalMinutes { get; set; } = 5.0;
    public bool WakeOnMail { get; set; } = true;
    public bool DeleteFromServerOnFetch { get; set; } = true;
    public int MaxAttachmentMb { get; set; } = 25;

    public bool SpamFilterEnabled { get; set; } = true;
    public bool RejectBulkMail { get; set; } = true;
    public bool LlmFilterEnabled { get; set; } = true;
    public bool FailClosed { get; set; } = true;
    public List<string> BlockedAttachmentExtensions { get; set; } = [.. DefaultBlockedAttachmentExtensions];

    public List<string> TrustedSourceAddresses { get; set; } = [AnyAddressToken];
    public List<string> AllowedDestinationAddresses { get; set; } = [AnyAddressToken];

    public string EffectiveUsername =>
        string.IsNullOrWhiteSpace(Username) ? Email.Trim() : Username.Trim();

    public bool IsBlockedAttachmentExtension(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || BlockedAttachmentExtensions.Count == 0)
            return false;

        var ext = System.IO.Path.GetExtension(fileName.Trim());
        if (string.IsNullOrWhiteSpace(ext))
            return false;

        foreach (var raw in BlockedAttachmentExtensions)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                continue;

            var normalized = trimmed.StartsWith('.') ? trimmed : "." + trimmed;
            if (ext.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public bool HasAnyTrustedSource => ContainsAnyAddress(TrustedSourceAddresses);
    public bool HasAnyAllowedDestination => ContainsAnyAddress(AllowedDestinationAddresses);

    public bool IsTrustedSource(MimeMessage message)
    {
        if (HasAnyTrustedSource)
            return true;

        var allowed = BuildNormalizedAddressSet(TrustedSourceAddresses);
        if (allowed.Count == 0)
            return false;

        var fromAddresses = message.From.Mailboxes
            .Select(m => m.Address?.Trim())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .ToList();

        if (fromAddresses.Count == 0 && !string.IsNullOrWhiteSpace(message.Sender?.Address))
            fromAddresses.Add(message.Sender.Address.Trim());

        if (fromAddresses.Count == 0)
            return false;

        return fromAddresses.All(addr => allowed.Contains(addr!));
    }

    public bool IsAllowedDestination(IEnumerable<MailboxAddress> recipients, out string? blockedAddress)
    {
        blockedAddress = null;
        if (HasAnyAllowedDestination)
            return true;

        var allowed = BuildNormalizedAddressSet(AllowedDestinationAddresses);
        foreach (var recipient in recipients)
        {
            var addr = recipient.Address?.Trim();
            if (string.IsNullOrWhiteSpace(addr) || !allowed.Contains(addr))
            {
                blockedAddress = addr ?? recipient.ToString();
                return false;
            }
        }

        return true;
    }

    public bool IsConfiguredForPop3(out string error)
    {
        if (!Enabled)
        {
            error = $"ERR_MAIL_DISABLED: Set enabled = true in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Pop3Host) || Pop3Host.Equals("pop.example.com", StringComparison.OrdinalIgnoreCase))
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Configure pop3_host in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (Pop3Port <= 0 || Pop3Port > 65535)
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Invalid pop3_port ({Pop3Port}) in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(EffectiveUsername))
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Configure email or username in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (RequiresPassword(Pop3Host) && IsMissingOrPlaceholderPassword(Password))
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Configure password in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public bool IsConfiguredForSmtp(out string error)
    {
        if (!Enabled)
        {
            error = $"ERR_MAIL_DISABLED: Set enabled = true in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(SmtpHost) || SmtpHost.Equals("smtp.example.com", StringComparison.OrdinalIgnoreCase))
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Configure smtp_host in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (SmtpPort <= 0 || SmtpPort > 65535)
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Invalid smtp_port ({SmtpPort}) in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Email) || !MailboxAddress.TryParse(Email.Trim(), out _))
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Configure a valid sender email address in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        if (RequiresPassword(SmtpHost) && IsMissingOrPlaceholderPassword(Password))
        {
            error = $"ERR_MAIL_NOT_CONFIGURED: Configure password in {SandboxFileSystem.MailCredentialsRelativePath}.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public bool HasUsablePassword() => !IsMissingOrPlaceholderPassword(Password);

    public SecureSocketOptions GetPop3Security()
    {
        if (!Pop3UseSsl)
            return SecureSocketOptions.None;

        return Pop3Port == 995
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;
    }

    public SecureSocketOptions GetSmtpSecurity()
    {
        if (!SmtpUseSsl)
            return SecureSocketOptions.None;

        return SmtpPort == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;
    }

    private static bool RequiresPassword(string host)
    {
        var h = host.Trim();
        return !h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
               !h.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
               !h.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingOrPlaceholderPassword(string? password) =>
        string.IsNullOrWhiteSpace(password) ||
        password.Trim().Equals("REPLACE_WITH_MAIL_PASSWORD", StringComparison.Ordinal);

    private static bool ContainsAnyAddress(IEnumerable<string> addresses) =>
        addresses.Any(a => a.Trim().Equals(AnyAddressToken, StringComparison.OrdinalIgnoreCase));

    private static HashSet<string> BuildNormalizedAddressSet(IEnumerable<string> addresses)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in addresses)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                continue;

            if (MailboxAddress.TryParse(trimmed, out var mb) && !string.IsNullOrWhiteSpace(mb.Address))
                set.Add(mb.Address.Trim());
            else
                set.Add(trimmed);
        }
        return set;
    }
}

public sealed class MailCredentialsStore
{
    private readonly SandboxFileSystem _fs;
    private readonly LoadedConfig _config;
    private readonly object _gate = new();

    public string FilePath => _fs.ResolveSafePath(SandboxFileSystem.MailCredentialsRelativePath);

    public MailCredentialsStore(SandboxFileSystem fs, LoadedConfig config)
    {
        _fs = fs;
        _config = config;
        EnsureSeeded();
    }

    public void EnsureSeeded()
    {
        lock (_gate)
        {
            var path = FilePath;
            if (File.Exists(path))
                return;

            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, BuildStarterToml(), Encoding.UTF8);
        }
    }

    public MailCredentialsSettings Load()
    {
        EnsureSeeded();
        var defaults = CreateDefaults();

        lock (_gate)
        {
            try
            {
                var text = File.ReadAllText(FilePath);
                var root = TomlSerializer.Deserialize<TomlTable>(text) ?? new TomlTable();
                var table = FindSectionCaseInsensitive(root, "mail") ?? root;

                var settings = new MailCredentialsSettings
                {
                    Enabled = GetBool(table, "enabled") ?? defaults.Enabled,
                    Callsign = GetString(table, "callsign") ?? defaults.Callsign,
                    Email = GetString(table, "email") ?? defaults.Email,
                    Username = GetString(table, "username") ?? defaults.Username,
                    Password = GetString(table, "password") ?? defaults.Password,
                    Pop3Host = GetString(table, "pop3_host") ?? defaults.Pop3Host,
                    Pop3Port = GetInt(table, "pop3_port") ?? defaults.Pop3Port,
                    Pop3UseSsl = GetBool(table, "pop3_use_ssl") ?? defaults.Pop3UseSsl,
                    SmtpHost = GetString(table, "smtp_host") ?? defaults.SmtpHost,
                    SmtpPort = GetInt(table, "smtp_port") ?? defaults.SmtpPort,
                    SmtpUseSsl = GetBool(table, "smtp_use_ssl") ?? defaults.SmtpUseSsl,
                    PollIntervalMinutes = Math.Clamp(GetDouble(table, "poll_interval_minutes") ?? defaults.PollIntervalMinutes, 0.25, 1440.0),
                    WakeOnMail = GetBool(table, "wake_on_mail") ?? defaults.WakeOnMail,
                    DeleteFromServerOnFetch = GetBool(table, "delete_from_server_on_fetch") ?? defaults.DeleteFromServerOnFetch,
                    MaxAttachmentMb = Math.Clamp(GetInt(table, "max_attachment_mb") ?? defaults.MaxAttachmentMb, 1, 100),
                    SpamFilterEnabled = GetBool(table, "spam_filter_enabled") ?? defaults.SpamFilterEnabled,
                    RejectBulkMail = GetBool(table, "reject_bulk_mail") ?? defaults.RejectBulkMail,
                    LlmFilterEnabled = GetBool(table, "llm_filter_enabled") ?? defaults.LlmFilterEnabled,
                    FailClosed = GetBool(table, "fail_closed") ?? defaults.FailClosed,
                    BlockedAttachmentExtensions = GetStringList(table, "blocked_attachment_extensions") ?? [.. defaults.BlockedAttachmentExtensions],
                    TrustedSourceAddresses = GetStringList(table, "trusted_source_addresses") ?? [.. defaults.TrustedSourceAddresses],
                    AllowedDestinationAddresses = GetStringList(table, "allowed_destination_addresses") ?? [.. defaults.AllowedDestinationAddresses]
                };

                if (string.IsNullOrWhiteSpace(settings.Password) ||
                    settings.Password.Equals("REPLACE_WITH_MAIL_PASSWORD", StringComparison.Ordinal))
                {
                    var passwordEnv = _config.Options.Agents.FirstOrDefault()?.PasswordEnv;
                    if (!string.IsNullOrWhiteSpace(passwordEnv))
                    {
                        var envPass = Environment.GetEnvironmentVariable(passwordEnv);
                        if (!string.IsNullOrWhiteSpace(envPass))
                            settings.Password = envPass.Trim();
                    }
                }

                return settings;
            }
            catch
            {
                return defaults;
            }
        }
    }

    private MailCredentialsSettings CreateDefaults()
    {
        var agent = _config.Options.Agents.FirstOrDefault();
        var legacyMail = _config.Options.Comms.Mail;

        return new MailCredentialsSettings
        {
            Enabled = false,
            Callsign = string.IsNullOrWhiteSpace(agent?.Callsign) ? _config.Options.System.Callsign : agent.Callsign,
            Email = string.IsNullOrWhiteSpace(agent?.Email) ? "kestrel@example.com" : agent.Email,
            Username = string.Empty,
            Password = "REPLACE_WITH_MAIL_PASSWORD",
            Pop3Host = string.IsNullOrWhiteSpace(legacyMail.Pop3Host) || legacyMail.Pop3Host == "127.0.0.1" ? "pop.example.com" : legacyMail.Pop3Host,
            Pop3Port = legacyMail.Pop3Port is 110 or <= 0 ? 995 : legacyMail.Pop3Port,
            Pop3UseSsl = true,
            SmtpHost = string.IsNullOrWhiteSpace(legacyMail.SmtpHost) || legacyMail.SmtpHost == "127.0.0.1" ? "smtp.example.com" : legacyMail.SmtpHost,
            SmtpPort = legacyMail.SmtpPort <= 0 ? 587 : legacyMail.SmtpPort,
            SmtpUseSsl = true,
            PollIntervalMinutes = 5.0,
            WakeOnMail = true,
            DeleteFromServerOnFetch = legacyMail.DeleteFromServerOnFetch,
            MaxAttachmentMb = legacyMail.MaxAttachmentMb > 0 ? legacyMail.MaxAttachmentMb : 25,
            SpamFilterEnabled = true,
            RejectBulkMail = true,
            LlmFilterEnabled = true,
            FailClosed = true,
            BlockedAttachmentExtensions = [.. MailCredentialsSettings.DefaultBlockedAttachmentExtensions],
            TrustedSourceAddresses = [MailCredentialsSettings.AnyAddressToken],
            AllowedDestinationAddresses = [MailCredentialsSettings.AnyAddressToken]
        };
    }

    private string BuildStarterToml()
    {
        var d = CreateDefaults();
        var blockedExtList = string.Join(", ", d.BlockedAttachmentExtensions.Select(ext => $"\"{EscapeToml(ext)}\""));
        return $"""
            # Kestrel Per-Sandbox Email Credentials & Policy (Read-Protected from Agent Tools)
            # Edit this file manually; changes take effect automatically on the next poll/send/fetch.

            enabled = false
            callsign = "{EscapeToml(d.Callsign)}"
            email = "{EscapeToml(d.Email)}"
            # Leave username empty to authenticate with 'email' above.
            username = ""
            password = "REPLACE_WITH_MAIL_PASSWORD"

            pop3_host = "{EscapeToml(d.Pop3Host)}"
            pop3_port = {d.Pop3Port}
            pop3_use_ssl = true

            smtp_host = "{EscapeToml(d.SmtpHost)}"
            smtp_port = {d.SmtpPort}
            smtp_use_ssl = true

            # Mailbox check interval while Kestrel is sleeping (in minutes).
            # Set wake_on_mail = false for fixed-schedule public agents so mail does not interrupt sleep.
            poll_interval_minutes = {d.PollIntervalMinutes.ToString("0.##", CultureInfo.InvariantCulture)}
            wake_on_mail = true
            delete_from_server_on_fetch = {(d.DeleteFromServerOnFetch ? "true" : "false")}
            max_attachment_mb = {d.MaxAttachmentMb}

            # Two-layer incoming email firewall (screens ALL senders, including trusted addresses).
            # Confirmed spam/malicious mail is hard-deleted from POP3 before entering context or saving attachments.
            spam_filter_enabled = true
            reject_bulk_mail = true
            llm_filter_enabled = true
            # When true, transient LLM bouncer errors block delivery and leave the message on POP3 for retry.
            fail_closed = true
            blocked_attachment_extensions = [{blockedExtList}]

            # Include "ANY_ADDRESS" to allow any sender/recipient, or list explicit email addresses.
            # Note: Untrusted incoming emails are deleted from the POP3 server immediately.
            trusted_source_addresses = ["ANY_ADDRESS"]
            allowed_destination_addresses = ["ANY_ADDRESS"]
            """;
    }

    private static string EscapeToml(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static TomlTable? FindSectionCaseInsensitive(TomlTable root, string sectionName)
    {
        foreach (var (key, value) in root)
        {
            if (key.Equals(sectionName, StringComparison.OrdinalIgnoreCase) && value is TomlTable table)
                return table;
        }
        return null;
    }

    private static string? GetString(TomlTable table, string name)
    {
        if (!TryGetValueFlexible(table, name, out var value) || value is null)
            return null;

        return value.ToString()?.Trim();
    }

    private static bool? GetBool(TomlTable table, string name)
    {
        if (!TryGetValueFlexible(table, name, out var value) || value is null)
            return null;

        return value switch
        {
            bool b => b,
            _ when bool.TryParse(value.ToString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static int? GetInt(TomlTable table, string name)
    {
        if (!TryGetValueFlexible(table, name, out var value) || value is null)
            return null;

        return value switch
        {
            int i => i,
            long l => (int)l,
            double d => (int)d,
            _ when int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static double? GetDouble(TomlTable table, string name)
    {
        if (!TryGetValueFlexible(table, name, out var value) || value is null)
            return null;

        return value switch
        {
            double d => d,
            float f => f,
            long l => l,
            int i => i,
            _ when double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static List<string>? GetStringList(TomlTable table, string name)
    {
        if (!TryGetValueFlexible(table, name, out var value) || value is null)
            return null;

        if (value is string single)
        {
            var trimmed = single.Trim();
            return string.IsNullOrWhiteSpace(trimmed) ? [] : [trimmed];
        }

        if (value is IEnumerable seq)
        {
            var list = new List<string>();
            foreach (var item in seq)
            {
                var s = item?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s);
            }
            return list;
        }

        return null;
    }

    private static bool TryGetValueFlexible(TomlTable table, string targetName, out object? value)
    {
        var normalizedTarget = targetName.Replace("_", string.Empty, StringComparison.Ordinal);
        foreach (var (key, val) in table)
        {
            if (key.Replace("_", string.Empty, StringComparison.Ordinal)
                .Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                value = val;
                return true;
            }
        }

        value = null;
        return false;
    }
}
