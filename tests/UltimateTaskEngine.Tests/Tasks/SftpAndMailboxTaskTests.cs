using System.Text;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>What can be checked without an SFTP or mail server. The rest is in UltimateTaskEngine.ServerTests.</summary>
public sealed class SftpAndMailboxTaskTests
{
    [Fact]
    public void Paths_stay_inside_the_root_folder()
    {
        Assert.Equal("/data/in/a.csv", SftpPaths.Combine("/data", "in/a.csv"));
        Assert.Equal("/data/in/a.csv", SftpPaths.Combine("/data", "/in//./a.csv"));
        Assert.Equal("/data", SftpPaths.Combine("/data", "."));
        Assert.Equal("/in", SftpPaths.Combine("/", "in"));
        Assert.Equal("./in", SftpPaths.Combine(".", "in"));
        Assert.Equal("/data", SftpPaths.Root("/data/"));
        Assert.Equal("/", SftpPaths.Root("/"));
        Assert.Contains("'..'", Assert.Throws<ArgumentException>(() => SftpPaths.Combine("/data", "in/../../etc/passwd")).Message);
        Assert.Throws<ArgumentException>(() => SftpPaths.Combine("/data", ".."));
        Assert.Throws<ArgumentException>(() => SftpPaths.Combine("/data", @"in\a.csv"));
        Assert.Equal("in/a.csv", SftpPaths.Relative("/data", "/data/in/a.csv"));
        Assert.Equal("in/a.csv", SftpPaths.Relative("/", "/in/a.csv"));
        Assert.Equal("/data", SftpPaths.Folder("/data/a.csv"));
        Assert.Equal("a.csv", SftpPaths.Name("/data/a.csv"));
    }

    [Fact]
    public void Patterns_match_whole_names()
    {
        var csv = SftpPaths.Pattern("*.csv");

        Assert.Matches(csv, "orders.csv");
        Assert.DoesNotMatch(csv, "orders.csv.bak");
        Assert.DoesNotMatch(csv, "orders.CSV");
        Assert.Matches(SftpPaths.Pattern("a+b?.txt"), "a+b1.txt");
        Assert.DoesNotMatch(SftpPaths.Pattern("a+b?.txt"), "aab1.txt");
    }

    [Fact]
    public void Fingerprints_compare_the_way_people_copy_them()
    {
        Assert.True(SftpPaths.SameFingerprint("abcDEF123", "SHA256:abcDEF123"));
        Assert.True(SftpPaths.SameFingerprint("abcDEF123", " abcDEF123= "));
        Assert.False(SftpPaths.SameFingerprint("abcDEF123", "SHA256:abcdef123"));
        Assert.False(SftpPaths.SameFingerprint("abcDEF123", "abcDEF12"));
    }

    [Fact]
    public async Task Unsafe_settings_are_refused_before_connecting()
    {
        // Nothing listens on port 1, so a task that got as far as the server would fail differently.
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddUltimateTaskEngine(engine => engine
                .AddSftpTasks()
                .AddSftpServer("unknown key", _ => new SftpServerOptions { Host = "127.0.0.1", Port = 1, Username = "u", Password = "p" })
                .AddSftpServer("no login", _ => new SftpServerOptions { Host = "127.0.0.1", Port = 1, Username = "u", AcceptAnyHostKey = true })
                .AddMailboxTasks()
                .AddMailbox("plain", _ => new MailboxOptions { Host = "127.0.0.1", Port = 1, Security = MailKit.Security.SecureSocketOptions.None }))
            .BuildServiceProvider();
        var engine = provider.GetRequiredService<TaskEngine>();
        engine.Start();
        var messages = TaskRunner.NewTable("Id", ["1.1"]);

        async Task<string> Error(string type, object input) =>
            (await engine.Submit(type, input).Completion.WaitAsync(TimeSpan.FromSeconds(30))).Error!.Message;

        Assert.Contains("no SFTP server 'other'", await Error("sftp.list", new SftpListInput("other")));
        Assert.Contains("no host key fingerprint", await Error("sftp.list", new SftpListInput("unknown key")));
        Assert.Contains("neither a password nor a private key", await Error("sftp.read", new SftpReadInput("no login", "a.txt")));
        Assert.Contains("neither a password nor a private key", await Error("sftp.read-file", new SftpReadFileInput("no login", "a.pdf")));
        Assert.Contains("either text or file", await Error("sftp.write", new SftpWriteInput("no login", "a.txt")));
        Assert.Contains("either text or file", await Error("sftp.write", new SftpWriteInput("no login", "a.txt", "x", File: new FileContent("a.txt", []))));
        Assert.Contains("'nope'", await Error("sftp.read", new SftpReadInput("no login", "a.txt", "nope")));
        Assert.Contains("'nope'", await Error("sftp.read-all", new SftpReadAllInput("no login", Encoding: "nope")));
        Assert.Contains("'nope'", await Error("sftp.write", new SftpWriteInput("no login", "a.txt", "x", Encoding: "nope")));
        Assert.Contains("no mailbox 'other'", await Error("mailbox.find", new MailboxFindInput("other")));
        Assert.Contains("unencrypted", await Error("mailbox.find", new MailboxFindInput("plain")));
        Assert.Contains("nothing to do", await Error("mailbox.mark", new MailboxMarkInput("plain", messages, Read: null)));
        Assert.Contains("more than 0", await Error("mailbox.find", new MailboxFindInput("plain", Newest: 0)));
    }

    [Fact]
    public void Names_are_checked_when_registering()
    {
        new ServiceCollection().AddUltimateTaskEngine(engine =>
        {
            engine.AddSftpServer("files", _ => null!).AddMailbox("inbox", _ => null!);
            Assert.Throws<ArgumentException>(() => engine.AddSftpServer("FILES", _ => null!));
            Assert.Throws<ArgumentException>(() => engine.AddMailbox("Inbox", _ => null!));
            Assert.Throws<ArgumentException>(() => engine.AddSftpServer(" ", _ => null!));
        });
    }

    [Fact]
    public void Message_ids_only_work_in_the_folder_they_came_from()
    {
        var ids = Mail.Ids(77, TaskRunner.NewTable("Id From", ["77.5", "a"], ["77.12", "b"])).ToList();

        Assert.Equal([5u, 12u], ids.Select(i => i.Id.Id));
        Assert.Equal("77.12", ids[1].Text);
        Assert.Contains("rebuilt", Assert.Throws<InvalidDataException>(() => Mail.Ids(78, TaskRunner.NewTable("Id", ["77.5"])).ToList()).Message);
        foreach (var bad in new[] { "5", "77.x", "77.0", "77.5.1", "-1.5" })
        {
            Assert.Throws<InvalidDataException>(() => Mail.Ids(77, TaskRunner.NewTable("Id", [bad])).ToList());
        }

        Assert.Throws<InvalidDataException>(() => Mail.Ids(77, TaskRunner.NewTable("Id", [(object?)null])).ToList());
    }

    [Fact]
    public void Only_text_attachments_are_read()
    {
        var csv = new MimePart("text", "csv") { FileName = "a.csv", Content = Content("id,name\n1,Grüße"u8) };
        csv.ContentType.Charset = "utf-8";
        var json = new MimePart("application", "json") { FileName = "a.json", Content = Content("{\"a\":1}"u8) };
        var picture = new MimePart("image", "png") { FileName = "a.png", Content = Content([137, 80, 78, 71]) };
        var broken = new MimePart("application", "octet-stream") { FileName = "a.dat", Content = Content([0xC3, 0x28]) };

        Assert.Equal("id,name\n1,Grüße", Mail.Text(csv));
        Assert.Equal("id,name\n1,Grüße", Mail.Text(new MimePart("text", "csv") { Content = Content([0xEF, 0xBB, 0xBF, .. "id,name\n1,Grüße"u8]) }));
        Assert.Equal("{\"a\":1}", Mail.Text(json));
        Assert.Contains("image/png, not text", Assert.Throws<InvalidDataException>(() => Mail.Text(picture)).Message);
        Assert.Contains("isn't utf-8", Assert.Throws<InvalidDataException>(() => Mail.Text(broken)).Message);
        Assert.Equal("a.csv", Mail.FileName(csv));

        static MimeContent Content(ReadOnlySpan<byte> bytes) => new(new MemoryStream(bytes.ToArray()));
    }

    [Fact]
    public void Text_attachments_use_their_character_set()
    {
        var latin = new TextPart("plain") { FileName = "a.txt" };
        latin.SetText(Encoding.Latin1, "Grüße");

        Assert.Equal("Grüße", Mail.Text(latin));
    }
}
