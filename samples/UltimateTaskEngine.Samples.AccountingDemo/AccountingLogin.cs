using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace UltimateTaskEngine.Samples.AccountingDemo;

/// <summary>
/// Logs in to the accounting service with OAuth. This belongs to the application, not to the tasks: it keeps the tokens,
/// gets new ones when they run out, and adds them to each request.
/// </summary>
/// <param name="tokenAddress">Where the service hands out tokens.</param>
/// <param name="clientId">The application's own id at the service.</param>
/// <param name="clientSecret">The application's own secret.</param>
/// <param name="tokens">Keeps the refresh token.</param>
/// <param name="time">The clock.</param>
public sealed class AccountingLogin(Uri tokenAddress, string clientId, string clientSecret, IRefreshTokenStore tokens, TimeProvider time)
    : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
{
    // A token that's about to run out could do so on its way.
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan RenewalLimit = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private AccessToken? _current;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is not null)
        {
            // Read into memory, so that it can be sent a second time.
            await request.Content.LoadIntoBufferAsync(cancellationToken);
        }

        var token = await GetTokenAsync(refused: null, cancellationToken);
        var response = await SendWithAsync(token);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // The service may have ended the token early. If a new one is refused too, that's the answer.
        response.Dispose();
        return await SendWithAsync(await GetTokenAsync(refused: token, cancellationToken));

        Task<HttpResponseMessage> SendWithAsync(string value)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
            return base.SendAsync(request, cancellationToken);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _oneAtATime.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task<string> GetTokenAsync(string? refused, CancellationToken cancellationToken)
    {
        // One at a time: a refresh token often works only once, so two refreshes at once would lock the application out.
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            if (_current is { } current && current.Value != refused && current.EndsAt - Margin > time.GetUtcNow())
            {
                return current.Value;
            }

            // From here on, canceling the task doesn't stop the renewal: the old refresh token may stop working as soon as
            // the service gets the request, so the new one must not be lost. It has a time limit of its own instead.
            using var limit = new CancellationTokenSource(RenewalLimit);
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenAddress)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = await tokens.GetAsync(limit.Token),
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                }),
            };
            using var response = await base.SendAsync(request, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                // Without the answer's text, which could repeat a secret.
                throw new HttpRequestException(
                    $"The accounting service refused to renew the login (status {(int)response.StatusCode}). The application must be connected to it again.",
                    null,
                    response.StatusCode);
            }

            var answer = await response.Content.ReadFromJsonAsync<TokenAnswer>(limit.Token)
                ?? throw new InvalidDataException("The accounting service gave no token.");

            // Stored first, before anything else can go wrong.
            await tokens.SetAsync(answer.RefreshToken, CancellationToken.None);
            _current = new AccessToken(answer.AccessToken, time.GetUtcNow().AddSeconds(answer.ExpiresIn));
            return answer.AccessToken;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private sealed record AccessToken(string Value, DateTimeOffset EndsAt);

    private sealed record TokenAnswer(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

/// <summary>Keeps the refresh token between runs of the application.</summary>
public interface IRefreshTokenStore
{
    ValueTask<string> GetAsync(CancellationToken cancellationToken);

    ValueTask SetAsync(string token, CancellationToken cancellationToken);
}

/// <summary>
/// Forgets the token when the application ends, which is enough for a demo. A real application keeps it where it keeps
/// its other secrets, such as a key vault or an encrypted table: whoever has it can use the account.
/// </summary>
public sealed class MemoryTokenStore(string first) : IRefreshTokenStore
{
    private volatile string _token = first;

    public ValueTask<string> GetAsync(CancellationToken cancellationToken) => ValueTask.FromResult(_token);

    public ValueTask SetAsync(string token, CancellationToken cancellationToken)
    {
        _token = token;
        return ValueTask.CompletedTask;
    }
}
