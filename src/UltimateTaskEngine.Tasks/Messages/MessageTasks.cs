using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>A text file to send with an email.</summary>
/// <param name="FileName">Its name. The ending decides its type, such as <c>.csv</c> or <c>.html</c>.</param>
/// <param name="Text">What's in it.</param>
/// <param name="Encoding">How to store the text, such as <c>utf-8</c>, <c>utf-8-bom</c> or <c>windows-1252</c>.</param>
public sealed record TextAttachment(string FileName, string Text, string Encoding = "utf-8");

/// <summary>How a table is attached to an email. The same choices as in <c>table.to-csv</c>, and which columns.</summary>
/// <param name="Columns">The columns to attach, in this order. All of them if left out.</param>
/// <param name="Delimiter">The character between fields.</param>
/// <param name="IncludeHeader">Whether the first record holds the column names.</param>
/// <param name="QuoteAll">Whether to put quotes around every field.</param>
/// <param name="SafeForSpreadsheets">Whether to put a <c>'</c> before text that a spreadsheet program would run as a formula.</param>
/// <param name="Encoding">How to store the text. Excel needs <c>utf-8-bom</c> to show accented letters.</param>
public sealed record CsvAttachmentOptions(
    IReadOnlyList<string>? Columns = null,
    string Delimiter = ",",
    bool IncludeHeader = true,
    bool QuoteAll = false,
    bool SafeForSpreadsheets = false,
    string Encoding = "utf-8");

/// <summary>Input for <see cref="EmailSendTask"/>.</summary>
/// <param name="Sender">The name under which the application registered the sender. It decides the From address.</param>
/// <param name="To">The recipients. An item may hold several addresses, separated by <c>;</c> or <c>,</c>.</param>
/// <param name="Subject">The subject, a template like <c>text.template</c>'s. Line breaks become spaces.</param>
/// <param name="Body">The text, a template.</param>
/// <param name="Cc">Copies.</param>
/// <param name="Bcc">Blind copies.</param>
/// <param name="Format">Whether the body is plain text or HTML. HTML escapes the values put in.</param>
/// <param name="Table">A table, which the templates know as <c>rows</c>.</param>
/// <param name="AttachTableAs">If set, the table is attached as CSV with this file name, a template.</param>
/// <param name="Attachments">Other files. They come after the table.</param>
/// <param name="Values">Values for the templates, by name.</param>
/// <param name="Files">Files that other steps made or read, such as PDFs. They come last.</param>
/// <param name="Tables">More tables for the templates, by name.</param>
/// <param name="Region">The region for the templates' formats, such as <c>en-US</c>.</param>
/// <param name="ReplyTo">Where replies go, a template. Several addresses are separated by <c>;</c> or <c>,</c>. The From address if empty.</param>
/// <param name="Csv">How the table is attached.</param>
public sealed record EmailSendInput(
    string Sender,
    IReadOnlyList<string> To,
    string Subject,
    string Body,
    IReadOnlyList<string>? Cc = null,
    IReadOnlyList<string>? Bcc = null,
    TemplateFormat Format = TemplateFormat.Text,
    Table? Table = null,
    string? AttachTableAs = null,
    IReadOnlyList<TextAttachment>? Attachments = null,
    IReadOnlyDictionary<string, object?>? Values = null,
    IReadOnlyList<FileContent>? Files = null,
    IReadOnlyDictionary<string, Table>? Tables = null,
    string? Region = null,
    string? ReplyTo = null,
    CsvAttachmentOptions? Csv = null);

/// <summary>Sends one email. Addresses and templates are checked before it's sent.</summary>
[TaskType("email.send")]
public sealed class EmailSendTask(MessageSenders senders) : ITask<EmailSendInput, SendResult>
{
    /// <inheritdoc/>
    public async Task<SendResult> ExecuteAsync(EmailSendInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (sender, settings) = senders.GetEmail(input.Sender);
        var templates = new EmailTemplates(input.Subject, input.Body, input.Format, input.ReplyTo, input.AttachTableAs, input.Csv);
        var data = new TemplateData(input.Table, input.Tables, input.Values, input.Region, context.RunStartedAt);
        List<EmailAttachment> attachments = [];
        if (input.AttachTableAs is not null)
        {
            attachments.Add(await templates.AttachTableAsync(input.Table ?? throw new ArgumentException("There is no table to attach."), data, context, cancellationToken));
        }

        attachments.AddRange((input.Attachments ?? []).Select(Outbox.Attach));
        attachments.AddRange((input.Files ?? []).Select(Outbox.Attach));
        var message = Outbox.Email(
            settings,
            input.To,
            input.Cc,
            input.Bcc,
            await templates.ReplyToAsync(data, cancellationToken),
            await templates.Subject.RenderAsync(data, cancellationToken),
            await templates.Body.RenderAsync(data, cancellationToken),
            input.Format == TemplateFormat.Html,
            attachments) ?? throw new ArgumentException("The email has no recipient.");
        return await Outbox.SendAsync([message], sender, settings, continueOnError: false, context.Logger, cancellationToken);
    }
}

/// <summary>Input for <see cref="EmailSendRowsTask"/>.</summary>
/// <param name="Sender">The name under which the application registered the sender.</param>
/// <param name="Table">The rows.</param>
/// <param name="ToColumn">The text column with the recipients. A cell may hold several, separated by <c>;</c> or <c>,</c>.</param>
/// <param name="Subject">The subject, a template. A name means a column of the row, or of the group's first row.</param>
/// <param name="Body">The text, a template. <c>rows</c> has the group's rows.</param>
/// <param name="GroupBy">
/// Columns that put rows together into one email, such as a customer number. Leave out for one email per row. With
/// groups, only these columns can be used outside a loop over <c>rows</c>.
/// </param>
/// <param name="Cc">Copies of every email.</param>
/// <param name="Bcc">Blind copies of every email.</param>
/// <param name="Format">Whether the body is plain text or HTML.</param>
/// <param name="AttachRowsAs">If set, each email's rows are attached as CSV with this file name, a template such as <c>orders-{{region}}.csv</c>.</param>
/// <param name="Values">More values for the templates, by name.</param>
/// <param name="SkipRowsWithoutRecipient">Whether rows without a recipient are skipped, with a warning, instead of being an error.</param>
/// <param name="ContinueOnError">Whether to go on if an email fails. The task then succeeds, and the result counts the failures.</param>
/// <param name="Tables">More tables for the templates, by name. Every email can use all their rows, for example those that match its customer.</param>
/// <param name="Region">The region for the templates' formats, such as <c>en-US</c>.</param>
/// <param name="ReplyTo">
/// Where replies go, a template such as <c>{{salesperson_email}}</c>. Several addresses are separated by <c>;</c> or
/// <c>,</c>. The From address if empty.
/// </param>
/// <param name="Csv">How the rows are attached, for example without the column of addresses.</param>
public sealed record EmailSendRowsInput(
    string Sender,
    Table Table,
    string ToColumn,
    string Subject,
    string Body,
    IReadOnlyList<string>? GroupBy = null,
    IReadOnlyList<string>? Cc = null,
    IReadOnlyList<string>? Bcc = null,
    TemplateFormat Format = TemplateFormat.Text,
    string? AttachRowsAs = null,
    IReadOnlyDictionary<string, object?>? Values = null,
    bool SkipRowsWithoutRecipient = false,
    bool ContinueOnError = false,
    IReadOnlyDictionary<string, Table>? Tables = null,
    string? Region = null,
    string? ReplyTo = null,
    CsvAttachmentOptions? Csv = null);

/// <summary>
/// Sends one email per row, or per group of rows, in order. Every email is made and checked before the first is sent,
/// so a wrong address or template sends nothing. Emails that were sent can't be called back.
/// </summary>
[TaskType("email.send-rows")]
public sealed class EmailSendRowsTask(MessageSenders senders) : ITask<EmailSendRowsInput, SendResult>
{
    /// <inheritdoc/>
    public async Task<SendResult> ExecuteAsync(EmailSendRowsInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var (sender, settings) = senders.GetEmail(input.Sender);
        var templates = new EmailTemplates(input.Subject, input.Body, input.Format, input.ReplyTo, input.AttachRowsAs, input.Csv);
        var messages = new List<EmailMessage>();
        foreach (var group in Outbox.Groups(input.Table, input.ToColumn, input.GroupBy, input.Values))
        {
            var data = new TemplateData(group.Rows, input.Tables, group.Values, input.Region, context.RunStartedAt);
            var message = await group.CheckAsync(async () => Outbox.Email(
                settings,
                group.Recipients,
                input.Cc,
                input.Bcc,
                await templates.ReplyToAsync(data, cancellationToken),
                await templates.Subject.RenderAsync(data, cancellationToken),
                await templates.Body.RenderAsync(data, cancellationToken),
                input.Format == TemplateFormat.Html,
                input.AttachRowsAs is null ? [] : [await templates.AttachTableAsync(group.Rows, data, context, cancellationToken)]));
            if (group.ShouldSend(message is null, input.SkipRowsWithoutRecipient, context.Logger))
            {
                messages.Add(message!);
            }
        }

        return await Outbox.SendAsync(messages, sender, settings, input.ContinueOnError, context.Logger, cancellationToken);
    }
}

/// <summary>The templates of an email, read once, however many emails they make.</summary>
internal sealed class EmailTemplates
{
    private readonly Template? _replyTo;
    private readonly Template? _attachAs;
    private readonly CsvAttachmentOptions _csv;

    public EmailTemplates(string subject, string body, TemplateFormat format, string? replyTo, string? attachAs, CsvAttachmentOptions? csv)
    {
        if (format is not (TemplateFormat.Text or TemplateFormat.Html))
        {
            throw new ArgumentException($"An email is text or HTML, not {format}.");
        }

        if (csv is not null && attachAs is null)
        {
            throw new ArgumentException("The csv settings are for an attached table, but it has no file name.");
        }

        Subject = new Template(subject, TemplateFormat.Text);
        Body = new Template(body, format);
        _replyTo = replyTo is null ? null : new Template(replyTo, TemplateFormat.Text);
        _attachAs = attachAs is null ? null : new Template(attachAs, TemplateFormat.Text);
        _csv = csv ?? new CsvAttachmentOptions();
    }

    public Template Subject { get; }

    public Template Body { get; }

    public async Task<string[]> ReplyToAsync(TemplateData data, CancellationToken cancellationToken) =>
        _replyTo is null ? [] : [await _replyTo.RenderAsync(data, cancellationToken)];

    public async Task<EmailAttachment> AttachTableAsync(Table table, TemplateData data, TaskContext context, CancellationToken cancellationToken)
    {
        var name = await _attachAs!.RenderAsync(data, cancellationToken);
        if (_csv.Columns is { } names)
        {
            int[] columns = [.. names.Select(table.IndexOf)];
            table = new Table(columns.Select(c => table.Columns[c]), table.Rows.Select(r => columns.Select(c => r[c]).ToArray()));
        }

        var csv = new ToCsvInput(table, _csv.Delimiter, _csv.IncludeHeader, _csv.QuoteAll, _csv.SafeForSpreadsheets);
        return Outbox.Attach(new TextAttachment(name, await new ToCsvTask().ExecuteAsync(csv, context, cancellationToken), _csv.Encoding));
    }
}

/// <summary>What the email tasks share.</summary>
internal static class Outbox
{
    private static readonly char[] Separators = [';', ','];

    /// <summary>Makes an email, or returns null if it has no recipient. A test recipient replaces all of them.</summary>
    public static EmailMessage? Email(
        NamedSender settings,
        IEnumerable<string> to,
        IEnumerable<string>? cc,
        IEnumerable<string>? bcc,
        IEnumerable<string> replyTo,
        string subject,
        string body,
        bool isHtml,
        IReadOnlyList<EmailAttachment> attachments)
    {
        var (toList, ccList, bccList) = (Split(to, MessageSenders.CheckEmail), Split(cc, MessageSenders.CheckEmail), Split(bcc, MessageSenders.CheckEmail));
        var replyList = Split(replyTo, MessageSenders.CheckEmail);
        if (toList.Count == 0)
        {
            return null;
        }

        if (settings.Options.TestRecipient is { } test)
        {
            (toList, ccList, bccList, replyList) = ([test], [], [], []);
        }

        subject = string.Join(' ', subject.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return new EmailMessage(settings.From, settings.Options.FromName, toList, ccList, bccList, subject, body, isHtml, attachments, replyList);
    }

    public static EmailAttachment Attach(TextAttachment file) =>
        new(FileNames.Check(file.FileName), FileNames.ContentType(file.FileName), TextEncoding.GetBytes(file.Text, TextEncoding.Get(file.Encoding)));

    public static EmailAttachment Attach(FileContent file) => new(file.FileName, file.ContentType, file.Content);

    /// <summary>Puts rows together by the group columns, in the order in which each group first appears.</summary>
    public static List<Group> Groups(Table table, string toColumn, IReadOnlyList<string>? groupBy, IReadOnlyDictionary<string, object?>? values)
    {
        var to = table.IndexOf(toColumn);
        if (table.Columns[to].Type != ColumnType.Text)
        {
            throw new ArgumentException($"Column '{toColumn}' holds {table.Columns[to].Type}, not text with addresses.");
        }

        int[] keys = groupBy is { Count: > 0 } ? [.. groupBy.Select(table.IndexOf).Distinct()] : [];
        var shown = keys.Length > 0 ? keys : [.. Enumerable.Range(0, table.Columns.Count)];
        var groups = new List<Group>();
        var byKey = new Dictionary<object?[], Group>(new CellsComparer(ignoreCase: false));
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var row = table.Rows[i];
            if (keys.Length == 0 || !byKey.TryGetValue([.. keys.Select(k => row[k])], out var group))
            {
                var named = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, value) in (values ?? new Dictionary<string, object?>()).Concat(shown.Select(c => KeyValuePair.Create(table.Columns[c].Name, row[c]))))
                {
                    if (!named.TryAdd(name, value))
                    {
                        throw new ArgumentException($"'{name}' is both a column and one of the values.");
                    }
                }

                group = new Group(i, keys.Length > 0, named, table.Columns);
                groups.Add(group);
                if (keys.Length > 0)
                {
                    byKey.Add([.. keys.Select(k => row[k])], group);
                }
            }

            group.Add(row, (string?)row[to]);
        }

        return groups;
    }

    public static async Task<SendResult> SendAsync(
        IReadOnlyList<EmailMessage> messages,
        IEmailSender sender,
        NamedSender settings,
        bool continueOnError,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (messages.Count > settings.Options.MaxMessagesPerTask)
        {
            throw new InvalidOperationException(
                $"This would send {messages.Count} emails, more than the {settings.Options.MaxMessagesPerTask} that sender '{settings.Name}' allows per task. Nothing was sent.");
        }

        if (settings.Options.TestRecipient is not null && messages.Count > 0)
        {
            logger.LogInformation("Sender {Sender} sends everything to its test recipient instead", settings.Name);
        }

        int sent = 0, failed = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await sender.SendAsync(messages[i], cancellationToken);
                sent++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (!continueOnError)
                {
                    throw new MessageSendException(
                        $"Email {i + 1} of {messages.Count} failed, and the {sent} before it were sent. {exception.Message}", sent, exception);
                }

                failed++;
                logger.LogWarning(exception, "Email {Number} of {Count} failed", i + 1, messages.Count);
            }
        }

        logger.LogInformation("Emails with sender {Sender}: {Sent} sent, {Failed} failed", settings.Name, sent, failed);
        return new SendResult(sent, failed);
    }

    private static List<string> Split(IEnumerable<string>? values, Func<string, string> check) =>
    [
        .. (values ?? [])
            // It can come from JSON, so it can be null.
            // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
            .SelectMany(v => (v ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(check)
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    /// <summary>The rows of one email, and what its templates can use.</summary>
    internal sealed class Group(int firstRow, bool isGroup, Dictionary<string, object?> values, IReadOnlyList<Column> columns)
    {
        private readonly List<IReadOnlyList<object?>> _rows = [];
        private Table? _table;

        public List<string> Recipients { get; } = [];

        public Dictionary<string, object?> Values => values;

        public Table Rows => _table ??= new Table(columns, _rows);

        public void Add(IReadOnlyList<object?> row, string? recipients)
        {
            _rows.Add(row);
            if (!string.IsNullOrWhiteSpace(recipients))
            {
                Recipients.Add(recipients);
            }
        }

        /// <summary>Says which rows a mistake is in.</summary>
        public async Task<T> CheckAsync<T>(Func<Task<T>> make)
        {
            try
            {
                return await make();
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                throw new InvalidDataException($"{Where}: {exception.Message}", exception);
            }
        }

        /// <summary>Returns whether to send, or throws if there's no recipient and that isn't allowed.</summary>
        public bool ShouldSend(bool noRecipient, bool allowed, ILogger logger)
        {
            if (!noRecipient)
            {
                return true;
            }

            if (!allowed)
            {
                throw new InvalidDataException($"{Where} has no recipient. To skip such rows, set skipRowsWithoutRecipient.");
            }

            logger.LogWarning("{Where} has no recipient and is skipped", Where);
            return false;
        }

        private string Where => isGroup ? $"The group that starts at row {firstRow + 1}" : $"Row {firstRow + 1}";
    }
}
