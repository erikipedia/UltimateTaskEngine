using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Renci.SshNet.Common;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="SftpListTask"/>.</summary>
/// <param name="Server">The name under which the application registered the server.</param>
/// <param name="Path">The folder, below the server's root folder.</param>
/// <param name="Pattern">Which names, with <c>*</c> and <c>?</c>, such as <c>*.csv</c>. Capital and small letters matter.</param>
public sealed record SftpListInput(string Server, string Path = ".", string Pattern = "*");

/// <summary>Lists a folder: one row per file or folder, with its name, path, size, time and whether it's a folder.</summary>
[TaskType("sftp.list")]
public sealed class SftpListTask(SftpServers servers) : ITask<SftpListInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(SftpListInput input, TaskContext context, CancellationToken cancellationToken)
    {
        using var connection = await servers.ConnectAsync(input.Server, cancellationToken);
        var rows = new List<IReadOnlyList<object?>>();
        await foreach (var file in Sftp.ListAsync(connection, input.Path, input.Pattern, cancellationToken))
        {
            rows.Add([file.Name, connection.Relative(file.FullName), file.IsDirectory ? null : file.Length, file.LastWriteTimeUtc, file.IsDirectory]);
        }

        context.Logger.LogInformation("Found {Count} entries in {Path} on {Server}", rows.Count, input.Path, input.Server);
        return new Table(Sftp.ListColumns, rows.OrderBy(r => (string)r[0]!, StringComparer.Ordinal));
    }
}

/// <summary>Input for <see cref="SftpReadTask"/>.</summary>
/// <param name="Server">The name under which the application registered the server.</param>
/// <param name="Path">The file, below the server's root folder.</param>
/// <param name="Encoding">How the text is stored, such as <c>utf-8</c> or <c>windows-1252</c>. A byte order mark in the file wins.</param>
public sealed record SftpReadInput(string Server, string Path, string Encoding = "utf-8");

/// <summary>Reads a text file. Bytes that aren't valid text are an error.</summary>
[TaskType("sftp.read")]
public sealed class SftpReadTask(SftpServers servers) : ITask<SftpReadInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(SftpReadInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var encoding = TextEncoding.Get(input.Encoding);
        using var connection = await servers.ConnectAsync(input.Server, cancellationToken);
        var text = await Sftp.ReadAsync(connection, connection.Resolve(input.Path), encoding, cancellationToken);
        context.Logger.LogInformation("Read {Path} from {Server}", input.Path, input.Server);
        return text;
    }
}

/// <summary>Input for <see cref="SftpReadFileTask"/>.</summary>
/// <param name="Server">The name under which the application registered the server.</param>
/// <param name="Path">The file, below the server's root folder.</param>
public sealed record SftpReadFileInput(string Server, string Path);

/// <summary>
/// Reads a file of any kind, such as a PDF or an image, for a step that takes a file: <c>email.send</c>,
/// <c>file.write</c> or <c>sftp.write</c>.
/// </summary>
[TaskType("sftp.read-file")]
public sealed class SftpReadFileTask(SftpServers servers) : ITask<SftpReadFileInput, FileContent>
{
    /// <inheritdoc/>
    public async Task<FileContent> ExecuteAsync(SftpReadFileInput input, TaskContext context, CancellationToken cancellationToken)
    {
        using var connection = await servers.ConnectAsync(input.Server, cancellationToken);
        var path = connection.Resolve(input.Path);
        using var stream = await Sftp.DownloadAsync(connection, path, cancellationToken);
        context.Logger.LogInformation("Read {Bytes} bytes from {Path} on {Server}", stream.Length, input.Path, input.Server);
        return new FileContent(SftpPaths.Name(path), stream.ToArray());
    }
}

/// <summary>Input for <see cref="SftpReadAllTask"/>.</summary>
/// <param name="Server">The name under which the application registered the server.</param>
/// <param name="Path">The folder, below the server's root folder.</param>
/// <param name="Pattern">Which files, such as <c>*.csv</c>.</param>
/// <param name="Encoding">How the texts are stored, such as <c>utf-8</c> or <c>windows-1252</c>. A byte order mark in a file wins.</param>
public sealed record SftpReadAllInput(string Server, string Path = ".", string Pattern = "*", string Encoding = "utf-8");

/// <summary>Reads every matching text file in a folder: one row per file, with its name, path and text.</summary>
[TaskType("sftp.read-all")]
public sealed class SftpReadAllTask(SftpServers servers) : ITask<SftpReadAllInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(SftpReadAllInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var encoding = TextEncoding.Get(input.Encoding);
        using var connection = await servers.ConnectAsync(input.Server, cancellationToken);
        var rows = new List<IReadOnlyList<object?>>();
        await foreach (var file in Sftp.ListAsync(connection, input.Path, input.Pattern, cancellationToken))
        {
            if (!file.IsDirectory)
            {
                rows.Add([file.Name, connection.Relative(file.FullName), await Sftp.ReadAsync(connection, file.FullName, encoding, cancellationToken)]);
            }
        }

        context.Logger.LogInformation("Read {Count} files in {Path} from {Server}", rows.Count, input.Path, input.Server);
        return new Table([new("Name"), new("Path"), new("Text")], rows.OrderBy(r => (string)r[0]!, StringComparer.Ordinal));
    }
}

/// <summary>Input for <see cref="SftpWriteTask"/>.</summary>
/// <param name="Server">The name under which the application registered the server.</param>
/// <param name="Path">
/// The file, below the server's root folder. With <paramref name="File"/>, a path that ends with <c>/</c> means into
/// that folder, under the file's own name.
/// </param>
/// <param name="Text">Text to write. Give this or <paramref name="File"/>.</param>
/// <param name="Overwrite">Whether to replace a file that's there. Otherwise that's an error.</param>
/// <param name="CreateFolders">Whether to create missing folders. Otherwise that's an error.</param>
/// <param name="File">A file that another step made, such as a PDF. Give this or <paramref name="Text"/>.</param>
/// <param name="Encoding">
/// How to store <paramref name="Text"/>, such as <c>utf-8</c>, <c>windows-1252</c> or <c>utf-8-bom</c>: UTF-8 with a byte
/// order mark, which Excel needs to show accented letters in a CSV file.
/// </param>
public sealed record SftpWriteInput(
    string Server,
    string Path,
    string? Text = null,
    bool Overwrite = false,
    bool CreateFolders = false,
    FileContent? File = null,
    string Encoding = "utf-8");

/// <summary>
/// Writes a text file or another step's file, and returns its size in bytes. It's uploaded under a temporary name first, so nobody ever sees
/// half a file, and a failed upload leaves nothing behind.
/// </summary>
[TaskType("sftp.write")]
public sealed class SftpWriteTask(SftpServers servers) : ITask<SftpWriteInput, long>
{
    /// <inheritdoc/>
    public async Task<long> ExecuteAsync(SftpWriteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var bytes = (input.Text, input.File) switch
        {
            ({ } text, null) => TextEncoding.GetBytes(text, TextEncoding.Get(input.Encoding)),
            (null, { } file) => file.Content,
            _ => throw new ArgumentException("Give either text or file."),
        };
        var target = input.File is { } named && input.Path.EndsWith('/') ? input.Path + named.FileName : input.Path;
        using var connection = await servers.ConnectAsync(input.Server, cancellationToken);
        var client = connection.Client;
        var path = connection.Resolve(target);
        var folder = SftpPaths.Folder(path);
        if (!input.Overwrite && await client.ExistsAsync(path, cancellationToken))
        {
            throw new IOException($"'{target}' is already there. Set overwrite to replace it.");
        }

        if (input.CreateFolders)
        {
            await Sftp.CreateFoldersAsync(connection, folder, cancellationToken);
        }

        var temporary = $"{folder}/.{SftpPaths.Name(path)}.{Guid.NewGuid():N}.part";
        try
        {
            using (var stream = new MemoryStream(bytes))
            {
                await client.UploadFileAsync(stream, temporary, cancellationToken);
            }

            await Sftp.RenameAsync(connection, temporary, path, input.Overwrite, cancellationToken);
        }
        catch
        {
            await Sftp.TryDeleteAsync(connection, temporary);
            throw;
        }

        context.Logger.LogInformation("Wrote {Bytes} bytes to {Path} on {Server}", bytes.Length, target, input.Server);
        return bytes.Length;
    }
}

/// <summary>Input for <see cref="SftpMoveTask"/>.</summary>
/// <param name="Server">The name under which the application registered the server.</param>
/// <param name="From">The file or folder, below the server's root folder.</param>
/// <param name="To">Where it goes. A path that ends with <c>/</c> means into that folder, keeping the name.</param>
/// <param name="Overwrite">Whether to replace a file that's there. Otherwise that's an error.</param>
public sealed record SftpMoveInput(string Server, string From, string To, bool Overwrite = false);

/// <summary>Moves or renames a file or folder, and returns its new path.</summary>
[TaskType("sftp.move")]
public sealed class SftpMoveTask(SftpServers servers) : ITask<SftpMoveInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(SftpMoveInput input, TaskContext context, CancellationToken cancellationToken)
    {
        using var connection = await servers.ConnectAsync(input.Server, cancellationToken);
        var from = connection.Resolve(input.From);
        var to = connection.Resolve(input.To.EndsWith('/') ? input.To + SftpPaths.Name(from) : input.To);
        if (!await connection.Client.ExistsAsync(from, cancellationToken))
        {
            throw new FileNotFoundException($"'{input.From}' isn't there.");
        }

        if (!input.Overwrite && await connection.Client.ExistsAsync(to, cancellationToken))
        {
            throw new IOException($"'{connection.Relative(to)}' is already there. Set overwrite to replace it.");
        }

        await Sftp.RenameAsync(connection, from, to, input.Overwrite, cancellationToken);
        context.Logger.LogInformation("Moved {From} to {To} on {Server}", input.From, connection.Relative(to), input.Server);
        return connection.Relative(to);
    }
}

/// <summary>Input for <see cref="SftpDeleteTask"/>.</summary>
/// <param name="Server">The name under which the application registered the server.</param>
/// <param name="Path">The file, below the server's root folder.</param>
/// <param name="MissingIsError">Whether a file that isn't there is an error. Otherwise the task returns false.</param>
public sealed record SftpDeleteInput(string Server, string Path, bool MissingIsError = true);

/// <summary>Deletes a file, and returns whether it was there. Folders aren't deleted.</summary>
[TaskType("sftp.delete")]
public sealed class SftpDeleteTask(SftpServers servers) : ITask<SftpDeleteInput, bool>
{
    /// <inheritdoc/>
    public async Task<bool> ExecuteAsync(SftpDeleteInput input, TaskContext context, CancellationToken cancellationToken)
    {
        using var connection = await servers.ConnectAsync(input.Server, cancellationToken);
        var path = connection.Resolve(input.Path);
        if (!await connection.Client.ExistsAsync(path, cancellationToken))
        {
            return input.MissingIsError ? throw new FileNotFoundException($"'{input.Path}' isn't there.") : false;
        }

        if ((await connection.Client.GetAttributesAsync(path, cancellationToken)).IsDirectory)
        {
            throw new IOException($"'{input.Path}' is a folder. Only files are deleted.");
        }

        await connection.Client.DeleteFileAsync(path, cancellationToken);
        context.Logger.LogInformation("Deleted {Path} on {Server}", input.Path, input.Server);
        return true;
    }
}

/// <summary>What the SFTP tasks share.</summary>
internal static class Sftp
{
    public static readonly Column[] ListColumns =
    [
        new("Name"), new("Path"), new("Size", ColumnType.Integer), new("Modified", ColumnType.DateTime), new("IsFolder", ColumnType.Boolean),
    ];

    public static async IAsyncEnumerable<Renci.SshNet.Sftp.ISftpFile> ListAsync(
        SftpConnection connection, string path, string pattern, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var match = SftpPaths.Pattern(pattern);
        await foreach (var file in connection.Client.ListDirectoryAsync(connection.Resolve(path), cancellationToken))
        {
            if (file.Name is not ("." or "..") && match.IsMatch(file.Name))
            {
                yield return file;
            }
        }
    }

    /// <summary>Downloads a file into memory, and returns it from its start.</summary>
    public static async Task<MemoryStream> DownloadAsync(SftpConnection connection, string path, CancellationToken cancellationToken)
    {
        var attributes = await connection.Client.GetAttributesAsync(path, cancellationToken);
        if (attributes.IsDirectory)
        {
            throw new IOException($"'{connection.Relative(path)}' is a folder.");
        }

        if (attributes.Size > connection.MaxFileBytes)
        {
            throw new InvalidDataException(
                $"'{connection.Relative(path)}' has {attributes.Size} bytes, more than the {connection.MaxFileBytes} allowed.");
        }

        var stream = new LimitedStream(connection.MaxFileBytes, connection.Relative(path));
        await connection.Client.DownloadFileAsync(path, stream, cancellationToken);
        stream.Position = 0;
        return stream;
    }

    public static async Task<string> ReadAsync(
        SftpConnection connection, string path, Encoding encoding, CancellationToken cancellationToken)
    {
        using var stream = await DownloadAsync(connection, path, cancellationToken);
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
        try
        {
            return await reader.ReadToEndAsync(cancellationToken);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException($"'{connection.Relative(path)}' isn't {encoding.WebName} text.", exception);
        }
    }

    public static async Task CreateFoldersAsync(SftpConnection connection, string folder, CancellationToken cancellationToken)
    {
        var path = "";
        foreach (var part in folder.Split('/'))
        {
            path = path.Length == 0 && folder.StartsWith('/') ? "/" + part : path.Length == 0 ? part : $"{path}/{part}";
            if (part.Length > 0 && part != "." && !await connection.Client.ExistsAsync(path, cancellationToken))
            {
                await connection.Client.CreateDirectoryAsync(path, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Renames. Replacing a file uses the server's atomic rename, so the old file stays whole until the new one takes
    /// its place; servers without it can't overwrite.
    /// </summary>
    public static async Task RenameAsync(SftpConnection connection, string from, string to, bool overwrite, CancellationToken cancellationToken)
    {
        if (overwrite)
        {
            await Task.Run(() => connection.Client.RenameFile(from, to, isPosix: true), cancellationToken);
        }
        else
        {
            await connection.Client.RenameFileAsync(from, to, cancellationToken);
        }
    }

    public static async Task TryDeleteAsync(SftpConnection connection, string path)
    {
        try
        {
            if (connection.Client.IsConnected)
            {
                await connection.Client.DeleteFileAsync(path, CancellationToken.None);
            }
        }
        catch (Exception exception) when (exception is SshException or IOException)
        {
            // It's only the temporary file, and it may not have been made at all.
        }
    }

    /// <summary>Stops a download that's bigger than the limit, even if the file grew after its size was read.</summary>
    private sealed class LimitedStream(long limit, string name) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Check(count);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }

        private void Check(int count)
        {
            if (Length + count > limit)
            {
                throw new InvalidDataException($"'{name}' has more than the {limit} bytes allowed.");
            }
        }
    }
}

/// <summary>Paths on the server. Pipelines can't leave the root folder.</summary>
internal static partial class SftpPaths
{
    public static string Root(string root)
    {
        var trimmed = root.Replace('\\', '/').TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    /// <summary>A path from a pipeline is always below the root, even if it starts with a slash.</summary>
    public static string Combine(string root, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Contains('\\') || path.Contains('\0'))
        {
            throw new ArgumentException($"'{path}' isn't a path for SFTP. Use / between folders.");
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToArray();
        if (parts.Contains(".."))
        {
            throw new ArgumentException($"'{path}' goes up with '..', which isn't allowed. Paths stay inside the server's root folder.");
        }

        return parts.Length == 0 ? root : root == "/" ? "/" + string.Join('/', parts) : $"{root}/{string.Join('/', parts)}";
    }

    public static string Relative(string root, string fullPath) =>
        root == "/" ? fullPath.TrimStart('/')
        : fullPath.StartsWith(root + "/", StringComparison.Ordinal) ? fullPath[(root.Length + 1)..]
        : fullPath;

    public static string Folder(string path) => path.LastIndexOf('/') switch
    {
        < 0 => ".",
        0 => "/",
        var i => path[..i],
    };

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];

    public static Regex Pattern(string pattern) =>
        new($"^{Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal)}$", RegexOptions.CultureInvariant);

    /// <summary>Compares fingerprints the way people copy them: with or without "SHA256:" and the padding.</summary>
    public static bool SameFingerprint(string received, string expected) =>
        Normalize(received) == Normalize(expected);

    private static string Normalize(string fingerprint) =>
        (fingerprint.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase) ? fingerprint[7..] : fingerprint).Trim().TrimEnd('=');
}
