using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>Paper sizes.</summary>
public enum PdfPageSize
{
    /// <summary>210 × 297 mm.</summary>
    A4,

    /// <summary>297 × 420 mm.</summary>
    A3,

    /// <summary>148 × 210 mm.</summary>
    A5,

    /// <summary>8.5 × 11 inches.</summary>
    Letter,

    /// <summary>8.5 × 14 inches.</summary>
    Legal,
}

/// <summary>Which way the page is turned.</summary>
public enum PdfOrientation
{
    /// <summary>Taller than wide.</summary>
    Portrait,

    /// <summary>Wider than tall.</summary>
    Landscape,
}

/// <summary>Margins that differ from the usual one, in millimeters.</summary>
/// <param name="Top">At the top, where the header is.</param>
/// <param name="Bottom">At the bottom, where the footer is.</param>
/// <param name="Left">On the left.</param>
/// <param name="Right">On the right.</param>
public sealed record PdfMargins(double? Top = null, double? Bottom = null, double? Left = null, double? Right = null);

/// <summary>
/// Input for <see cref="PdfCreateTask"/>. Give a title, text, a table, blocks, or any of them. They come in this order.
/// </summary>
/// <param name="FileName">The PDF's file name. It must end with <c>.pdf</c>.</param>
/// <param name="Title">A heading at the top, which is also the document's title.</param>
/// <param name="Text">Plain text under the title, such as from <c>text.template</c>. Each line is a line in the PDF.</param>
/// <param name="Table">A table under the text. Its column names are repeated at the top of every page.</param>
/// <param name="Header">Text at the top of every page. <c>{page}</c> and <c>{pages}</c> become page numbers.</param>
/// <param name="Footer">Text at the bottom of every page, like the header.</param>
/// <param name="PageSize">The paper size.</param>
/// <param name="Orientation">Which way the page is turned. Landscape fits more columns.</param>
/// <param name="MarginMm">The margin on every side, in millimeters.</param>
/// <param name="FontSize">The size of the text, in points. The title is bigger.</param>
/// <param name="Columns">How the columns of <paramref name="Table"/> look. Columns that aren't listed are shown as usual.</param>
/// <param name="TotalRow">Whether the last row of <paramref name="Table"/> is a total, shown in bold.</param>
/// <param name="Region">The region whose way of writing numbers, dates and money the columns' formats follow, such as <c>en-US</c>.</param>
/// <param name="Margins">Sides whose margin differs from <paramref name="MarginMm"/>.</param>
/// <param name="Blocks">Headings, paragraphs, tables, images and page breaks, from top to bottom.</param>
/// <param name="BlocksJson">The same as JSON text, such as from <c>text.template</c>, instead of <paramref name="Blocks"/>.</param>
/// <param name="Tables">Tables that blocks use by name.</param>
/// <param name="Images">Images that blocks use by name.</param>
public sealed record PdfCreateInput(
    string FileName = "report.pdf",
    string? Title = null,
    string? Text = null,
    Table? Table = null,
    string? Header = null,
    string? Footer = "Page {page} of {pages}",
    PdfPageSize PageSize = PdfPageSize.A4,
    PdfOrientation Orientation = PdfOrientation.Portrait,
    double MarginMm = 20,
    double FontSize = 10,
    IReadOnlyList<PdfColumn>? Columns = null,
    bool TotalRow = false,
    string? Region = null,
    PdfMargins? Margins = null,
    IReadOnlyList<PdfBlock>? Blocks = null,
    string? BlocksJson = null,
    IReadOnlyDictionary<string, Table>? Tables = null,
    IReadOnlyDictionary<string, FileContent>? Images = null);

/// <summary>
/// Makes a PDF and returns it as a file for <c>file.write</c>, <c>email.send</c> or <c>sftp.write</c>. Values in tables are
/// written as in CSV, with dates as yyyy-MM-dd, unless their column has a format.
/// </summary>
[TaskType("pdf.create")]
public sealed class PdfCreateTask(PdfFonts fonts) : ITask<PdfCreateInput, FileContent>
{
    /// <inheritdoc/>
    public Task<FileContent> ExecuteAsync(PdfCreateInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var blocks = Blocks(input, out var first);
        if (!input.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{input.FileName}' doesn't end with .pdf.");
        }

        var name = new FileContent(input.FileName, []).FileName;
        var size = Size(input.PageSize, input.Orientation);
        var margins = Margins(input, size);
        PdfLayout.CheckSize(input.FontSize);
        using var layout = new PdfLayout(fonts, size, margins, input.FontSize, new RegionFormat(input.Region), cancellationToken);
        for (var i = 0; i < blocks.Count; i++)
        {
            try
            {
                Add(layout, blocks[i], input);
            }
            catch (ArgumentException exception) when (i >= first)
            {
                throw new ArgumentException($"In block {i - first + 1}: {exception.Message}", exception);
            }
        }

        var content = layout.Finish(input.Title ?? Path.GetFileNameWithoutExtension(name), input.Header, input.Footer, context.RunStartedAt);
        context.Logger.LogInformation("Made {File} with {Pages} pages and {Bytes} bytes", name, layout.PageCount, content.Length);
        return Task.FromResult(new FileContent(name, content));
    }

    /// <summary>Everything as blocks: a title, text and a table are a short way to write three of them.</summary>
    /// <param name="input">The input.</param>
    /// <param name="first">Where the list that the user wrote starts.</param>
    private static List<PdfBlock> Blocks(PdfCreateInput input, out int first)
    {
        if (input.Blocks is not null && input.BlocksJson is not null)
        {
            throw new ArgumentException("Give either blocks or blocksJson.");
        }

        if (input.Table is null && (input.Columns is not null || input.TotalRow))
        {
            throw new ArgumentException("Columns and totalRow are for 'table', which is missing. In a block, they go next to its table.");
        }

        var blocks = new List<PdfBlock>();
        if (input.Title is not null)
        {
            blocks.Add(new PdfBlock(PdfBlockType.Heading, input.Title));
        }

        if (input.Text is not null)
        {
            blocks.Add(new PdfBlock(PdfBlockType.Paragraph, input.Text));
        }

        if (input.Table is not null)
        {
            blocks.Add(new PdfBlock(PdfBlockType.Table, Table: input.Table, Columns: input.Columns, TotalRow: input.TotalRow));
        }

        first = blocks.Count;
        blocks.AddRange(input.Blocks ?? (input.BlocksJson is { } json ? PdfBlock.Parse(json) : []));
        return blocks.Count > 0 ? blocks : throw new ArgumentException("There's nothing to put in the PDF: give a title, text, a table or blocks.");
    }

    private static void Add(PdfLayout layout, PdfBlock block, PdfCreateInput input)
    {
        block.Check();
        switch (block.Type)
        {
            case PdfBlockType.Heading or PdfBlockType.Paragraph:
                layout.AddText(block);
                break;
            case PdfBlockType.Table:
                layout.AddTable(
                    block.Table ?? Named(input.Tables, block.TableName!, "table"), block.Columns, block.TotalRow ?? false, block.FontSize ?? input.FontSize);
                break;
            case PdfBlockType.Image:
                layout.AddImage(block.Image ?? Named(input.Images, block.ImageName!, "image"), block.WidthMm, block.Align ?? PdfAlignment.Left);
                break;
            default:
                layout.NewPage();
                break;
        }
    }

    private static T Named<T>(IReadOnlyDictionary<string, T>? items, string name, string what) =>
        items?.FirstOrDefault(i => i.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Key: not null } found
            ? found.Value
            : throw new ArgumentException($"There is no {what} named '{name}' in the input's {what}s.");

    private static (double Top, double Bottom, double Left, double Right) Margins(PdfCreateInput input, (double Width, double Height) page)
    {
        var usual = input.MarginMm;
        var (top, bottom, left, right) = (
            input.Margins?.Top ?? usual, input.Margins?.Bottom ?? usual, input.Margins?.Left ?? usual, input.Margins?.Right ?? usual);
        foreach (var (first, second, length) in ((double, double, double)[])[(top, bottom, page.Height), (left, right, page.Width)])
        {
            // At least 20 mm must be left.
            if (!(first >= 0 && second >= 0 && first + second <= length - 20))
            {
                throw new ArgumentException($"Margins of {first} and {second} mm don't fit on a page of {length} mm.");
            }
        }

        return (top, bottom, left, right);
    }

    /// <summary>Width and height in millimeters.</summary>
    private static (double Width, double Height) Size(PdfPageSize size, PdfOrientation orientation)
    {
        var (width, height) = size switch
        {
            PdfPageSize.A4 => (210, 297),
            PdfPageSize.A3 => (297, 420),
            PdfPageSize.A5 => (148, 210),
            PdfPageSize.Letter => (215.9, 279.4),
            PdfPageSize.Legal => (215.9, 355.6),
            _ => throw new ArgumentException($"Unknown page size {size}."),
        };
        return orientation switch
        {
            PdfOrientation.Portrait => (width, height),
            PdfOrientation.Landscape => (height, width),
            _ => throw new ArgumentException($"Unknown orientation {orientation}."),
        };
    }
}

/// <summary>Registers the PDF tasks.</summary>
public static class PdfTasks
{
    /// <summary>Registers <c>pdf.create</c>.</summary>
    /// <param name="engine">The builder.</param>
    /// <param name="configure">Changes the settings, such as the font.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddPdfTasks(this TaskEngineBuilder engine, Action<PdfOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var options = new PdfOptions();
        configure?.Invoke(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FontFamily, "FontFamily");
        if (options.FontFiles is { Regular: null or "" or " " })
        {
            throw new ArgumentException("FontFiles needs at least the regular font.");
        }

        engine.Services.TryAddSingleton(new PdfFonts(options));
        return engine.AddTask<PdfCreateTask>();
    }
}
