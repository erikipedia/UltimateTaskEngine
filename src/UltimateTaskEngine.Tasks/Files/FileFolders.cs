namespace UltimateTaskEngine.Tasks;

/// <summary>Where the file tasks may read and write.</summary>
public sealed class FileTaskOptions
{
    /// <summary>
    /// The folders that pipelines may use, with everything below them. They can be on this computer or the network,
    /// such as <c>\\server\share\orders</c>. A relative one belongs to the current folder at the time of registering.
    /// </summary>
    public IList<string> Folders { get; } = [];

    /// <summary>
    /// Lets pipelines use every file that the application can, instead of <see cref="Folders"/>. Only for pipeline
    /// definitions that you trust.
    /// </summary>
    public bool AllowAnyFolder { get; set; }
}

/// <summary>The folders that the application allows, and what the file tasks do with paths.</summary>
public sealed class FileFolders
{
    private const int MostLinks = 40;
    private static readonly StringComparison Comparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // Null if any folder is allowed.
    private readonly string[]? _allowed;

    internal FileFolders(FileTaskOptions options)
    {
        if (options.AllowAnyFolder == options.Folders.Count > 0)
        {
            throw new ArgumentException(options.AllowAnyFolder
                ? "The file tasks have both folders and AllowAnyFolder. Choose one."
                : "Say which folders the file tasks may use, such as AddFileTasks(\"data\"), or set AllowAnyFolder.");
        }

        _allowed = options.AllowAnyFolder ? null : [.. options.Folders.Select(Allowed)];

        static string Allowed(string folder)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(folder);
            return IsDevice(folder)
                ? throw new ArgumentException($"'{folder}' can't be allowed. Write the folder without \\\\?\\ or \\\\.\\.")
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }
    }

    /// <summary>Returns the full path, if the tasks may use it.</summary>
    /// <exception cref="UnauthorizedAccessException">It's outside the allowed folders, or a link leads outside.</exception>
    internal string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (_allowed is null)
        {
            return full;
        }

        // Links are followed first, so that one inside an allowed folder doesn't open up another place.
        return !IsDevice(full) && FollowLinks(full, 0) is var real && _allowed.Any(folder => IsInside(real, FollowLinks(folder, 0)))
            ? full
            : throw new UnauthorizedAccessException(
                $"'{path}' is outside the folders that the file tasks may use: {string.Join(", ", _allowed.Select(f => $"'{f}'"))}.");
    }

    /// <summary>Resolves where a file goes. A path that ends with a slash means into that folder, under the file's own name.</summary>
    internal string ResolveTarget(string path, string name, bool createFolders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Resolve(Path.EndsInDirectorySeparator(path) ? path + name : path);
        if (createFolders && Path.GetDirectoryName(full) is { } folder)
        {
            Directory.CreateDirectory(folder);
        }

        return full;
    }

    /// <summary>Whether it's an allowed folder itself, which must stay where it is.</summary>
    internal bool IsAllowedFolder(string fullPath) =>
        _allowed?.Any(folder => folder.Equals(Path.TrimEndingDirectorySeparator(fullPath), Comparison)) ?? false;

    private static bool IsDevice(string path) =>
        OperatingSystem.IsWindows() && path.Replace('/', '\\') is var windows
        && (windows.StartsWith(@"\\?\", StringComparison.Ordinal) || windows.StartsWith(@"\\.\", StringComparison.Ordinal));

    private static bool IsInside(string path, string folder) =>
        path.Equals(folder, Comparison)
        || path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, Comparison);

    /// <summary>Follows every link in a path. The parts that don't exist yet stay as they are.</summary>
    private static string FollowLinks(string fullPath, int depth)
    {
        if (depth > MostLinks)
        {
            throw new IOException($"'{fullPath}' has too many links.");
        }

        var current = Path.GetPathRoot(fullPath)!;
        foreach (var part in fullPath[current.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            FileSystemInfo entry = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            current = entry.LinkTarget is { } target ? FollowLinks(Path.GetFullPath(target, current), depth + 1) : next;
        }

        return Path.TrimEndingDirectorySeparator(current);
    }
}
