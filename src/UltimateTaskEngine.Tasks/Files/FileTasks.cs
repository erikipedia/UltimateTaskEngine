using System.Text;

namespace UltimateTaskEngine.Tasks;

/// <summary>Input for <see cref="ReadTextTask"/>.</summary>
/// <param name="Path">The file.</param>
/// <param name="Encoding">How the text is stored, such as <c>utf-8</c> or <c>windows-1252</c>. A byte order mark in the file wins.</param>
public sealed record ReadTextInput(string Path, string Encoding = "utf-8");

/// <summary>Reads a text file. Bytes that aren't valid text are an error.</summary>
[TaskType("file.read-text")]
public sealed class ReadTextTask(FileFolders folders) : ITask<ReadTextInput, string>
{
    /// <inheritdoc/>
    public Task<string> ExecuteAsync(ReadTextInput input, TaskContext context, CancellationToken cancellationToken) =>
        File.ReadAllTextAsync(folders.Resolve(input.Path), TextEncoding.Get(input.Encoding), cancellationToken);
}

/// <summary>What to do if the file is already there.</summary>
public enum IfFileExists
{
    /// <summary>Fail and leave it alone.</summary>
    Fail,

    /// <summary>Replace it.</summary>
    Replace,

    /// <summary>Add to its end. Not safe to retry: if an attempt fails halfway, part of the text may be there already.</summary>
    Append,
}

/// <summary>Input for <see cref="WriteTextTask"/>.</summary>
/// <param name="Path">The file.</param>
/// <param name="Text">The text.</param>
/// <param name="IfExists">What to do if the file is already there.</param>
/// <param name="Encoding">
/// How to store the text, such as <c>utf-8</c>, <c>windows-1252</c> or <c>utf-8-bom</c>: UTF-8 with a byte order mark,
/// which Excel needs to show accented letters in a CSV file.
/// </param>
/// <param name="CreateFolders">Whether to create missing folders. Otherwise that's an error.</param>
public sealed record WriteTextInput(
    string Path, string Text, IfFileExists IfExists = IfFileExists.Fail, string Encoding = "utf-8", bool CreateFolders = false);

/// <summary>Writes a text file and returns its full path. Except when appending, nobody ever sees a half-written file.</summary>
[TaskType("file.write-text")]
public sealed class WriteTextTask(FileFolders folders) : ITask<WriteTextInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(WriteTextInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var encoding = TextEncoding.Get(input.Encoding);
        if (Path.EndsInDirectorySeparator(input.Path))
        {
            throw new ArgumentException($"'{input.Path}' is a folder. Text needs a file name.");
        }

        var path = folders.ResolveTarget(input.Path, "", input.CreateFolders);
        if (input.IfExists == IfFileExists.Append)
        {
            await File.AppendAllTextAsync(path, input.Text, encoding, cancellationToken);
            return path;
        }

        await WholeFile.WriteAsync(path, input.IfExists, t => File.WriteAllTextAsync(t, input.Text, encoding, cancellationToken));
        return path;
    }
}

/// <summary>Input for <see cref="WriteFileTask"/>.</summary>
/// <param name="Path">The file. If it ends with a slash, the file goes into that folder under its own name.</param>
/// <param name="File">The file, such as a PDF that another step made.</param>
/// <param name="IfExists">What to do if the file is already there. Appending isn't possible.</param>
/// <param name="CreateFolders">Whether to create missing folders. Otherwise that's an error.</param>
public sealed record WriteFileInput(string Path, FileContent File, IfFileExists IfExists = IfFileExists.Fail, bool CreateFolders = false);

/// <summary>Writes a file that another step made, and returns its full path. Nobody ever sees a half-written file.</summary>
[TaskType("file.write")]
public sealed class WriteFileTask(FileFolders folders) : ITask<WriteFileInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(WriteFileInput input, TaskContext context, CancellationToken cancellationToken)
    {
        // The name that the setting has in a pipeline.
        // ReSharper disable once NotResolvedInText
        ArgumentNullException.ThrowIfNull(input.File, "file");
        if (input.IfExists is not (IfFileExists.Fail or IfFileExists.Replace))
        {
            throw new ArgumentException($"A file can't be written with {input.IfExists}; use Fail or Replace.");
        }

        var path = folders.ResolveTarget(input.Path, input.File.FileName, input.CreateFolders);
        await WholeFile.WriteAsync(path, input.IfExists, t => File.WriteAllBytesAsync(t, input.File.Content, cancellationToken));
        return path;
    }
}

/// <summary>Writes files so that nobody ever sees half of one.</summary>
internal static class WholeFile
{
    /// <summary>Copies a file with its time.</summary>
    public static Task CopyAsync(string from, string to, bool overwrite, CancellationToken cancellationToken) =>
        WriteAsync(to, overwrite ? IfFileExists.Replace : IfFileExists.Fail, async temporary =>
        {
            await using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                // Fails before copying, not after.
                if (!overwrite && File.Exists(to))
                {
                    throw new IOException($"'{to}' is already there. Set overwrite to replace it.");
                }

                await source.CopyToAsync(copy, cancellationToken);
            }

            File.SetLastWriteTimeUtc(temporary, File.GetLastWriteTimeUtc(from));
        });

    public static async Task WriteAsync(string path, IfFileExists ifExists, Func<string, Task> write)
    {
        if (!Enum.IsDefined(ifExists))
        {
            throw new ArgumentException($"Unknown choice {ifExists} for an existing file.");
        }

        // Written next to the target, because a move within a folder happens all at once.
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await write(temporary);
            File.Move(temporary, path, overwrite: ifExists == IfFileExists.Replace);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

/// <summary>Finds encodings that report problems instead of quietly replacing characters.</summary>
internal static class TextEncoding
{
    /// <exception cref="ArgumentException">There is no encoding with that name.</exception>
    public static Encoding Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        }

        if (name.Equals("utf-8-bom", StringComparison.OrdinalIgnoreCase))
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        }

        // Windows' own encodings aren't available by default. Asked directly, so nothing changes for the application.
        return CodePagesEncodingProvider.Instance.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
            ?? Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    /// <summary>Turns text into the bytes of a file, with a byte order mark if the encoding has one.</summary>
    public static byte[] GetBytes(string text, Encoding encoding) => [.. encoding.Preamble, .. encoding.GetBytes(text)];
}
