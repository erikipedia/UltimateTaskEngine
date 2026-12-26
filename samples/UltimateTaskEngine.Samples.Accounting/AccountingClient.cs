using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace UltimateTaskEngine.Samples.Accounting;

/// <summary>Speaks the accounting service's language, so that the tasks don't have to.</summary>
public sealed class AccountingClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // A field that the service leaves out or renames is an error here, not a quiet null in somebody's books.
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly HttpClient _http;
    private readonly AccountingOptions _options;

    internal AccountingClient(AccountingOptions options, HttpMessageHandler handler)
    {
        _options = options;
        _http = new HttpClient(handler)
        {
            // Without the last slash, a path would replace the last part of the address instead of following it.
            BaseAddress = new Uri($"{options.BaseAddress!.AbsoluteUri.TrimEnd('/')}/companies/{Uri.EscapeDataString(options.CompanyId!)}/"),

            // Each request has its own time limit below, which gives a clearer error.
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();

    /// <summary>Reads every invoice that matches, page by page.</summary>
    internal async IAsyncEnumerable<Invoice> GetInvoicesAsync(
        string? status, DateTimeOffset? changedSince, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? cursor = null;
        for (var page = 1; ; page++)
        {
            var query = new List<string> { $"limit={_options.PageSize}" };
            Add("status", status);
            Add("changedSince", changedSince?.UtcDateTime.ToString("O"));
            Add("cursor", cursor);
            var path = $"invoices?{string.Join('&', query)}";
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), "reading invoices", cancellationToken);
            await CheckAsync(response, "reading invoices", cancellationToken);
            var result = await ReadAsync<InvoicePage>(response, "reading invoices", cancellationToken);
            foreach (var invoice in result.Invoices)
            {
                yield return invoice;
            }

            if (result.NextCursor is null)
            {
                yield break;
            }

            if (result.NextCursor == cursor || page == _options.MaxPages)
            {
                throw new InvalidDataException(result.NextCursor == cursor
                    ? "The accounting service gave the same page of invoices twice."
                    : $"The accounting service has more than {_options.MaxPages} pages of invoices.");
            }

            cursor = result.NextCursor;

            void Add(string name, string? value)
            {
                if (value is not null)
                {
                    query.Add($"{name}={Uri.EscapeDataString(value)}");
                }
            }
        }
    }

    /// <summary>
    /// Writes one payment. Returns its id, or why the service refused it. Trouble that has nothing to do with this
    /// payment, such as a wrong login, is thrown instead.
    /// </summary>
    internal async Task<(string? Id, string? Refusal)> AddPaymentAsync(Payment payment, CancellationToken cancellationToken)
    {
        const string What = "writing a payment";
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, "payments") { Content = JsonContent.Create(payment, options: Json) }, What, cancellationToken);
        // Only the status that this service uses for a payment it won't take. A 404, for example, means a wrong address.
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return (null, await GetMessageAsync(response, cancellationToken));
        }

        await CheckAsync(response, What, cancellationToken);
        return ((await ReadAsync<PaymentAdded>(response, What, cancellationToken)).Id, null);
    }

    /// <summary>Sends one request and waits for the whole answer, for as long as the settings allow.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, string what, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_options.Timeout);
        using var request = create();
        try
        {
            return await _http.SendAsync(request, limit.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Without this, a slow service would look as if somebody had canceled the task.
            throw new TimeoutException($"The accounting service took longer than {_options.Timeout.TotalSeconds} seconds {what}.", exception);
        }
    }

    private static async Task CheckAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var hint = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? " Check the application's login." : "";
        throw new HttpRequestException(
            $"The accounting service gave status {(int)response.StatusCode} {what}.{hint} It says: {await GetMessageAsync(response, cancellationToken)}",
            null,
            response.StatusCode);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw new JsonException("The answer is null.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The accounting service gave an answer that can't be read, {what}. {exception.Message}", exception);
        }
    }

    private static async Task<string> GetMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<ServiceError>(body, Json)!.Message;
        }
        catch (JsonException)
        {
            // Something between here and the service may have answered instead.
            return body.Length <= 300 ? body : body[..300] + "...";
        }
    }

    private sealed record InvoicePage(IReadOnlyList<Invoice> Invoices, string? NextCursor);

    private sealed record PaymentAdded(string Id);

    private sealed record ServiceError(string Message);
}

/// <summary>An invoice, as the service sends it.</summary>
internal sealed record Invoice(
    string Id, string Number, string Customer, DateOnly DueOn, decimal Total, decimal Open, string Status, DateTimeOffset ChangedAt);

/// <summary>A payment, as the service takes it.</summary>
/// <param name="InvoiceId">The invoice that's paid.</param>
/// <param name="Amount">How much.</param>
/// <param name="PaidOn">When.</param>
/// <param name="Reference">
/// The payment's own number. The service takes each only once, and answers the second time as it did the first.
/// </param>
internal sealed record Payment(string InvoiceId, decimal Amount, DateOnly PaidOn, string Reference);
