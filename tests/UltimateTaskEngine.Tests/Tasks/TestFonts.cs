using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>PDFs need font files outside Windows. The tests take whichever common font is installed.</summary>
internal static class TestFonts
{
    private static readonly (string Regular, string Bold)[] Common =
    [
        ("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"),
        ("/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf", "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf"),
        ("/usr/share/fonts/truetype/ubuntu/Ubuntu-R.ttf", "/usr/share/fonts/truetype/ubuntu/Ubuntu-B.ttf"),
        ("/System/Library/Fonts/Supplemental/Arial.ttf", "/System/Library/Fonts/Supplemental/Arial Bold.ttf"),
    ];

    /// <summary>The files to use, or null on Windows, which finds its own.</summary>
    public static PdfFontFiles? Find()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        var (regular, bold) = Common.FirstOrDefault(f => File.Exists(f.Regular) && File.Exists(f.Bold));
        return regular is null
            ? throw new InvalidOperationException("The PDF tests need a font. Install one, such as the package fonts-dejavu-core.")
            : new PdfFontFiles(regular, bold);
    }
}
