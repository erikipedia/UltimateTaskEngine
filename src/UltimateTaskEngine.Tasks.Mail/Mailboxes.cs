using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MimeKit;

namespace UltimateTaskEngine.Tasks;

/// <summary>How to reach a mail server, and how to log in.</summary>
public class MailServerOptions
{
    /// <summary>The server's name or address.</summary>
    public required string Host { get; set; }

    /// <summary>Its port. If not set, the usual one for the kind of server and <see cref="Security"/>.</summary>
    public int? Port { get; set; }

    /// <summary>How the connection is encrypted. TLS from the start if not set.</summary>
    public SecureSocketOptions Security { get; set; } = SecureSocketOptions.SslOnConnect;

    /// <summary>
    /// Allows a connection without encryption, where anyone in between can read the password and the mail. Only for
    /// tests on this computer. <see cref="Security"/> <c>None</c> is an error without it.
    /// </summary>
    public bool AllowUnencrypted { get; set; }

    /// <summary>The account. Leave out if the server needs no login.</summary>
    public string? Username { get; set; }

    /// <summary>The password. Read it from a secret store.</summary>
    public string? Password { get; set; }

    /// <summary>Gets an OAuth 2.0 access token instead of a password, as Microsoft 365 and Gmail want.</summary>
    public Func<CancellationToken, Task<string>>? AccessToken { get; set; }

    /// <summary>How long connecting and each step may take. 100 seconds if not set.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(100);

    internal async Task ConnectAsync(MailService client, string name, int usualTlsPort, int usualPort, CancellationToken cancellationToken)
    {
        if (Security == SecureSocketOptions.None && !AllowUnencrypted)
        {
            throw new InvalidOperationException($"Mail server '{name}' would send the password unencrypted. Use TLS, or set AllowUnencrypted for tests.");
        }

        client.Timeout = (int)Timeout.TotalMilliseconds;
        await client.ConnectAsync(Host, Port ?? (Security == SecureSocketOptions.SslOnConnect ? usualTlsPort : usualPort), Security, cancellationToken);
        if (AccessToken is not null)
        {
            await client.AuthenticateAsync(new SaslMechanismOAuth2(Username ?? "", await AccessToken(cancellationToken)), cancellationToken);
        }
        else if (Username is not null)
        {
            await client.AuthenticateAsync(Username, Password ?? "", cancellationToken);
        }
    }
}

/// <summary>A mailbox that pipelines may read.</summary>
public sealed class MailboxOptions : MailServerOptions
{
    /// <summary>The folder that tasks use unless they name another. <c>INBOX</c> if not set.</summary>
    public string Folder { get; set; } = "INBOX";

    /// <summary>The largest message a task may read. 25 MB if not set.</summary>
    public long MaxMessageBytes { get; set; } = 25 * 1024 * 1024;
}

/// <summary>Sends email with MailKit, which can also use TLS from the start, OAuth 2.0 and other things .NET's own client can't.</summary>
/// <param name="options">The server and login.</param>
public sealed class MailKitEmailSender(MailServerOptions options) : IEmailSender
{
    /// <inheritdoc/>
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var mail = new MimeMessage { Subject = message.Subject };
        mail.From.Add(new MailboxAddress(message.FromName ?? "", message.From));
        mail.To.AddRange(message.To.Select(MailboxAddress.Parse));
        mail.Cc.AddRange(message.Cc.Select(MailboxAddress.Parse));
        mail.Bcc.AddRange(message.Bcc.Select(MailboxAddress.Parse));
        mail.ReplyTo.AddRange((message.ReplyTo ?? []).Select(MailboxAddress.Parse));
        var body = new BodyBuilder();
        if (message.IsHtml)
        {
            body.HtmlBody = message.Body;
        }
        else
        {
            body.TextBody = message.Body;
        }

        foreach (var file in message.Attachments)
        {
            body.Attachments.Add(file.FileName, file.Content, ContentType.Parse(file.ContentType));
        }

        mail.Body = body.ToMessageBody();
        using var client = new SmtpClient();
        await options.ConnectAsync(client, "SMTP", 465, 587, cancellationToken);
        await client.SendAsync(mail, cancellationToken);
        await client.DisconnectAsync(quit: true, cancellationToken);
    }
}

/// <summary>Registers the mailbox tasks.</summary>
public static class MailTasks
{
    /// <summary>
    /// Registers the tasks that read mailboxes over IMAP. Their names start with <c>mailbox.</c>. Add the mailboxes
    /// themselves with <see cref="AddMailbox"/>.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddMailboxTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Services.TryAddSingleton(services => new Mailboxes(services, services.GetServices<NamedMailbox>()));
        return engine
            .AddTask<MailboxFindTask>()
            .AddTask<MailboxReadTask>()
            .AddTask<MailboxAttachmentTask>()
            .AddTask<MailboxMarkTask>();
    }

    /// <summary>Makes a mailbox available to pipelines. They can read, mark and move its messages, but not delete them.</summary>
    /// <param name="engine">The builder.</param>
    /// <param name="name">What pipelines call it.</param>
    /// <param name="options">Makes the settings. It's called each time a task connects, so a password can come from a secret store.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">The name is missing or taken.</exception>
    public static TaskEngineBuilder AddMailbox(this TaskEngineBuilder engine, string name, Func<IServiceProvider, MailboxOptions> options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (engine.Services.Select(s => s.IsKeyedService ? null : s.ImplementationInstance as NamedMailbox)
            .Any(other => other is not null && other.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"The name '{name}' is already taken.", nameof(name));
        }

        engine.Services.AddSingleton(new NamedMailbox(name, options));
        return engine;
    }
}

/// <summary>The mailboxes that the application registered with <see cref="MailTasks.AddMailbox"/>.</summary>
public sealed class Mailboxes
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, NamedMailbox> _mailboxes;

    internal Mailboxes(IServiceProvider services, IEnumerable<NamedMailbox> mailboxes)
    {
        _services = services;
        _mailboxes = mailboxes.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Connects, logs in and opens a folder. The caller disposes the client.</summary>
    internal async Task<(ImapClient Client, IMailFolder Folder, MailboxOptions Options)> OpenAsync(
        string name, string? folder, FolderAccess access, CancellationToken cancellationToken)
    {
        if (!_mailboxes.TryGetValue(name, out var mailbox))
        {
            throw new ArgumentException($"There is no mailbox '{name}'. The registered ones are: {string.Join(", ", _mailboxes.Keys)}.");
        }

        var options = mailbox.Options(_services);
        var client = new ImapClient();
        try
        {
            await options.ConnectAsync(client, name, 993, 143, cancellationToken);
            var opened = await client.GetFolderAsync(folder ?? options.Folder, cancellationToken);
            await opened.OpenAsync(access, cancellationToken);
            return (client, opened, options);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

internal sealed record NamedMailbox(string Name, Func<IServiceProvider, MailboxOptions> Options);
