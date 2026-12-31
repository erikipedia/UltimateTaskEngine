using System.Text.Json.Serialization;

namespace UltimateTaskEngine.Tasks;

/// <summary>What a column holds. Every column can also hold nulls.</summary>
public enum ColumnType
{
    /// <summary>Text, as <see cref="string"/>.</summary>
    Text,

    /// <summary>Whole numbers, as <see cref="long"/>.</summary>
    Integer,

    /// <summary>Exact decimal numbers such as money, as <see cref="decimal"/>.</summary>
    Decimal,

    /// <summary>Approximate numbers such as measurements, as <see cref="double"/>.</summary>
    Double,

    /// <summary>True or false, as <see cref="bool"/>.</summary>
    Boolean,

    /// <summary>A date without a time, as <see cref="DateOnly"/>.</summary>
    Date,

    /// <summary>
    /// A date and time, as <see cref="System.DateTime"/>. It's either UTC or has no time zone; local times
    /// are converted to UTC, so results don't depend on the machine.
    /// </summary>
    DateTime,
}

/// <summary>A column of a <see cref="Table"/>.</summary>
/// <param name="Name">The name. Case is ignored when looking it up.</param>
/// <param name="Type">What it holds.</param>
public sealed record Column(string Name, ColumnType Type = ColumnType.Text);

/// <summary>Rows of typed columns. Never changes once created, so steps can share one safely.</summary>
/// <remarks>
/// As JSON: <c>{ "columns": [{ "name": "id", "type": "integer" }], "rows": [[1], [2]] }</c>.
/// </remarks>
[JsonConverter(typeof(TableJsonConverter))]
public sealed class Table
{
    private readonly Dictionary<string, int> _indexes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates a table.</summary>
    /// <param name="columns">The columns. Their names must differ by more than case.</param>
    /// <param name="rows">The rows, each with one value per column, in order. They're copied.</param>
    /// <exception cref="ArgumentException">A name is missing or used twice, or a value doesn't fit its column.</exception>
    public Table(IEnumerable<Column> columns, IEnumerable<IReadOnlyList<object?>> rows)
        : this([.. columns ?? throw new ArgumentNullException(nameof(columns))], [])
    {
        ArgumentNullException.ThrowIfNull(rows);
        Rows = [.. rows.Select(CheckRow)];
    }

    private Table(Column[] columns, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        for (var i = 0; i < columns.Length; i++)
        {
            // It can come from JSON, so it can be null.
            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
            if (string.IsNullOrWhiteSpace(columns[i]?.Name))
            {
                throw new ArgumentException($"Column {i + 1} has no name.", nameof(columns));
            }

            if (!Enum.IsDefined(columns[i].Type))
            {
                throw new ArgumentException($"Column '{columns[i].Name}' has an unknown type.", nameof(columns));
            }

            if (!_indexes.TryAdd(columns[i].Name, i))
            {
                throw new ArgumentException($"More than one column is named '{columns[i].Name}'.", nameof(columns));
            }
        }

        Columns = Array.AsReadOnly(columns);
        Rows = rows;
    }

    /// <summary>The columns, in order.</summary>
    public IReadOnlyList<Column> Columns { get; }

    /// <summary>The rows, in order. Each has one value per column.</summary>
    public IReadOnlyList<IReadOnlyList<object?>> Rows { get; }

    /// <summary>Gets one value.</summary>
    /// <param name="row">The row's position, starting at 0.</param>
    /// <param name="column">The column's name.</param>
    /// <returns>The value, or null.</returns>
    /// <exception cref="ArgumentException">There is no such column.</exception>
    public object? this[int row, string column] => Rows[row][IndexOf(column)];

    /// <summary>Finds a column.</summary>
    /// <param name="column">The column's name. Case is ignored.</param>
    /// <returns>Its position, starting at 0.</returns>
    /// <exception cref="ArgumentException">There is no such column.</exception>
    public int IndexOf(string column) => TryIndexOf(column) ?? throw new ArgumentException(
        $"There is no column '{column}'. The columns are: {string.Join(", ", Columns.Select(c => $"'{c.Name}'"))}.", nameof(column));

    internal int? TryIndexOf(string? column) => column is not null && _indexes.TryGetValue(column, out var index) ? index : null;

    /// <summary>Creates a table from rows that are known to fit and that nobody will change. They aren't copied.</summary>
    internal static Table FromChecked(IEnumerable<Column> columns, IReadOnlyList<IReadOnlyList<object?>> rows) =>
        new([.. columns], rows);

    private IReadOnlyList<object?> CheckRow(IReadOnlyList<object?> row, int index)
    {
        // It can come from JSON, so it can be null.
        // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
        if (row?.Count != Columns.Count)
        {
            throw new ArgumentException($"Row {index + 1} has {row?.Count ?? 0} values, but there are {Columns.Count} columns.");
        }

        var cells = new object?[row.Count];
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i] = Cell.Fit(row[i], Columns[i].Type) ?? (row[i] is null
                ? null
                : throw new ArgumentException(
                    $"In row {index + 1}, column '{Columns[i].Name}' holds {Columns[i].Type}, not {row[i]!.GetType()}."));
        }

        return Array.AsReadOnly(cells);
    }
}
