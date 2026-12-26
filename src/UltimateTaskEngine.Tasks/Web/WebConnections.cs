using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>How to reach a web service.</summary>
public sealed class WebConnectionOptions
{
    /// <summary>
    /// Logs in with each request, for example with <see cref="WebLogin.Bearer(string)"/>. Pipeline definitions and logs
    /// never see it.
    /// </summary>
    public WebLogin? Login { get; set; }

    /// <summary>
    /// Changes each request before it's sent, after <see cref="Login"/>. This is the place for logins that need code.
    /// </summary>
    public Func<HttpRequestMessage, CancellationToken, ValueTask>? PrepareRequest { get; set; }

    /// <summary>How long one request may take, including reading the response. Waiting for a busy service isn't counted.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>
    /// How long to wait in total, for each request, when the service is busy. If it asks for longer, its answer is taken as
    /// it is, which is an error in most tasks. Zero never waits.
    /// </summary>
    /// <remarks>
    /// It waits when a service answers 429 (too many requests), as long as it asks or else 1, 2, 4... seconds, and when it
    /// answers 503 (unavailable) and says how long. After a 503, only requests that read are sent again, see
    /// <see cref="ResendChangesWhenUnavailable"/>.
    /// </remarks>
    public TimeSpan MaxBusyWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether a request that can change something, such as a POST, is also sent again after a 503 (unavailable) that says
    /// how long to wait. Off by default, because the service may have handled it before it answered. Turn it on only for
    /// a service that ignores what it has already had.
    /// </summary>
    public bool ResendChangesWhenUnavailable { get; set; }

    /// <summary>The largest response to accept, after unpacking. Larger ones are an error.</summary>
    public long MaxResponseBytes { get; set; } = 50 * 1024 * 1024;

    /// <summary>Creates what sends the requests. Set it to use a proxy or client certificate, or to send nothing in a test.</summary>
    /// <remarks>The default doesn't follow redirects, because those could take a login to another server.</remarks>
    public Func<HttpMessageHandler> CreateHandler { get; set; } = () => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };
}

/// <summary>The web services that the application registered with <see cref="StandardTasks.AddWebConnection"/>.</summary>
/// <remarks>Pipelines only know their names, so they can't send anything to other addresses.</remarks>
public sealed class WebConnections : IDisposable
{
    private readonly Dictionary<string, (NamedWebConnection Settings, Lazy<HttpClient> Client)> _connections;
    private readonly TimeProvider _time;

    internal WebConnections(IEnumerable<NamedWebConnection> connections, TimeProvider time)
    {
        _time = time;
        _connections = connections.ToDictionary(
            c => c.Name,
            c => (c, new Lazy<HttpClient>(() => new HttpClient(c.Options.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan })),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var (_, client) in _connections.Values)
        {
            if (client.IsValueCreated)
            {
                client.Value.Dispose();
            }
        }
    }

    /// <summary>
    /// Sends one request and reads the whole response, whatever its status. If the service is busy, it waits and sends it
    /// again.
    /// </summary>
    internal async Task<WebAnswer> SendAsync(WebCall call, ILogger logger, CancellationToken cancellationToken)
    {
        var waited = TimeSpan.Zero;
        for (var attempt = 0; ; attempt++)
        {
            var response = await SendOnceAsync(call, logger, cancellationToken);
            var options = Get(call).Settings.Options;
            var limit = options.MaxBusyWait;
            if (limit <= TimeSpan.Zero || GetWait(response, attempt) is not { } wait)
            {
                return response;
            }

            if (response.Result.Status == 503 && !call.OnlyReads && !options.ResendChangesWhenUnavailable)
            {
                logger.LogWarning(
                    "{Connection} is unavailable (status 503). The {Method} isn't sent again, because the service may have handled it",
                    call.Connection, call.Method);
                return response;
            }

            if (wait > limit - waited)
            {
                logger.LogWarning(
                    "{Connection} is busy (status {Status}). Waiting {Wait} s more would pass the limit of {Limit} s",
                    call.Connection, response.Result.Status, Math.Ceiling(wait.TotalSeconds), limit.TotalSeconds);
                return response with { BusyFor = wait };
            }

            logger.LogWarning(
                "{Connection} is busy (status {Status}). Trying again in {Wait} s",
                call.Connection, response.Result.Status, Math.Ceiling(wait.TotalSeconds));
            await Task.Delay(wait, _time, cancellationToken);
            waited += wait;
        }
    }

    // At least a second, because a service that says 0 would otherwise be asked without a pause and without an end.
    private static TimeSpan? GetWait(WebAnswer response, int attempt) => (response.Result.Status, response.RetryAfter) switch
    {
        (429 or 503, { } asked) => asked < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : asked,
        (429, null) => TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempt, 20))),
        _ => null,
    };

    private (NamedWebConnection Settings, Lazy<HttpClient> Client) Get(WebCall call) =>
        _connections.TryGetValue(call.Connection, out var connection)
            ? connection
            : throw new ArgumentException(
                $"There is no web connection '{call.Connection}'. The registered ones are: {string.Join(", ", _connections.Keys)}.");

    private async Task<WebAnswer> SendOnceAsync(WebCall call, ILogger logger, CancellationToken cancellationToken)
    {
        var connection = Get(call);
        var options = connection.Settings.Options;
        var address = GetAddress(connection.Settings.BaseAddress, call);
        using var request = new HttpRequestMessage(new HttpMethod(call.Method), address);
        if (call.Body is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(call.Body));
            request.Content.Headers.TryAddWithoutValidation("Content-Type", $"{call.ContentType}; charset=utf-8");
        }

        foreach (var (name, value) in call.Headers ?? new Dictionary<string, string>())
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                throw new ArgumentException($"'{name}' can't be set as a header. For the content type, use its own setting.");
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        var started = Stopwatch.GetTimestamp();
        try
        {
            options.Login?.AddTo(request);
            if (options.PrepareRequest is not null)
            {
                await options.PrepareRequest(request, timeout.Token);
            }

            using var response = await connection.Client.Value.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var body = await ReadAsync(response, options.MaxResponseBytes, call, timeout.Token);

            // Without the query, which may hold personal data.
            logger.LogInformation(
                "{Method} {Path} on {Connection} gave status {Status} in {Elapsed} ms",
                call.Method, call.Path, call.Connection, (int)response.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return new WebAnswer(
                new WebResult((int)response.StatusCode, body, response.Content.Headers.ContentType?.MediaType),
                address,
                response.Headers.Location?.ToString(),
                response.Headers.TryGetValues("Link", out var links) ? string.Join(", ", links) : null,
                response.Headers.RetryAfter is { } after ? after.Delta ?? after.Date - _time.GetUtcNow() : null);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"{call} took longer than {options.Timeout.TotalSeconds} seconds.", exception);
        }
    }

    /// <summary>Sends one request. A status that doesn't mean success is an error.</summary>
    internal async Task<WebAnswer> SendAndCheckAsync(WebCall call, ILogger logger, CancellationToken cancellationToken)
    {
        var response = await SendAsync(call, logger, cancellationToken);
        var result = response.Result;
        if (result.IsSuccess)
        {
            return response;
        }

        var details = response.Location is { } location ? $" It redirects to '{location}', and redirects aren't followed."
            : string.IsNullOrWhiteSpace(result.Body) ? ""
            : $" It says: {(result.Body.Length <= 500 ? result.Body : result.Body[..500] + "...")}";
        if (response.BusyFor is { } busy)
        {
            details = $" It's busy, and waiting {Math.Ceiling(busy.TotalSeconds)} s more would pass the connection's limit.{details}";
        }

        throw new HttpRequestException($"{call} gave status {result.Status}.{details}", null, (HttpStatusCode)result.Status);
    }

    /// <summary>Puts the address together. The result is always below the base address.</summary>
    internal static Uri GetAddress(Uri baseAddress, WebCall call)
    {
        if (call.Next is { } next)
        {
            return next.Address.UserInfo.Length == 0 && baseAddress.IsBaseOf(next.Address)
                ? next.Address
                : throw new InvalidDataException(
                    $"{call} gave a next page outside the web connection, at '{next.Address.GetLeftPart(UriPartial.Path)}'. It isn't followed.");
        }

        if (call.Path.AsSpan().ContainsAny('?', '#'))
        {
            throw new ArgumentException($"The path '{call.Path}' can't have a '?' or '#'. Use the query setting.");
        }

        if (!Uri.TryCreate(baseAddress, call.Path.TrimStart('/'), out var address) || !baseAddress.IsBaseOf(address))
        {
            throw new ArgumentException($"The path '{call.Path}' leads outside the web connection '{call.Connection}'.");
        }

        var query = string.Join('&', (call.Query ?? new Dictionary<string, object?>())
            .Where(q => q.Value is not (null or JsonElement { ValueKind: JsonValueKind.Null }))
            .Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(Cell.ToText(Cell.Infer(q.Value!).Value))}"));
        return query.Length == 0 ? address : new UriBuilder(address) { Query = query }.Uri;
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response, long limit, WebCall call, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var bytes = new MemoryStream();
        var buffer = new byte[81920];
        while (await stream.ReadAsync(buffer, cancellationToken) is var count and > 0)
        {
            if (bytes.Length + count > limit)
            {
                throw new InvalidDataException($"{call} gave a response larger than the limit of {limit} bytes.");
            }

            bytes.Write(buffer, 0, count);
        }

        bytes.Position = 0;
        var charset = response.Content.Headers.ContentType?.CharSet?.Trim('"') ?? "utf-8";
        try
        {
            // A byte order mark wins over the header.
            using var reader = new StreamReader(bytes, TextEncoding.Get(charset));
            return await reader.ReadToEndAsync(cancellationToken);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException($"{call} gave a response that can't be read as {charset} text.", exception);
        }
    }
}

/// <summary>One request to make.</summary>
internal sealed record WebCall(
    string Connection,
    string Method,
    string Path,
    IReadOnlyDictionary<string, object?>? Query = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? Body = null,
    string ContentType = "application/json",
    NextPage? Next = null)
{
    /// <summary>Whether its method promises to change nothing.</summary>
    public bool OnlyReads => Method.ToUpperInvariant() is "GET" or "HEAD" or "OPTIONS";

    /// <summary>For messages. Leaves out the query and headers, which may hold personal data.</summary>
    public override string ToString() => $"{Method} '{Path}' on '{Connection}'";
}

/// <summary>An address that a service gave for its next page. It replaces the path and query.</summary>
internal sealed record NextPage(Uri Address);

internal sealed record NamedWebConnection(string Name, Uri BaseAddress, WebConnectionOptions Options);
