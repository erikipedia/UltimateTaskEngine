namespace UltimateTaskEngine.Tasks;

/// <summary>A stretch of time that has a start.</summary>
public enum Period
{
    /// <summary>From 1 January.</summary>
    Year,

    /// <summary>From 1 January, April, July or October.</summary>
    Quarter,

    /// <summary>From the first of the month.</summary>
    Month,

    /// <summary>From Monday, unless told otherwise.</summary>
    Week,

    /// <summary>From midnight.</summary>
    Day,

    /// <summary>From the full hour.</summary>
    Hour,
}

/// <summary>Input for <see cref="PeriodStartTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">The date column.</param>
/// <param name="Period">The period whose start is wanted.</param>
/// <param name="Name">The new column's name. Leave out for a name such as <c>StartOfMonth_Ordered</c>.</param>
/// <param name="WeekStart">The day on which weeks start.</param>
public sealed record PeriodStartInput(
    Table Table, string Column, Period Period, string? Name = null, DayOfWeek WeekStart = DayOfWeek.Monday);

/// <summary>
/// Adds a column with the start of each date's period, such as the first day of its month, to group by. Unlike the month's
/// number, it keeps the same months of different years apart.
/// </summary>
[TaskType("table.period-start")]
public sealed class PeriodStartTask : ITask<PeriodStartInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(PeriodStartInput input, TaskContext context, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(input.Period) || !Enum.IsDefined(input.WeekStart))
        {
            throw new ArgumentException($"Unknown period {input.Period} or day {input.WeekStart}.");
        }

        var table = input.Table;
        var index = Dates.Find(table, input.Column, input.Period == Period.Hour ? DateUnit.Hour : DateUnit.Day);
        var column = table.Columns[index];
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add([.. row, Dates.ToTime(row[index]) is { } time ? Cell.ChangeType(Dates.StartOf(time, input.Period, input.WeekStart), column.Type) : null]);
        }

        return Task.FromResult(Table.FromChecked(
            [.. table.Columns, column with { Name = input.Name ?? $"StartOf{input.Period}_{column.Name}" }], rows));
    }
}

/// <summary>Input for <see cref="ChangeTimeZoneTask"/>.</summary>
/// <param name="Table">The table.</param>
/// <param name="Column">The DateTime column.</param>
/// <param name="From">
/// The zone the times are in, as a fixed name such as <c>Europe/Berlin</c> or a column with names. Can be left out for
/// times that are marked as UTC.
/// </param>
/// <param name="To">The zone to convert to, also fixed or in a column. Leave out for UTC.</param>
/// <param name="Name">The name of a new column for the result. Leave out to change the column itself.</param>
public sealed record ChangeTimeZoneInput(Table Table, string Column, Operand? From = null, Operand? To = null, string? Name = null);

/// <summary>Converts times from one time zone to another. Only times in UTC are marked as such in the result.</summary>
/// <remarks>
/// When clocks go back, an hour happens twice; the second one, in standard time, is assumed. When they go forward, an hour
/// is skipped, and a time in it is an error.
/// </remarks>
[TaskType("table.change-time-zone")]
public sealed class ChangeTimeZoneTask : ITask<ChangeTimeZoneInput, Table>
{
    /// <inheritdoc/>
    public Task<Table> ExecuteAsync(ChangeTimeZoneInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var table = input.Table;
        var index = table.IndexOf(input.Column);
        if (table.Columns[index].Type != ColumnType.DateTime)
        {
            throw new ArgumentException($"Column '{input.Column}' holds {table.Columns[index].Type}, not DateTime.");
        }

        var from = input.From is null ? null : Zone(input.From, table);
        var to = input.To is null ? _ => TimeZoneInfo.Utc : Zone(input.To, table);
        var rows = new List<IReadOnlyList<object?>>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object?[] copy = input.Name is null ? [.. row] : [.. row, null];
            try
            {
                copy[input.Name is null ? index : ^1] = row[index] is DateTime time ? Convert(time, from?.Invoke(row), to(row)) : null;
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"In row {rows.Count + 1}, column '{input.Column}': {exception.Message}", exception);
            }

            rows.Add(copy);
        }

        return Task.FromResult(Table.FromChecked(
            input.Name is null ? table.Columns : [.. table.Columns, new Column(input.Name, ColumnType.DateTime)], rows));
    }

    private static DateTime Convert(DateTime time, TimeZoneInfo? from, TimeZoneInfo to)
    {
        if (time.Kind == DateTimeKind.Utc)
        {
            if (from is not null && !from.HasSameRules(TimeZoneInfo.Utc))
            {
                throw new ArgumentException($"'{Cell.ToText(time)}' is marked as UTC, so it can't be in {from.Id}.");
            }
        }
        else if (from is null)
        {
            throw new ArgumentException($"'{Cell.ToText(time)}' has no time zone. Say which one it's in with 'from'.");
        }
        else
        {
            time = from.IsInvalidTime(time)
                ? throw new ArgumentException($"'{Cell.ToText(time)}' doesn't exist in {from.Id}, because the clocks went forward.")
                : TimeZoneInfo.ConvertTimeToUtc(time, from);
        }

        return to.HasSameRules(TimeZoneInfo.Utc) ? time : DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(time, to), DateTimeKind.Unspecified);
    }

    private static Func<IReadOnlyList<object?>, TimeZoneInfo> Zone(Operand zone, Table table)
    {
        switch (zone)
        {
            case { Column: null, Value: { } value }:
                var one = Dates.FindZone(Cell.ToText(Cell.Infer(value).Value));
                return _ => one;

            case { Column: { } name, Value: null }:
                var index = table.IndexOf(name);
                var known = new Dictionary<string, TimeZoneInfo>();
                return row =>
                {
                    var id = row[index] is { } cell ? Cell.ToText(cell) : throw new ArgumentException($"There is no time zone in column '{name}'.");
                    return known.TryGetValue(id, out var found) ? found : known[id] = Dates.FindZone(id);
                };

            default:
                throw new ArgumentException("A time zone needs either a column or a value.");
        }
    }
}

/// <summary>A range of days, by name.</summary>
public enum DateRangeName
{
    /// <summary>The day on which the run started.</summary>
    Today,

    /// <summary>The day before.</summary>
    Yesterday,

    /// <summary>From the start of the week up to today.</summary>
    ThisWeek,

    /// <summary>The whole week before this one.</summary>
    LastWeek,

    /// <summary>From the first of the month up to today.</summary>
    ThisMonth,

    /// <summary>The whole month before this one.</summary>
    LastMonth,

    /// <summary>From 1 January up to today.</summary>
    ThisYear,

    /// <summary>The whole year before this one.</summary>
    LastYear,

    /// <summary>Today and the 6 days before.</summary>
    Last7Days,

    /// <summary>Today and the 29 days before.</summary>
    Last30Days,

    /// <summary>This month up to today, and the 11 whole months before.</summary>
    Last12Months,
}

/// <summary>Input for <see cref="DateRangeTask"/>.</summary>
/// <param name="Range">The range.</param>
/// <param name="TimeZone">The time zone whose days count, such as <c>America/Chicago</c>.</param>
/// <param name="WeekStart">The day on which weeks start.</param>
public sealed record DateRangeInput(DateRangeName Range, string TimeZone = "UTC", DayOfWeek WeekStart = DayOfWeek.Monday);

/// <summary>A range of days. For times, use <c>&gt;= Start</c> and <c>&lt; End</c>.</summary>
/// <param name="FirstDay">The first day.</param>
/// <param name="LastDay">The last day, which belongs to the range.</param>
/// <param name="Start">When the first day starts, in UTC.</param>
/// <param name="End">When the day after the last one starts, in UTC. It doesn't belong to the range.</param>
public sealed record DateRange(DateOnly FirstDay, DateOnly LastDay, DateTime Start, DateTime End);

/// <summary>
/// Turns a name such as "last month" into dates and times, for a query, a web request or a filter: with a step named
/// <c>range</c>, <c>range.start</c> and <c>range.end</c>. "Today" is the day on which the run started.
/// </summary>
[TaskType("date.range")]
public sealed class DateRangeTask : ITask<DateRangeInput, DateRange>
{
    /// <inheritdoc/>
    public Task<DateRange> ExecuteAsync(DateRangeInput input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Find(input, context.RunStartedAt));

    internal static DateRange Find(DateRangeInput input, DateTimeOffset now)
    {
        if (!Enum.IsDefined(input.WeekStart))
        {
            throw new ArgumentException($"Unknown day {input.WeekStart}.");
        }

        var zone = Dates.FindZone(input.TimeZone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var week = Dates.StartOf(today, Period.Week, input.WeekStart);
        var month = Dates.StartOf(today, Period.Month);
        var year = Dates.StartOf(today, Period.Year);
        var (first, last) = input.Range switch
        {
            DateRangeName.Today => (today, today),
            DateRangeName.Yesterday => (today.AddDays(-1), today.AddDays(-1)),
            DateRangeName.ThisWeek => (week, today),
            DateRangeName.LastWeek => (week.AddDays(-7), week.AddDays(-1)),
            DateRangeName.ThisMonth => (month, today),
            DateRangeName.LastMonth => (month.AddMonths(-1), month.AddDays(-1)),
            DateRangeName.ThisYear => (year, today),
            DateRangeName.LastYear => (year.AddYears(-1), year.AddDays(-1)),
            DateRangeName.Last7Days => (today.AddDays(-6), today),
            DateRangeName.Last30Days => (today.AddDays(-29), today),
            DateRangeName.Last12Months => (month.AddMonths(-11), today),
            _ => throw new ArgumentException($"Unknown date range {input.Range}."),
        };
        return new DateRange(
            DateOnly.FromDateTime(first), DateOnly.FromDateTime(last), Dates.StartOfDay(first, zone), Dates.StartOfDay(last.AddDays(1), zone));
    }
}
