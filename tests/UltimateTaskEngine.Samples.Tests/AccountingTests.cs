using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using UltimateTaskEngine.Samples.Accounting;
using UltimateTaskEngine.Samples.AccountingDemo;
using UltimateTaskEngine.Tasks;

namespace UltimateTaskEngine.Samples.Tests;

/// <summary>Tests the example connector against the demo's fake service on this computer.</summary>
public sealed class AccountingTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _loginTime = new(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero));
    private readonly MemoryTokenStore _tokens = new(FakeAccountingService.FirstRefreshToken);
    private FakeAccountingService _service = null!;
    private ServiceProvider _provider = null!;
    private TaskEngine _engine = null!;

    public async Task InitializeAsync()
    {
        _service = await FakeAccountingService.StartAsync();
        _service.AddInvoice("1001", "Bakery", "2026-01-05", 120.50m, changedAt: "2026-01-01");
        _service.AddInvoice("1002", "Bicycles", "2026-01-10", 80m, status: "paid", changedAt: "2026-01-02");
        _service.AddInvoice("1003", "Books", "2026-01-12", 45.90m, changedAt: "2026-01-03");
        Start(_ => { });
    }

    public async Task DisposeAsync()
    {
        await _engine.StopAsync();
        await _provider.DisposeAsync();
        await _service.DisposeAsync();
    }

    [Fact]
    public async Task Invoices_become_a_typed_table_page_by_page()
    {
        var requests = 0;
        _service.Interfere = request =>
        {
            requests += request.Path.Value!.EndsWith("/invoices", StringComparison.Ordinal) ? 1 : 0;
            return Task.FromResult<IResult?>(null);
        };

        var table = await RunAsync<Table>("accounting.read-invoices", new ReadInvoicesInput());

        Assert.Equal(2, requests);
        Assert.Equal(["1001", "1002", "1003"], table.Rows.Select(r => r[1]));
        Assert.Equal(new DateOnly(2026, 1, 5), table[0, "dueOn"]);
        Assert.Equal(120.50m, table[0, "total"]);
        Assert.Equal(0m, table[1, "open"]);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), table[0, "changedAt"]);
    }

    [Fact]
    public async Task Filters_reach_the_service_and_no_invoices_still_have_columns()
    {
        var table = await RunAsync<Table>(
            "accounting.read-invoices", new ReadInvoicesInput("open", new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(["1003"], table.Rows.Select(r => r[1]));

        table = await RunAsync<Table>("accounting.read-invoices", new ReadInvoicesInput("unknown"));
        Assert.Empty(table.Rows);
        Assert.Equal(8, table.Columns.Count);
    }

    [Fact]
    public async Task A_refused_payment_does_not_stop_the_others()
    {
        var result = await RunAsync<Table>("accounting.write-payments", new WritePaymentsInput(Payments(
            ("inv-1", 500m, "A"), ("inv-9", 1m, "B"), ("inv-3", 45.90m, "C"))));

        Assert.Equal([null, null, "payment-C"], result.Rows.Select(r => r[result.IndexOf("paymentId")]));
        Assert.Equal(
            ["Invoice 1001 has only 120.50 open.", "There is no invoice inv-9.", null],
            result.Rows.Select(r => r[result.IndexOf("error")]));
        Assert.Equal("C", Assert.Single(_service.Payments).Reference);
    }

    [Fact]
    public async Task A_lost_answer_does_not_pay_twice()
    {
        var calls = 0;
        _service.Interfere = request => Task.FromResult(
            request.Method == "POST" && request.Path.Value!.EndsWith("/payments", StringComparison.Ordinal) && ++calls == 2
                ? Results.Json(new { message = "Try again." }, statusCode: 503)
                : null);

        // The second payment fails, so the task runs again from the start and sends the first one again.
        var result = await RunAsync<Table>(
            "accounting.write-payments", new WritePaymentsInput(Payments(("inv-1", 20m, "A"), ("inv-3", 5m, "B"))));

        Assert.Equal(4, calls);
        Assert.Equal(["payment-A", "payment-B"], result.Rows.Select(r => r[result.IndexOf("paymentId")]));
        Assert.Equal(["A", "B"], _service.Payments.Select(p => p.Reference));
    }

    [Fact]
    public async Task Mistakes_in_the_table_are_found_before_anything_is_sent()
    {
        var twice = await ErrorAsync("accounting.write-payments", new WritePaymentsInput(Payments(("inv-1", 1m, "A"), ("inv-3", 1m, "A"))));
        Assert.Contains("Row 2 has the reference 'A' again", twice.Message);

        var empty = await ErrorAsync("accounting.write-payments", new WritePaymentsInput(Payments(("inv-1", 1m, "A"), ("inv-3", null, "B"))));
        Assert.Contains("In row 2, column 'amount' must hold Decimal, but it's empty", empty.Message);
        Assert.Empty(_service.Payments);
    }

    [Fact]
    public async Task The_login_is_renewed_when_it_runs_out_and_when_it_is_refused()
    {
        await ReadAsync();
        await ReadAsync();
        Assert.Equal(1, _service.TokensGiven);

        _loginTime.Advance(_service.TokenLifetime);
        await ReadAsync();
        Assert.Equal(2, _service.TokensGiven);

        _service.EndToken();
        await ReadAsync();
        Assert.Equal(3, _service.TokensGiven);
        Assert.Equal("refresh-3", await _tokens.GetAsync(CancellationToken.None));

        Task ReadAsync() => RunAsync<Table>("accounting.read-invoices", new ReadInvoicesInput());
    }

    [Fact]
    public async Task Tasks_at_the_same_time_renew_the_login_once()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => RunAsync<Table>("accounting.read-invoices", new ReadInvoicesInput())));

        Assert.Equal(1, _service.TokensGiven);
    }

    [Fact]
    public async Task A_lost_login_is_a_clear_error_without_secrets()
    {
        await _tokens.SetAsync("private-token", CancellationToken.None);

        var error = Assert.IsType<HttpRequestException>(await ErrorAsync("accounting.read-invoices", new ReadInvoicesInput()));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Contains("must be connected to it again", error.Message);
        Assert.DoesNotContain("private-token", error.ToString());
    }

    [Fact]
    public async Task Canceling_during_a_renewal_does_not_lose_the_new_token()
    {
        var asked = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        _service.Interfere = async request =>
        {
            if (request.Path == "/token")
            {
                asked.SetResult();
                await answer.Task;
            }

            return null;
        };
        var run = _engine.Submit("accounting.read-invoices", new ReadInvoicesInput());
        await asked.Task.WaitAsync(Limit);

        run.Cancel();
        answer.SetResult();

        Assert.Equal(TaskRunState.Cancelled, (await run.Completion.WaitAsync(Limit)).State);
        Assert.Equal("refresh-1", await _tokens.GetAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Slow_and_strange_answers_are_clear_errors()
    {
        await RestartAsync(options => options.Timeout = TimeSpan.FromMilliseconds(300));
        await RunAsync<Table>("accounting.read-invoices", new ReadInvoicesInput());
        _service.Interfere = async request =>
        {
            await Task.Delay(Timeout.Infinite, request.HttpContext.RequestAborted);
            return null;
        };
        Assert.Contains("took longer than 0.3 seconds reading invoices", Assert.IsType<TimeoutException>(
            await ErrorAsync("accounting.read-invoices", new ReadInvoicesInput())).Message);

        await RestartAsync(_ => { });
        Answer("""{ "invoices": [{ "id": "inv-1" }] }""");
        Assert.Contains("can't be read", Assert.IsType<InvalidDataException>(
            await ErrorAsync("accounting.read-invoices", new ReadInvoicesInput())).Message);

        Answer("""{ "invoices": [], "nextCursor": "x" }""");
        Assert.Contains("the same page of invoices twice", (await ErrorAsync("accounting.read-invoices", new ReadInvoicesInput())).Message);

        void Answer(string json) => _service.Interfere = request => Task.FromResult(
            request.Path == "/token" ? null : Results.Text(json, "application/json"));
    }

    [Fact]
    public async Task A_wrong_address_fails_the_task_instead_of_refusing_each_payment()
    {
        await RestartAsync(options => options.BaseAddress = new Uri(_service.Address, "wrong/"));

        var error = await ErrorAsync("accounting.write-payments", new WritePaymentsInput(Payments(("inv-1", 1m, "A"))));

        Assert.Contains("gave status 404 writing a payment", error.Message);
    }

    [Fact]
    public void Wrong_settings_are_found_at_startup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddUltimateTaskEngine(
            engine => engine.AddAccountingTasks(options => options.CompanyId = "c", _ => new HttpClientHandler())));

        Assert.Contains("BaseAddress must be an http or https address", error.Message);
    }

    [Fact]
    public async Task The_demo_pipeline_pays_what_is_due()
    {
        var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "pipelines", "pay-open-invoices.json"));
        var pipeline = _engine.CreatePipeline(PipelineJson.Parse(json));

        var result = await _engine.Submit(pipeline, new { PayOn = new DateOnly(2026, 1, 6) }).Completion.WaitAsync(Limit);

        Assert.True(result.Succeeded, result.Error?.ToString());
        Assert.Contains("inv-1,Bakery,120.50,2026-01-06,PAY-1001,payment-PAY-1001,", result.GetOutput<string>());
        Assert.Equal("inv-1", Assert.Single(_service.Payments).InvoiceId);
    }

    private static Table Payments(params (string Invoice, decimal? Amount, string Reference)[] rows) => new(
        [new("invoiceId"), new("amount", ColumnType.Decimal), new("paidOn", ColumnType.Date), new("reference")],
        rows.Select(r => new object?[] { r.Invoice, r.Amount, new DateOnly(2026, 1, 31), r.Reference }));

    private void Start(Action<AccountingOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUltimateTaskEngine(engine =>
        {
            engine.AddTableTasks().AddAccountingTasks(
                options =>
                {
                    options.BaseAddress = new Uri(_service.Address, "api");
                    options.CompanyId = "test company";
                    options.PageSize = 2;
                    configure(options);
                },
                _ => new AccountingLogin(
                    new Uri(_service.Address, "token"), FakeAccountingService.ClientId, FakeAccountingService.ClientSecret, _tokens, _loginTime));
            foreach (var task in new[] { "accounting.read-invoices", "accounting.write-payments" })
            {
                engine.ConfigureTask(task, policy => policy.RetryDelay = TimeSpan.FromMilliseconds(1));
            }
        });
        _provider = services.BuildServiceProvider(validateScopes: true);
        _engine = _provider.GetRequiredService<TaskEngine>();
        _engine.Start();
    }

    private async Task RestartAsync(Action<AccountingOptions> configure)
    {
        await _engine.StopAsync();
        await _provider.DisposeAsync();
        Start(configure);
    }

    private async Task<T> RunAsync<T>(string task, object input)
    {
        var result = await _engine.Submit(task, input).Completion.WaitAsync(Limit);
        Assert.True(result.Succeeded, result.Error?.ToString());
        return result.GetOutput<T>();
    }

    private async Task<Exception> ErrorAsync(string task, object input)
    {
        var result = await _engine.Submit(task, input).Completion.WaitAsync(Limit);
        Assert.Equal(TaskRunState.Failed, result.State);
        return result.Error!;
    }
}
