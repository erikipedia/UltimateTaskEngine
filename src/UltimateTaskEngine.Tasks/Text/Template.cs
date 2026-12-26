using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Fluid;
using Fluid.Ast;
using Fluid.Values;

namespace UltimateTaskEngine.Tasks;

/// <summary>What a template can use.</summary>
/// <param name="Rows">The table named <c>rows</c>.</param>
/// <param name="Tables">Other tables, by name.</param>
/// <param name="Values">Single values, by name.</param>
/// <param name="Region">The region for formats, or null for a neutral style.</param>
/// <param name="Now">What <c>now</c> means: when the run started.</param>
internal sealed record TemplateData(
    Table? Rows, IReadOnlyDictionary<string, Table>? Tables, IEnumerable<KeyValuePair<string, object?>>? Values, string? Region, DateTimeOffset Now);

/// <summary>
/// A template in the Liquid language. Fluid reads and runs it; what names mean, how values are written and the formats are
/// our own, so that they follow the same rules as the rest: exact numbers, nothing taken from the computer's settings, and no
/// name that silently gives nothing.
/// </summary>
internal sealed partial class Template
{
    /// <summary>Enough for a million rows with some columns, but an endless loop ends within seconds.</summary>
    private const int MaxSteps = 50_000_000;

    private const int MaxLength = 200_000_000;

    private static readonly FluidParser Parser = CreateParser();
    internal static readonly TemplateOptions Options = CreateOptions();
    private static readonly TextEncoder Markup = HtmlEncoder.Create(UnicodeRanges.All);

    private readonly IFluidTemplate _template;
    private readonly TemplateFormat _format;

    /// <exception cref="ArgumentException">The template can't be read.</exception>
    public Template(string text, TemplateFormat format)
    {
        if (!Enum.IsDefined(format))
        {
            throw new ArgumentException($"Unknown template format {format}.");
        }

        _format = format;
        if (!Parser.TryParse(text, out var template, out var error))
        {
            throw new ArgumentException(OldPattern().IsMatch(text)
                ? "The template has {{#rows}} or {{/rows}}. Write {% for row in rows %} … {% endfor %}, and in between {{ row.name }} for a column."
                : $"The template can't be read: {error}");
        }

        _template = new CellOutput().VisitTemplate(template);
    }

    /// <summary>Fills in the template.</summary>
    /// <exception cref="ArgumentException">The template uses something that isn't there, or in a way that doesn't work.</exception>
    public async Task<string> RenderAsync(TemplateData data, CancellationToken cancellationToken)
    {
        var context = new TemplateContext(new Names(data), Options) { CancellationToken = cancellationToken };
        context.AmbientValues[TemplateFilters.Region] = new RegionFormat(data.Region);
        context.AmbientValues[TemplateFilters.Format] = _format;
        try
        {
            using var writer = new StringWriter();
            await _template.RenderAsync(writer, context, _format switch
            {
                TemplateFormat.Text => NullEncoder.Default,
                TemplateFormat.Json => JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                _ => Markup,
            });
            var text = writer.ToString();
            return _format == TemplateFormat.Xml && NotXmlPattern().Match(text) is { Success: true } wrong
                ? throw new ArgumentException($"A value has the character {wrong.Value}, which XML can't hold.")
                : text;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ArgumentException or OutOfMemoryException))
        {
            throw new ArgumentException($"The template can't be filled in: {exception.Message}", exception);
        }
    }

    private static FluidParser CreateParser()
    {
        var parser = new FluidParser();

        // The first two read other files. The others do the same as something else, or aren't about text.
        foreach (var tag in (string[])["include", "render", "liquid", "echo", "increment", "decrement", "tablerow"])
        {
            parser.RegisteredTags.Remove(tag);
        }

        return parser;
    }

    private static TemplateOptions CreateOptions() => new TemplateOptionsBuilder()
        .WithStrictVariables(true)
        .WithStrictFilters(true)
        .WithCultureInfo(System.Globalization.CultureInfo.InvariantCulture)
        .WithTimeZone(TimeZoneInfo.Utc)
        .WithMaxSteps(MaxSteps)
        .WithMaxOutputSize(MaxLength)
        .ConfigureFilters(TemplateFilters.Add)
        .Build();

    [GeneratedRegex(@"\{\{\s*[#/]")]
    private static partial Regex OldPattern();

    // The encoder writes characters that XML forbids as references, which XML forbids too.
    [GeneratedRegex(@"&#x(?:[0-8BCEF]|1[0-9A-F]|FFF[EF]|D[89A-F][0-9A-F]{2});", RegexOptions.IgnoreCase)]
    private static partial Regex NotXmlPattern();

    /// <summary>Makes <c>{{ … }}</c> write numbers and dates as our cells do: 1.50 stays 1.50.</summary>
    private sealed class CellOutput : AstRewriter
    {
        protected override Statement VisitOutputStatement(OutputStatement outputStatement) => new CellStatement(outputStatement.Expression);
    }

    private sealed class CellStatement(Expression expression) : Statement
    {
        public override async ValueTask<Completion> WriteToAsync(IFluidOutput output, TextEncoder encoder, TemplateContext context)
        {
            context.IncrementSteps();
            context.CancellationToken.ThrowIfCancellationRequested();
            var value = await expression.EvaluateAsync(context);
            if (value.Type is FluidValues.Number or FluidValues.DateTime)
            {
                output.Write(TemplateValues.ToText(value, context));
            }
            else
            {
                await value.WriteToAsync(output, encoder, context);
            }

            return Completion.Normal;
        }
    }

    /// <summary>The names that a template can use outside of its own variables.</summary>
    private sealed class Names : TemplateObject
    {
        private readonly Dictionary<string, FluidValue> _names = new(StringComparer.OrdinalIgnoreCase);
        private readonly Table? _rows;

        public Names(TemplateData data)
        {
            _rows = data.Rows;
            var values = new Dictionary<string, FluidValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in data.Values ?? [])
            {
                Add(name, TemplateValues.FromSetting(name, value));
                values.Add(name, _names[name]);
            }

            if (data.Rows is not null)
            {
                Add("rows", new TableValue("rows", data.Rows));
            }

            foreach (var (name, table) in data.Tables ?? new Dictionary<string, Table>())
            {
                Add(name, new TableValue(name, table));
            }

            // A value or table with one of these names goes first.
            _names.TryAdd("now", TemplateValues.FromCell(data.Now.UtcDateTime));
            _names.TryAdd("values", new ValuesByName(values));
        }

        public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context) =>
            _names.TryGetValue(name, out var value) ? value
            : name.Equals("rows", StringComparison.OrdinalIgnoreCase) ? throw new ArgumentException("The template uses 'rows', but there is no table.")
            : throw new ArgumentException($"The template uses '{name}', which isn't one of its names: {string.Join(", ", _names.Keys.Take(20))}."
                + (_rows?.TryIndexOf(name) is null ? "" : $" It's a column, so write {{{{ row.{name} }}}} inside {{% for row in rows %}}."));

        protected override string Kind => "The list of names";

        private void Add(string name, FluidValue value)
        {
            if (!_names.TryAdd(name, value))
            {
                throw new ArgumentException($"More than one value or table is named '{name}'.");
            }
        }
    }

    /// <summary>The single values, for names that can't be written on their own: <c>values['Order total']</c>.</summary>
    private sealed class ValuesByName(Dictionary<string, FluidValue> values) : TemplateObject
    {
        public override ValueTask<FluidValue> GetValueAsync(string name, TemplateContext context) =>
            values.TryGetValue(name, out var value) ? value : throw new ArgumentException($"The template uses '{name}', which isn't one of the values.");

        protected override string Kind => "The list of values";
    }
}
