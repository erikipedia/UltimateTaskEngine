using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace UltimateTaskEngine.Tasks;

/// <summary>How several values become one. Except for counting rows, nulls are left out.</summary>
[SuppressMessage("Design", "CA1069:Enums values should not be duplicated", Justification = "Mean is a second name for Average.")]
public enum AggregateFunction
{
    /// <summary>The number of values, or of rows if no column is given.</summary>
    Count,

    /// <summary>The number of different values.</summary>
    CountDistinct,

    /// <summary>The sum.</summary>
    Sum,

    /// <summary>The average. Whole numbers give a decimal result.</summary>
    Average,

    /// <summary>The smallest value.</summary>
    Min,

    /// <summary>The largest value.</summary>
    Max,

    /// <summary>All values as one text.</summary>
    Concatenate,

    /// <summary>The middle value, or the average of the two in the middle. Whole numbers give a decimal result.</summary>
    Median,

    /// <summary>The most frequent value. If several are equally frequent, the one that appears first.</summary>
    Mode,

    /// <summary>All values that are the most frequent, as a JSON list in the order in which they appear.</summary>
    Modes,

    /// <summary>The first value, in the order of the rows.</summary>
    First,

    /// <summary>The last value, in the order of the rows.</summary>
    Last,

    /// <summary>
    /// The standard deviation, if the values are a sample of all there are (Excel's <c>STDEV.S</c>, SQL Server's
    /// <c>STDEV</c>). A single value gives null.
    /// </summary>
    StandardDeviationSample,

    /// <summary>The standard deviation, if the values are all there are (Excel's <c>STDEV.P</c>, SQL Server's <c>STDEVP</c>).</summary>
    StandardDeviationPopulation,

    /// <summary>
    /// The values as a JSON list or, with several columns, one JSON object per row, in the order of the rows. In
    /// objects, nulls are kept.
    /// </summary>
    JsonArray,

    /// <summary>A second name for <see cref="Average"/>.</summary>
    Mean = Average,
}

/// <summary>Works out one function over one column. Without values, counts give 0, JSON lists are empty, and the others are null.</summary>
internal sealed class Aggregator
{
    private readonly AggregateFunction _function;
    private readonly int? _column;
    private readonly Table? _objects;
    private readonly int[] _objectColumns = [];
    private readonly string _separator;
    private readonly bool _ignoreCase;
    private readonly Func<IReadOnlyList<object?>, bool>? _where;

    public Aggregator(
        Table table,
        AggregateFunction function,
        string? column,
        string separator,
        bool ignoreCase,
        IReadOnlyList<string>? columns = null,
        Func<IReadOnlyList<object?>, bool>? where = null)
    {
        _function = function;
        _separator = separator;
        _ignoreCase = ignoreCase;
        _where = where;
        if (columns is not null)
        {
            if (function != AggregateFunction.JsonArray || column is not null || columns.Count == 0)
            {
                throw new ArgumentException($"Several columns only work with {AggregateFunction.JsonArray}, and without a single column.");
            }

            _objectColumns = [.. columns.Select(table.IndexOf)];
            _objects = Table.FromChecked(_objectColumns.Select(i => table.Columns[i]), []);
            OutputType = ColumnType.Text;
            return;
        }

        _column = column is not null ? table.IndexOf(column)
            : function == AggregateFunction.Count ? null
            : throw new ArgumentException($"{NameOf(function)} needs a column.");
        var type = _column is { } index ? table.Columns[index].Type : ColumnType.Integer;
        OutputType = function switch
        {
            AggregateFunction.Count or AggregateFunction.CountDistinct => ColumnType.Integer,
            AggregateFunction.Min or AggregateFunction.Max or AggregateFunction.Mode or AggregateFunction.First or AggregateFunction.Last => type,
            AggregateFunction.Concatenate or AggregateFunction.Modes or AggregateFunction.JsonArray => ColumnType.Text,
            _ when !Enum.IsDefined(function) => throw new ArgumentException($"Unknown aggregate function {function}."),
            _ when !Arithmetic.IsNumber(type) =>
                throw new ArgumentException($"{NameOf(function)} only works on numbers, but column '{column}' holds {type}."),
            AggregateFunction.Sum => type,
            AggregateFunction.StandardDeviationSample or AggregateFunction.StandardDeviationPopulation => ColumnType.Double,
            _ => type == ColumnType.Double ? type : ColumnType.Decimal,
        };
    }

    public ColumnType OutputType { get; }

    /// <summary>The function's name for a column. Always the first of two names.</summary>
    public static string NameOf(AggregateFunction function) => function == AggregateFunction.Average ? "Average" : $"{function}";

    public object? Compute(IReadOnlyList<IReadOnlyList<object?>> all)
    {
        var rows = _where is null ? all : [.. all.Where(_where)];
        if (_objects is not null)
        {
            return ToJson(writer =>
            {
                foreach (var row in rows)
                {
                    ToJsonTask.WriteRow(writer, _objects, [.. _objectColumns.Select(c => row[c])]);
                }
            });
        }

        if (_column is not { } column)
        {
            return (long)rows.Count;
        }

        var values = rows.Select(r => r[column]).OfType<object>();
        return _function switch
        {
            AggregateFunction.Count => values.LongCount(),
            AggregateFunction.CountDistinct => (long)ByValue(values).Count,
            AggregateFunction.Min => values.Aggregate((object?)null, (a, b) => a is null || Cell.Compare(b, a, _ignoreCase) < 0 ? b : a),
            AggregateFunction.Max => values.Aggregate((object?)null, (a, b) => a is null || Cell.Compare(b, a, _ignoreCase) > 0 ? b : a),
            AggregateFunction.Concatenate => values.Any() ? string.Join(_separator, values.Select(Cell.ToText)) : null,
            AggregateFunction.Sum => values.Aggregate((object?)null, Add),
            AggregateFunction.Median => Median([.. values.Select(v => Cell.ChangeType(v, OutputType)!).Order()]),
            AggregateFunction.Mode => MostFrequent(values).FirstOrDefault(),
            AggregateFunction.Modes => ToJson(MostFrequent(values)),
            AggregateFunction.First => values.FirstOrDefault(),
            AggregateFunction.Last => values.LastOrDefault(),
            AggregateFunction.StandardDeviationSample => Deviation(values, less: 1),
            AggregateFunction.StandardDeviationPopulation => Deviation(values, less: 0),
            AggregateFunction.JsonArray => ToJson(values),
            _ => Average(values),
        };
    }

    private static object Add(object? sum, object value) => (sum, value) switch
    {
        (null, _) => value,
        (long a, long b) => checked(a + b),
        (decimal a, decimal b) => a + b,
        _ => (double)sum + (double)value,
    };

    private static object? Median(object[] sorted)
    {
        if (sorted.Length == 0)
        {
            return null;
        }

        var (low, high) = (sorted[(sorted.Length - 1) / 2], sorted[sorted.Length / 2]);
        return low is decimal a ? ReferenceEquals(low, high) ? low : (a + (decimal)high) / 2 : ((double)low + (double)high) / 2;
    }

    // Welford's method: one pass, without the large intermediate sums that lose digits.
    private static object? Deviation(IEnumerable<object> values, int less)
    {
        var (count, mean, squares) = (0L, 0d, 0d);
        foreach (var value in values.Select(v => (double)Cell.ChangeType(v, ColumnType.Double)!))
        {
            count++;
            var distance = value - mean;
            mean += distance / count;
            squares += distance * (value - mean);
        }

        return count <= less ? null : Math.Sqrt(squares / (count - less));
    }

    private static string ToJson(IEnumerable<object> values) => ToJson(writer =>
    {
        foreach (var value in values)
        {
            TableJsonConverter.WriteCell(writer, value);
        }
    });

    private static string ToJson(Action<Utf8JsonWriter> writeItems)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            writeItems(writer);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private object? Average(IEnumerable<object> values)
    {
        var count = values.LongCount();
        return values.Select(v => Cell.ChangeType(v, OutputType)!).Aggregate((object?)null, Add) switch
        {
            null => null,
            decimal sum => sum / count,
            var sum => (double)sum / count,
        };
    }

    /// <summary>The different values with how often each appears, in the order in which they first do.</summary>
    private OrderedDictionary<object?[], long> ByValue(IEnumerable<object> values)
    {
        var counts = new OrderedDictionary<object?[], long>(new CellsComparer(_ignoreCase));
        foreach (var value in values)
        {
            object?[] key = [value];
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return counts;
    }

    private IEnumerable<object> MostFrequent(IEnumerable<object> values)
    {
        var counts = ByValue(values);
        var most = counts.Values.DefaultIfEmpty().Max();
        return counts.Where(c => c.Value == most).Select(c => c.Key[0]!);
    }
}
