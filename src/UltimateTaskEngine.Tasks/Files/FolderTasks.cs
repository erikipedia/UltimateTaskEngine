using System.IO.Enumeration;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="FileListTask"/>.</summary>
/// <param name="Path">The folder.</param>
/// <param name="Pattern">Which names, with <c>*</c> and <c>?</c>, such as <c>*.csv</c>. Capital and small letters don't matter.</param>
public sealed record FileListInput(string Path, string Pattern = "*");

/// <summary>
/// Lists a folder: one row per file or folder, with its name, full path, size, time (UTC) and whether it's a folder.
/// Folders inside it aren't searched.
/// </summary>
[TaskType("file.list")]
public sealed class FileListTask(FileFolders folders) : ITask<FileListInput, Table>
{
    private static readonly Column[] Columns =
    [
        new("Name"), new("Path"), new("Size", ColumnType.Integer), new("Modified", ColumnType.DateTime), new("IsFolder", ColumnType.Boolean),
    ];

    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(FileListInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var folder = folders.Resolve(input.Path);
        var rows = new List<IReadOnlyList<object?>>();

        // The pattern is only compared with names. .NET would also take one such as ..\* and leave the folder.
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos(
            "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FileSystemName.MatchesSimpleExpression(input.Pattern, entry.Name))
            {
                rows.Add([entry.Name, entry.FullName, entry is FileInfo { Exists: true } file ? file.Length : null, entry.LastWriteTimeUtc, entry is DirectoryInfo]);
            }
        }

        context.Logger.LogInformation("Found {Count} entries in {Path}", rows.Count, folder);
        return Task.FromResult(new Table(Columns, rows.OrderBy(r => (string)r[0]!, StringComparer.Ordinal)));
    }
}

/// <summary>Input for <see cref="ReadFileTask"/>.</summary>
/// <param name="Path">The file.</param>
public sealed record ReadFileInput(string Path);

/// <summary>
/// Reads a file of any kind, such as a PDF or an image, for a step that takes a file: <c>email.send</c>,
/// <c>sftp.write</c> or <c>file.write</c>. For text to work with, use <c>file.read-text</c>.
/// </summary>
[TaskType("file.read")]
public sealed class ReadFileTask(FileFolders folders) : ITask<ReadFileInput, FileContent>
{
    /// <inheritdoc/>
    public async Task<FileContent> ExecuteAsync(ReadFileInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var path = folders.Resolve(input.Path);
        var content = await File.ReadAllBytesAsync(path, cancellationToken);
        context.Logger.LogInformation("Read {Bytes} bytes from {Path}", content.Length, path);
        return new FileContent(Path.GetFileName(path), content);
    }
}

/// <summary>Input for <see cref="FileCopyTask"/>.</summary>
/// <param name="From">The file.</param>
/// <param name="To">Where the copy goes. A path that ends with a slash means into that folder, keeping the name.</param>
/// <param name="Overwrite">Whether to replace a file that's there. Otherwise that's an error.</param>
/// <param name="CreateFolders">Whether to create missing folders. Otherwise that's an error.</param>
public sealed record FileCopyInput(string From, string To, bool Overwrite = false, bool CreateFolders = false);

/// <summary>Copies a file, and returns the copy's full path. Nobody ever sees a half-written copy. Folders aren't copied.</summary>
[TaskType("file.copy")]
public sealed class FileCopyTask(FileFolders folders) : ITask<FileCopyInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(FileCopyInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var from = folders.Resolve(input.From);
        if (!File.Exists(from))
        {
            throw Directory.Exists(from) ? new IOException($"'{input.From}' is a folder. Only files are copied.") : new FileNotFoundException($"'{input.From}' isn't there.");
        }

        var to = folders.ResolveTarget(input.To, Path.GetFileName(from), input.CreateFolders);
        await WholeFile.CopyAsync(from, to, input.Overwrite, cancellationToken);
        context.Logger.LogInformation("Copied {From} to {To}", from, to);
        return to;
    }
}

/// <summary>Input for <see cref="FileMoveTask"/>.</summary>
/// <param name="From">The file or folder.</param>
/// <param name="To">Where it goes. A path that ends with a slash means into that folder, keeping the name.</param>
/// <param name="Overwrite">Whether to replace a file that's there. Otherwise that's an error. Folders are never replaced.</param>
/// <param name="CreateFolders">Whether to create missing folders. Otherwise that's an error.</param>
public sealed record FileMoveInput(string From, string To, bool Overwrite = false, bool CreateFolders = false);

/// <summary>
/// Moves or renames a file or folder, and returns its new full path. A file can go to another drive; it's copied whole
/// before the old one is deleted. A folder can't.
/// </summary>
[TaskType("file.move")]
public sealed class FileMoveTask(FileFolders folders) : ITask<FileMoveInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(FileMoveInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var from = Path.TrimEndingDirectorySeparator(folders.Resolve(input.From));
        var isFolder = Directory.Exists(from);
        if (!isFolder && !File.Exists(from))
        {
            throw new FileNotFoundException($"'{input.From}' isn't there.");
        }

        if (folders.IsAllowedFolder(from))
        {
            throw new IOException($"'{input.From}' is one of the folders that the file tasks work in, so it can't be moved.");
        }

        var to = folders.ResolveTarget(input.To, Path.GetFileName(from), input.CreateFolders);
        if (isFolder)
        {
            Directory.Move(from, to);
        }
        else if (Volume(from) == Volume(to))
        {
            File.Move(from, to, input.Overwrite);
        }
        else
        {
            await WholeFile.CopyAsync(from, to, input.Overwrite, cancellationToken);
            File.Delete(from);
        }

        context.Logger.LogInformation("Moved {From} to {To}", from, to);
        return to;
    }

    /// <summary>The drive or mounted file system that a path is on. Moving within one happens all at once.</summary>
    private static string Volume(string path) => OperatingSystem.IsWindows()
        ? Path.GetPathRoot(path)!.ToUpperInvariant()
        : DriveInfo.GetDrives().Select(d => d.Name).Where(d => (path + "/").StartsWith(d.TrimEnd('/') + "/", StringComparison.Ordinal)).MaxBy(d => d.Length) ?? "/";
}

/// <summary>Input for <see cref="FileDeleteTask"/>.</summary>
/// <param name="Path">The file.</param>
/// <param name="MissingIsError">Whether a file that isn't there is an error. Otherwise the task returns false.</param>
public sealed record FileDeleteInput(string Path, bool MissingIsError = true);

/// <summary>Deletes a file for good, and returns whether it was there. Folders aren't deleted.</summary>
[TaskType("file.delete")]
public sealed class FileDeleteTask(FileFolders folders) : ITask<FileDeleteInput, bool>
{
    /// <inheritdoc/>
    public Task<bool> ExecuteAsync(FileDeleteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var path = folders.Resolve(input.Path);
        if (Directory.Exists(path))
        {
            throw new IOException($"'{input.Path}' is a folder. Only files are deleted.");
        }

        if (!File.Exists(path))
        {
            return input.MissingIsError ? throw new FileNotFoundException($"'{input.Path}' isn't there.") : Task.FromResult(false);
        }

        File.Delete(path);
        context.Logger.LogInformation("Deleted {Path}", path);
        return Task.FromResult(true);
    }
}
