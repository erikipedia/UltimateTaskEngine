using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public sealed class MessageTaskTests : IAsyncLifetime
{
    private readonly FakeSender _email = new();
    private ServiceProvider _provider = null!;

    public Task InitializeAsync()
    {
        Start(_ => { });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task Files_from_other_steps_are_attached_last()
    {
        byte[] content = [37, 80, 68, 70, 0, 255];

        await Run<SendResult>("email.send", new EmailSendInput(
            "mail", ["ann@example.com"], "Report", "Attached.", Attachments: [new TextAttachment("note.txt", "€", "windows-1252")], Files: [new FileContent("report.pdf", content), new FileContent("b.png", [1])]));

        var mail = Assert.IsType<EmailMessage>(Assert.Single(_email.Sent));
        Assert.Equal(["note.txt", "report.pdf", "b.png"], mail.Attachments.Select(a => a.FileName));
        Assert.Equal("application/pdf", mail.Attachments[1].ContentType);
        Assert.Equal(content, mail.Attachments[1].Content);
        Assert.Equal([0x80], mail.Attachments[0].Content);
    }

    [Fact]
    public async Task Each_group_names_its_file_and_gets_its_own_reply_address()
    {
        var table = TaskRunner.NewTable(
            "region email seller item",
            ["North", "n@example.com", "ann@example.com", "=1+1"], ["South", "s@example.com", null, "Ink"], ["North", "n@example.com", "ann@example.com", "Pen"]);

        await Run<SendResult>("email.send-rows", new EmailSendRowsInput(
            "mail", table, "email", "s", "b", GroupBy: ["region", "seller"],
            AttachRowsAs: "orders-{{region}}-{{ now | date: 'yyyy' }}.csv",
            ReplyTo: "{{seller}}",
            Csv: new CsvAttachmentOptions(["item", "Region"], Delimiter: ";", SafeForSpreadsheets: true, Encoding: "utf-8-bom")));

        var mails = _email.Sent.Cast<EmailMessage>().ToList();
        var year = DateTime.UtcNow.Year;
        Assert.Equal([$"orders-North-{year}.csv", $"orders-South-{year}.csv"], mails.Select(m => m.Attachments.Single().FileName));
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "item;region\r\n'=1+1;North\r\nPen;North\r\n"u8], mails[0].Attachments[0].Content);
        Assert.Equal(["ann@example.com"], mails[0].ReplyTo!);
        Assert.Empty(mails[1].ReplyTo!);
    }

    [Fact]
    public async Task Email_send_has_the_same_choices()
    {
        await Run<SendResult>("email.send", new EmailSendInput(
            "mail", ["ann@example.com"], "s", "b", Table: TaskRunner.NewTable("item price", ["Tea", "1"]),
            AttachTableAs: "{{what}}.csv", Values: new Dictionary<string, object?> { ["what"] = "prices" },
            ReplyTo: "bo@example.com, cy@example.com", Csv: new CsvAttachmentOptions(["item"], IncludeHeader: false, QuoteAll: true)));

        var mail = (EmailMessage)Assert.Single(_email.Sent);
        Assert.Equal(["bo@example.com", "cy@example.com"], mail.ReplyTo!);
        Assert.Equal("prices.csv", mail.Attachments[0].FileName);
        Assert.Equal("\"Tea\"\r\n", Encoding.UTF8.GetString(mail.Attachments[0].Content));
    }

    [Theory]
    [InlineData("a.csv", "nobody", "email", "Row 1: 'nobody' isn't an email address")]
    [InlineData("{{item}}.csv", null, "email", "Row 1: 'a/b.csv' isn't a file name")]
    [InlineData("a.csv", null, "zip", "zip")]
    [InlineData(null, null, "email", "no file name")]
    public async Task Mistakes_in_names_and_reply_addresses_send_nothing(string? fileName, string? replyTo, string column, string expected)
    {
        var input = new EmailSendRowsInput(
            "mail", TaskRunner.NewTable("email item", ["a@example.com", "a/b"]), "email", "s", "b",
            AttachRowsAs: fileName, ReplyTo: replyTo, Csv: new CsvAttachmentOptions([column]));

        var result = await _provider.GetRequiredService<TaskEngine>().Submit("email.send-rows", input).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Contains(expected, result.Error!.Message);
        Assert.Empty(_email.Sent);
    }

    [Fact]
    public async Task One_email_is_filled_in_and_sent()
    {
        var table = TaskRunner.NewTable("item total:Decimal", ["Tea <green>", 1.5m], ["Cake", 2m]);

        var result = await Run<SendResult>("email.send", new EmailSendInput(
            "mail",
            ["ann@example.com; bo@example.com", "ANN@example.com"],
            "Orders for\r\n{{who}}",
            "<p>Hi {{who}}</p>{% for row in rows %}<li>{{row.item}}: {{row.total}}</li>{% endfor %}",
            Cc: ["cy@example.com"],
            Format: TemplateFormat.Html,
            Table: table,
            AttachTableAs: "orders.csv",
            Attachments: [new TextAttachment("note.txt", "Grüße")],
            Values: new Dictionary<string, object?> { ["who"] = "Ann & Bo" }));

        Assert.Equal(new SendResult(1, 0), result);
        var mail = Assert.IsType<EmailMessage>(Assert.Single(_email.Sent));
        Assert.Equal(("shop@example.com", "Shop"), (mail.From, mail.FromName));
        Assert.Equal(["ann@example.com", "bo@example.com"], mail.To);
        Assert.Equal(["cy@example.com"], mail.Cc);
        Assert.Equal("Orders for Ann & Bo", mail.Subject);
        Assert.Equal("<p>Hi Ann &amp; Bo</p><li>Tea &lt;green&gt;: 1.5</li><li>Cake: 2</li>", mail.Body);
        Assert.True(mail.IsHtml);
        Assert.Equal(["orders.csv text/csv", "note.txt text/plain"], mail.Attachments.Select(a => $"{a.FileName} {a.ContentType}"));
        Assert.Equal("item,total\r\nTea <green>,1.5\r\nCake,2\r\n", Encoding.UTF8.GetString(mail.Attachments[0].Content));
        Assert.Equal("Grüße", Encoding.UTF8.GetString(mail.Attachments[1].Content));
    }

    [Fact]
    public async Task Templates_of_emails_take_tables_and_a_region()
    {
        var customers = TaskRunner.NewTable("id:Integer email", [1, "ann@example.com"], [2, "bo@example.com"]);
        var tables = new Dictionary<string, Table> { ["lines"] = TaskRunner.NewTable("customer:Integer total:Decimal", [1, 1234.5m], [2, 3m], [1, 0.5m]) };
        const string body = "{% assign mine = lines | where: 'customer', id %}{% for l in mine %}{{l.total | money}};{% endfor %}";

        await Run<SendResult>("email.send-rows", new EmailSendRowsInput("mail", customers, "email", "{{ lines.size | number: 1 }}", body, Tables: tables, Region: "en-US"));
        await Run<SendResult>("email.send", new EmailSendInput("mail", ["ann@example.com"], "s", "{{lines.last.total | number: 2}}", Tables: tables, Region: "de-DE"));

        Assert.Equal(["3.0|$1,234.50;$0.50;", "3.0|$3.00;", "s|0,50"], _email.Sent.Cast<EmailMessage>().Select(m => $"{m.Subject}|{m.Body}"));

        // A mistake that only shows in the second row sends nothing, and the message names the row.
        var broken = await RunToError("email.send-rows", new EmailSendRowsInput(
            "mail", customers, "email", "{% if id == 2 %}{{nope}}{% endif %}", "b"));
        Assert.Contains("Row 2: The template uses 'nope'", broken.Message);
        Assert.Contains("text or HTML, not Json", (await RunToError("email.send", new EmailSendInput(
            "mail", ["ann@example.com"], "s", "b", Format: TemplateFormat.Json))).Message);
        Assert.Equal(3, _email.Sent.Count);
    }

    [Fact]
    public async Task Each_row_gets_its_own_email()
    {
        var table = TaskRunner.NewTable("name email", ["Ann", "ann@example.com"], ["Bo", "bo@example.com, bo2@example.com"]);

        await Run<SendResult>("email.send-rows", new EmailSendRowsInput("mail", table, "email", "Hello {{name}}", "Dear {{name}}{% for row in rows %}, {{row.email}}{% endfor %}"));

        Assert.Equal(
            ["ann@example.com|Hello Ann|Dear Ann, ann@example.com", "bo@example.com,bo2@example.com|Hello Bo|Dear Bo, bo@example.com, bo2@example.com"],
            _email.Sent.Cast<EmailMessage>().Select(m => $"{string.Join(',', m.To)}|{m.Subject}|{m.Body}"));
    }

    [Fact]
    public async Task Groups_of_rows_share_an_email_and_an_attachment()
    {
        var table = TaskRunner.NewTable(
            "shop email item",
            ["North", "n@example.com", "Tea"],
            ["South", "s@example.com", "Cake"],
            ["North", "boss@example.com", "Jam"],
            ["North", "n@example.com", "Bread"]);

        var result = await Run<SendResult>("email.send-rows", new EmailSendRowsInput(
            "mail", table, "email", "{{shop}}", "{% for row in rows %}{{row.item}} {% endfor %}", GroupBy: ["shop"], AttachRowsAs: "rows.csv"));
        var outside = await RunToError("email.send-rows", new EmailSendRowsInput("mail", table, "email", "{{item}}", "", GroupBy: ["shop"]));

        Assert.Equal(new SendResult(2, 0), result);
        Assert.Equal(
            ["North|n@example.com,boss@example.com|Tea Jam Bread |4", "South|s@example.com|Cake |2"],
            _email.Sent.Cast<EmailMessage>().Select(m =>
                $"{m.Subject}|{string.Join(',', m.To)}|{m.Body}|{Encoding.UTF8.GetString(m.Attachments[0].Content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length}"));
        Assert.Contains("'item'", outside.Message);
    }

    [Fact]
    public async Task A_test_recipient_replaces_everyone()
    {
        Start(o => o.TestRecipient = "test@example.com");
        var table = TaskRunner.NewTable("email", ["a@example.com"], ["b@example.com"]);

        await Run<SendResult>("email.send-rows", new EmailSendRowsInput("mail", table, "email", "s", "b", Cc: ["c@example.com"], Bcc: ["d@example.com"], ReplyTo: "e@example.com"));
        var badAddress = await RunToError("email.send", new EmailSendInput("mail", ["not an address"], "s", "b"));

        Assert.All(_email.Sent.Cast<EmailMessage>(), m => Assert.Equal("test@example.com|||", $"{string.Join(',', m.To)}|{string.Join(',', m.Cc)}|{string.Join(',', m.Bcc)}|{string.Join(',', m.ReplyTo!)}"));
        Assert.Equal(2, _email.Sent.Count);
        Assert.Contains("isn't an email address", badAddress.Message);
    }

    [Fact]
    public async Task Nothing_is_sent_if_any_message_is_wrong()
    {
        var table = TaskRunner.NewTable("email", ["a@example.com"], ["b@example.com"], ["b.example.com"], [null]);

        var badAddress = await RunToError("email.send-rows", new EmailSendRowsInput("mail", table, "email", "s", "b"));
        var noRecipient = await RunToError("email.send-rows", new EmailSendRowsInput("mail", TaskRunner.NewTable("email", ["a@example.com"], [" "]), "email", "s", "b"));
        var badTemplate = await RunToError("email.send-rows", new EmailSendRowsInput("mail", table, "email", "{{nmae}}", "b"));

        Assert.Equal("Row 3: 'b.example.com' isn't an email address.", badAddress.Message);
        Assert.StartsWith("Row 2 has no recipient", noRecipient.Message);
        Assert.Contains("'nmae'", badTemplate.Message);
        Assert.Empty(_email.Sent);
    }

    [Fact]
    public async Task Rows_without_recipient_can_be_skipped()
    {
        var table = TaskRunner.NewTable("email shop", ["a@example.com", "N"], [null, "S"], ["", "N"]);

        var rows = await Run<SendResult>("email.send-rows", new EmailSendRowsInput("mail", table, "email", "s", "b", SkipRowsWithoutRecipient: true));
        var groups = await Run<SendResult>("email.send-rows", new EmailSendRowsInput("mail", table, "email", "s", "b", GroupBy: ["shop"], SkipRowsWithoutRecipient: true));

        Assert.Equal(new SendResult(1, 0), rows);
        Assert.Equal(new SendResult(1, 0), groups);
    }

    [Fact]
    public async Task A_failure_says_how_many_were_sent()
    {
        var table = TaskRunner.NewTable("email", ["a@example.com"], ["b@example.com"], ["c@example.com"]);
        _email.FailOn = 2;

        var stopped = await RunToError("email.send-rows", new EmailSendRowsInput("mail", table, "email", "s", "b"));
        var sentBefore = _email.Sent.Count;
        _email.FailOn = 2;
        var goingOn = await Run<SendResult>("email.send-rows", new EmailSendRowsInput("mail", table, "email", "s", "b", ContinueOnError: true));

        var error = Assert.IsType<MessageSendException>(stopped);
        Assert.StartsWith("Email 2 of 3 failed, and the 1 before it were sent.", error.Message);
        Assert.Equal((1, 1), (error.Sent, sentBefore));
        Assert.Equal(new SendResult(2, 1), goingOn);
    }

    [Fact]
    public async Task Too_many_messages_send_nothing()
    {
        Start(o => o.MaxMessagesPerTask = 2);
        var table = TaskRunner.NewTable("email", ["a@example.com"], ["b@example.com"], ["c@example.com"]);

        var error = await RunToError("email.send-rows", new EmailSendRowsInput("mail", table, "email", "s", "b"));

        Assert.Contains("more than the 2", error.Message);
        Assert.Empty(_email.Sent);
    }

    [Fact]
    public async Task Senders_are_checked()
    {
        var unknown = await RunToError("email.send", new EmailSendInput("other", ["a@example.com"], "s", "b"));
        var services = new ServiceCollection();

        Assert.Contains("no email sender 'other'. The registered ones are: mail", unknown.Message);
        services.AddUltimateTaskEngine(engine =>
        {
            Assert.Throws<ArgumentException>(() => engine.AddEmailSender("a", "not an address", _ => _email));
            Assert.Throws<ArgumentException>(() => engine.AddEmailSender("b", "a@example.com", _ => _email, o => o.TestRecipient = "x"));
            Assert.Throws<ArgumentException>(() => engine.AddEmailSender("c", "a@example.com", _ => _email, o => o.MaxMessagesPerTask = 0));
            engine.AddEmailSender("e", "a@example.com", _ => _email);
            Assert.Throws<ArgumentException>(() => engine.AddEmailSender("E", "a@example.com", _ => _email));
        });
    }

    [Fact]
    public async Task Smtp_delivers_to_every_recipient()
    {
        using var server = new FakeSmtpServer();
        var sender = new SmtpEmailSender(new SmtpOptions { Host = "127.0.0.1", Port = server.Port, UseTls = false, Timeout = TimeSpan.FromSeconds(10) });

        await sender.SendAsync(
            new EmailMessage(
                "shop@example.com", "Shop", ["a@example.com"], ["b@example.com"], ["c@example.com"], "Orders", "Hello",
                IsHtml: false, [new EmailAttachment("orders.csv", "text/csv", Encoding.UTF8.GetBytes("a,b"))], ["sales@example.com"]),
            CancellationToken.None);
        var (envelope, data) = await server.Received.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("MAIL FROM:<shop@example.com>", envelope[0]);
        Assert.Equal(["RCPT TO:<a@example.com>", "RCPT TO:<b@example.com>", "RCPT TO:<c@example.com>"], envelope.Skip(1).Order());
        Assert.Contains("Subject: Orders", data);
        Assert.Contains("Reply-To: sales@example.com", data, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("orders.csv", data);
        Assert.DoesNotContain("c@example.com", data);
    }

    private void Start(Action<MessageSenderOptions> email)
    {
        // Null if a test failed before it was made.
        // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
        _provider?.Dispose();
        _email.Sent.Clear();
        _provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(engine => engine
                .AddMessageTasks()
                .AddEmailSender("mail", "shop@example.com", _ => _email, o =>
                {
                    o.FromName = "Shop";
                    email(o);
                }))
            .BuildServiceProvider();
        _provider.GetRequiredService<TaskEngine>().Start();
    }

    private async Task<T> Run<T>(string type, object input) => (await RunAsync(type, input)).GetOutput<T>();

    private async Task<Exception> RunToError(string type, object input)
    {
        var result = await RunAsync(type, input);
        Assert.Equal(TaskRunState.Failed, result.State);
        return result.Error!;
    }

    private Task<TaskRunResult> RunAsync(string type, object input) =>
        _provider.GetRequiredService<TaskEngine>().Submit(type, input).Completion.WaitAsync(TimeSpan.FromSeconds(30));

    private sealed class FakeSender : IEmailSender
    {
        private int _calls;

        public List<object> Sent { get; } = [];

        // Counts from when it's set.
        public int FailOn
        {
            get;
            set
            {
                field = value;
                _calls = 0;
            }
        }

        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken) => Add(message);

        private Task Add(object message)
        {
            if (++_calls == FailOn)
            {
                throw new InvalidOperationException("The provider refused it.");
            }

            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    /// <summary>Just enough of SMTP to receive one email, on this computer only.</summary>
    private sealed class FakeSmtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeSmtpServer()
        {
            _listener.Start();
            Received = ReceiveAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Task<(List<string> Envelope, string Data)> Received { get; }

        public void Dispose() => _listener.Stop();

        private async Task<(List<string>, string)> ReceiveAsync()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            var envelope = new List<string>();
            var data = new StringBuilder();
            await writer.WriteLineAsync("220 localhost");
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250 localhost");
                }
                else if (line.StartsWith("MAIL", StringComparison.OrdinalIgnoreCase) || line.StartsWith("RCPT", StringComparison.OrdinalIgnoreCase))
                {
                    envelope.Add(line.Split(' ', 3) is [var verb, var to, ..] ? $"{verb} {to}" : line);
                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 Go on");
                    while (await reader.ReadLineAsync() is { } body && body != ".")
                    {
                        data.AppendLine(body);
                    }

                    await writer.WriteLineAsync("250 OK");
                }
                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 Bye");
                    break;
                }
                else
                {
                    await writer.WriteLineAsync("250 OK");
                }
            }

            return (envelope, data.ToString());
        }
    }
}
