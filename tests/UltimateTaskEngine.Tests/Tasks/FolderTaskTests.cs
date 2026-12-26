using System.Diagnostics;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>The file tasks, limited to one folder. Next to it is another folder that they must not reach.</summary>
public sealed class FolderTaskTests : IAsyncLifetime
{
    private readonly string _base = Directory.CreateTempSubdirectory("ute-folders-").FullName;
    private readonly string _in;
    private readonly string _outside;
    private readonly EngineFixture _fixture;

    public FolderTaskTests()
    {
        _in = Directory.CreateDirectory(Path.Combine(_base, "in")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_base, "in-other")).FullName;
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "secret");
        _fixture = new(engine => engine.AddFileTasks(_in));
    }

    public Task InitializeAsync()
    {
        _fixture.Engine.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        var link = At("link");
        if (Directory.Exists(link))
        {
            // Only the link, not what it leads to.
            Directory.Delete(link);
        }

        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task A_folder_is_listed_with_sizes_and_times()
    {
        await File.WriteAllTextAsync(At("b.csv"), "12345");
        await File.WriteAllTextAsync(At("A.CSV"), "");
        await File.WriteAllTextAsync(At("c.txt"), "x");
        Directory.CreateDirectory(At("sub.csv"));
        File.SetLastWriteTimeUtc(At("b.csv"), new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc));

        var table = await Run<Table>("file.list", new FileListInput(_in, "*.csv"));

        Assert.Equal(["Name", "Path", "Size", "Modified", "IsFolder"], table.Columns.Select(c => c.Name));
        Assert.Equal(["A.CSV", "b.csv", "sub.csv"], table.Rows.Select(r => r[0]));
        Assert.Equal([At("b.csv"), 5L, new DateTime(2026, 3, 1, 12, 0, 0), false], table.Rows[1].Skip(1));
        Assert.Equal([null, true], [table.Rows[2][2], table.Rows[2][4]]);
        Assert.Equal(4, (await Run<Table>("file.list", new FileListInput(_in))).Rows.Count);
        Assert.Empty((await Run<Table>("file.list", new FileListInput(_in, "../in-other/*"))).Rows);
        Assert.IsType<DirectoryNotFoundException>(await RunToError("file.list", new FileListInput(At("missing"))));
    }

    [Fact]
    public async Task Any_kind_of_file_is_read_and_written_with_its_folders()
    {
        byte[] content = [37, 80, 68, 70, 0, 255, 13, 10];
        await File.WriteAllBytesAsync(At("r.pdf"), content);

        var file = await Run<FileContent>("file.read", new ReadFileInput(At("r.pdf")));
        Assert.Equal(("r.pdf", "application/pdf"), (file.FileName, file.ContentType));
        Assert.Equal(content, file.Content);

        var target = At("new/deep") + "/";
        Assert.IsType<DirectoryNotFoundException>(await RunToError("file.write", new WriteFileInput(target, file)));
        var written = await Run<string>("file.write", new WriteFileInput(target, file, CreateFolders: true));
        Assert.Equal(At("new", "deep", "r.pdf"), written);
        Assert.Equal(content, await File.ReadAllBytesAsync(written));

        await Run<string>("file.write-text", new WriteTextInput(At("text", "a.txt"), "a", CreateFolders: true));
        Assert.Equal("a", await File.ReadAllTextAsync(At("text", "a.txt")));
        Assert.Contains("is a folder", (await RunToError("file.write-text", new WriteTextInput(At("text") + "/", "a"))).Message);
    }

    [Fact]
    public async Task Copies_keep_their_time_and_replace_only_when_asked()
    {
        await File.WriteAllTextAsync(At("a.txt"), "one");
        File.SetLastWriteTimeUtc(At("a.txt"), new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc));

        Assert.Equal(At("done", "a.txt"), await Run<string>("file.copy", new FileCopyInput(At("a.txt"), At("done") + "/", CreateFolders: true)));
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 6), File.GetLastWriteTimeUtc(At("done", "a.txt")));

        await File.WriteAllTextAsync(At("a.txt"), "two");
        Assert.Contains("already there", (await RunToError("file.copy", new FileCopyInput(At("a.txt"), At("done", "a.txt")))).Message);
        Assert.Equal("one", await File.ReadAllTextAsync(At("done", "a.txt")));
        await Run<string>("file.copy", new FileCopyInput(At("a.txt"), At("done", "a.txt"), Overwrite: true));
        Assert.Equal("two", await File.ReadAllTextAsync(At("done", "a.txt")));
        Assert.Equal("two", await File.ReadAllTextAsync(At("a.txt")));
        Assert.Single(Directory.GetFiles(At("done")));

        Assert.Contains("is a folder", (await RunToError("file.copy", new FileCopyInput(At("done"), At("x")))).Message);
        Assert.IsType<FileNotFoundException>(await RunToError("file.copy", new FileCopyInput(At("no.txt"), At("x"))));
    }

    [Fact]
    public async Task Files_and_folders_move()
    {
        await File.WriteAllTextAsync(At("a.txt"), "a");
        await File.WriteAllTextAsync(At("b.txt"), "b");
        Directory.CreateDirectory(At("done"));

        Assert.Equal(At("done", "a.txt"), await Run<string>("file.move", new FileMoveInput(At("a.txt"), At("done") + "/")));
        Assert.False(File.Exists(At("a.txt")));
        Assert.IsAssignableFrom<IOException>(await RunToError("file.move", new FileMoveInput(At("b.txt"), At("done", "a.txt"))));
        Assert.Equal("b", await File.ReadAllTextAsync(At("b.txt")));
        await Run<string>("file.move", new FileMoveInput(At("b.txt"), At("done", "a.txt"), Overwrite: true));
        Assert.Equal("b", await File.ReadAllTextAsync(At("done", "a.txt")));

        Assert.Equal(At("old", "done"), await Run<string>("file.move", new FileMoveInput(At("done") + "/", At("old") + "/", CreateFolders: true)));
        Assert.True(File.Exists(At("old", "done", "a.txt")));
        Assert.Contains("can't be moved", (await RunToError("file.move", new FileMoveInput(_in, At("old", "x")))).Message);
        Assert.IsType<FileNotFoundException>(await RunToError("file.move", new FileMoveInput(At("no"), At("x"))));
    }

    [Fact]
    public async Task A_file_moves_to_another_drive()
    {
        // The tests' own folder is on another drive than the temporary one on some computers. Elsewhere it's a plain move.
        var other = Path.Combine(AppContext.BaseDirectory, $"move-{Guid.NewGuid():N}");
        await using var fixture = new EngineFixture(engine => engine.AddFileTasks(_in, other));
        fixture.Engine.Start();
        await File.WriteAllTextAsync(At("a.txt"), "a");
        try
        {
            var moved = await fixture.RunAsync("file.move", new FileMoveInput(At("a.txt"), other + "/", CreateFolders: true));

            Assert.Equal(Path.Combine(other, "a.txt"), moved.GetOutput<string>());
            Assert.Equal("a", await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(other))));
            Assert.False(File.Exists(At("a.txt")));
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_takes_files_only()
    {
        await File.WriteAllTextAsync(At("a.txt"), "a");

        Assert.True(await Run<bool>("file.delete", new FileDeleteInput(At("a.txt"))));
        Assert.False(File.Exists(At("a.txt")));
        Assert.False(await Run<bool>("file.delete", new FileDeleteInput(At("a.txt"), MissingIsError: false)));
        Assert.IsType<FileNotFoundException>(await RunToError("file.delete", new FileDeleteInput(At("a.txt"))));
        Assert.Contains("is a folder", (await RunToError("file.delete", new FileDeleteInput(_in))).Message);
    }

    [Fact]
    public async Task No_task_leaves_the_allowed_folder()
    {
        var secret = Path.Combine(_outside, "secret.txt");
        var up = Path.Combine(_in, "..", "in-other", "secret.txt");
        var file = new FileContent("secret.txt", [1]);
        await File.WriteAllTextAsync(At("a.txt"), "a");
        (string Task, object Input)[] attempts =
        [
            ("file.list", new FileListInput(_outside)),
            ("file.list", new FileListInput(_base)),
            ("file.read", new ReadFileInput(secret)),
            ("file.read", new ReadFileInput(up)),
            ("file.read-text", new ReadTextInput(up)),
            ("file.write", new WriteFileInput(_outside + "/", file, IfFileExists.Replace)),
            ("file.write-text", new WriteTextInput(secret, "x", IfFileExists.Append)),
            ("file.write-text", new WriteTextInput(Path.Combine(_outside, "new", "x.txt"), "x", CreateFolders: true)),
            ("file.copy", new FileCopyInput(secret, At("b.txt"))),
            ("file.copy", new FileCopyInput(At("a.txt"), secret, Overwrite: true)),
            ("file.move", new FileMoveInput(secret, At("b.txt"))),
            ("file.move", new FileMoveInput(At("a.txt"), secret, Overwrite: true)),
            ("file.delete", new FileDeleteInput(secret)),
        ];

        foreach (var (task, input) in attempts)
        {
            Assert.Contains("outside the folders", Assert.IsType<UnauthorizedAccessException>(await RunToError(task, input)).Message);
        }

        Assert.Equal("secret", await File.ReadAllTextAsync(secret));
        Assert.Single(Directory.GetFileSystemEntries(_outside));
        Assert.Equal(At("a.txt"), Assert.Single(Directory.GetFileSystemEntries(_in)));
    }

    [Fact]
    public async Task A_link_does_not_lead_outside()
    {
        if (OperatingSystem.IsWindows())
        {
            // Unlike other links, a junction needs no special rights.
            using var made = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", At("link"), _outside]) { RedirectStandardOutput = true })!;
            await made.WaitForExitAsync();
        }
        else
        {
            Directory.CreateSymbolicLink(At("link"), _outside);
        }

        Assert.True(File.Exists(At("link", "secret.txt")));
        Assert.IsType<UnauthorizedAccessException>(await RunToError("file.read", new ReadFileInput(At("link", "secret.txt"))));
        Assert.IsType<UnauthorizedAccessException>(await RunToError("file.write-text", new WriteTextInput(At("link", "new", "x.txt"), "x", CreateFolders: true)));
        Assert.Contains("link", (await Run<Table>("file.list", new FileListInput(_in))).Rows.Select(r => r[0]));

        // An allowed folder may itself be a link.
        await using var fixture = new EngineFixture(engine => engine.AddFileTasks(At("link")));
        fixture.Engine.Start();
        Assert.Equal("secret", (await fixture.RunAsync("file.read-text", new ReadTextInput(At("link", "secret.txt")))).GetOutput<string>());
    }

    [Fact]
    public void The_folders_must_be_chosen()
    {
        Assert.Contains("Say which folders", Assert.Throws<ArgumentException>(() => new FileFolders(new FileTaskOptions())).Message);
        Assert.Contains("Choose one", Assert.Throws<ArgumentException>(() => new FileFolders(new FileTaskOptions { AllowAnyFolder = true, Folders = { "data" } })).Message);
        Assert.Throws<ArgumentException>(() => new FileFolders(new FileTaskOptions { Folders = { " " } }));
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("can't be allowed", Assert.Throws<ArgumentException>(() => new FileFolders(new FileTaskOptions { Folders = { @"\\?\C:\data" } })).Message);
            var folders = new FileFolders(new FileTaskOptions { Folders = { @"C:\data", @"\\server\share\in" } });
            Assert.Equal(@"C:\DATA\a.txt", folders.Resolve(@"C:\DATA\a.txt"));
            Assert.Throws<UnauthorizedAccessException>(() => folders.Resolve(@"\\?\C:\data\..\x"));
            Assert.Throws<UnauthorizedAccessException>(() => folders.Resolve(@"C:\database\x"));
        }

        var root = new FileFolders(new FileTaskOptions { Folders = { Path.GetPathRoot(_base)! } });
        Assert.Equal(_base, root.Resolve(_base));
    }

    private string At(params string[] parts) => Path.GetFullPath(Path.Combine([_in, .. parts]));

    private async Task<T> Run<T>(string task, object input) => (await _fixture.RunAsync(task, input)).GetOutput<T>();

    private async Task<Exception> RunToError(string task, object input)
    {
        var result = await _fixture.RunAsync(task, input);
        Assert.Equal(TaskRunState.Failed, result.State);
        return result.Error!;
    }
}
