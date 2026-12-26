using Microsoft.Win32;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Operations.General;
using UglyToad.PdfPig.Writer;

namespace UltimateTaskEngine.Tasks;

/// <summary>Settings for the PDF tasks.</summary>
public sealed class PdfOptions
{
    /// <summary>The name of an installed Windows font. Arial if not set. Only used without <see cref="FontFiles"/>.</summary>
    public string FontFamily { get; set; } = "Arial";

    /// <summary>
    /// The TrueType files (.ttf) of the font. Not needed on Windows, which has its own fonts; elsewhere, required, such as
    /// DejaVuSans.ttf and DejaVuSans-Bold.ttf. A font only shows the characters it has.
    /// </summary>
    public PdfFontFiles? FontFiles { get; set; }
}

/// <summary>The files of one font.</summary>
/// <param name="Regular">The normal letters.</param>
/// <param name="Bold">Bold letters. Made from the normal ones if not set.</param>
public sealed record PdfFontFiles(string Regular, string? Bold = null);

/// <summary>Finds and reads the font files, once.</summary>
public sealed class PdfFonts
{
    private readonly Lazy<(byte[] Regular, byte[]? Bold)> _files;

    internal PdfFonts(PdfOptions options) => _files = new(() => Read(options), LazyThreadSafetyMode.PublicationOnly);

    internal byte[] Regular => _files.Value.Regular;

    internal byte[]? Bold => _files.Value.Bold;

    private static (byte[] Regular, byte[]? Bold) Read(PdfOptions options)
    {
        var files = options.FontFiles
            ?? (OperatingSystem.IsWindows()
                ? new PdfFontFiles(
                    Installed(options.FontFamily) ?? throw new InvalidOperationException($"Windows has no TrueType font '{options.FontFamily}'."),
                    Installed(options.FontFamily + " Bold"))
                : throw new InvalidOperationException(
                    "PDFs need font files on this system. Set FontFiles in AddPdfTasks, such as DejaVuSans.ttf and DejaVuSans-Bold.ttf."));
        return (ReadFont(files.Regular), files.Bold is null ? null : ReadFont(files.Bold));
    }

    private static byte[] ReadFont(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var builder = new PdfDocumentBuilder();
        return builder.CanUseTrueTypeFont(bytes, out var reasons)
            ? bytes
            : throw new InvalidOperationException($"The font file '{path}' can't be used in a PDF: {string.Join(" ", reasons)}");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? Installed(string name)
    {
        foreach (var root in (RegistryKey[])[Registry.LocalMachine, Registry.CurrentUser])
        {
            using var fonts = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
            if (fonts?.GetValue(name + " (TrueType)") is string file && file.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase))
            {
                // Fonts for all users are given without a folder.
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
            }
        }

        return null;
    }
}

/// <summary>The font lacks a character. The one who knows where the text comes from adds that.</summary>
internal sealed class MissingCharacterException(string message) : Exception(message);

/// <summary>
/// One weight of the font in one document: measures, wraps and draws text. The library embeds at most 255 different
/// characters per font, so when a font is full, the next characters go into another copy of it.
/// </summary>
/// <param name="builder">The document.</param>
/// <param name="file">The font file.</param>
/// <param name="thicken">Whether to make the letters bold by drawing their outline too.</param>
internal sealed class PdfFace(PdfDocumentBuilder builder, byte[] file, bool thicken)
{
    private const int MostPerCopy = 250;

    private readonly List<PdfDocumentBuilder.AddedFont> _copies = [];
    private readonly Dictionary<char, Glyph> _glyphs = [];
    private int _inLastCopy = MostPerCopy;

    private readonly record struct Glyph(int Copy, char Drawn, double Width);

    public double Measure(string text, double size, PdfPageBuilder page)
    {
        var width = 0d;
        foreach (var character in text)
        {
            width += Find(character, page).Width;
        }

        return width * size;
    }

    /// <summary>The width of the longest line.</summary>
    public double Longest(string text, double size, PdfPageBuilder page)
    {
        text = Clean(text);
        return text.Contains('\n', StringComparison.Ordinal) ? text.Split('\n').Max(line => Measure(line, size, page)) : Measure(text, size, page);
    }

    /// <summary>Splits text into lines that fit, at spaces if possible.</summary>
    public List<string> Wrap(string text, double size, double width, PdfPageBuilder page)
    {
        var lines = new List<string>();
        foreach (var line in Clean(text).Split('\n'))
        {
            if (Measure(line, size, page) <= width)
            {
                lines.Add(line);
                continue;
            }

            var (start, space, used) = (0, -1, 0d);
            for (var i = 0; i < line.Length; i++)
            {
                var next = Find(line[i], page).Width * size;
                if (line[i] == ' ')
                {
                    space = i;
                }
                else if (used + next > width && i > start)
                {
                    // Spaces at the start are an indent, not a place to break.
                    var end = space > start && !string.IsNullOrWhiteSpace(line[start..space]) ? space : i;
                    lines.Add(line[start..end].TrimEnd(' '));
                    start = end == i ? i : end + 1;
                    space = -1;
                    used = Measure(line[start..i], size, page);
                }

                used += next;
            }

            lines.Add(line[start..].TrimEnd(' '));
        }

        return lines;
    }

    /// <summary>Draws one line with its start at a point.</summary>
    public void Draw(string text, double size, double x, double y, PdfPageBuilder page)
    {
        if (thicken)
        {
            page.SetTextRenderingMode(TextRenderingMode.FillThenStroke);
            page.CurrentStream.Operations.Add(new SetLineWidth(size * 0.03));
        }

        for (var start = 0; start < text.Length;)
        {
            var copy = Find(text[start], page).Copy;
            var (end, width) = (start, 0d);
            while (end < text.Length && Find(text[end], page) is var glyph && glyph.Copy == copy)
            {
                width += glyph.Width;
                end++;
            }

            var part = string.Create(end - start, (text, start), (span, from) =>
            {
                for (var i = 0; i < span.Length; i++)
                {
                    span[i] = _glyphs[from.text[from.start + i]].Drawn;
                }
            });
            if (!string.IsNullOrWhiteSpace(part))
            {
                page.AddText(part, size, new PdfPoint(x, y), _copies[copy]);
            }

            x += width * size;
            start = end;
        }

        if (thicken)
        {
            page.CurrentStream.Operations.Add(new SetLineWidth(1));
            page.SetTextRenderingMode(TextRenderingMode.Fill);
        }
    }

    /// <summary>Makes letters with accents one character each, as fonts have them, and tabs spaces.</summary>
    private static string Clean(string text)
    {
        text = text.ReplaceLineEndings("\n").Replace("\t", "    ", StringComparison.Ordinal);
        try
        {
            return text.Normalize();
        }
        catch (ArgumentException)
        {
            // Half a character, which the search for its letter then reports.
            return text;
        }
    }

    private Glyph Find(char character, PdfPageBuilder page) =>
        _glyphs.TryGetValue(character, out var glyph) ? glyph : _glyphs[character] = Add(character, page);

    private Glyph Add(char character, PdfPageBuilder page)
    {
        if (_inLastCopy == MostPerCopy)
        {
            _copies.Add(builder.AddTrueTypeFont(file));
            _inLastCopy = 0;
        }

        foreach (var drawn in Alternatives(character))
        {
            try
            {
                var letter = page.MeasureText(drawn.ToString(), 1000, new PdfPoint(0, 0), _copies[^1])[0];
                _inLastCopy++;
                return new Glyph(_copies.Count - 1, drawn, (letter.EndBaseLine.X - letter.StartBaseLine.X) / 1000);
            }
            catch (InvalidOperationException)
            {
                // The font lacks it.
            }
        }

        throw new MissingCharacterException(char.IsSurrogate(character)
            ? "PDFs can't show emoji and other characters beyond the first 65,536."
            : $"The font has no character '{(char.IsControl(character) ? ' ' : character)}' (U+{(int)character:X4}). Use a font that has it, with FontFamily or FontFiles in AddPdfTasks.");
    }

    /// <summary>What to draw instead if a font lacks one of the special spaces and dashes that regions use in numbers.</summary>
    private static char[] Alternatives(char character) => character switch
    {
        '\u00A0' or '\u2007' or '\u2009' or '\u202F' => [character, ' '],
        '\u2011' or '\u2212' => [character, '-'],
        _ => [character],
    };
}
