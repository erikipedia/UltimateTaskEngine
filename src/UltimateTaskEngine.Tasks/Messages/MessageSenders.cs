using System.Net.Mail;

namespace UltimateTaskEngine.Tasks;

/// <summary>An email, ready to send.</summary>
/// <param name="From">The sender's address.</param>
/// <param name="FromName">The sender's name, if any.</param>
/// <param name="To">The recipients.</param>
/// <param name="Cc">Copies.</param>
/// <param name="Bcc">Blind copies.</param>
/// <param name="Subject">The subject, on one line.</param>
/// <param name="Body">The text.</param>
/// <param name="IsHtml">Whether the text is HTML.</param>
/// <param name="Attachments">Files sent with it.</param>
/// <param name="ReplyTo">Where replies go, if not to the sender's address.</param>
public sealed record EmailMessage(
    string From,
    string? FromName,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    string Body,
    bool IsHtml,
    IReadOnlyList<EmailAttachment> Attachments,
    IReadOnlyList<string>? ReplyTo = null);

/// <summary>A file sent with an email.</summary>
/// <param name="FileName">Its name, such as <c>orders.csv</c>.</param>
/// <param name="ContentType">What it holds, such as <c>text/csv</c>.</param>
/// <param name="Content">Its bytes.</param>
public sealed record EmailAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>Sends email. Implement it for your provider, or use <see cref="SmtpEmailSender"/>.</summary>
public interface IEmailSender
{
    /// <summary>Sends one email.</summary>
    /// <param name="message">The email.</param>
    /// <param name="cancellationToken">Cancels it, if it hasn't gone yet.</param>
    /// <returns>A task that completes when the provider has accepted it.</returns>
    Task SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>Settings of a sender that pipelines can't change.</summary>
public sealed class MessageSenderOptions
{
    /// <summary>
    /// If set, every email goes to this address instead, without copies or a reply-to address. For test systems,
    /// so that they never reach real people.
    /// </summary>
    public string? TestRecipient { get; set; }

    /// <summary>The most emails one task may send. Nothing is sent if there would be more. 1000 if not set.</summary>
    public int MaxMessagesPerTask { get; set; } = 1000;

    /// <summary>The sender's name that recipients see.</summary>
    public string? FromName { get; set; }
}

/// <summary>What one task sent.</summary>
/// <param name="Sent">How many emails were sent.</param>
/// <param name="Failed">How many failed. Only more than 0 if the task was told to go on after failures.</param>
public sealed record SendResult(int Sent, int Failed);

/// <summary>Some emails couldn't be sent. Those before them were, and can't be called back.</summary>
public sealed class MessageSendException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened.</param>
    /// <param name="sent">How many were sent before.</param>
    /// <param name="innerException">The provider's error.</param>
    public MessageSendException(string message, int sent, Exception innerException)
        : base(message, innerException) => Sent = sent;

    /// <summary>How many emails were sent before the failure.</summary>
    public int Sent { get; }
}

/// <summary>The senders that the application registered, by name.</summary>
public sealed class MessageSenders
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, NamedSender> _senders;

    internal MessageSenders(IServiceProvider services, IEnumerable<NamedSender> senders)
    {
        _services = services;
        _senders = senders.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
    }

    internal (IEmailSender Sender, NamedSender Settings) GetEmail(string name)
    {
        return _senders.TryGetValue(name, out var settings)
            ? (settings.Create(_services), settings)
            : throw new ArgumentException($"There is no email sender '{name}'. The registered ones are: {string.Join(", ", _senders.Values.Select(s => s.Name))}.");
    }

    /// <summary>Checks an email address. Only plain addresses are allowed, without a name.</summary>
    internal static string CheckEmail(string address) =>
        MailAddress.TryCreate(address, out var parsed) && parsed.Address == address && parsed.DisplayName.Length == 0
            ? address
            : throw new FormatException($"'{address}' isn't an email address.");
}

internal sealed record NamedSender(string Name, Func<IServiceProvider, IEmailSender> Create, string From, MessageSenderOptions Options);
