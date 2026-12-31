using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>What templates can do: tables, nesting, formats and escaping, and how they explain mistakes.</summary>
public sealed class TemplateTests : TaskRunner
{
    private static readonly Table Orders = NewTable(
        "id:Integer shop total:Decimal ordered:Date paid:Boolean note",
        [1, "A & B", 1234.50m, new DateOnly(2026, 12, 1), true, null],
        [2, "<C>", 0.10m, new DateOnly(2026, 12, 24), false, "late"],
        [3, "D", null, null, null, ""]);

    private static readonly Table OrderLines = NewTable(
        "orderId:Integer item price:Double",
        [1, "Tea", 1.5],
        [2, "Cake", 2.0],
        [1, "Jam", 0.1]);

    private static readonly Dictionary<string, Table> Both = new() { ["orders"] = Orders, ["lines"] = OrderLines };

    private static readonly Dictionary<string, object?> Single = new()
    {
        ["who"] = "Ann",
        ["n"] = 1234.5m,
        ["Order total"] = 7,
        ["none"] = null,
        ["when"] = new DateTime(2026, 3, 4, 13, 5, 0),
        ["utc"] = new DateTime(2026, 7, 1, 3, 0, 0, DateTimeKind.Utc),
        ["share"] = 0.125m,
        ["html"] = "<b>\"x\" & 'y'</b>",
        ["big"] = 1e300,
        ["yes"] = true,
    };

    private Task<string> Fill(string template, string? region = null, TemplateFormat format = TemplateFormat.Text) =>
        Run<string>("text.template", new TextTemplateInput(template, Orders, Single, format, Both, region));

    private async Task Fails(string template, string expected, TemplateFormat format = TemplateFormat.Text) => Assert.Contains(
        expected, (await RunToError("text.template", new TextTemplateInput(template, Orders, Single, format, Both))).Message);

    // --- tables

    [Theory]
    [InlineData("{% for o in orders %}{{o.id}}:{% assign mine = lines | where: 'orderId', o.id %}{% for l in mine %} {{l.item}}{% endfor %}; {% endfor %}", "1: Tea Jam; 2: Cake; 3:; ")]
    [InlineData("{% for o in orders %}{% for l in lines %}{% if l.orderId == o.id %}{{o.id}}{{l.item}} {% endif %}{% endfor %}{% endfor %}", "1Tea 1Jam 2Cake ")]
    [InlineData("{{orders[0].shop}}|{{orders.first.SHOP}}|{{orders.last.id}}|{{orders[-2].id}}|{{ORDERS.size}}|{{orders | size}}", "A & B|A & B|3|2|3|3")]
    [InlineData("{% for c in lines.columns %}{{c}} {% endfor %}", "orderId item price ")]
    [InlineData("{% for r in lines %}{% for c in lines.columns %}{{r[c]}},{% endfor %}|{% endfor %}", "1,Tea,1.5,|2,Cake,2,|1,Jam,0.1,|")]
    [InlineData("{% for c in lines.first %}{{c[0]}}={{c[1]}} {% endfor %}", "orderId=1 item=Tea price=1.5 ")]
    [InlineData("{% for r in rows limit: 2 %}{{forloop.index}}{% unless forloop.last %},{% endunless %}{% endfor %}", "1,2")]
    [InlineData("{% assign s = lines | sort: 'price' %}{% for l in s %}{{l.item}} {% endfor %}", "Jam Tea Cake ")]
    [InlineData("{{lines | sum: 'price'}} {{orders | sum: 'total'}} {{lines | map: 'item' | join: '+'}} {{orders | map: 'total' | join: '; '}}", "3.6 1234.60 Tea+Cake+Jam 1234.50; 0.10; ")]
    [InlineData("{% assign p = orders | where: 'paid' %}{{p | size}} {% assign q = orders | where: 'shop', 'D' | where: 'id', 3 %}{{q | size}}", "1 1")]
    [InlineData("{% assign p = orders | where: 'id', none %}{{p | size}}", "0")]
    public async Task Tables_can_be_used_in_many_ways(string template, string expected) => Assert.Equal(expected, await Fill(template));

    [Fact]
    public async Task Columns_with_any_name_can_be_used()
    {
        var table = NewTable("size first", ["1", "2"]);
        table = new Table([.. table.Columns, new Column("Order total")], [["1", "2", "3"]]);

        Assert.Equal("1 2 3", await Run<string>("text.template", new TextTemplateInput(
            "{% for r in rows %}{{r.size}} {{r.first}} {{r['order total']}}{% endfor %}", table)));
        Assert.Equal("7", await Fill("{{values['Order total']}}"));
    }

    // --- values

    [Theory]
    [InlineData("{{who}} {{ WHO }} {{none}}|{{yes}}|{{when}}|{{utc}}|{{big}}", "Ann Ann |true|2026-03-04T13:05:00|2026-07-01T03:00:00Z|1E+300")]
    [InlineData("{{orders[1].total}} {{orders[1].total | times: 3}} {{orders[1].total | append: ' EUR'}} {{orders[0].ordered | prepend: 'on '}}", "0.10 0.30 0.10 EUR on 2026-12-01")]
    [InlineData("{% for o in orders %}{% if o.total > 100 %}big{% elsif o.total < 100 %}small{% else %}none{% endif %} {% endfor %}", "big small none ")]
    [InlineData("{% for o in orders %}{% if o.note == nil %}-{% else %}[{{o.note}}]{% endif %}{% if o.paid %}paid{% endif %}{% endfor %}", "-paid[late][]")]
    [InlineData("{% for o in orders %}{{o.note | default: 'x'}}{% endfor %}", "xlatex")]
    [InlineData("{% if orders[0].ordered < orders[1].ordered %}earlier{% endif %}", "earlier")]
    [InlineData("{% case who %}{% when 'Ann' %}A{% else %}B{% endcase %}{% comment %}no{% endcomment %}", "A")]
    [InlineData("{% capture x %}[{{who}}]{% endcapture %}{{x}} {{who | upcase}}", "[Ann] ANN")]
    public async Task Values_are_written_as_cells_are(string template, string expected) => Assert.Equal(expected, await Fill(template));

    // --- formats

    [Theory]
    [InlineData("{{n}} {{n | number: 2}} {{n | number}}", "en-US", "1234.5 1,234.50 1,234.5")]
    [InlineData("{{n}} {{n | number: 2}}", "de-DE", "1234.5 1.234,50")]
    [InlineData("{{n | money}} {{n | money: 'EUR', 0}}", "en-US", "$1,234.50 EUR 1,235")]
    [InlineData("{{share | percent}} {{share | percent: 0}} {{0.5 | percent}} {{ -0.004 | percent: 0}}", "en-US", "12.5% 13% 50% 0%")]
    [InlineData("{{when | date}} {{when | date: 'd MMMM yyyy'}}", "de-DE", "04.03.2026 13:05 4 März 2026")]
    [InlineData("{{when | date: 'yyyy-MM-dd'}} {{n | format: '000000.00'}}", null, "2026-03-04 001234.50")]
    [InlineData("{{125 | duration: 'minutes'}} {{ -7265 | duration}} {{1.5 | duration: 'day'}} {{0 | duration}} {{none | duration}}|", null, "2h 5m -2h 1m 5s 1d 12h 0s |")]
    [InlineData("{{none | number: 2}}{{none | money: 'EUR'}}{{none | date}}{{none | percent}}{{none | format: '0'}}|", null, "|")]
    [InlineData("{{utc | time_zone: 'America/Chicago' | date: 'yyyy-MM-dd HH:mm'}}", null, "2026-06-30 22:00")]
    public async Task Formats_follow_the_stated_region(string template, string? region, string expected) =>
        Assert.Equal(expected, await Fill(template, region));

    [Fact]
    public async Task Now_is_when_the_run_started()
    {
        var before = DateTime.UtcNow;
        var now = DateTime.Parse(await Fill("{{now}}"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.InRange(now, before.AddSeconds(-1), DateTime.UtcNow);
        Assert.Matches(@"^orders-\d{4}-\d\d-\d\d\.csv$", await Fill("orders-{{ now | date: 'yyyy-MM-dd' }}.csv"));
        Assert.Equal("mine", await Run<string>("text.template", new TextTemplateInput("{{now}}", Values: new Dictionary<string, object?> { ["now"] = "mine" })));
    }

    // --- escaping

    [Fact]
    public async Task Html_is_escaped_unless_trusted()
    {
        Assert.Equal("&lt;b&gt;&quot;x&quot; &amp; &#x27;y&#x27;&lt;/b&gt;", await Fill("{{html}}", format: TemplateFormat.Html));
        Assert.Equal("<b>\"x\" & 'y'</b>", await Fill("{{html | raw}}", format: TemplateFormat.Html));
        Assert.Equal("<i>é &lt;C&gt;</i>", await Fill("<i>é {{orders[1].shop}}</i>", format: TemplateFormat.Html));
        Assert.Equal("é", await Run<string>("text.template", new TextTemplateInput("{{a}}", Values: new Dictionary<string, object?> { ["a"] = "é" }, Format: TemplateFormat.Html)));
        Assert.DoesNotContain("<C>", await Fill("{{orders | json}}{% capture c %}{{orders[1].shop}}{% endcapture %}{{c}}", format: TemplateFormat.Html));
    }

    [Fact]
    public async Task Only_raw_can_put_markup_into_html()
    {
        foreach (var filter in Template.Options.Filters.Select(f => f.Key).Where(f => f != "raw"))
        {
            foreach (var arguments in new[] { "", ": '<i>'", ": '<i>', '<u>'" })
            {
                var result = await Fixture.RunAsync("text.template", new TextTemplateInput($"{{{{ html | {filter}{arguments} }}}}", Values: Single, Format: TemplateFormat.Html));
                if (result.State == TaskRunState.Succeeded)
                {
                    var text = result.GetOutput<string>().Replace("<br />", "", StringComparison.Ordinal);
                    Assert.False(text.Contains('<'), $"{filter}{arguments}: {text}");
                }
            }
        }
    }

    [Fact]
    public async Task Json_stays_json()
    {
        var text = await Fill(
            """{"who":"{{html}}","n":{{n}},"none":{{none | json}},"row":{{orders[0] | json}},"all":{{lines | json}},"some":{{lines | where: 'orderId', 2 | json}},"c":{{lines.columns | json}},"t":{{when | json}}}""",
            format: TemplateFormat.Json);

        var json = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal((string)Single["html"]!, json.GetProperty("who").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("none").ValueKind);
        Assert.Equal("""{"id":1,"shop":"A & B","total":1234.50,"ordered":"2026-12-01","paid":true,"note":null}""", json.GetProperty("row").GetRawText());
        Assert.Equal(3, json.GetProperty("all").GetArrayLength());
        Assert.Equal("""[{"orderId":2,"item":"Cake","price":2}]""", json.GetProperty("some").GetRawText());
        Assert.Equal("""["orderId","item","price"]""", json.GetProperty("c").GetRawText());
        Assert.Equal("2026-03-04T13:05:00", json.GetProperty("t").GetString());
    }

    [Fact]
    public async Task Xml_stays_xml()
    {
        var text = await Fill("<o a=\"{{html}}\">{{html}}</o>", format: TemplateFormat.Xml);
        var xml = XElement.Parse(text);
        Assert.Equal((string)Single["html"]!, xml.Value);
        Assert.Equal((string)Single["html"]!, xml.Attribute("a")!.Value);

        var bad = new TextTemplateInput("<o>{{a}}</o>", Values: new Dictionary<string, object?> { ["a"] = "x\u0001" }, Format: TemplateFormat.Xml);
        Assert.Contains("XML can't hold", (await RunToError("text.template", bad)).Message);
        Assert.Equal("a\tb\nc", XElement.Parse(await Run<string>("text.template", bad with { Values = new Dictionary<string, object?> { ["a"] = "a\tb\nc" } })).Value);
    }

    // --- mistakes

    [Theory]
    [InlineData("{{nope}}", "'nope', which isn't one of its names: who")]
    [InlineData("{% if nope %}a{% endif %}", "'nope'")]
    [InlineData("{{shop}}", "It's a column, so write {{ row.shop }} inside {% for row in rows %}")]
    [InlineData("{{orders[0].nope}}", "has no column 'nope'. It has: id, shop")]
    [InlineData("{{orders.shop}}", "orders.first.shop")]
    [InlineData("{{orders[9].shop}}", "has 3 rows, so there is no row 9")]
    [InlineData("{{who.nope}}", "nope")]
    [InlineData("{{who | nope}}", "nope")]
    [InlineData("{{values['nope']}}", "isn't one of the values")]
    [InlineData("{{orders}}", "isn't a single value")]
    [InlineData("{{orders[0]}}", "A row of table 'orders' isn't a single value")]
    [InlineData("{{orders | number}}", "needs a single value")]
    [InlineData("{{who | number}}", "Only numbers")]
    [InlineData("{{who | duration}}", "Only numbers")]
    [InlineData("{{n | duration: 'week'}}", "not 'week'")]
    [InlineData("{{n | number: 1, 2}}", "at most 1")]
    [InlineData("{{n | number: 'x'}}", "whole number")]
    [InlineData("{{n | money}}", "Give a currency")]
    [InlineData("{{when | date: '%Y'}}", "Formats are .NET's")]
    [InlineData("{{when | time_zone: 'UTC'}}", "needs a time in UTC")]
    [InlineData("{{utc | time_zone: 'Mars'}}", "no time zone 'Mars'")]
    [InlineData("{% assign x = orders | where: 'nope', 1 %}", "no column 'nope'")]
    [InlineData("{% assign x = orders | where: 'id', '1' %}", "holds Integer, so it can't be compared with '1'")]
    [InlineData("{% for x in orders %}", "can't be read")]
    [InlineData("{% include 'C:/Windows/win.ini' %}", "can't be read")]
    [InlineData("{% render 'x' %}", "can't be read")]
    [InlineData("{{ {#rows}} }}", "can't be read")]
    public async Task Mistakes_are_explained(string template, string expected) => await Fails(template, expected);

    [Fact]
    public async Task Names_must_be_clear()
    {
        Assert.Contains("named 'WHO'", (await RunToError("text.template", new TextTemplateInput(
            "", Values: new Dictionary<string, object?> { ["who"] = 1 }, Tables: new Dictionary<string, Table> { ["WHO"] = OrderLines }))).Message);
        Assert.Contains("'list' can't be used", (await RunToError("text.template", new TextTemplateInput(
            "", Values: new Dictionary<string, object?> { ["list"] = new[] { 1 } }))).Message);
        Assert.Contains("no region 'nowhere'", (await RunToError("text.template", new TextTemplateInput("", Region: "nowhere"))).Message);
        Assert.Contains("has no rows", (await RunToError("text.template", new TextTemplateInput("{{rows.first.a}}", NewTable("a")))).Message);
        Assert.Contains("Unknown template format", (await RunToError("text.template", new TextTemplateInput("", Format: (TemplateFormat)9))).Message);
    }

    // --- limits and speed

    [Fact]
    public async Task Templates_without_end_are_stopped()
    {
        var watch = Stopwatch.StartNew();
        await RunToError("text.template", new TextTemplateInput("{% for i in (1..100000) %}{% for j in (1..100000) %}{% assign x = 1 %}{% endfor %}{% endfor %}"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"It took {watch.Elapsed}.");
    }

    [Fact]
    public async Task Inner_loops_over_large_tables_are_fast()
    {
        var parents = NewTable("id:Integer", [.. Enumerable.Range(0, 5000).Select(i => new object?[] { i })]);
        var children = NewTable("p:Integer t", [.. Enumerable.Range(0, 50_000).Select(i => new object?[] { i % 5000, "x" })]);
        var watch = Stopwatch.StartNew();

        var text = await Run<string>("text.template", new TextTemplateInput(
            "{% for o in rows %}{% assign mine = kids | where: 'p', o.id %}{{ mine | size }}{% endfor %}", parents, Tables: new Dictionary<string, Table> { ["kids"] = children }));
        Assert.Equal(string.Concat(Enumerable.Repeat("10", 5000)), text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"It took {watch.Elapsed}.");
    }

    // --- in pipelines

    [Fact]
    public async Task Tables_of_other_steps_get_names()
    {
        var pipeline = Fixture.Engine.CreatePipeline(PipelineJson.Parse("""
            {
              "name": "nested",
              "steps": [
                { "id": "a", "task": "table.from-csv", "input": { "fields": { "text": { "value": "id,shop\n1,N\n2,S\n" } } } },
                { "id": "b", "task": "table.from-csv", "input": { "fields": { "text": { "value": "order,item\n1,Tea\n1,Jam\n" } } } },
                { "id": "text", "task": "text.template", "input": { "fields": {
                    "template": { "value": "{% for o in orders %}{{o.shop}}:{% assign l = lines | where: 'order', o.id %}{{ l | map: 'item' | join: ',' }};{% endfor %}" },
                    "region": { "value": "en-US" },
                    "tables": { "fields": { "orders": { "from": "a" }, "lines": { "from": "b" } } } } } }
              ],
              "output": "text"
            }
            """));

        var result = await Fixture.Engine.Submit(pipeline).Completion.WaitAsync(EngineFixture.Limit);

        Assert.Equal("N:Tea,Jam;S:;", result.GetOutput<string>());
    }
}
