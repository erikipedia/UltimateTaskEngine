using System.Diagnostics;
using System.Text.RegularExpressions;

namespace UltimateTaskEngine.Samples.Tests;

/// <summary>Keeps the README and the guide true: their links lead somewhere, and the quick start is the sample itself.</summary>
public sealed partial class GuideTests
{
    private const string Sample = "samples/UltimateTaskEngine.Samples.CsvToDatabase";

    private static readonly string Root = FindRoot(AppContext.BaseDirectory);

    [Fact]
    public void Links_lead_somewhere()
    {
        string[] pages = [Path.Combine(Root, "README.md"), .. Directory.GetFiles(Path.Combine(Root, "guide"), "*.md")];
        var broken = new List<string>();
        foreach (var page in pages)
        {
            foreach (Match link in Link().Matches(WithoutCode(page)))
            {
                var target = link.Groups["target"].Value;
                if (target.Contains("://", StringComparison.Ordinal))
                {
                    continue;
                }

                var parts = target.Split('#');
                var file = parts[0].Length == 0 ? page : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(page)!, parts[0]));
                if (!Path.Exists(file) || (parts.Length > 1 && !Anchors(file).Contains(parts[1])))
                {
                    broken.Add($"{Path.GetFileName(page)}: {target}");
                }
            }
        }

        Assert.Empty(broken);
    }

    [Theory]
    [InlineData("Program.cs")]
    [InlineData("import-orders.json")]
    public void The_quick_start_shows_the_sample(string file) =>
        Assert.Contains(Read(Path.Combine(Root, Sample, file)).Trim(), Read(Path.Combine(Root, "README.md")));

    [Fact]
    public async Task The_quick_start_can_be_run_twice()
    {
        // A copy, so that the database starts out empty and nothing stays behind in the output folder.
        var folder = Directory.CreateTempSubdirectory("ute-quick-start-").FullName;
        try
        {
            // Built with the same settings as this test: bin/Debug/net10.0 or bin/Release/net10.0.
            var name = Path.GetFileName(Sample);
            var built = Path.Combine(Root, Sample, Path.GetRelativePath(Path.Combine(Root, "tests", "UltimateTaskEngine.Samples.Tests"), AppContext.BaseDirectory));
            foreach (var file in Directory.GetFiles(built, "*", SearchOption.AllDirectories).Where(f => Path.GetExtension(f) != ".db"))
            {
                var copy = Path.Combine(folder, Path.GetRelativePath(built, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }

            Assert.Equal("3 orders added, 0 updated.", await RunAsync(Path.Combine(folder, $"{name}.dll")));
            Assert.Equal("0 orders added, 3 updated.", await RunAsync(Path.Combine(folder, $"{name}.dll")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<string> RunAsync(string program)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", [program]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var (output, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
        return (await output + await errors).Trim();
    }

    /// <summary>The names GitHub gives to a page's headings.</summary>
    private static HashSet<string> Anchors(string file) =>
        [.. Heading().Matches(WithoutCode(file)).Select(m => NotInAnchor().Replace(m.Groups["text"].Value.Trim().ToLowerInvariant(), "").Replace(' ', '-'))];

    private static string WithoutCode(string file) => CodeBlock().Replace(Read(file), "");

    private static string Read(string file) => File.ReadAllText(file).ReplaceLineEndings("\n");

    private static string FindRoot(string folder) =>
        File.Exists(Path.Combine(folder, "UltimateTaskEngine.slnx")) ? folder : FindRoot(Path.GetDirectoryName(folder)!);

    [GeneratedRegex(@"\]\((?<target>[^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex("^#+ (?<text>.+)$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"[^\w\- ]")]
    private static partial Regex NotInAnchor();

    [GeneratedRegex("^```.*?^```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex CodeBlock();
}
