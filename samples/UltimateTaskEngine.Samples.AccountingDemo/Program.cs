// Shows how to write tasks for a system of your own, with an accounting service that's made up.
//
//   dotnet run        starts the fake service on this computer, pays the invoices that are due, and shows the result
//
// Where to look:
//   ../UltimateTaskEngine.Samples.Accounting    the connector: settings, a client for the service, and two tasks
//   AccountingLogin.cs                          the application's part: it keeps the tokens and logs in
//   pipelines/pay-open-invoices.json            uses the connector's tasks together with the ready-made ones
//   FakeAccountingService.cs                    stands in for the service. Yours is already there
using UltimateTaskEngine;
using UltimateTaskEngine.Samples.Accounting;
using UltimateTaskEngine.Samples.AccountingDemo;
using UltimateTaskEngine.Tasks;

await using var service = await FakeAccountingService.StartAsync();
service.AddInvoice("1001", "Corner Bakery", "2026-01-05", 120.50m);
service.AddInvoice("1002", "Blue Bicycle Shop", "2026-01-10", 80m, status: "paid");
service.AddInvoice("1003", "Harbor Books", "2026-01-12", 45.90m);
service.AddInvoice("1004", "Corner Bakery", "2026-01-15", 310m);
service.AddInvoice("1005", "Hill Street Café", "2026-02-20", 99m);

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddUltimateTaskEngine(engine => engine
    .AddTableTasks()
    .AddAccountingTasks(
        options =>
        {
            builder.Configuration.GetSection("Accounting").Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
            options.BaseAddress = new Uri(service.Address, "api/");
        },
        provider => new AccountingLogin(
            new Uri(service.Address, "token"),
            FakeAccountingService.ClientId,
            FakeAccountingService.ClientSecret,
            new MemoryTokenStore(FakeAccountingService.FirstRefreshToken),
            provider.GetRequiredService<TimeProvider>())));
using var application = builder.Build();

var engine = application.Services.GetRequiredService<TaskEngine>();
engine.Start();
var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "pipelines", "pay-open-invoices.json"));
var pipeline = engine.CreatePipeline(PipelineJson.Parse(json));
var result = await engine.Submit(pipeline, new PayInput(new DateOnly(2026, 1, 31))).Completion;
if (!result.Succeeded)
{
    Console.Error.WriteLine(result.Error);
    return 1;
}

Console.WriteLine(result.GetOutput<string>());
await engine.StopAsync();
return 0;

/// <summary>What the pipeline is given: the day the payments are made. Invoices due later are left alone.</summary>
internal sealed record PayInput(DateOnly PayOn);
