using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Tests.Tasks;

/// <summary>Most tests use a fake service in memory. A few use a server on this machine. Nothing reaches a network.</summary>
public sealed class WebTaskTests : IAsyncLifetime
{
    private readonly FakeService _service = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 2, 3, 0, 0, TimeSpan.Zero));
    private readonly EngineFixture _fixture;
    private WebConnectionOptions _options = null!;

    public WebTaskTests()
    {
        _fixture = new EngineFixture(engine =>
        {
            engine.Services.AddSingleton<TimeProvider>(_time);
            engine.AddWebTasks().AddWebConnection("orders", "https://shop.invalid/api", web =>
            {
                web.CreateHandler = () => _service;
                web.MaxResponseBytes = 2000;
                _options = web;
                web.PrepareRequest = (request, _) =>
                {
                    request.Headers.Add("X-Key", "very-secret");
                    return ValueTask.CompletedTask;
                };
            });
        });
        _fixture.Engine.Start();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    // --- requests

    [Fact]
    public async Task Get_returns_the_text()
    {
        _service.Answer = _ => Text("Grüße");

        var text = await Run<string>("web.get", new WebGetInput(
            "Orders",
            "/list/all",
            new Dictionary<string, object?> { ["q"] = "a&b=ü", ["day"] = new DateOnly(2026, 1, 2), ["none"] = null },
            new Dictionary<string, string> { ["X-Extra"] = "1" }));

        Assert.Equal("Grüße", text);
        var request = Assert.Single(_service.Requests);
        Assert.Equal("GET https://shop.invalid/api/list/all?q=a%26b%3D%C3%BC&day=2026-01-02", request.Line);
        Assert.Contains("X-Key: very-secret", request.Headers);
        Assert.Contains("X-Extra: 1", request.Headers);
    }

    [Theory]
    [InlineData("https://evil.invalid/x")]
    [InlineData("//evil.invalid/x")]
    [InlineData("\\\\evil.invalid\\x")]
    [InlineData("../secret")]
    [InlineData("a/../../secret")]
    [InlineData("%2e%2e/secret")]
    [InlineData("..\\secret")]
    [InlineData("x?a=1")]
    [InlineData("x#a")]
    public async Task Requests_stay_below_the_base_address(string path)
    {
        await _fixture.RunAsync("web.get", new WebGetInput("orders", path));

        Assert.All(_service.Requests, r => Assert.StartsWith("GET https://shop.invalid/api/", r.Line, StringComparison.Ordinal));
        Assert.DoesNotContain(_service.Requests, r => r.Line.Contains("?a", StringComparison.Ordinal) || r.Line.EndsWith("api/secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Error_status_fails_the_task()
    {
        _service.Answer = _ => Text("no such order", HttpStatusCode.NotFound);

        var error = Assert.IsType<HttpRequestException>(await Error(
            "web.get", new WebGetInput("orders", "7", new Dictionary<string, object?> { ["token"] = "private" })));

        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Contains("GET '7' on 'orders' gave status 404. It says: no such order", error.Message);
        Assert.DoesNotContain(_fixture.Log.Entries, e => $"{e.Message}{e.Exception}".Contains("private") || $"{e.Message}{e.Exception}".Contains("very-secret"));
    }

    [Fact]
    public async Task Slow_or_huge_answers_are_errors()
    {
        _service.Answer = _ => Text(new string('x', 2001));
        Assert.Contains("larger than the limit of 2000", (await Error("web.get", new WebGetInput("orders", "a"))).Message);

        _service.Delay = Timeout.InfiniteTimeSpan;
        _options.Timeout = TimeSpan.FromMilliseconds(50);
        Assert.IsType<TimeoutException>(await Error("web.get", new WebGetInput("orders", "a")));
    }

    [Fact]
    public async Task Canceling_is_not_a_timeout()
    {
        _service.Delay = Timeout.InfiniteTimeSpan;
        var run = _fixture.Engine.Submit("web.get", new WebGetInput("orders", "a"));
        await EngineFixture.UntilAsync(() => !_service.Requests.IsEmpty);

        run.Cancel();

        Assert.Equal(TaskRunState.Cancelled, (await run.Completion.WaitAsync(EngineFixture.Limit)).State);
    }

    [Fact]
    public async Task Text_is_decoded_as_the_service_says()
    {
        _service.Answer = _ => Bytes(Encoding.Latin1.GetBytes("Grüße"), "text/plain; charset=\"iso-8859-1\"");
        Assert.Equal("Grüße", await Run<string>("web.get", new WebGetInput("orders", "a")));

        _service.Answer = _ => Bytes(Encoding.Latin1.GetBytes("Grüße"), "text/plain");
        Assert.Contains("can't be read as utf-8", (await Error("web.get", new WebGetInput("orders", "a"))).Message);
    }

    [Fact]
    public async Task Send_posts_a_body_and_returns_the_answer()
    {
        _service.Answer = _ => Text("{\"id\":7}", HttpStatusCode.Created, "application/json");

        var response = await Run<WebResult>("web.send", new WebSendInput("orders", "new", "<a>ü</a>", "PUT", "application/xml"));

        Assert.Equal(new WebResult(201, "{\"id\":7}", "application/json"), response);
        var request = Assert.Single(_service.Requests);
        Assert.Equal(("PUT https://shop.invalid/api/new", "<a>ü</a>"), (request.Line, request.Body));
        Assert.Contains("Content-Type: application/xml; charset=utf-8", request.Headers);
    }

    [Fact]
    public async Task Send_can_return_an_error_status()
    {
        _service.Answer = _ => Text("busy", HttpStatusCode.Conflict);
        var input = new WebSendInput("orders", "new");

        Assert.IsType<HttpRequestException>(await Error("web.send", input));
        Assert.Equal(409, (await Run<WebResult>("web.send", input with { FailOnErrorStatus = false })).Status);
    }

    // --- tables

    [Theory]
    [InlineData(WebPagingKind.Offset, 0, "0,2,3")]
    [InlineData(WebPagingKind.PageNumber, 1, "1,2,3")]
    public async Task Table_is_read_page_by_page(WebPagingKind kind, int first, string expected)
    {
        // The second page is short, but it isn't the last one until an empty page says so.
        var pages = new Queue<string>(["""[{"id":1},{"id":2}]""", """[{"id":3}]""", "[]"]);
        _service.Answer = _ => Text($$"""{"items":{{pages.Dequeue()}}}""");

        var table = await Run<Table>("web.get-table", new WebGetTableInput(
            "orders", "list", [new JsonField("id", Type: ColumnType.Integer)], "items",
            new Dictionary<string, object?> { ["open"] = true }, Paging: new WebPaging(kind, "at", first, "size", 2)));

        Assert.Equal([1L, 2L, 3L], table.Rows.Select(r => r[0]));
        Assert.Equal(
            expected.Split(',').Select(at => $"GET https://shop.invalid/api/list?open=true&at={at}&size=2"), _service.Requests.Select(r => r.Line));
    }

    [Fact]
    public async Task Endless_pages_are_an_error()
    {
        var paging = new WebPaging(WebPagingKind.Offset, "at", 0, MaxPages: 3);
        var input = new WebGetTableInput("orders", "list", [new JsonField("id")], Paging: paging);

        _service.Answer = _ => Text("""[{"id":1}]""");
        Assert.Contains("same page twice", (await Error("web.get-table", input)).Message);

        _service.Requests.Clear();
        _service.Answer = _ => Text($$"""[{"id":{{_service.Requests.Count}}}]""");
        Assert.Contains("more than 3 pages", (await Error("web.get-table", input)).Message);

        // Exactly the limit is fine.
        _service.Requests.Clear();
        _service.Answer = _ => Text(_service.Requests.Count > 3 ? "[]" : $$"""[{"id":{{_service.Requests.Count}}}]""");
        Assert.Equal(3, (await Run<Table>("web.get-table", input)).Rows.Count);
    }

    [Theory]
    [InlineData("https://shop.invalid/api/list?after=a%2Fb&size=2")]
    [InlineData("/api/list?after=a%2Fb&size=2")]
    [InlineData("?after=a%2Fb&size=2")]
    public async Task Next_link_in_the_json_is_followed(string link)
    {
        // The dot is part of the name. An empty page in the middle isn't the end.
        var pages = new Queue<string>([
            $$"""{"items":[{"id":1}],"@odata.nextLink":"{{link}}"}""", """{"items":[],"@odata.nextLink":"list?after=z"}""", """{"items":[{"id":2}]}"""]);
        _service.Answer = _ => Text(pages.Dequeue());

        var table = await Run<Table>("web.get-table", new WebGetTableInput(
            "orders", "list", [new JsonField("id")], "items", new Dictionary<string, object?> { ["open"] = true },
            Paging: new WebPaging(WebPagingKind.NextLink, SizeParameter: "size", Size: 2, NextPath: "@odata.nextLink")));

        Assert.Equal(["1", "2"], table.Rows.Select(r => r[0]));
        Assert.Equal(
            ["list?open=true&size=2", "list?after=a%2Fb&size=2", "list?after=z"],
            _service.Requests.Select(r => r.Line["GET https://shop.invalid/api/".Length..]));
        Assert.All(_service.Requests, r => Assert.Contains("X-Key: very-secret", r.Headers));
    }

    [Fact]
    public async Task Next_link_in_the_header_is_followed()
    {
        _service.Answer = r =>
        {
            var last = r.Line.EndsWith("page=2", StringComparison.Ordinal);
            var response = Text(last ? """[{"id":2}]""" : """[{"id":1}]""");
            response.Headers.Add("Link", last
                ? "<https://shop.invalid/api/list?page=1>; rel=\"prev\""
                : "<https://shop.invalid/api/list?page=9,9>; title=\"a, b\"; rel=last, <https://shop.invalid/api/list?page=2>; rel=\"x next\"");
            return response;
        };

        var table = await Run<Table>("web.get-table", new WebGetTableInput(
            "orders", "list", [new JsonField("id")], Paging: new WebPaging(WebPagingKind.NextLink)));

        Assert.Equal(["1", "2"], table.Rows.Select(r => r[0]));
    }

    [Theory]
    [InlineData("https://evil.invalid/api/list")]
    [InlineData("http://shop.invalid/api/list")]
    [InlineData("https://shop.invalid/other")]
    [InlineData("//evil.invalid/api/list")]
    [InlineData("../other")]
    [InlineData("https://user@shop.invalid/api/list")]
    public async Task Next_link_must_stay_in_the_connection(string link)
    {
        _service.Answer = _ => Text($$"""{"items":[{"id":1}],"next":"{{link}}"}""");

        var error = await Error("web.get-table", new WebGetTableInput(
            "orders", "list", [new JsonField("id")], "items", Paging: new WebPaging(WebPagingKind.NextLink, NextPath: "next")));

        Assert.Contains("outside the web connection", error.Message);
        Assert.Single(_service.Requests);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    [InlineData("false")]
    public async Task Cursor_is_followed_until_there_is_none(string end)
    {
        var pages = new Queue<string>([
            """{"items":[{"id":1}],"meta":{"next":"a&b="}}""", """{"items":[{"id":2}],"meta":{"next":17}}""", $$$"""{"items":[{"id":3}],"meta":{"next":{{{end}}}}}"""]);
        _service.Answer = _ => Text(pages.Dequeue());

        var table = await Run<Table>("web.get-table", new WebGetTableInput(
            "orders", "list", [new JsonField("id")], "items", new Dictionary<string, object?> { ["open"] = true },
            Paging: new WebPaging(WebPagingKind.Cursor, "cursor", NextPath: "meta.next")));

        Assert.Equal(["1", "2", "3"], table.Rows.Select(r => r[0]));
        Assert.Equal(
            ["list?open=true", "list?open=true&cursor=a%26b%3D", "list?open=true&cursor=17"],
            _service.Requests.Select(r => r.Line["GET https://shop.invalid/api/".Length..]));
    }

    [Fact]
    public async Task Cursors_that_never_end_are_an_error()
    {
        var input = new WebGetTableInput(
            "orders", "list", [new JsonField("id")], "items", Paging: new WebPaging(WebPagingKind.Cursor, "cursor", NextPath: "next", MaxPages: 3));

        _service.Answer = _ => Text($$"""{"items":[{"id":1}],"next":{{_service.Requests.Count}}}""");
        Assert.Contains("more than 3 pages", (await Error("web.get-table", input)).Message);
        Assert.Equal(3, _service.Requests.Count);

        _service.Answer = _ => Text("""{"items":[{"id":1}],"next":"x"}""");
        Assert.Contains("is the page itself", (await Error("web.get-table", input)).Message);

        // A service that keeps giving its last position is done once there are no more rows.
        _service.Answer = r => Text(r.Line.Contains("cursor", StringComparison.Ordinal) ? """{"items":[],"next":"x"}""" : """{"items":[{"id":1}],"next":"x"}""");
        Assert.Single((await Run<Table>("web.get-table", input)).Rows);
    }

    [Fact]
    public async Task Missing_next_page_is_logged()
    {
        _service.Answer = _ => Text("""{"items":[{"id":1}],"next":null}""");
        var input = new WebGetTableInput(
            "orders", "list", [new JsonField("id")], "items", Paging: new WebPaging(WebPagingKind.Cursor, "cursor", NextPath: "next"));

        await Run<Table>("web.get-table", input);
        Assert.DoesNotContain(_fixture.Log.Entries, e => e.Message.Contains("only one page"));

        await Run<Table>("web.get-table", input with { Paging = input.Paging! with { NextPath = "nxet" } });
        Assert.Contains(_fixture.Log.Entries, e => e.Message.Contains("no nxet, so only one page"));
    }

    [Theory]
    [InlineData(WebPagingKind.Offset, "at", null, null)]
    [InlineData(WebPagingKind.PageNumber, null, 1, null)]
    [InlineData(WebPagingKind.NextLink, "at", null, null)]
    [InlineData(WebPagingKind.Cursor, "at", null, null)]
    [InlineData(WebPagingKind.Cursor, null, null, "next")]
    [InlineData((WebPagingKind)9, "at", null, null)]
    public async Task Paging_that_makes_no_sense_is_refused(WebPagingKind kind, string? parameter, int? first, string? nextPath)
    {
        Assert.Contains("Paging of the kind", (await Error("web.get-table", new WebGetTableInput(
            "orders", "list", [new JsonField("id")], Paging: new WebPaging(kind, parameter, first, NextPath: nextPath)))).Message);
        Assert.Empty(_service.Requests);
    }

    // --- busy services

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "7", 7)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "7", 7)]
    [InlineData(HttpStatusCode.TooManyRequests, "Fri, 02 Jan 2026 03:00:30 GMT", 30)]
    [InlineData(HttpStatusCode.TooManyRequests, "Fri, 02 Jan 2026 02:00:00 GMT", 1)]
    [InlineData(HttpStatusCode.TooManyRequests, "0", 1)]
    [InlineData(HttpStatusCode.TooManyRequests, null, 1)]
    public async Task Busy_service_is_asked_again_when_it_says(HttpStatusCode status, string? retryAfter, int seconds)
    {
        _service.Answer = _ => _service.Requests.Count > 1 ? Text("done") : Busy(status, retryAfter);
        _options.ResendChangesWhenUnavailable = true;
        var run = _fixture.Engine.Submit("web.send", new WebSendInput("orders", "new", "{}"));
        await EngineFixture.UntilAsync(() => _fixture.Log.Entries.Any(e => e.Message.Contains($"Trying again in {seconds} s")));

        // Not a moment too early.
        await AdvanceWhenWaitingAsync(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
        Assert.Single(_service.Requests);
        await EngineFixture.UntilAsync(() => run.Completion.IsCompleted, () => _time.Advance(TimeSpan.FromMilliseconds(1)));

        Assert.Equal(200, (await run.Completion).GetOutput<WebResult>().Status);
        Assert.Equal(["{}", "{}"], _service.Requests.Select(r => r.Body));
        Assert.All(_service.Requests, r => Assert.Contains("X-Key: very-secret", r.Headers));
    }

    [Fact]
    public async Task A_change_is_not_sent_again_after_a_503()
    {
        _service.Answer = _ => _service.Requests.Count > 1 ? Text("done") : Busy(HttpStatusCode.ServiceUnavailable, "7");

        Assert.Contains("gave status 503", (await Error("web.send", new WebSendInput("orders", "pay", "{}"))).Message);
        Assert.Single(_service.Requests);
        Assert.Contains(_fixture.Log.Entries, e => e.Message.Contains("The POST isn't sent again"));

        // Reading changes nothing, so that's still tried again.
        _service.Requests.Clear();
        var run = _fixture.Engine.Submit("web.get", new WebGetInput("orders", "a"));
        await EngineFixture.UntilAsync(() => run.Completion.IsCompleted, () => _time.Advance(TimeSpan.FromMilliseconds(100)));
        Assert.True((await run.Completion).Succeeded);
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public async Task Waiting_has_a_limit()
    {
        // 1 + 2 + 4 seconds fit, 8 more don't.
        _options.MaxBusyWait = TimeSpan.FromSeconds(10);
        _service.Answer = _ => Busy(HttpStatusCode.TooManyRequests, null);
        var run = _fixture.Engine.Submit("web.get", new WebGetInput("orders", "a"));
        await EngineFixture.UntilAsync(() => run.Completion.IsCompleted, () => _time.Advance(TimeSpan.FromMilliseconds(100)));

        var error = Assert.IsType<HttpRequestException>((await run.Completion).Error);
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Contains("waiting 8 s more would pass the connection's limit. It says: slow down", error.Message);
        Assert.Equal(4, _service.Requests.Count);
    }

    [Fact]
    public async Task Some_answers_are_not_waited_for()
    {
        // Without a time, a 503 may be an outage, and the request may have been handled.
        _service.Answer = _ => Busy(HttpStatusCode.ServiceUnavailable, null);
        Assert.Contains("gave status 503. It says", (await Error("web.get", new WebGetInput("orders", "a"))).Message);

        _service.Answer = _ => Busy(HttpStatusCode.TooManyRequests, "3600");
        Assert.Equal(429, (await Run<WebResult>("web.send", new WebSendInput("orders", "a", FailOnErrorStatus: false))).Status);

        _options.MaxBusyWait = TimeSpan.Zero;
        _service.Answer = _ => Busy(HttpStatusCode.TooManyRequests, "1");
        Assert.Contains("gave status 429. It says", (await Error("web.get", new WebGetInput("orders", "a"))).Message);
        Assert.Equal(3, _service.Requests.Count);
    }

    [Fact]
    public async Task Waiting_can_be_canceled()
    {
        _service.Answer = _ => Busy(HttpStatusCode.TooManyRequests, "60");
        var run = _fixture.Engine.Submit("web.get", new WebGetInput("orders", "a"));
        await EngineFixture.UntilAsync(() => _fixture.Log.Entries.Any(e => e.Message.Contains("Trying again in 60 s")));

        run.Cancel();

        Assert.Equal(TaskRunState.Cancelled, (await run.Completion.WaitAsync(EngineFixture.Limit)).State);
    }

    // --- logins

    [Fact]
    public async Task Logins_are_added_to_each_request()
    {
        async Task<string> Headers(WebLogin login, string stepHeader)
        {
            _options.Login = login;
            _service.Requests.Clear();
            await Run<string>("web.get", new WebGetInput("orders", "a", Headers: new Dictionary<string, string> { [stepHeader] = "from-the-step" }));
            return Assert.Single(_service.Requests).Headers;
        }

        // "käte:pass:word" in UTF-8. What the step says in the same header is replaced.
        var basic = await Headers(WebLogin.Basic("käte", "pass:word"), "Authorization");
        Assert.Contains($"Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes("käte:pass:word"))}", basic);
        Assert.DoesNotContain("from-the-step", basic);

        Assert.Contains("Authorization: Bearer abc.def==", await Headers(WebLogin.Bearer("abc.def=="), "Authorization"));

        var key = await Headers(WebLogin.ApiKey("X-Api-Key", "k 1"), "x-api-key");
        Assert.Contains("X-Api-Key: k 1", key, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("from-the-step", key);

        var count = 0;
        var changing = WebLogin.Bearer(() => $"token{++count}");
        await Headers(changing, "X-Other");
        Assert.Contains("Bearer token2", await Headers(changing, "X-Other"));
    }

    [Fact]
    public async Task Bad_logins_are_refused_without_showing_them()
    {
        Assert.Throws<ArgumentException>(() => WebLogin.Basic("a:b", "x"));
        Assert.Throws<ArgumentException>(() => WebLogin.Basic("", "x"));
        Assert.Throws<ArgumentNullException>(() => WebLogin.Basic("a", (string)null!));
        Assert.Throws<ArgumentException>(() => WebLogin.Bearer((string)null!));
        Assert.Throws<ArgumentException>(() => WebLogin.ApiKey("Content-Type", "x"));
        Assert.Throws<ArgumentException>(() => WebLogin.ApiKey("not a header", "x"));
        Assert.DoesNotContain("s3cret", Assert.Throws<ArgumentException>(() => WebLogin.Bearer("s3cret\n")).ToString());

        _options.Login = WebLogin.Bearer(() => "s3cret\r\nX-Evil: 1");
        await Error("web.get", new WebGetInput("orders", "a"));
        Assert.Empty(_service.Requests);
        Assert.DoesNotContain(_fixture.Log.Entries, e => $"{e.Message}{e.Exception}".Contains("s3cret"));
    }

    [Fact]
    public async Task Rows_are_sent_one_by_one()
    {
        _service.Answer = r => Text($"ok {r.Body}");

        var lines = TaskRunner.Lines(await Run<Table>("web.send-rows", new WebSendRowsInput(
            "orders", "items/{ID}/price", TaskRunner.NewTable("id price:Decimal", ["a/b c", 1.50m], ["2", null]), "PUT")));

        Assert.Equal(
            ["id,price,Status,Response", """a/b c,1.50,200,ok {"id":"a/b c","price":1.50}""", """2,NULL,200,ok {"id":"2","price":null}"""], lines);
        Assert.Equal(
            ["PUT https://shop.invalid/api/items/a%2Fb%20c/price", "PUT https://shop.invalid/api/items/2/price"], _service.Requests.Select(r => r.Line));
    }

    [Fact]
    public async Task Failed_row_stops_the_task_unless_told_otherwise()
    {
        _service.Answer = r => r.Line.EndsWith('2') ? Text("bad", HttpStatusCode.BadRequest) : Text("ok");
        var input = new WebSendRowsInput("orders", "{id}", TaskRunner.NewTable("id", ["1"], ["2"], ["3"]), "DELETE", SendBody: false);

        var error = Assert.IsType<HttpRequestException>(await Error("web.send-rows", input));
        Assert.Contains("Row 2 of 3 failed, and the 1 before it were sent", error.Message);
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Equal(2, _service.Requests.Count);
        Assert.All(_service.Requests, r => Assert.Null(r.Body));

        var table = await Run<Table>("web.send-rows", input with { ContinueOnError = true });
        Assert.Equal([200L, 400L, 200L], table.Rows.Select(r => r[1]));
    }

    [Theory]
    [InlineData("{nope}", "1", "no column 'nope'")]
    [InlineData("{id}", "..", "row 2, column 'id'")]
    [InlineData("{id}", null, "row 2, column 'id'")]
    public async Task Nothing_is_sent_if_a_row_cannot_be(string path, string? id, string expected)
    {
        var error = await Error("web.send-rows", new WebSendRowsInput("orders", path, TaskRunner.NewTable("id", ["1"], [id])));

        Assert.Contains(expected, error.Message);
        Assert.Empty(_service.Requests);
    }

    // --- connections

    [Theory]
    [InlineData("ftp://shop.invalid")]
    [InlineData("shop.invalid")]
    [InlineData("https://user:password@shop.invalid")]
    [InlineData("https://shop.invalid/?a=1")]
    public void Bad_base_addresses_are_refused(string address) =>
        Assert.Throws<ArgumentException>(() => new EngineFixture(engine => engine.AddWebConnection("a", address)));

    [Fact]
    public async Task Unknown_connection_is_an_error() =>
        Assert.Contains("registered ones are: orders", (await Error("web.get", new WebGetInput("nope", "a"))).Message);

    [Fact]
    public async Task Real_connection_unpacks_answers_and_does_not_follow_redirects()
    {
        using var listener = new HttpListener();
        var address = Listen(listener);
        var paths = new ConcurrentQueue<string>();
        var serving = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                var context = await listener.GetContextAsync();
                paths.Enqueue(context.Request.Url!.AbsolutePath);
                if (context.Request.Url.AbsolutePath == "/moved")
                {
                    context.Response.Redirect("/elsewhere");
                }
                else
                {
                    context.Response.AddHeader("Content-Encoding", "gzip");
                    await using var zip = new GZipStream(context.Response.OutputStream, CompressionMode.Compress);
                    await zip.WriteAsync("hello"u8.ToArray());
                }

                context.Response.Close();
            }
        });
        await using var fixture = new EngineFixture(engine => engine.AddWebTasks().AddWebConnection("local", address));
        fixture.Engine.Start();

        Assert.Equal("hello", (await fixture.RunAsync("web.get", new WebGetInput("local", "zipped"))).GetOutput<string>());
        Assert.Contains("redirects to '/elsewhere'", (await fixture.RunAsync("web.get", new WebGetInput("local", "moved"))).Error!.Message);
        await serving.WaitAsync(EngineFixture.Limit);
        Assert.Equal(["/zipped", "/moved"], paths);
    }

    // The log entry comes just before the wait starts, so give it a moment to start.
    private async Task AdvanceWhenWaitingAsync(TimeSpan time)
    {
        await Task.Delay(50);
        _time.Advance(time);
        await Task.Delay(50);
    }

    private static HttpResponseMessage Busy(HttpStatusCode status, string? retryAfter)
    {
        var response = Text("slow down", status);
        if (retryAfter is not null)
        {
            response.Headers.Add("Retry-After", retryAfter);
        }

        return response;
    }

    private static string Listen(HttpListener listener)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        return $"http://localhost:{port}/";
    }

    private static HttpResponseMessage Text(string text, HttpStatusCode status = HttpStatusCode.OK, string type = "text/plain") =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, type) };

    private static HttpResponseMessage Bytes(byte[] bytes, string type)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.TryAddWithoutValidation("Content-Type", type);
        return new HttpResponseMessage { Content = content };
    }

    private async Task<T> Run<T>(string type, object input) => (await _fixture.RunAsync(type, input)).GetOutput<T>();

    private async Task<Exception> Error(string type, object input) => (await _fixture.RunAsync(type, input)).Error!;

    private sealed record Received(string Line, string Headers, string? Body);

    private sealed class FakeService : HttpMessageHandler
    {
        public ConcurrentQueue<Received> Requests { get; } = new();

        public Func<Received, HttpResponseMessage> Answer { get; set; } = _ => Text("ok");

        public TimeSpan Delay { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var received = new Received(
                $"{request.Method} {request.RequestUri!.AbsoluteUri}",
                $"{request.Headers}{request.Content?.Headers}",
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Enqueue(received);
            await Task.Delay(Delay, cancellationToken);
            return Answer(received);
        }
    }
}
