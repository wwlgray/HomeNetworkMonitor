using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The mail server alert emails go out through. Configuration only (appsettings or the environment:
/// Email__FromAddress, Email__Smtp__Host, Email__Smtp__Port, Email__Smtp__Username,
/// Email__Smtp__Password, Email__Smtp__Encryption) - the password never sits in the database or the
/// repo. With no host set, alert email is off and the history says so.
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>The address alerts come from. Must be one the mail account may send as.</summary>
    public string FromAddress { get; set; } = "";

    public SmtpOptions Smtp { get; set; } = new();

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Smtp.Host) && !string.IsNullOrWhiteSpace(FromAddress);
}

public sealed class SmtpOptions
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    /// <summary>StartTls (the default), SslOnConnect, StartTlsWhenAvailable, None or Auto.</summary>
    public SecureSocketOptions Encryption { get; set; } = SecureSocketOptions.StartTls;
    public string Username { get; set; } = "";
    public string? Password { get; set; }
    /// <summary>Gives up on a mail server that hangs, rather than stalling the alert loop.</summary>
    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>One email.</summary>
public sealed record EmailMessage(string To, string FromName, string Subject, string TextBody, string HtmlBody);

public interface IEmailSender
{
    /// <summary>Sends one email, or throws with the mail server's reason.</summary>
    Task SendAsync(EmailMessage message, CancellationToken ct = default);
}

/// <summary>Sends through the SMTP server in <see cref="EmailOptions"/> with MailKit.</summary>
public sealed class SmtpEmailSender(IOptions<EmailOptions> options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        var o = options.Value;
        if (!o.IsConfigured) throw new InvalidOperationException("no mail server is set (Email__Smtp__Host and Email__FromAddress)");

        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(message.FromName, o.FromAddress));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = new BodyBuilder { TextBody = message.TextBody, HtmlBody = message.HtmlBody }.ToMessageBody();

        using var client = new SmtpClient { Timeout = Math.Max(5, o.Smtp.TimeoutSeconds) * 1000 };
        await client.ConnectAsync(o.Smtp.Host, o.Smtp.Port, o.Smtp.Encryption, ct);
        if (!string.IsNullOrWhiteSpace(o.Smtp.Username))
            await client.AuthenticateAsync(o.Smtp.Username, o.Smtp.Password ?? "", ct);
        await client.SendAsync(mime, ct);
        await client.DisconnectAsync(true, ct);
        logger.LogInformation("Sent alert email: {Subject}", message.Subject);
    }
}
