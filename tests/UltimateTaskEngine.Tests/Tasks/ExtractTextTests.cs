using System.Diagnostics;
using System.Globalization;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

public class ExtractTextTests : TaskRunner
{
    private const string Mail = """
        Hello,

        Thank you for your order.
        Order Id:   00123
        order date : 12/31/2026
        Customer: Ann  Lee
        Notes:
        Total: $1,234.50 (paid)
        Order Id: 00456
        """;

    [Fact]
    public async Task Each_text_gives_a_row_and_each_value_a_column()
    {
        var table = NewTable("id:Integer body from", [1L, Mail, "a@example.com"], [2L, "Nothing here", "b@example.com"], [3L, null, "c@example.com"]);
        TextValue[] values =
        [
            new("orderId", "Order Id: {number}", Type: ColumnType.Text),
            new("ordered", "Order Date: {date}"),
            new("customer", "Customer: {text}"),
            new("notes", "Notes: {text}"),
            new("total", "Total: ${number}"),
        ];

        var lines = await RunToLines("table.extract-text", new ExtractTextInput(table, "body", values, "en-US"));

        Assert.Equal(
            [
                "id,orderId,ordered,customer,notes,total,from",
                "1,00123,2026-12-31,Ann  Lee,NULL,1234.50,a@example.com",
                "2,NULL,NULL,NULL,NULL,NULL,b@example.com",
                "3,NULL,NULL,NULL,NULL,NULL,c@example.com",
            ],
            lines);
    }

    [Fact]
    public async Task The_text_can_stay()
    {
        var table = NewTable("body", ["Id: 5"]);

        var lines = await RunToLines("table.extract-text", new ExtractTextInput(table, "body", [new("id", "Id: {number}", Type: ColumnType.Integer)], KeepColumn: true));

        Assert.Equal(["body,id", "Id: 5,5"], lines);
    }

    [Theory]
    [InlineData("Id: {text}", "Paid: 5", null)] // Not the end of another word.
    [InlineData("Id: {text}", "ID:5", "5")]
    [InlineData("Id: {text}", "Id\u00a0:\u00a0 5 ", "5")]
    [InlineData("Order Id: {text}", "OrderId: 5", null)]
    [InlineData("Order Id: {text}", "Order \t Id: 5", "5")]
    [InlineData("Order {text}", "Orders shipped", null)]
    [InlineData("Order Id: {text}", "Order\nId: 5", null)]
    [InlineData("Id: {text}", "Id:\nName: x", null)] // The next line isn't the value.
    [InlineData("Id:\n{text}", "Id:\r\n\r\n  5\r\nName: x", "5")]
    [InlineData("Id: {text}", "Id:\nId: 6", "6")] // An empty one doesn't count.
    [InlineData("Id: {TEXT} is", "id: this one is late", "this one")]
    [InlineData("Id: {text}, thanks", "Id: 5 , thanks", "5")]
    [InlineData("{text} is late", "Order 5 is late", "Order 5")]
    [InlineData("{text} is late", "Order 5 is lately", null)]
    [InlineData("a.b (x)* {text}", "a.b (x)* 5", "5")] // Nothing in it is a pattern.
    [InlineData("a.b {text}", "axb 5", null)]
    [InlineData("Größe: {text}", "GRÖSSE: 5, größe: 6", "6")]
    [InlineData("{x} and {text} 5", "", "error")]
    [InlineData("Id:", "", "error")]
    [InlineData("{text}", "", "error")]
    [InlineData("{word}: {text}", "", "error")]
    public void Words_around_the_value_say_where_it_is(string find, string text, string? expected)
    {
        if (expected == "error")
        {
            Assert.Throws<ArgumentException>(() => Find(new TextValue("a", find), text));
            return;
        }

        Assert.Equal(expected, Find(new TextValue("a", find), text));
    }

    [Theory]
    [InlineData(null, "5", "5")]
    [InlineData(null, "-1234.50 EUR", "-1234.50")]
    [InlineData(null, "−5", "-5")]
    [InlineData(null, "+.5.", "0.5")]
    [InlineData(null, "5%", "5")]
    [InlineData(null, "1,234", "error")] // Means different numbers in different countries.
    [InlineData(null, "1.2.3", "error")]
    [InlineData(null, "none", null)]
    [InlineData(null, "12-345", null)] // An id, not the number 12.
    [InlineData(null, "123A", null)]
    [InlineData(null, "1.5kg", null)]
    [InlineData("en-US", "1,234,567.89", "1234567.89")]
    [InlineData("en-US", "5, 6", "5")]
    [InlineData("en-US", "1,23", "error")]
    [InlineData("en-US", "1.234,50", "error")]
    [InlineData("de-DE", "1.234,50", "1234.50")]
    [InlineData("de-DE", "1.234", "1234")]
    [InlineData("de-DE", "1.5", "error")]
    [InlineData("fr-FR", "1 234 567,89 €", "1234567.89")]
    [InlineData("fr-FR", "1\u202f234,5", "1234.5")]
    [InlineData("fr-FR", "5 2026", "5")]
    [InlineData("de-CH", "1'234.50", "1234.50")]
    [InlineData("de-CH", "1’234.50", "1234.50")]
    [InlineData("en-IN", "12,34,567", "1234567")]
    public void Numbers_are_read_as_the_region_writes_them(string? region, string text, string? expected)
    {
        var value = new TextValue("a", "Total: {number}");
        if (expected == "error")
        {
            Assert.Throws<FormatException>(() => Find(value, $"Total: {text}", region));
            return;
        }

        Assert.Equal(expected, Cell.ToText(Find(value, $"Total: {text}", region)) is { Length: > 0 } found ? found : null);
    }

    [Fact]
    public void Words_can_touch_the_number()
    {
        Assert.Equal(5m, Find(new TextValue("a", "{number}kg"), "about 5 kg"));
        Assert.Equal(1.5m, Find(new TextValue("a", "Weight {number} kg"), "weight 1.5 kg"));
        Assert.Null(Find(new TextValue("a", "{number} items"), "12-5 items"));
        Assert.Equal(7L, Find(new TextValue("a", "#{number}", Type: ColumnType.Integer), "Ticket #7: x"));
        Assert.Throws<FormatException>(() => Find(new TextValue("a", "#{number}", Type: ColumnType.Integer), "#7.5"));
    }

    [Theory]
    [InlineData(null, "2026-12-31", "2026-12-31")]
    [InlineData(null, "2026-12-31T23:30:00-05:00", "2026-12-31")]
    [InlineData(null, "2026-12-31, by post", "2026-12-31")]
    [InlineData(null, "12/31/2026", "error")]
    [InlineData(null, "2026-02-31", "error")]
    [InlineData(null, "tomorrow", null)]
    [InlineData("en-US", "2026-12-31", "2026-12-31")]
    [InlineData("en-US", "1/5/2026", "2026-01-05")]
    [InlineData("en-US", "01/05/26", "2026-01-05")]
    [InlineData("en-US", "31/12/2026", "error")]
    [InlineData("en-US", "January 5, 2026 at noon", "2026-01-05")]
    [InlineData("en-US", "Mon, 5 Jan 2026 10:00:00 +0200", "2026-01-05")]
    [InlineData("en-US", "Tue, 5 Jan 2026", "error")] // It was a Monday.
    [InlineData("en-US", "5 Jan 10:00", "error")] // Not 2010.
    [InlineData("en-GB", "1/5/2026", "2026-05-01")]
    [InlineData("de-DE", "5.1.2026", "2026-01-05")]
    [InlineData("de-DE", "5. Januar 2026", "2026-01-05")]
    [InlineData("nl-NL", "5 januari 2026", "2026-01-05")]
    public void Dates_are_read_as_the_region_writes_them(string? region, string text, string? expected)
    {
        var value = new TextValue("a", "Date: {date}");
        if (expected == "error")
        {
            Assert.Throws<FormatException>(() => Find(value, $"Date: {text}", region));
            return;
        }

        Assert.Equal(expected is null ? null : DateOnly.ParseExact(expected, "yyyy-MM-dd"), Find(value, $"Date: {text}", region));
    }

    [Theory]
    [InlineData(null, "2026-01-05 15:04", "2026-01-05T15:04:00")]
    [InlineData(null, "2026-01-05T15:04:00+02:00.", "2026-01-05T13:04:00Z")]
    [InlineData(null, "2026-01-05", "2026-01-05T00:00:00")]
    [InlineData(null, "2026-01-05 25:00", "error")]
    [InlineData("en-US", "1/5/2026 3:04 PM", "2026-01-05T15:04:00")]
    [InlineData("en-US", "1/5/2026 3:04\u202fPM", "2026-01-05T15:04:00")]
    [InlineData("en-US", "Jan 5, 2026 3:04 pm sharp", "2026-01-05T15:04:00")]
    [InlineData("en-US", "Jan 5, 2026 at 3pm", "error")] // Not midnight.
    [InlineData("en-US", "Jan 5, 2026, for 3 people", "2026-01-05T00:00:00")]
    [InlineData("en-US", "Jan 5, 2026 15:04 +0200", "error")]
    [InlineData("en-GB", "5/1/2026 15:04:05", "2026-01-05T15:04:05")]
    [InlineData("de-DE", "5.1.2026 15:04", "2026-01-05T15:04:00")]
    [InlineData("de-DE", "5.1.2026 3:04 PM", "2026-01-05T15:04:00")]
    public void Times_are_read_as_the_region_writes_them(string? region, string text, string expected)
    {
        var value = new TextValue("a", "Date: {date}", Type: ColumnType.DateTime);
        if (expected == "error")
        {
            Assert.Throws<FormatException>(() => Find(value, $"Date: {text}", region));
            return;
        }

        Assert.Equal(expected, ((DateTime)Find(value, $"Date: {text}", region)!).ToString("yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_date_can_have_a_format_or_stay_text()
    {
        Assert.Equal(new DateOnly(2026, 1, 5), Find(new TextValue("a", "On {date}", Format: "yyyyMMdd"), "On 20260105."));
        Assert.Equal(new DateOnly(2026, 1, 5), Find(new TextValue("a", "On {date}", Format: "dd/MM/yyyy"), "On 05/01/2026", "de-DE"));
        Assert.Throws<FormatException>(() => Find(new TextValue("a", "On {date}", Format: "dd/MM/yyyy"), "On 5/1/2026"));
        Assert.Throws<FormatException>(() => // Not 3:04 in the morning.
            Find(new TextValue("a", "On {date}", Type: ColumnType.DateTime, Format: "yyyy-MM-dd H:mm"), "On 2026-01-05 3:04 PM"));
        Assert.Equal("5 Jan 2026", Find(new TextValue("a", "On {date}", Type: ColumnType.Text), "On 5 Jan 2026 in town", "en-US"));
    }

    [Theory]
    [InlineData(WhichValue.First, "00123")]
    [InlineData(WhichValue.Last, "00456")]
    public void One_of_several_is_taken(WhichValue which, string expected) =>
        Assert.Equal(expected, Find(new TextValue("a", "Order Id: {number}", Type: ColumnType.Text, Which: which), Mail));

    [Fact]
    public async Task Several_can_be_an_error()
    {
        var input = new ExtractTextInput(NewTable("body", ["x"], [Mail]), "body", [new("id", "Order Id: {number}", Which: WhichValue.Fail)]);

        var error = await RunToError("table.extract-text", input with { Unreadable = UnreadableValue.Null });

        Assert.IsType<InvalidDataException>(error);
        Assert.Equal("In row 2, value 'id': It's in the text more than once.", error.Message);
    }

    [Fact]
    public async Task An_unreadable_value_is_an_error_or_null()
    {
        var input = new ExtractTextInput(
            NewTable("body", ["Date: 31 February"], ["Date: 2026-01-05"]), "body", [new("date", "Date: {date}")]);

        var error = await RunToError("table.extract-text", input);
        var lines = await RunToLines("table.extract-text", input with { Unreadable = UnreadableValue.Null });

        Assert.IsType<InvalidDataException>(error);
        Assert.StartsWith("In row 1, value 'date': '31 February' ", error.Message, StringComparison.Ordinal);
        Assert.Equal(["date", "NULL", "2026-01-05"], lines);
    }

    [Theory]
    [InlineData(@"[A-Z]{2}-\d+", "ab-12")]
    [InlineData(@"ref (\w+)-(\d+)", "AB")]
    [InlineData(@"(ref) (?<value>\S+)", "AB-12")]
    [InlineData(@"^second (.+)$", "line")]
    [InlineData(@"nothing (.+)", null)]
    public void A_pattern_finds_harder_values(string pattern, string? expected) =>
        Assert.Equal(expected, Find(new TextValue("a", Pattern: pattern), "it's ab-12\r\nSecond line\r\nREF AB-12"));

    [Fact]
    public void A_pattern_can_give_other_types()
    {
        Assert.Equal(1234.5m, Find(new TextValue("a", Pattern: "for (.+?) euro", Type: ColumnType.Decimal), "for 1.234,5 euro", "de-DE"));
        Assert.Equal(new DateOnly(2026, 1, 5), Find(new TextValue("a", Pattern: @"\d{8}", Type: ColumnType.Date, Format: "yyyyMMdd"), "a 20260105"));
        Assert.Throws<FormatException>(() => Find(new TextValue("a", Pattern: "on (.+)", Type: ColumnType.Date), "on 2026-01-05 or so"));
        Assert.Equal(true, Find(new TextValue("a", "Paid: {text}", Type: ColumnType.Boolean), "Paid: TRUE"));
    }

    [Fact]
    public void A_pattern_that_takes_forever_is_stopped()
    {
        var clock = Stopwatch.StartNew();

        var error = Assert.Throws<InvalidDataException>(() => Find(new TextValue("a", Pattern: "^(a+)+$"), new string('a', 60) + "b"));

        Assert.Contains("took more than 2 seconds", error.Message, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Long_texts_are_no_problem()
    {
        var text = string.Concat(Enumerable.Repeat("Id: \n" + new string(' ', 1000) + "Id 5 : x\n", 2000)) + "Id: 7 done";

        Assert.Equal("7", Find(new TextValue("a", "Id: {text} done"), text));
        Assert.Equal(7m, Find(new TextValue("a", "Id: {number}"), text));
    }

    [Fact]
    public async Task Wrong_settings_are_errors()
    {
        var table = NewTable("body n:Integer", ["x", 1L]);
        ExtractTextInput[] wrong =
        [
            new(table, "n", [new("a", "a {text}")]),
            new(table, "body", []),
            new(table, "body", [new("a")]),
            new(table, "body", [new("a", "a {text}", "a")]),
            new(table, "body", [new("a", Pattern: "(")]),
            new(table, "body", [new("a", "a {number}", Type: ColumnType.Date)]),
            new(table, "body", [new("a", "a {date}", Type: ColumnType.Integer)]),
            new(table, "body", [new("a", "a {number}", Format: "yyyy")]),
            new(table, "body", [new("a", "a {text}", Which: (WhichValue)9)]),
            new(table, "body", [new("a", "a {text}")], "xx-nowhere"),
        ];

        foreach (var input in wrong)
        {
            Assert.IsAssignableFrom<ArgumentException>(await RunToError("table.extract-text", input));
        }
    }

    private static object? Find(TextValue value, string text, string? region = null) =>
        new TextFinder(value, new TextValueReader(region)).Find(text.ReplaceLineEndings("\n"));
}
