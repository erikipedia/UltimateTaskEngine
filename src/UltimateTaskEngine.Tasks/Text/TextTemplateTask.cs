namespace UltimateTaskEngine.Tasks;

/// <summary>What a template produces, which decides how values are escaped.</summary>
public enum TemplateFormat
{
    /// <summary>Plain text. Values are put in as they are.</summary>
    Text,

    /// <summary>HTML. Characters in values that mean something in HTML are escaped, unless the template says <c>| raw</c>.</summary>
    Html,

    /// <summary>JSON. Values are escaped for use between quotes; <c>| json</c> writes a value with its quotes, or a whole row or table.</summary>
    Json,

    /// <summary>XML. Characters in values that mean something in XML are escaped, and ones that it can't hold are an error.</summary>
    Xml,
}

/// <summary>Input for <see cref="TextTemplateTask"/>.</summary>
/// <param name="Template">The template, in the Liquid language.</param>
/// <param name="Table">A table, which the template knows as <c>rows</c>.</param>
/// <param name="Values">Single values, by name. Case is ignored.</param>
/// <param name="Format">What the template produces.</param>
/// <param name="Tables">More tables, by name, for example <c>orders</c> and <c>lines</c>.</param>
/// <param name="Region">
/// The region whose way of writing numbers, dates and money the formats follow, such as <c>en-US</c>. Leave out for a neutral
/// style. It's never the computer's own.
/// </param>
public sealed record TextTemplateInput(
    string Template,
    Table? Table = null,
    IReadOnlyDictionary<string, object?>? Values = null,
    TemplateFormat Format = TemplateFormat.Text,
    IReadOnlyDictionary<string, Table>? Tables = null,
    string? Region = null);

/// <summary>Fills in a text template.</summary>
/// <remarks>
/// <c>{{ name }}</c> is replaced by a value, <c>{% for row in rows %} … {% endfor %}</c> repeats for every row, and there
/// <c>{{ row.name }}</c> is a column. An unknown name is an error. Templates can't read files or run code.
/// </remarks>
[TaskType("text.template")]
public sealed class TextTemplateTask : ITask<TextTemplateInput, string>
{
    /// <inheritdoc/>
    public Task<string> ExecuteAsync(TextTemplateInput input, TaskContext context, CancellationToken cancellationToken) =>
        new Template(input.Template, input.Format).RenderAsync(
            new TemplateData(input.Table, input.Tables, input.Values, input.Region, context.RunStartedAt), cancellationToken);
}
