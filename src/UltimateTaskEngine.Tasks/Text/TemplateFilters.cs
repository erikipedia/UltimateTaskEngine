using System.Text;
using System.Text.Json;
using Fluid;
using Fluid.Values;

namespace UltimateTaskEngine.Tasks;

/// <summary>What can come after a <c>|</c> in a template, besides what Liquid has.</summary>
internal static class TemplateFilters
{
    public const string Region = "region";
    public const string Format = "format";

    public static void Add(FilterCollection filters)
    {
        // These follow the library's own rules for regions, which ours replace.
        foreach (var name in (string[])["format_number", "format_string", "format_date"])
        {
            filters.Remove(name);
        }

        // Liquid would write 1.50 as 1.5 when it becomes part of a text.
        foreach (var name in (string[])["append", "prepend", "replace", "replace_first", "replace_last", "remove", "remove_first", "remove_last", "split", "truncate", "slice", "join"])
        {
            if (!filters.TryGetValue(name, out var original))
            {
                throw new InvalidOperationException($"The template library has no filter '{name}'.");
            }

            filters.AddFilter(name, async (input, arguments, context) =>
                await original(name == "join" ? await ItemsAsText(input, context) : AsText(input, context), AsText(name, arguments, context), context));
        }

        filters.TryGetValue("where", out var where);
        filters.AddFilter("where", (input, arguments, context) => input is TableValue table && arguments.Count == 2
            ? table.Where(arguments.At(0).ToStringValue(context), arguments.At(1), context)
            : where!(input, arguments, context));
        filters.AddFilter("default", (input, arguments, context) =>
            TemplateValues.ToCell(input, context) is null or "" ? arguments.At(0) : input);

        filters.AddFilter("number", (input, arguments, context) => Write(
            "number", input, arguments, 1, context, (region, cell) => region.Number(cell, Whole("number", arguments, 0, context))));
        filters.AddFilter("money", (input, arguments, context) => Write(
            "money", input, arguments, 2, context, (region, cell) => region.Money(cell, Text(arguments, 0, context), Whole("money", arguments, 1, context))));
        filters.AddFilter("percent", (input, arguments, context) => Write(
            "percent", input, arguments, 1, context, (region, cell) => region.Percent(cell, Whole("percent", arguments, 0, context))));
        filters.AddFilter("duration", (input, arguments, context) => Write(
            "duration", input, arguments, 1, context, (_, cell) => RegionFormat.Duration(cell, Text(arguments, 0, context) ?? "second")));
        filters.AddFilter("date", (input, arguments, context) => Write("date", input, arguments, 1, context, (region, cell) =>
            Text(arguments, 0, context) is var format && format?.Contains('%') == true
                ? throw new ArgumentException($"'{format}' isn't a date format here. Formats are .NET's, such as yyyy-MM-dd or d MMMM yyyy.")
                : region.Date(cell, format)));
        filters.AddFilter("format", (input, arguments, context) => Write("format", input, arguments, 1, context, (region, cell) =>
            cell is null ? "" : region.Format(cell, Text(arguments, 0, context))));
        filters.AddFilter("time_zone", (input, arguments, context) =>
        {
            Count("time_zone", arguments, 1);
            var cell = TemplateValues.ToCell(input, context);
            return cell switch
            {
                null => input,
                DateTime { Kind: DateTimeKind.Utc } time => TemplateValues.FromCell(DateTime.SpecifyKind(
                    TimeZoneInfo.ConvertTimeFromUtc(time, Dates.FindZone(Text(arguments, 0, context) ?? "")), DateTimeKind.Unspecified)),
                _ => throw new ArgumentException("time_zone needs a time in UTC, such as now. For others, use table.change-time-zone first."),
            };
        });
        filters.AddFilter("json", Json);
        filters.AddFilter("table", (input, arguments, context) =>
        {
            Count("table", arguments, 0);
            return input is TableValue table
                ? JsonText(JsonSerializer.Serialize(table.Table), context)
                : throw new ArgumentException("table needs a table, or its rows found with where.");
        });
    }

    private static ValueTask<FluidValue> Write(
        string name, FluidValue input, FilterArguments arguments, int most, TemplateContext context, Func<RegionFormat, object?, string> write)
    {
        Count(name, arguments, most);
        var cell = TemplateValues.ToCell(input, context);
        return StringValue.Create(cell is FluidValue
            ? throw new ArgumentException($"{name} needs a single value, not a table, a row or a list.")
            : write((RegionFormat)context.AmbientValues[Region], cell));
    }

    /// <summary>Writes anything as JSON, with quotes around text. Only in HTML and XML is that escaped again.</summary>
    private static async ValueTask<FluidValue> Json(FluidValue input, FilterArguments arguments, TemplateContext context)
    {
        Count("json", arguments, 0);
        using var stream = new MemoryStream();
        await using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            await WriteJson(writer, input, context);
        }

        return JsonText(Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length), context);
    }

    private static FluidValue JsonText(string json, TemplateContext context) =>
        StringValue.Create(json, encode: (TemplateFormat)context.AmbientValues[Format] is TemplateFormat.Html or TemplateFormat.Xml);

    private static async ValueTask WriteJson(Utf8JsonWriter writer, FluidValue value, TemplateContext context)
    {
        if (value is RowValue row)
        {
            ToJsonTask.WriteRow(writer, row.Table, row.Cells);
        }
        else if (value.Type == FluidValues.Array)
        {
            writer.WriteStartArray();
            await foreach (var item in value.EnumerateAsync(context))
            {
                context.IncrementSteps();
                await WriteJson(writer, item, context);
            }

            writer.WriteEndArray();
        }
        else
        {
            TableJsonConverter.WriteCell(writer, TemplateValues.ToCell(value, context) is var cell and not FluidValue
                ? cell
                : throw new ArgumentException("json needs a value, a row, a table or a list."));
        }
    }

    private static FluidValue AsText(FluidValue value, TemplateContext context) =>
        value.Type is FluidValues.Number or FluidValues.DateTime ? StringValue.Create(TemplateValues.ToText(value, context)) : value;

    private static FilterArguments AsText(string filter, FilterArguments arguments, TemplateContext context)
    {
        // The arguments of these two are positions and lengths.
        if (filter is "truncate" or "slice")
        {
            return arguments;
        }

        var texts = new FilterArguments();
        for (var i = 0; i < arguments.Count; i++)
        {
            texts.Add(AsText(arguments.At(i), context));
        }

        return texts;
    }

    private static async ValueTask<FluidValue> ItemsAsText(FluidValue list, TemplateContext context)
    {
        if (list.Type != FluidValues.Array)
        {
            return list;
        }

        var items = new List<FluidValue>();
        await foreach (var item in list.EnumerateAsync(context))
        {
            context.IncrementSteps();
            items.Add(AsText(item, context));
        }

        return ArrayValue.Create(items);
    }

    private static void Count(string filter, FilterArguments arguments, int most)
    {
        if (arguments.Count > most)
        {
            throw new ArgumentException($"{filter} takes {(most == 0 ? "no settings" : $"at most {most}")}, not {arguments.Count}.");
        }
    }

    private static string? Text(FilterArguments arguments, int index, TemplateContext context) =>
        TemplateValues.ToCell(arguments.At(index), context) switch
        {
            null => null,
            FluidValue => throw new ArgumentException("A format's setting must be a single value."),
            var cell => Cell.ToText(cell),
        };

    private static int? Whole(string filter, FilterArguments arguments, int index, TemplateContext context) =>
        TemplateValues.ToCell(arguments.At(index), context) switch
        {
            null => null,
            decimal number when number % 1 == 0 && Math.Abs(number) < 1000 => (int)number,
            _ => throw new ArgumentException($"{filter} takes the number of decimals as a whole number."),
        };
}
