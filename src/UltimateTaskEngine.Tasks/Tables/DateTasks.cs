namespace UltimateTaskEngine.Tasks;

/// <summary>A part of a date or time.</summary>
public enum DateUnit
{
    /// <summary>The year.</summary>
    Year,

    /// <summary>The month, 1 to 12.</summary>
    Month,

    /// <summary>The day of the month.</summary>
    Day,

    /// <summary>The hour, 0 to 23.</summary>
    Hour,

    /// <summary>The minute.</summary>
    Minute,

    /// <summary>The second.</summary>
    Second,
}

/// <summary>Input for <see cref="DatePartTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">The date column.</param>
/// <param name="Part">The part to take.</param>
/// <param name="Name">The new column's name. Leave out for a name such as <c>Year_Ordered</c>.</param>
public sealed record DatePartInput(Table Table, string Column, DateUnit Part, string? Name = null);

/// <summary>Adds a column with one part of a date, such as the year. Times in UTC give the part in UTC.</summary>
[TaskType("table.date-part")]
public sealed class DatePartTask : ITask<DatePartInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(DatePartInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var index = Dates.Find(table, input.Column, input.Part);
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add([.. row, Dates.ToTime(row[index]) is { } time ? Dates.Part(time, input.Part) : null]);
        }

        var name = input.Name ?? $"{input.Part}_{table.Columns[index].Name}";
        return Task.FromResult(Table.FromChecked([.. table.Columns, new Column(name, ColumnType.Integer)], rows));
    }
}

/// <summary>Input for <see cref="DateAddTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">The date column.</param>
/// <param name="Amount">How much to add. Negative goes back.</param>
/// <param name="Unit">What the amount counts.</param>
/// <param name="Name">The name of a new column for the result. Leave out to change the column itself.</param>
public sealed record DateAddInput(Table Table, string Column, int Amount, DateUnit Unit, string? Name = null);

/// <summary>Moves dates forward or back. A month after 31 January is the last day of February.</summary>
[TaskType("table.date-add")]
public sealed class DateAddTask : ITask<DateAddInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(DateAddInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var index = Dates.Find(table, input.Column, input.Unit);
        var type = table.Columns[index].Type;
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object? moved;
            try
            {
                moved = Dates.ToTime(row[index]) is { } time ? Cell.ChangeType(Dates.Add(time, input.Amount, input.Unit), type) : null;
            }
            catch (ArgumentOutOfRangeException exception)
            {
                throw new InvalidDataException(
                    $"In row {rows.Count + 1}, column '{input.Column}': the result is outside the years 1 to 9999.", exception);
            }

            object?[] copy = input.Name is null ? [.. row] : [.. row, null];
            copy[input.Name is null ? index : ^1] = moved;
            rows.Add(copy);
        }

        return Task.FromResult(Table.FromChecked(
            input.Name is null ? table.Columns : [.. table.Columns, new Column(input.Name, type)], rows));
    }
}

/// <summary>What the date tasks share.</summary>
internal static class Dates
{
    public static int Find(Table table, string column, DateUnit unit)
    {
        if (!Enum.IsDefined(unit))
        {
            throw new ArgumentException($"Unknown date unit {unit}.");
        }

        var index = table.IndexOf(column);
        return table.Columns[index].Type switch
        {
            ColumnType.DateTime => index,
            ColumnType.Date when unit is DateUnit.Year or DateUnit.Month or DateUnit.Day => index,
            ColumnType.Date => throw new ArgumentException(
                $"Column '{column}' holds dates without a time, so {unit} doesn't work. Convert it to DateTime with table.select first."),
            var other => throw new ArgumentException($"Column '{column}' holds {other}, not dates."),
        };
    }

    public static DateTime? ToTime(object? cell) =>
        cell is DateOnly date ? date.ToDateTime(TimeOnly.MinValue) : (DateTime?)cell;

    public static long Part(DateTime time, DateUnit part) => part switch
    {
        DateUnit.Year => time.Year,
        DateUnit.Month => time.Month,
        DateUnit.Day => time.Day,
        DateUnit.Hour => time.Hour,
        DateUnit.Minute => time.Minute,
        _ => time.Second,
    };

    public static DateTime Add(DateTime time, int amount, DateUnit unit) => unit switch
    {
        DateUnit.Year => time.AddYears(amount),
        DateUnit.Month => time.AddMonths(amount),
        DateUnit.Day => time.AddDays(amount),
        DateUnit.Hour => time.AddHours(amount),
        DateUnit.Minute => time.AddMinutes(amount),
        _ => time.AddSeconds(amount),
    };

    /// <summary>When the period that a time is in started. Keeps whether it's UTC.</summary>
    public static DateTime StartOf(DateTime time, Period period, DayOfWeek weekStart = DayOfWeek.Monday)
    {
        var day = time.Date;
        return period switch
        {
            Period.Year => day.AddDays(1 - day.DayOfYear),
            Period.Quarter => day.AddDays(1 - day.Day).AddMonths(-((day.Month - 1) % 3)),
            Period.Month => day.AddDays(1 - day.Day),

            // The very first days of the calendar have no week start before them.
            Period.Week => ((day.DayOfWeek - weekStart + 7) % 7) is var past && (day - DateTime.MinValue.Date).Days >= past ? day.AddDays(-past) : day,
            Period.Day => day,
            _ => day.AddHours(time.Hour),
        };
    }

    /// <summary>When a day starts in a time zone, in UTC. That isn't always midnight.</summary>
    public static DateTime StartOfDay(DateTime day, TimeZoneInfo zone)
    {
        var start = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified);

        // In some places the clocks go forward at midnight, so the day starts at 1:00.
        while (zone.IsInvalidTime(start))
        {
            start = start.AddMinutes(15);
        }

        // In others they go back to before midnight or at it, so it happens twice. The day starts with the first.
        return zone.IsAmbiguousTime(start)
            ? DateTime.SpecifyKind(start - zone.GetAmbiguousTimeOffsets(start).Max(), DateTimeKind.Utc)
            : TimeZoneInfo.ConvertTimeToUtc(start, zone);
    }

    /// <exception cref="ArgumentException">There is no such time zone.</exception>
    public static TimeZoneInfo FindZone(string name) => TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone)
        ? zone
        : throw new ArgumentException($"There is no time zone '{name}'. Use a name such as Europe/Berlin or UTC.");

    /// <summary>How many whole units have passed, negative if the end comes first. Fits with <see cref="Add"/>.</summary>
    public static long Difference(DateTime start, DateTime end, DateUnit unit)
    {
        if (end < start)
        {
            return -Difference(end, start, unit);
        }

        if (unit is DateUnit.Year or DateUnit.Month)
        {
            var months = ((end.Year - start.Year) * 12) + end.Month - start.Month;
            months -= start.AddMonths(months) > end ? 1 : 0;
            return unit == DateUnit.Year ? months / 12 : months;
        }

        return (end.Ticks - start.Ticks) / unit switch
        {
            DateUnit.Day => TimeSpan.TicksPerDay,
            DateUnit.Hour => TimeSpan.TicksPerHour,
            DateUnit.Minute => TimeSpan.TicksPerMinute,
            _ => TimeSpan.TicksPerSecond,
        };
    }
}
