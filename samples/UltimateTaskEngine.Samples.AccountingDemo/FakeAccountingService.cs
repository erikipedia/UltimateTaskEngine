using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace UltimateTaskEngine.Samples.AccountingDemo;

/// <summary>
/// A made-up accounting service on this computer, so that the demo and its tests need no account and no internet. It
/// isn't part of the connector.
/// </summary>
public sealed class FakeAccountingService : IAsyncDisposable
{
    public const string ClientId = "demo-client";
    public const string ClientSecret = "demo-secret";
    public const string FirstRefreshToken = "refresh-0";

    private readonly Lock _gate = new();
    private readonly WebApplication _app;
    private readonly List<FakeInvoice> _invoices = [];
    private readonly Dictionary<string, FakePayment> _payments = new(StringComparer.Ordinal);
    private string? _accessToken;
    private string _refreshToken = FirstRefreshToken;

    private FakeAccountingService(WebApplication app) => _app = app;

    public Uri Address { get; private set; } = null!;

    /// <summary>How many times it handed out a token.</summary>
    public int TokensGiven { get; private set; }

    /// <summary>How long its tokens last.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Lets a test answer a request in its own way. Null means as usual.</summary>
    public Func<HttpRequest, Task<IResult?>>? Interfere { get; set; }

    public IReadOnlyList<FakePayment> Payments
    {
        get
        {
            lock (_gate)
            {
                return [.. _payments.Values];
            }
        }
    }

    public static async Task<FakeAccountingService> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var service = new FakeAccountingService(app);
        app.Use(async (context, next) =>
        {
            if (service.Interfere is { } interfere && await interfere(context.Request) is { } answer)
            {
                await answer.ExecuteAsync(context);
                return;
            }

            await next(context);
        });
        app.MapPost("/token", (Func<HttpRequest, Task<IResult>>)service.GiveTokenAsync);
        app.MapGet("/api/companies/{company}/invoices", service.GetInvoices);
        app.MapPost("/api/companies/{company}/payments", service.AddPayment);
        await app.StartAsync();
        service.Address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return service;
    }

    public void AddInvoice(string number, string customer, string dueOn, decimal total, string status = "open", string changedAt = "2026-01-01")
    {
        lock (_gate)
        {
            _invoices.Add(new FakeInvoice(
                $"inv-{_invoices.Count + 1}",
                number,
                customer,
                DateOnly.Parse(dueOn, System.Globalization.CultureInfo.InvariantCulture),
                total,
                status == "open" ? total : 0,
                status,
                new DateTimeOffset(DateTime.Parse(changedAt, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.Zero)));
        }
    }

    /// <summary>Ends the token that's in use, as a service does when a password changes.</summary>
    public void EndToken()
    {
        lock (_gate)
        {
            _accessToken = null;
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static IResult Error(int status, string message) => Results.Json(new { message }, statusCode: status);

    private async Task<IResult> GiveTokenAsync(HttpRequest request)
    {
        var form = await request.ReadFormAsync();
        lock (_gate)
        {
            // Each refresh token works once.
            if (form["grant_type"] != "refresh_token" || form["refresh_token"] != _refreshToken
                || form["client_id"] != ClientId || form["client_secret"] != ClientSecret)
            {
                return Error(400, "invalid_grant");
            }

            TokensGiven++;
            _accessToken = $"access-{TokensGiven}";
            _refreshToken = $"refresh-{TokensGiven}";
            return Results.Json(new { access_token = _accessToken, refresh_token = _refreshToken, expires_in = (int)TokenLifetime.TotalSeconds });
        }
    }

    private IResult GetInvoices(HttpRequest request, string company, string? status, DateTimeOffset? changedSince, string? cursor, int limit)
    {
        lock (_gate)
        {
            if (Refuse(request) is { } refused)
            {
                return refused;
            }

            var skip = cursor is null ? 0 : int.Parse(cursor.AsSpan("after-".Length), System.Globalization.CultureInfo.InvariantCulture);
            var found = _invoices.Where(i => (status is null || i.Status == status) && (changedSince is null || i.ChangedAt >= changedSince)).ToList();
            return Results.Json(new
            {
                invoices = found.Skip(skip).Take(limit),
                nextCursor = skip + limit < found.Count ? $"after-{skip + limit}" : null,
            });
        }
    }

    private IResult AddPayment(HttpRequest request, string company, FakePayment payment)
    {
        lock (_gate)
        {
            if (Refuse(request) is { } refused)
            {
                return refused;
            }

            // The same payment again is answered as before, so a lost answer can't make anyone pay twice.
            if (!_payments.TryGetValue(payment.Reference, out _))
            {
                var index = _invoices.FindIndex(i => i.Id == payment.InvoiceId);
                if (index < 0)
                {
                    return Error(422, $"There is no invoice {payment.InvoiceId}.");
                }

                var invoice = _invoices[index];
                if (payment.Amount <= 0 || payment.Amount > invoice.Open)
                {
                    return Error(422, $"Invoice {invoice.Number} has only {invoice.Open} open.");
                }

                var open = invoice.Open - payment.Amount;
                _invoices[index] = invoice with { Open = open, Status = open == 0 ? "paid" : "open" };
                _payments.Add(payment.Reference, payment);
            }

            return Results.Json(new { id = $"payment-{payment.Reference}" }, statusCode: 201);
        }
    }

    private IResult? Refuse(HttpRequest request) =>
        _accessToken is not null && request.Headers.Authorization == $"Bearer {_accessToken}" ? null : Error(401, "The token isn't valid.");

    public sealed record FakePayment(string InvoiceId, decimal Amount, DateOnly PaidOn, string Reference);

    private sealed record FakeInvoice(
        string Id, string Number, string Customer, DateOnly DueOn, decimal Total, decimal Open, string Status, DateTimeOffset ChangedAt);
}
