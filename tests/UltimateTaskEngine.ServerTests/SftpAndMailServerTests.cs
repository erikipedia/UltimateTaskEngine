using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.ServerTests;

/// <summary>Runs only if the environment variable describes a server, as eng/test-servers.ps1 sets it.</summary>
public sealed class ServerFactAttribute : FactAttribute
{
    public ServerFactAttribute(string variable) =>
        Skip = Environment.GetEnvironmentVariable(variable) is null ? $"Set {variable}, or run eng/test-servers.ps1." : null;
}

/// <summary>Runs tasks through a real engine, against servers that eng/test-servers.ps1 describes.</summary>
public abstract class EngineTests : IAsyncDisposable
{
    private ServiceProvider? _provider;

    /// <summary>The settings in a variable such as <c>Host=127.0.0.1;Port=1234</c>.</summary>
    protected static Dictionary<string, string> Settings(string variable) =>
        Environment.GetEnvironmentVariable(variable)!.Split(';').Select(s => s.Split('=', 2)).ToDictionary(s => s[0], s => s[1]);

    protected void Start(Action<TaskEngineBuilder> configure)
    {
        _provider = new ServiceCollection().AddLogging().AddUltimateTaskEngine(configure).BuildServiceProvider();
        _provider.GetRequiredService<TaskEngine>().Start();
    }

    protected async Task<T> Run<T>(string type, object input) => (await RunAsync(type, input)).GetOutput<T>();

    protected async Task<Exception> RunToError(string type, object input)
    {
        var result = await RunAsync(type, input);
        Assert.Equal(TaskRunState.Failed, result.State);
        return result.Error!;
    }

    /// <summary>A new container needs a while, so this tries again for up to two minutes.</summary>
    protected static async Task WaitUntilReadyAsync(Func<Task> connect)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            try
            {
                await connect();
                return;
            }
            catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException
                or Renci.SshNet.Common.SshException or ServiceNotConnectedException or ProtocolException && DateTime.UtcNow < deadline)
            {
                await Task.Delay(1000);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    private Task<TaskRunResult> RunAsync(string type, object input) =>
        _provider!.GetRequiredService<TaskEngine>().Submit(type, input).Completion.WaitAsync(TimeSpan.FromMinutes(2));
}

/// <summary>The SFTP tasks against a real server. Each test works in a folder of its own.</summary>
public sealed class SftpServerTests : EngineTests
{
    private const string Variable = "UTE_TEST_SFTP";
    private readonly string _run = $"run-{Guid.NewGuid():N}";

    [ServerFact(Variable)]
    public async Task Files_go_up_and_come_back_unchanged()
    {
        await StartAsync();
        const string text = "id,name\n1,Grüße 日本\r\n2,\"a;b\"\n";

        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(text), await Run<long>("sftp.write", new SftpWriteInput("files", $"{_run}/in/a.csv", text, CreateFolders: true)));
        await Run<long>("sftp.write", new SftpWriteInput("files", $"{_run}/in/b.txt", "b"));
        await Run<long>("sftp.write", new SftpWriteInput("files", $"/{_run}/in/c.csv", "c"));

        Assert.Equal(text, await Run<string>("sftp.read", new SftpReadInput("files", $"{_run}/in/a.csv")));
        var list = await Run<Table>("sftp.list", new SftpListInput("files", $"{_run}/in", "*.csv"));
        Assert.Equal(["a.csv", "c.csv"], list.Rows.Select(r => r[0]));
        Assert.Equal($"{_run}/in/a.csv", list.Rows[0][1]);
        Assert.Equal((long)System.Text.Encoding.UTF8.GetByteCount(text), list.Rows[0][2]);
        Assert.Equal(false, list.Rows[0][4]);
        var all = await Run<Table>("sftp.list", new SftpListInput("files", _run));
        Assert.Equal([["in", true]], all.Rows.Select(r => new[] { r[0], r[4] }));
        var read = await Run<Table>("sftp.read-all", new SftpReadAllInput("files", $"{_run}/in"));
        Assert.Equal([text, "b", "c"], read.Rows.Select(r => r[2]));

        Assert.Equal(6L, await Run<long>("sftp.write", new SftpWriteInput("files", $"{_run}/old/a.csv", "Grüße€", CreateFolders: true, Encoding: "windows-1252")));
        Assert.Equal("Grüße€", await Run<string>("sftp.read", new SftpReadInput("files", $"{_run}/old/a.csv", "windows-1252")));
        Assert.Contains("isn't utf-8 text", (await RunToError("sftp.read", new SftpReadInput("files", $"{_run}/old/a.csv"))).Message);
        Assert.Equal("Grüße€", (await Run<Table>("sftp.read-all", new SftpReadAllInput("files", $"{_run}/old", Encoding: "windows-1252"))).Rows[0][2]);

        byte[] binary = [37, 80, 68, 70, 0, 255, 13, 10];
        Assert.Equal(8L, await Run<long>("sftp.write", new SftpWriteInput("files", $"{_run}/out/", File: new FileContent("r.pdf", binary), CreateFolders: true)));
        var settings = Settings(Variable);
        using var client = new Renci.SshNet.SftpClient(settings["Host"], int.Parse(settings["Port"], System.Globalization.CultureInfo.InvariantCulture), settings["Username"], settings["Password"]);
        await client.ConnectAsync(CancellationToken.None);
        Assert.Equal(binary, client.ReadAllBytes($"/upload/{_run}/out/r.pdf"));
        var fetched = await Run<FileContent>("sftp.read-file", new SftpReadFileInput("files", $"{_run}/out/r.pdf"));
        Assert.Equal(("r.pdf", "application/pdf"), (fetched.FileName, fetched.ContentType));
        Assert.Equal(binary, fetched.Content);
    }

    [ServerFact(Variable)]
    public async Task Nothing_is_replaced_unless_asked()
    {
        await StartAsync();
        var path = $"{_run}/a.txt";
        await Run<long>("sftp.write", new SftpWriteInput("files", path, "one", CreateFolders: true));

        Assert.Contains("already there", (await RunToError("sftp.write", new SftpWriteInput("files", path, "two"))).Message);
        Assert.Equal("one", await Run<string>("sftp.read", new SftpReadInput("files", path)));
        await Run<long>("sftp.write", new SftpWriteInput("files", path, "three", Overwrite: true));
        Assert.Equal("three", await Run<string>("sftp.read", new SftpReadInput("files", path)));

        // Only a.txt: the temporary files are gone.
        Assert.Equal(["a.txt"], (await Run<Table>("sftp.list", new SftpListInput("files", _run))).Rows.Select(r => r[0]));
        await RunToError("sftp.write", new SftpWriteInput("files", $"{_run}/missing/a.txt", "x"));
        Assert.Equal(["a.txt"], (await Run<Table>("sftp.list", new SftpListInput("files", _run))).Rows.Select(r => r[0]));
    }

    [ServerFact(Variable)]
    public async Task Files_are_moved_and_deleted()
    {
        await StartAsync();
        await Run<long>("sftp.write", new SftpWriteInput("files", $"{_run}/in/a.csv", "a", CreateFolders: true));
        await Run<long>("sftp.write", new SftpWriteInput("files", $"{_run}/done/b.csv", "b", CreateFolders: true));

        Assert.Equal($"{_run}/done/a.csv", await Run<string>("sftp.move", new SftpMoveInput("files", $"{_run}/in/a.csv", $"{_run}/done/")));
        Assert.Contains("already there", (await RunToError("sftp.move", new SftpMoveInput("files", $"{_run}/done/a.csv", $"{_run}/done/b.csv"))).Message);
        Assert.Contains("isn't there", (await RunToError("sftp.move", new SftpMoveInput("files", $"{_run}/in/a.csv", $"{_run}/done/"))).Message);
        Assert.Equal($"{_run}/done/b.csv", await Run<string>("sftp.move", new SftpMoveInput("files", $"{_run}/done/a.csv", $"{_run}/done/b.csv", Overwrite: true)));
        Assert.Equal("a", await Run<string>("sftp.read", new SftpReadInput("files", $"{_run}/done/b.csv")));

        Assert.True(await Run<bool>("sftp.delete", new SftpDeleteInput("files", $"{_run}/done/b.csv")));
        Assert.False(await Run<bool>("sftp.delete", new SftpDeleteInput("files", $"{_run}/done/b.csv", MissingIsError: false)));
        Assert.Contains("isn't there", (await RunToError("sftp.delete", new SftpDeleteInput("files", $"{_run}/done/b.csv"))).Message);
        Assert.Contains("is a folder", (await RunToError("sftp.delete", new SftpDeleteInput("files", $"{_run}/done"))).Message);
        Assert.Empty((await Run<Table>("sftp.list", new SftpListInput("files", $"{_run}/done"))).Rows);
    }

    [ServerFact(Variable)]
    public async Task Wrong_servers_and_logins_are_refused()
    {
        var settings = Settings(Variable);
        await StartAsync(
            e => e.AddSftpServer("impostor", _ => Options(settings, fingerprint: "SHA256:" + new string('A', 43)))
                .AddSftpServer("wrong password", _ => Options(settings, password: "not it"))
                .AddSftpServer("small", _ => Options(settings, maxFileBytes: 4)));
        await Run<long>("sftp.write", new SftpWriteInput("files", $"{_run}/a.txt", "12345", CreateFolders: true));

        var impostor = await RunToError("sftp.write", new SftpWriteInput("impostor", $"{_run}/b.txt", "x"));
        Assert.Contains("not the registered one", impostor.Message);
        Assert.Contains(settings["Fingerprint"]["SHA256:".Length..], impostor.Message);
        var login = await RunToError("sftp.list", new SftpListInput("wrong password"));
        Assert.DoesNotContain(settings["Password"], login.ToString());
        Assert.Contains("more than the 4", (await RunToError("sftp.read", new SftpReadInput("small", $"{_run}/a.txt"))).Message);
        Assert.Equal(["a.txt"], (await Run<Table>("sftp.list", new SftpListInput("files", _run))).Rows.Select(r => r[0]));
    }

    private static SftpServerOptions Options(Dictionary<string, string> settings, string? fingerprint = null, string? password = null, long maxFileBytes = 1024) => new()
    {
        Host = settings["Host"],
        Port = int.Parse(settings["Port"], System.Globalization.CultureInfo.InvariantCulture),
        Username = settings["Username"],
        Password = password ?? settings["Password"],
        HostKeyFingerprint = fingerprint ?? settings["Fingerprint"],
        RootPath = "/upload",
        MaxFileBytes = maxFileBytes,
    };

    private async Task StartAsync(Action<TaskEngineBuilder>? more = null)
    {
        var settings = Settings(Variable);
        await WaitUntilReadyAsync(async () =>
        {
            using var client = new Renci.SshNet.SftpClient(settings["Host"], int.Parse(settings["Port"], System.Globalization.CultureInfo.InvariantCulture), settings["Username"], settings["Password"]);
            await client.ConnectAsync(CancellationToken.None);
        });
        Start(e =>
        {
            e.AddSftpTasks().AddSftpServer("files", _ => Options(settings, maxFileBytes: 1024 * 1024));
            more?.Invoke(e);
        });
    }
}

/// <summary>Sends mail through MailKit, then finds, reads and files it over IMAP. Each test looks only at its own messages.</summary>
public sealed class MailServerTests : EngineTests
{
    private const string Variable = "UTE_TEST_MAIL";
    private readonly string _tag = Guid.NewGuid().ToString("N");

    [ServerFact(Variable)]
    public async Task Mail_that_was_sent_can_be_found_and_read()
    {
        var address = await StartAsync();
        const string csv = "id,name\n1,Grüße 日本\n";
        await Send(address, $"Orders {_tag}", "See the file.", new TextAttachment("orders.csv", csv), new TextAttachment("notes.txt", "n"));
        await Send(address, $"Other {_tag}", "Nothing attached.");

        var found = await Run<Table>("mailbox.find", new MailboxFindInput("inbox", Subject: _tag));
        Assert.Equal([$"Orders {_tag}", $"Other {_tag}"], found.Rows.Select(r => r[3]));
        Assert.Equal([2L, 0L], found.Rows.Select(r => r[7]));
        Assert.Equal([false, false], found.Rows.Select(r => r[6]));
        Assert.Contains(address, (string)found.Rows[0][1]!);
        Assert.Equal([$"Other {_tag}"], (await Run<Table>("mailbox.find", new MailboxFindInput("inbox", Subject: _tag, Newest: 1))).Rows.Select(r => r[3]));

        var orders = new Table(found.Columns, [found.Rows[0]]);
        var read = await Run<Table>("mailbox.read", new MailboxReadInput("inbox", orders));
        Assert.Equal("See the file.", ((string)read.Rows[0][6]!).TrimEnd());
        Assert.Equal("""["orders.csv","notes.txt"]""", read.Rows[0][8]);
        Assert.Equal(csv, await Run<string>("mailbox.attachment", new MailboxAttachmentInput("inbox", found, "*.CSV")));

        Assert.Contains("2 attachments match", (await RunToError("mailbox.attachment", new MailboxAttachmentInput("inbox", orders))).Message);
        Assert.Contains("None of the 2", (await RunToError("mailbox.attachment", new MailboxAttachmentInput("inbox", found, "*.pdf"))).Message);

        // Reading didn't mark anything as read.
        Assert.Equal(2, (await Run<Table>("mailbox.find", new MailboxFindInput("inbox", Subject: _tag, UnreadOnly: true))).Rows.Count);
    }

    [ServerFact(Variable)]
    public async Task Mail_that_was_dealt_with_is_filed_away()
    {
        var address = await StartAsync();
        var processed = $"Processed-{_tag}";
        await CreateFolder(processed);
        await Send(address, $"First {_tag}", "1");
        await Send(address, $"Second {_tag}", "2");
        var found = await Run<Table>("mailbox.find", new MailboxFindInput("inbox", Subject: _tag));
        var first = new Table(found.Columns, [found.Rows[0]]);

        Assert.Equal(1L, await Run<long>("mailbox.mark", new MailboxMarkInput("inbox", first, MoveTo: processed)));

        Assert.Equal([$"Second {_tag}"], (await Run<Table>("mailbox.find", new MailboxFindInput("inbox", Subject: _tag))).Rows.Select(r => r[3]));
        var filed = await Run<Table>("mailbox.find", new MailboxFindInput("inbox", processed, Subject: _tag));
        Assert.Equal([$"First {_tag}"], filed.Rows.Select(r => r[3]));
        Assert.Equal(true, filed.Rows[0][6]);
        Assert.Equal(1L, await Run<long>("mailbox.mark", new MailboxMarkInput("inbox", filed, Read: false, Folder: processed)));
        Assert.Single((await Run<Table>("mailbox.find", new MailboxFindInput("inbox", processed, UnreadOnly: true, Subject: _tag))).Rows);
        Assert.Contains("isn't there any more", (await RunToError("mailbox.read", new MailboxReadInput("inbox", first))).Message);
    }

    [ServerFact(Variable)]
    public async Task Wrong_logins_and_big_messages_are_refused()
    {
        var address = await StartAsync(e => e
            .AddMailbox("wrong password", _ => Options(Settings(Variable), password: "not it"))
            .AddMailbox("small", _ => Options(Settings(Variable), maxMessageBytes: 100)));
        await Send(address, $"Big {_tag}", new string('x', 1000));
        var found = await Run<Table>("mailbox.find", new MailboxFindInput("inbox", Subject: _tag));

        var login = await RunToError("mailbox.find", new MailboxFindInput("wrong password"));
        Assert.IsType<AuthenticationException>(login);
        Assert.DoesNotContain(Settings(Variable)["Password"], login.ToString());
        Assert.Contains("more than the 100", (await RunToError("mailbox.read", new MailboxReadInput("small", found))).Message);
    }

    private static MailboxOptions Options(Dictionary<string, string> settings, string? password = null, long maxMessageBytes = 1024 * 1024) => new()
    {
        Host = settings["Host"],
        Port = int.Parse(settings["Imap"], System.Globalization.CultureInfo.InvariantCulture),
        Security = SecureSocketOptions.None,
        AllowUnencrypted = true,
        Username = settings["Username"],
        Password = password ?? settings["Password"],
        MaxMessageBytes = maxMessageBytes,
    };

    private Task Send(string address, string subject, string body, params TextAttachment[] attachments) =>
        Run<UltimateTaskEngine.Tasks.SendResult>("email.send", new EmailSendInput("smtp", [address], subject, body, Attachments: attachments));

    private static async Task CreateFolder(string name)
    {
        var settings = Settings(Variable);
        using var client = new ImapClient();
        await client.ConnectAsync(settings["Host"], int.Parse(settings["Imap"], System.Globalization.CultureInfo.InvariantCulture), SecureSocketOptions.None);
        await client.AuthenticateAsync(settings["Username"], settings["Password"]);
        var root = client.GetFolder(client.PersonalNamespaces[0]);
        await root.CreateAsync(name, isMessageFolder: true);
        await client.DisconnectAsync(true);
    }

    private async Task<string> StartAsync(Action<TaskEngineBuilder>? more = null)
    {
        var settings = Settings(Variable);
        await WaitUntilReadyAsync(async () =>
        {
            using var client = new ImapClient();
            await client.ConnectAsync(settings["Host"], int.Parse(settings["Imap"], System.Globalization.CultureInfo.InvariantCulture), SecureSocketOptions.None);
            await client.AuthenticateAsync(settings["Username"], settings["Password"]);
        });
        Start(e =>
        {
            e.AddMailboxTasks().AddMailbox("inbox", _ => Options(settings));
            e.AddMessageTasks().AddEmailSender("smtp", settings["Address"], _ => new MailKitEmailSender(new MailServerOptions
            {
                Host = settings["Host"],
                Port = int.Parse(settings["Smtp"], System.Globalization.CultureInfo.InvariantCulture),
                Security = SecureSocketOptions.None,
                AllowUnencrypted = true,
                Username = settings["Username"],
                Password = settings["Password"],
            }));
            more?.Invoke(e);
        });
        return settings["Address"];
    }
}
