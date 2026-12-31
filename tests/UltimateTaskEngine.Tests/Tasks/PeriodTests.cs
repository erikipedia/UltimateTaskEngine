using System.Globalization;
using UltimateTaskEngine.Tasks;
using ColumnFormula = UltimateTaskEngine.Tasks.CalculateInput;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Starts of periods, time zones, and ranges of dates by name.</summary>
public sealed class PeriodTests : TaskRunner
{
    private static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(Period.Year, "2026-01-01")]
    [InlineData(Period.Quarter, "2026-10-01")]
    [InlineData(Period.Month, "2026-12-01")]
    [InlineData(Period.Week, "2026-12-14")]
    [InlineData(Period.Day, "2026-12-20")]
    public async Task Periods_start_on_a_date(Period period, string expected)
    {
        // 2026-12-20 is a Sunday.
        var table = NewTable("d:Date", [new DateOnly(2026, 12, 20)], [null]);

        Assert.Equal(
            [$"d,StartOf{period}_d", $"2026-12-20,{expected}", "NULL,NULL"],
            await RunToLines("table.period-start", new PeriodStartInput(table, "d", period)));
    }

    [Fact]
    public async Task Periods_of_times_keep_their_type()
    {
        var table = NewTable("t:DateTime", [Utc(2026, 5, 6, 7, 8)], [new DateTime(2026, 5, 6, 7, 8, 9)], [DateTime.MinValue]);

        var hours = await Run<Table>("table.period-start", new PeriodStartInput(table, "t", Period.Hour, "h"));
        Assert.Equal([Utc(2026, 5, 6, 7), new DateTime(2026, 5, 6, 7, 0, 0), DateTime.MinValue], hours.Rows.Select(r => (DateTime)r[1]!));
        Assert.Equal(DateTimeKind.Utc, ((DateTime)hours.Rows[0][1]!).Kind);

        // 2026-05-06 is a Wednesday, and the calendar's first day a Monday, so its week from Sunday starts before the calendar.
        var weeks = await Run<Table>("table.period-start", new PeriodStartInput(table, "t", Period.Week, WeekStart: DayOfWeek.Sunday));
        Assert.Equal([Utc(2026, 5, 3), new DateTime(2026, 5, 3), DateTime.MinValue], weeks.Rows.Select(r => (DateTime)r[1]!));

        await RunToError("table.period-start", new PeriodStartInput(NewTable("d:Date"), "d", Period.Hour));
        await RunToError("table.period-start", new PeriodStartInput(NewTable("d"), "d", Period.Day));
        Assert.Contains("Unknown period", (await RunToError("table.period-start", new PeriodStartInput(table, "t", (Period)9))).Message);
    }

    [Fact]
    public async Task Times_change_zones()
    {
        var table = NewTable("t:DateTime zone", [new DateTime(2026, 7, 1, 12, 0, 0), "Europe/Berlin"], [new DateTime(2026, 1, 1, 12, 0, 0), "America/Chicago"], [null, null]);
        async Task<DateTime?[]> Convert(Operand? from, Operand? to) =>
            [.. (await Run<Table>("table.change-time-zone", new ChangeTimeZoneInput(table, "t", from, to))).Rows.Select(r => (DateTime?)r[0])];

        Assert.Equal([Utc(2026, 7, 1, 10), Utc(2026, 1, 1, 18)], (await Convert(new("zone"), null))[..2]);
        Assert.Equal([Utc(2026, 7, 1, 17), Utc(2026, 1, 1, 18)], (await Convert(new(Value: "America/Chicago"), null))[..2]);
        var local = await Convert(new(Value: "UTC"), new("zone"));
        Assert.Equal([new DateTime(2026, 7, 1, 14, 0, 0), new DateTime(2026, 1, 1, 6, 0, 0), null], local);
        Assert.Equal(DateTimeKind.Unspecified, local[0]!.Value.Kind);

        var added = await Run<Table>("table.change-time-zone", new ChangeTimeZoneInput(NewTable("t:DateTime", [Utc(2026, 7, 1, 10)]), "t", To: new(Value: "Europe/Berlin"), Name: "local"));
        Assert.Equal([Utc(2026, 7, 1, 10), new DateTime(2026, 7, 1, 12, 0, 0)], added.Rows[0].Cast<DateTime>());
    }

    [Fact]
    public async Task Clock_changes_are_handled()
    {
        ChangeTimeZoneInput At(DateTime time) => new(NewTable("t:DateTime", [time]), "t", new(Value: "Europe/Berlin"));

        // In 2026, Berlin's clocks go forward on 29 March at 2:00 and back on 25 October at 3:00.
        Assert.Contains("doesn't exist in Europe/Berlin", (await RunToError("table.change-time-zone", At(new DateTime(2026, 3, 29, 2, 30, 0)))).Message);
        Assert.Equal(Utc(2026, 10, 25, 1, 30), (await Run<Table>("table.change-time-zone", At(new DateTime(2026, 10, 25, 2, 30, 0)))).Rows[0][0]);
    }

    [Fact]
    public async Task Zone_mistakes_are_explained()
    {
        var table = NewTable("t:DateTime zone", [new DateTime(2026, 1, 1), null]);
        async Task Fails(string expected, ChangeTimeZoneInput input) =>
            Assert.Contains(expected, (await RunToError("table.change-time-zone", input)).Message);

        await Fails("no time zone 'Mars/Base'", new(table, "t", new(Value: "Mars/Base")));
        await Fails("has no time zone. Say which one", new(table, "t"));
        await Fails("In row 1, column 't': There is no time zone in column 'zone'", new(table, "t", new("zone")));
        await Fails("either a column or a value", new(table, "t", new()));
        await Fails("holds Text, not DateTime", new(table, "zone", new(Value: "UTC")));
        await Fails("is marked as UTC", new(NewTable("t:DateTime", [Utc(2026, 1, 1)]), "t", new(Value: "Europe/Berlin")));
    }

    [Theory]
    [InlineData(DateRangeName.Today, "2026-03-01", "2026-03-01")]
    [InlineData(DateRangeName.Yesterday, "2026-02-28", "2026-02-28")]
    [InlineData(DateRangeName.ThisWeek, "2026-02-23", "2026-03-01")]
    [InlineData(DateRangeName.LastWeek, "2026-02-16", "2026-02-22")]
    [InlineData(DateRangeName.ThisMonth, "2026-03-01", "2026-03-01")]
    [InlineData(DateRangeName.LastMonth, "2026-02-01", "2026-02-28")]
    [InlineData(DateRangeName.ThisYear, "2026-01-01", "2026-03-01")]
    [InlineData(DateRangeName.LastYear, "2025-01-01", "2025-12-31")]
    [InlineData(DateRangeName.Last7Days, "2026-02-23", "2026-03-01")]
    [InlineData(DateRangeName.Last30Days, "2026-01-31", "2026-03-01")]
    [InlineData(DateRangeName.Last12Months, "2025-04-01", "2026-03-01")]
    public void Ranges_have_a_first_and_a_last_day(DateRangeName range, string first, string last)
    {
        // Sunday, 1 March. In Chicago it's still that day when UTC is on the next.
        var found = DateRangeTask.Find(new DateRangeInput(range, "America/Chicago"), new DateTimeOffset(2026, 3, 2, 3, 0, 0, TimeSpan.Zero));

        Assert.Equal((first, last), (found.FirstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), found.LastDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        Assert.Equal(found.FirstDay.ToDateTime(new TimeOnly(first is "2025-04-01" ? 5 : 6, 0)), found.Start);
        Assert.Equal(Utc(2026, 3, 2, 6) - (new DateOnly(2026, 3, 1).ToDateTime(default) - found.LastDay.ToDateTime(default)), found.End);
        Assert.Equal((DateTimeKind.Utc, DateTimeKind.Utc), (found.Start.Kind, found.End.Kind));
    }

    [Fact]
    public void Days_start_right_when_clocks_change_at_midnight()
    {
        static DateRange Day(string zone, DateTime now) => DateRangeTask.Find(new DateRangeInput(DateRangeName.Today, zone), new DateTimeOffset(now));

        // A day of 23 hours and one of 25.
        Assert.Equal((Utc(2026, 3, 28, 23), Utc(2026, 3, 29, 22)), (Day("Europe/Berlin", Utc(2026, 3, 29, 12)).Start, Day("Europe/Berlin", Utc(2026, 3, 29, 12)).End));
        Assert.Equal(25, (Day("Europe/Berlin", Utc(2026, 10, 25, 12)) is var day ? day.End - day.Start : default).TotalHours);

        // Havana's clocks go forward at 0:00 and back at 1:00, so midnight is skipped once and happens twice once.
        Assert.Equal(Utc(2025, 3, 9, 5), Day("America/Havana", Utc(2025, 3, 9, 15)).Start);
        Assert.Equal(Utc(2025, 11, 2, 4), Day("America/Havana", Utc(2025, 11, 2, 15)).Start);
    }

    [Fact]
    public async Task Ranges_fill_other_steps()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "range",
              "steps": [
                { "id": "table", "task": "table.from-csv", "input": { "fields": {
                    "text": { "from": "$input.csv" }, "columns": { "value": [{ "name": "t", "type": "dateTime" }] } } } },
                { "id": "range", "task": "date.range", "input": { "value": { "range": "yesterday" } } },
                { "id": "rows", "task": "table.filter", "input": { "fields": {
                    "table": { "from": "table" },
                    "conditions": { "list": [
                      { "fields": { "column": { "value": "t" }, "operator": { "value": "greaterThanOrEqual" }, "value": { "from": "range.start" } } },
                      { "fields": { "column": { "value": "t" }, "operator": { "value": "lessThan" }, "value": { "from": "range.end" } } }] } } } }
              ],
              "output": "rows"
            }
            """));
        var now = DateTime.UtcNow;
        var csv = $"t\n{now:yyyy-MM-ddTHH:mm:ssZ}\n{now.AddDays(-1):yyyy-MM-ddTHH:mm:ssZ}\n{now.AddDays(-3):yyyy-MM-ddTHH:mm:ssZ}\n";

        var result = await Fixture.Engine.Submit(pipeline, new Dictionary<string, object?> { ["csv"] = csv }).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal(now.AddDays(-1).Date, ((DateTime)Assert.Single(result.GetOutput<Table>().Rows)[0]!).Date);
    }

    [Fact]
    public async Task Range_mistakes_are_explained()
    {
        Assert.Contains("no time zone 'x'", (await RunToError("date.range", new DateRangeInput(DateRangeName.Today, "x"))).Message);
        Assert.Contains("Unknown date range", (await RunToError("date.range", new DateRangeInput((DateRangeName)99))).Message);
    }

    [Theory]
    [InlineData("WITHTIME(d, '14:30')", "2026-05-06T14:30:00")]
    [InlineData("WITHTIME(d, clock)", "2026-05-06T07:08:09")]
    [InlineData("WITHTIME(d, '2:30 PM', 'h:mm tt')", "2026-05-06T14:30:00")]
    [InlineData("WITHTIME(d, t)", "2026-05-06T23:59:00")]
    [InlineData("WITHTIME(t, clock)", "2025-01-01T07:08:09")]
    public async Task A_date_and_a_time_become_one(string formula, string expected)
    {
        var table = NewTable("d:Date clock t:DateTime", [new DateOnly(2026, 5, 6), "7:08:09", new DateTime(2025, 1, 1, 23, 59, 0)], [null, null, null]);

        var result = await Run<Table>("table.calculate", new ColumnFormula(table, "r", formula));

        Assert.Equal(DateTime.Parse(expected, CultureInfo.InvariantCulture), result.Rows[0][3]);
        Assert.Null(result.Rows[1][3]);
        Assert.Equal(ColumnType.DateTime, result.Columns[3].Type);
    }

    [Fact]
    public async Task A_time_that_is_none_is_an_error() =>
        Assert.Contains("'25:00' isn't a time such as 14:30", (await RunToError(
            "table.calculate", new ColumnFormula(NewTable("d:Date", [new DateOnly(2026, 5, 6)]), "r", "WITHTIME(d, '25:00')"))).Message);
}
