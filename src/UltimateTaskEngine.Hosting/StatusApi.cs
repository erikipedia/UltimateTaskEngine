using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Hosting;

/// <summary>
/// The read-only status API, on 127.0.0.1 only. Requests must name this computer as their host, so a web page
/// elsewhere can't reach it through a DNS trick. Only GET is answered.
/// </summary>
internal sealed class StatusApi(TaskEngineHost host, int port) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private WebApplication? _app;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var name = context.Request.Host.Host;
            if (name is not ("localhost" or "127.0.0.1"))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Only requests for localhost or 127.0.0.1 are answered.");
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            await next(context);
        });
        // Typed, so the result is written rather than dropped as by a plain request handler.
        app.MapGet("/status", (Func<HttpContext, Task<IResult>>)StatusAsync);
        app.MapGet("/agents", () => Results.Json(host.Engine.Agents, Json));
        app.MapGet("/runs", async (HttpContext context, string? job, int? limit) =>
            Results.Json(await host.History.GetRunsAsync(job, limit ?? 50, context.RequestAborted), Json));
        app.MapGet("/runs/{id:guid}", async (HttpContext context, Guid id) =>
            await FindRunAsync(id, context.RequestAborted) is var (run, steps)
                ? Results.Json(new { run, steps }, Json)
                : Results.Json(new { error = $"There's no run {id}." }, Json, statusCode: StatusCodes.Status404NotFound));
        await app.StartAsync(cancellationToken);
        _app = app;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
        {
            await _app.StopAsync(cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private async Task<(RunRecord Run, IReadOnlyList<RunRecord> Steps)?> FindRunAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await host.History.GetRunAsync(id, cancellationToken) is { } known)
        {
            return known;
        }

        if ((host.Runners.Select(r => r.FindWaiting(id)).FirstOrDefault(r => r is not null) ?? host.FindWithoutJob(id)) is { } waiting)
        {
            return (waiting, []);
        }

        // It may have left the line a moment ago, and the history is written in the background.
        await host.History.FlushAsync(cancellationToken);
        return await host.History.GetRunAsync(id, cancellationToken);
    }

    private async Task<IResult> StatusAsync(HttpContext context)
    {
        var jobs = new List<object>();
        foreach (var runner in host.Runners)
        {
            var state = await host.History.GetJobAsync(runner.Job.Name, context.RequestAborted);
            var runs = await host.History.GetRunsAsync(runner.Job.Name, 1, context.RequestAborted);
            var last = runs.Count > 0 ? runs[0] : null;
            jobs.Add(new
            {
                name = runner.Job.Name,
                triggers = runner.Job.Describe(),
                running = runner.IsRunning,
                waiting = runner.WaitingCount,
                nextRunAt = runner.NextRunAt,
                lastSuccessAt = state?.LastSuccessAt,
                lastRun = last,
            });
        }

        var engine = host.Engine.Completion switch
        {
            { IsFaulted: true } => "Failed",
            { IsCompleted: true } => "Stopped",
            _ => "Running",
        };
        return Results.Json(new { engine, startedAt = host.StartedAt, jobs }, Json);
    }
}
