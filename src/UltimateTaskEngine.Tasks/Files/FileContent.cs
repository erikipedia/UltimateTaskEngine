namespace UltimateTaskEngine.Tasks;

/// <summary>
/// A file that a task made, such as a PDF, on its way to another step: <c>file.write</c>, <c>email.send</c> or
/// <c>sftp.write</c>. It's held in memory.
/// </summary>
/// <param name="FileName">Its name, without a folder.</param>
/// <param name="Content">Its bytes.</param>
public sealed record FileContent(string FileName, byte[] Content)
{
    /// <summary>Its name, without a folder.</summary>
    public string FileName { get; } = FileNames.Check(FileName);

    /// <summary>Its bytes.</summary>
    public byte[] Content { get; } = Content ?? throw new ArgumentNullException(nameof(Content));

    /// <summary>The kind of file, from its extension, such as <c>application/pdf</c>.</summary>
    public string ContentType => FileNames.ContentType(FileName);
}

/// <summary>Checks file names, and tells kinds of files apart by their extension.</summary>
internal static class FileNames
{
    public static string Check(string name) =>
        string.IsNullOrWhiteSpace(name) || name.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) >= 0 || name is "." or ".."
            ? throw new ArgumentException($"'{name}' isn't a file name.")
            : name;

    public static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".csv" => "text/csv",
        ".txt" => "text/plain",
        ".json" => "application/json",
        ".geojson" => "application/geo+json",
        ".kml" => "application/vnd.google-earth.kml+xml",
        ".html" or ".htm" => "text/html",
        ".xml" => "application/xml",
        ".pdf" => "application/pdf",
        ".doc" => "application/msword",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".xlsm" => "application/vnd.ms-excel.sheet.macroEnabled.12",
        ".ppt" => "application/vnd.ms-powerpoint",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".zip" => "application/zip",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".bmp" => "image/bmp",
        ".tif" or ".tiff" => "image/tiff",
        _ => "application/octet-stream",
    };
}
