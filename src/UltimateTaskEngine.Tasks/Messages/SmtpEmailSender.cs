using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;

namespace UltimateTaskEngine.Tasks;

/// <summary>Settings for <see cref="SmtpEmailSender"/>.</summary>
public sealed class SmtpOptions
{
    /// <summary>The mail server, such as <c>smtp.example.com</c>.</summary>
    public required string Host { get; set; }

    /// <summary>Its port. 587 if not set.</summary>
    public int Port { get; set; } = 587;

    /// <summary>
    /// Whether to switch to TLS with STARTTLS. On if not set. Servers that want TLS from the start, usually on port 465,
    /// aren't supported; use a library such as MailKit with <see cref="IEmailSender"/> for those.
    /// </summary>
    public bool UseTls { get; set; } = true;

    /// <summary>The login, if the server wants one. Read it from a secret store, not from a pipeline.</summary>
    public NetworkCredential? Credentials { get; set; }

    /// <summary>How long one email may take. 100 seconds if not set.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(100);
}

/// <summary>Sends email through an SMTP server, with .NET's own mail client.</summary>
/// <param name="options">The server and login.</param>
public sealed class SmtpEmailSender(SmtpOptions options) : IEmailSender
{
    /// <inheritdoc/>
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var mail = new MailMessage
        {
            From = new MailAddress(message.From, message.FromName, Encoding.UTF8),
            Subject = message.Subject,
            SubjectEncoding = Encoding.UTF8,
            Body = message.Body,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = message.IsHtml,
        };
        foreach (var (addresses, list) in new[] { (message.To, mail.To), (message.Cc, mail.CC), (message.Bcc, mail.Bcc), (message.ReplyTo ?? [], mail.ReplyToList) })
        {
            foreach (var address in addresses)
            {
                list.Add(address);
            }
        }

        foreach (var file in message.Attachments)
        {
            mail.Attachments.Add(new Attachment(new MemoryStream(file.Content), new ContentType(file.ContentType) { Name = file.FileName }));
        }

        using var client = new SmtpClient(options.Host, options.Port)
        {
            EnableSsl = options.UseTls,
            Credentials = options.Credentials,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = (int)options.Timeout.TotalMilliseconds,
        };
        await client.SendMailAsync(mail, cancellationToken);
    }
}
