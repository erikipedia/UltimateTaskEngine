using System.Text.Json;
using System.Text.Json.Serialization;

namespace UltimateTaskEngine.Tasks;

/// <summary>The kinds of blocks a PDF can have.</summary>
public enum PdfBlockType
{
    /// <summary>A bold line of its own. It stays with what follows.</summary>
    Heading,

    /// <summary>Text. Each line is a line in the PDF, and long ones are wrapped.</summary>
    Paragraph,

    /// <summary>A table, with its heading at the top of every page.</summary>
    Table,

    /// <summary>A PNG or JPEG image.</summary>
    Image,

    /// <summary>What follows starts on a new page.</summary>
    PageBreak,
}

/// <summary>Where something is placed between the margins, or in a table's column.</summary>
public enum PdfAlignment
{
    /// <summary>On the left.</summary>
    Left,

    /// <summary>In the middle.</summary>
    Center,

    /// <summary>On the right.</summary>
    Right,
}

/// <summary>How a table's column writes its values.</summary>
public enum PdfColumnFormat
{
    /// <summary>As in CSV, with dates as yyyy-MM-dd.</summary>
    Plain,

    /// <summary>A number with its thousands separated.</summary>
    Number,

    /// <summary>An amount of money.</summary>
    Money,

    /// <summary>A share as a percentage: 0.125 is 12.5%.</summary>
    Percent,

    /// <summary>A date, or a date and time, in the region's short style.</summary>
    Date,
}

/// <summary>How a PDF shows one column of a table.</summary>
/// <param name="Name">The column's name in the table.</param>
/// <param name="Heading">What to write above it instead of its name.</param>
/// <param name="WidthMm">Its width in millimeters. Leave out to give it a share of the room by how long its values are.</param>
/// <param name="Align">Where its values are. Numbers are on the right and the rest on the left if not set.</param>
/// <param name="Format">How its values are written, following the PDF's region.</param>
/// <param name="Decimals">How many decimals numbers show. Leave out for as many as there are, or what's usual for money.</param>
/// <param name="Currency">For money, what to show as the currency, such as <c>€</c> or <c>EUR</c>. Leave out for the region's own.</param>
/// <param name="Pattern">A .NET format instead of the others, such as <c>d MMM yyyy</c> or <c>000</c>.</param>
public sealed record PdfColumn(
    string Name,
    string? Heading = null,
    double? WidthMm = null,
    PdfAlignment? Align = null,
    PdfColumnFormat? Format = null,
    int? Decimals = null,
    string? Currency = null,
    string? Pattern = null);

/// <summary>One part of a PDF, from top to bottom.</summary>
/// <param name="Type">What it is. It decides which of the other settings it can have.</param>
/// <param name="Text">The text of a heading or paragraph.</param>
/// <param name="Table">The table.</param>
/// <param name="TableName">Instead of <paramref name="Table"/>, the name of one of the PDF's <c>tables</c>.</param>
/// <param name="Columns">How the table's columns look. Columns that aren't listed are shown as usual.</param>
/// <param name="TotalRow">Whether the table's last row is a total, shown in bold. It goes with a pivot's total row.</param>
/// <param name="Image">The image.</param>
/// <param name="ImageName">Instead of <paramref name="Image"/>, the name of one of the PDF's <c>images</c>.</param>
/// <param name="WidthMm">The image's width in millimeters. It keeps its shape. Leave out for its own size, if that fits.</param>
/// <param name="Level">A heading's level, from 1, the largest, to 3.</param>
/// <param name="Bold">Whether a paragraph is bold, or whether a heading isn't.</param>
/// <param name="FontSize">The size of the letters in points.</param>
/// <param name="Align">Where the text or image is.</param>
/// <param name="Color">The text's color, such as <c>#C00000</c>.</param>
/// <param name="Background">The color behind the text.</param>
public sealed record PdfBlock(
    PdfBlockType Type,
    string? Text = null,
    Table? Table = null,
    string? TableName = null,
    IReadOnlyList<PdfColumn>? Columns = null,
    bool? TotalRow = null,
    FileContent? Image = null,
    string? ImageName = null,
    double? WidthMm = null,
    int? Level = null,
    bool? Bold = null,
    double? FontSize = null,
    PdfAlignment? Align = null,
    string? Color = null,
    string? Background = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,

        // Loops in templates leave a comma after the last item.
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    internal static IReadOnlyList<PdfBlock> Parse(string json)
    {
        try
        {
            var blocks = JsonSerializer.Deserialize<PdfBlock[]>(json, Options);
            // It comes from JSON, so it can be null.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            return blocks is not null && Array.TrueForAll(blocks, b => b is not null)
                ? blocks
                : throw new ArgumentException("The blocks must be a list, without null.");
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"The blocks can't be read: {exception.Message}", exception);
        }
    }

    /// <summary>Refuses settings that this kind of block would ignore.</summary>
    internal void Check()
    {
        var isText = Type is PdfBlockType.Heading or PdfBlockType.Paragraph;
        var (isTable, isImage) = (Type == PdfBlockType.Table, Type == PdfBlockType.Image);
        (string Name, bool IsSet, bool Fits)[] settings =
        [
            ("text", Text is not null, isText),
            ("table", Table is not null, isTable),
            ("tableName", TableName is not null, isTable),
            ("columns", Columns is not null, isTable),
            ("totalRow", TotalRow is not null, isTable),
            ("image", Image is not null, isImage),
            ("imageName", ImageName is not null, isImage),
            ("widthMm", WidthMm is not null, isImage),
            ("level", Level is not null, Type == PdfBlockType.Heading),
            ("bold", Bold is not null, isText),
            ("fontSize", FontSize is not null, isText || isTable),
            ("align", Align is not null, isText || isImage),
            ("color", Color is not null, isText),
            ("background", Background is not null, isText),
        ];
        if (settings.FirstOrDefault(s => s.IsSet && !s.Fits).Name is { } wrong)
        {
            throw new ArgumentException($"A {Type} can't have '{wrong}'.");
        }

        var problem = Type switch
        {
            _ when !Enum.IsDefined(Type) => $"There is no block type {Type}.",
            _ when isText && Text is null => $"A {Type} needs 'text'.",
            _ when isTable && Table is null == (TableName is null) => "A Table needs either 'table' or 'tableName'.",
            _ when isImage && Image is null == (ImageName is null) => "An Image needs either 'image' or 'imageName'.",
            _ when Level is < 1 or > 3 => $"A heading's level is from 1 to 3, not {Level}.",
            _ => null,
        };
        if (problem is not null)
        {
            throw new ArgumentException(problem);
        }
    }
}
