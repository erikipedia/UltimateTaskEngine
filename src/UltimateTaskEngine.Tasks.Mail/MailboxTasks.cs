using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Search;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="MailboxFindTask"/>.</summary>
/// <param name="Mailbox">The name under which the application registered the mailbox.</param>
/// <param name="Folder">The folder. The mailbox's own if left out.</param>
/// <param name="UnreadOnly">Only messages that haven't been read.</param>
/// <param name="Since">Only messages that arrived on this day or later. The server decides the time zone.</param>
/// <param name="From">Only messages whose sender contains this.</param>
/// <param name="Subject">Only messages whose subject contains this.</param>
/// <param name="Newest">Only the newest this many.</param>
public sealed record MailboxFindInput(
    string Mailbox,
    string? Folder = null,
    bool UnreadOnly = false,
    DateOnly? Since = null,
    string? From = null,
    string? Subject = null,
    int? Newest = null);

/// <summary>
/// Finds messages, oldest first, and returns what their headers say: one row each, with an <c>Id</c> that the other
/// mailbox tasks take. Nothing is marked as read.
/// </summary>
[TaskType("mailbox.find")]
public sealed class MailboxFindTask(Mailboxes mailboxes) : ITask<MailboxFindInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(MailboxFindInput input, TaskContext context, CancellationToken cancellationToken)
    {
        if (input.Newest is <= 0)
        {
            throw new ArgumentException("Newest must be more than 0.");
        }

        var (client, folder, _) = await mailboxes.OpenAsync(input.Mailbox, input.Folder, FolderAccess.ReadOnly, cancellationToken);
        using var closing = client;
        SearchQuery query = SearchQuery.All;
        query = input.UnreadOnly ? query.And(SearchQuery.NotSeen) : query;
        query = input.Since is { } since ? query.And(SearchQuery.DeliveredAfter(since.ToDateTime(TimeOnly.MinValue)).Or(SearchQuery.DeliveredOn(since.ToDateTime(TimeOnly.MinValue)))) : query;
        query = input.From is { } from ? query.And(SearchQuery.FromContains(from)) : query;
        query = input.Subject is { } subject ? query.And(SearchQuery.SubjectContains(subject)) : query;
        var ids = (await folder.SearchAsync(query, cancellationToken)).OrderBy(u => u.Id).ToList();
        if (input.Newest is { } newest)
        {
            ids = [.. ids.TakeLast(newest)];
        }

        var summaries = ids.Count == 0 ? [] : await folder.FetchAsync(
            ids,
            MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure,
            cancellationToken);
        var rows = summaries.OrderBy(s => s.UniqueId.Id).Select(s => (IReadOnlyList<object?>)
        [
            Mail.Id(folder, s.UniqueId),
            // Servers may leave these out.
            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
            s.Envelope?.From?.ToString(),
            // As above.
            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
            s.Envelope?.To?.ToString(),
            s.Envelope?.Subject,
            s.Envelope?.Date?.UtcDateTime,
            // The column holds a long, and this is a uint.
            // ReSharper disable once RedundantCast
            (long?)s.Size,
            s.Flags?.HasFlag(MessageFlags.Seen),
            (long)s.Attachments.Count(),
        ]);
        var table = new Table(Mail.FindColumns, rows);
        context.Logger.LogInformation("Found {Count} messages in {Folder} of {Mailbox}", table.Rows.Count, folder.FullName, input.Mailbox);
        return table;
    }
}

/// <summary>Input for <see cref="MailboxReadTask"/>.</summary>
/// <param name="Mailbox">The name under which the application registered the mailbox.</param>
/// <param name="Messages">The messages, as <c>mailbox.find</c> returns them. Only the <c>Id</c> column matters.</param>
/// <param name="Folder">The folder they were found in, if it isn't the mailbox's own.</param>
public sealed record MailboxReadInput(string Mailbox, Table Messages, string? Folder = null);

/// <summary>
/// Reads whole messages: one row each, with the sender, recipients, subject, date, text, HTML and the names of their
/// attachments as a JSON list. Reading doesn't mark them as read; <c>mailbox.mark</c> does.
/// </summary>
[TaskType("mailbox.read")]
public sealed class MailboxReadTask(Mailboxes mailboxes) : ITask<MailboxReadInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(MailboxReadInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (client, folder, options) = await mailboxes.OpenAsync(input.Mailbox, input.Folder, FolderAccess.ReadOnly, cancellationToken);
        using var closing = client;
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var (id, text) in Mail.Ids(folder.UidValidity, input.Messages))
        {
            var message = await Mail.GetAsync(folder, id, text, options, cancellationToken);
            rows.Add(
            [
                text,
                message.From.ToString(),
                message.To.ToString(),
                message.Cc.ToString(),
                message.Subject,
                message.Date == default ? null : message.Date.UtcDateTime,
                message.TextBody,
                message.HtmlBody,
                JsonSerializer.Serialize(message.Attachments.Select(Mail.FileName)),
            ]);
        }

        context.Logger.LogInformation("Read {Count} messages from {Mailbox}", rows.Count, input.Mailbox);
        return new Table(Mail.ReadColumns, rows);
    }
}

/// <summary>Input for <see cref="MailboxAttachmentTask"/>.</summary>
/// <param name="Mailbox">The name under which the application registered the mailbox.</param>
/// <param name="Messages">The messages to look in, as <c>mailbox.find</c> returns them.</param>
/// <param name="FileName">The attachment's name, with <c>*</c> and <c>?</c>, such as <c>*.csv</c>. Capital and small letters don't matter.</param>
/// <param name="Folder">The folder they were found in, if it isn't the mailbox's own.</param>
public sealed record MailboxAttachmentInput(string Mailbox, Table Messages, string FileName = "*", string? Folder = null);

/// <summary>
/// Returns the text of the one attachment that matches, such as a CSV file in the newest message. None or more than
/// one is an error, so the wrong file is never read.
/// </summary>
[TaskType("mailbox.attachment")]
public sealed class MailboxAttachmentTask(Mailboxes mailboxes) : ITask<MailboxAttachmentInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(MailboxAttachmentInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (client, folder, options) = await mailboxes.OpenAsync(input.Mailbox, input.Folder, FolderAccess.ReadOnly, cancellationToken);
        using var closing = client;
        var pattern = new Regex(
            $"^{Regex.Escape(input.FileName).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal)}$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var found = new List<(string Id, MimeEntity Part)>();
        foreach (var (id, text) in Mail.Ids(folder.UidValidity, input.Messages))
        {
            var message = await Mail.GetAsync(folder, id, text, options, cancellationToken);
            found.AddRange(message.Attachments.Where(a => pattern.IsMatch(Mail.FileName(a))).Select(a => (text, a)));
        }

        if (found.Count != 1)
        {
            throw new InvalidDataException(found.Count == 0
                ? $"None of the {input.Messages.Rows.Count} messages has an attachment named '{input.FileName}'."
                : $"{found.Count} attachments match '{input.FileName}': {string.Join(", ", found.Select(f => $"'{Mail.FileName(f.Part)}' in {f.Id}"))}. Narrow it down.");
        }

        var (from, part) = found[0];
        var content = Mail.Text(part);
        context.Logger.LogInformation("Read attachment {File} of message {Id} in {Mailbox}", Mail.FileName(part), from, input.Mailbox);
        return content;
    }
}

/// <summary>Input for <see cref="MailboxMarkTask"/>.</summary>
/// <param name="Mailbox">The name under which the application registered the mailbox.</param>
/// <param name="Messages">The messages, as <c>mailbox.find</c> returns them.</param>
/// <param name="Read">Marks them as read, or as unread if false. Left out, it doesn't change.</param>
/// <param name="MoveTo">A folder to move them to, such as <c>Processed</c>.</param>
/// <param name="Folder">The folder they were found in, if it isn't the mailbox's own.</param>
public sealed record MailboxMarkInput(string Mailbox, Table Messages, bool? Read = true, string? MoveTo = null, string? Folder = null);

/// <summary>Marks messages as read or unread, and files them in another folder, once they've been dealt with. Returns how many.</summary>
[TaskType("mailbox.mark")]
public sealed class MailboxMarkTask(Mailboxes mailboxes) : ITask<MailboxMarkInput, long>
{
    /// <inheritdoc/>
    public async Task<long> ExecuteAsync(MailboxMarkInput input, TaskContext context, CancellationToken cancellationToken)
    {
        if (input.Read is null && input.MoveTo is null)
        {
            throw new ArgumentException("There's nothing to do: set read, moveTo or both.");
        }

        var (client, folder, _) = await mailboxes.OpenAsync(input.Mailbox, input.Folder, FolderAccess.ReadWrite, cancellationToken);
        using var closing = client;
        var ids = Mail.Ids(folder.UidValidity, input.Messages).Select(i => i.Id).Distinct().ToList();
        var target = input.MoveTo is null ? null : await client.GetFolderAsync(input.MoveTo, cancellationToken);
        if (ids.Count > 0)
        {
            if (input.Read is { } read)
            {
                var request = new StoreFlagsRequest(read ? StoreAction.Add : StoreAction.Remove, MessageFlags.Seen) { Silent = true };
                await folder.StoreAsync(ids, request, cancellationToken);
            }

            if (target is not null)
            {
                await folder.MoveToAsync(ids, target, cancellationToken);
            }
        }

        context.Logger.LogInformation("Marked {Count} messages in {Mailbox}", ids.Count, input.Mailbox);
        return ids.Count;
    }
}

/// <summary>What the mailbox tasks share.</summary>
internal static class Mail
{
    public static readonly Column[] FindColumns =
    [
        new("Id"), new("From"), new("To"), new("Subject"), new("Date", ColumnType.DateTime),
        new("Size", ColumnType.Integer), new("IsRead", ColumnType.Boolean), new("Attachments", ColumnType.Integer),
    ];

    public static readonly Column[] ReadColumns =
    [
        new("Id"), new("From"), new("To"), new("Cc"), new("Subject"), new("Date", ColumnType.DateTime),
        new("Text"), new("Html"), new("Attachments"),
    ];

    /// <summary>
    /// A message's number is only good while the folder's validity number stays the same, so the id holds both, and
    /// an old id can never point at another message.
    /// </summary>
    public static string Id(IMailFolder folder, UniqueId id) => $"{folder.UidValidity}.{id.Id}";

    public static IEnumerable<(UniqueId Id, string Text)> Ids(uint folderValidity, Table messages)
    {
        var column = messages.IndexOf("Id");
        foreach (var row in messages.Rows)
        {
            var text = row[column] as string ?? throw new InvalidDataException("A message has no Id.");
            var parts = text.Split('.');
            if (parts.Length != 2 || !uint.TryParse(parts[0], CultureInfo.InvariantCulture, out var validity)
                || !uint.TryParse(parts[1], CultureInfo.InvariantCulture, out var number) || number == 0)
            {
                throw new InvalidDataException($"'{text}' isn't a message Id from mailbox.find.");
            }

            if (validity != folderValidity)
            {
                throw new InvalidDataException(
                    $"Message {text} is from another folder, or the folder was rebuilt since it was found. Find the messages again.");
            }

            yield return (new UniqueId(validity, number), text);
        }
    }

    public static async Task<MimeMessage> GetAsync(IMailFolder folder, UniqueId id, string text, MailboxOptions options, CancellationToken cancellationToken)
    {
        var summary = (await folder.FetchAsync([id], MessageSummaryItems.Size, cancellationToken)).SingleOrDefault()
            ?? throw new InvalidDataException($"Message {text} isn't there any more.");
        return summary.Size > options.MaxMessageBytes
            ? throw new InvalidDataException($"Message {text} has {summary.Size} bytes, more than the {options.MaxMessageBytes} allowed.")
            : await folder.GetMessageAsync(id, cancellationToken);
    }

    public static string FileName(MimeEntity part) => part switch
    {
        MimePart file => file.FileName ?? "",
        MessagePart message => message.ContentDisposition?.FileName ?? message.Message?.Subject ?? "",
        _ => part.ContentDisposition?.FileName ?? "",
    };

    /// <summary>
    /// The text of an attachment, exactly as sent, in the character set it names, or UTF-8. Bytes that don't fit
    /// that character set are an error, and so are files that aren't text.
    /// </summary>
    public static string Text(MimeEntity part)
    {
        var type = part.ContentType;
        if (part is not MimePart { Content: not null } file
            || !(type.MediaType.Equals("text", StringComparison.OrdinalIgnoreCase)
                || type.MediaType.Equals("application", StringComparison.OrdinalIgnoreCase)
                    && type.MediaSubtype.ToLowerInvariant() is "csv" or "json" or "xml" or "octet-stream"))
        {
            throw new InvalidDataException($"Attachment '{FileName(part)}' is {type.MimeType}, not text.");
        }

        System.Text.Encoding encoding;
        try
        {
            encoding = type.Charset is null
                ? new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true)
                : System.Text.Encoding.GetEncoding(
                    type.Charset, System.Text.EncoderFallback.ExceptionFallback, System.Text.DecoderFallback.ExceptionFallback);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException($"Attachment '{FileName(part)}' uses the character set '{type.Charset}', which isn't known.", exception);
        }

        using var stream = new MemoryStream();
        file.Content.DecodeTo(stream);
        var bytes = stream.ToArray();
        var preamble = encoding.CodePage == 65001 ? [0xEF, 0xBB, 0xBF] : encoding.GetPreamble();
        var skip = preamble.Length > 0 && bytes.AsSpan().StartsWith(preamble) ? preamble.Length : 0;
        try
        {
            return encoding.GetString(bytes, skip, bytes.Length - skip);
        }
        catch (System.Text.DecoderFallbackException exception)
        {
            throw new InvalidDataException($"Attachment '{FileName(part)}' isn't {encoding.WebName} text.", exception);
        }
    }
}
