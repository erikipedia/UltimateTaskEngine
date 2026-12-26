using System.Net.Http.Headers;
using System.Text;

namespace UltimateTaskEngine.Tasks;

/// <summary>A login that's added to every request of a web connection, for <see cref="WebConnectionOptions.Login"/>.</summary>
/// <remarks>
/// Read the secrets from your application's configuration. The versions that take a function call it for each request, so
/// that a changed secret is used without a restart. For other logins, use <see cref="WebConnectionOptions.PrepareRequest"/>.
/// </remarks>
public sealed class WebLogin
{
    private readonly Action<HttpRequestHeaders> _addTo;

    private WebLogin(Action<HttpRequestHeaders> addTo) => _addTo = addTo;

    /// <summary>A user name and password (HTTP Basic).</summary>
    /// <param name="user">The user name.</param>
    /// <param name="password">The password. It may be empty, because some services take a key as the user name.</param>
    /// <returns>The login.</returns>
    /// <exception cref="ArgumentException">The user name is missing or has a colon.</exception>
    public static WebLogin Basic(string user, string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var header = GetBasic(user, password);
        return new WebLogin(headers => headers.Authorization = header);
    }

    /// <summary>A user name and password (HTTP Basic), read for each request.</summary>
    /// <param name="user">The user name.</param>
    /// <param name="getPassword">Gives the password.</param>
    /// <returns>The login.</returns>
    /// <exception cref="ArgumentException">The user name is missing or has a colon.</exception>
    public static WebLogin Basic(string user, Func<string> getPassword)
    {
        ArgumentNullException.ThrowIfNull(getPassword);
        _ = GetBasic(user, "");
        return new WebLogin(headers => headers.Authorization = GetBasic(
            user, getPassword() ?? throw new InvalidOperationException("The password for the web login is missing.")));
    }

    /// <summary>A bearer token.</summary>
    /// <param name="token">The token, without the word "Bearer".</param>
    /// <returns>The login.</returns>
    /// <exception cref="ArgumentException">The token is missing or can't be in a header.</exception>
    public static WebLogin Bearer(string token)
    {
        Check(token, "bearer token");
        return new WebLogin(headers => headers.Authorization = new AuthenticationHeaderValue("Bearer", token));
    }

    /// <summary>A bearer token, read for each request.</summary>
    /// <param name="getToken">Gives the token, without the word "Bearer".</param>
    /// <returns>The login.</returns>
    public static WebLogin Bearer(Func<string> getToken)
    {
        ArgumentNullException.ThrowIfNull(getToken);
        return new WebLogin(headers => headers.Authorization = new AuthenticationHeaderValue("Bearer", Check(getToken(), "bearer token")));
    }

    /// <summary>A key in a header of its own.</summary>
    /// <param name="header">The header's name, such as <c>X-Api-Key</c>.</param>
    /// <param name="key">The key.</param>
    /// <returns>The login.</returns>
    /// <exception cref="ArgumentException">The name can't be a header, or the key is missing or can't be in one.</exception>
    public static WebLogin ApiKey(string header, string key)
    {
        Check(key, "API key");
        return ApiKey(header, () => key);
    }

    /// <summary>A key in a header of its own, read for each request.</summary>
    /// <param name="header">The header's name, such as <c>X-Api-Key</c>.</param>
    /// <param name="getKey">Gives the key.</param>
    /// <returns>The login.</returns>
    /// <exception cref="ArgumentException">The name can't be a header.</exception>
    public static WebLogin ApiKey(string header, Func<string> getKey)
    {
        ArgumentNullException.ThrowIfNull(getKey);
        using var test = new HttpRequestMessage();
        if (string.IsNullOrWhiteSpace(header) || !test.Headers.TryAddWithoutValidation(header, "x"))
        {
            throw new ArgumentException($"'{header}' can't be the name of a request header.", nameof(header));
        }

        return new WebLogin(headers =>
        {
            var key = Check(getKey(), "API key");
            headers.Remove(header);
            headers.TryAddWithoutValidation(header, key);
        });
    }

    /// <summary>Adds the login. It replaces what a pipeline may have put in the same header.</summary>
    internal void AddTo(HttpRequestMessage request) => _addTo(request.Headers);

    private static AuthenticationHeaderValue GetBasic(string user, string password) =>
        string.IsNullOrEmpty(user) || user.Contains(':')
            ? throw new ArgumentException("The user name for a web login can't be empty or have a colon.", nameof(user))
            : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

    // The message never has the secret in it, which .NET's own would.
    private static string Check(string? secret, string what) =>
        string.IsNullOrWhiteSpace(secret)
            ? throw new ArgumentException($"The {what} for the web login is missing.")
            : secret.Trim() != secret || secret.Any(c => c is < ' ' or > '~')
                ? throw new ArgumentException(
                    $"The {what} for the web login has a line break, a space around it or another character that a header can't have.")
                : secret;
}
