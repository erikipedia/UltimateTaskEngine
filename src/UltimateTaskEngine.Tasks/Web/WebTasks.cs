using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace UltimateTaskEngine.Tasks;

/// <summary>A web service's answer.</summary>
/// <param name="Status">The HTTP status, such as 200.</param>
/// <param name="Body">The text.</param>
/// <param name="ContentType">What kind of text it is, such as <c>application/json</c>.</param>
public sealed record WebResult(int Status, string Body, string? ContentType = null)
{
    /// <summary>Whether the status means success.</summary>
    [JsonIgnore]
    public bool IsSuccess => Status is >= 200 and <= 299;
}

/// <summary>A web service's answer, with what only the web tasks themselves need.</summary>
/// <param name="Result">What pipelines get.</param>
/// <param name="Address">Where the answer came from.</param>
/// <param name="Location">Where it redirects to.</param>
/// <param name="Links">The <c>Link</c> header, which can say where the next page is.</param>
/// <param name="RetryAfter">How long the service asks to wait.</param>
/// <param name="BusyFor">Set if that was too long to wait.</param>
internal sealed record WebAnswer(
    WebResult Result, Uri Address, string? Location, string? Links, TimeSpan? RetryAfter, TimeSpan? BusyFor = null);

/// <summary>Input for <see cref="WebGetTask"/>.</summary>
/// <param name="Connection">The name under which the application registered the web service.</param>
/// <param name="Path">The address below the connection's base address.</param>
/// <param name="Query">The values after the question mark. Nulls are left out.</param>
/// <param name="Headers">Extra headers. Logins belong in the connection, not here.</param>
public sealed record WebGetInput(
    string Connection,
    string Path,
    IReadOnlyDictionary<string, object?>? Query = null,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>Gets a text from a web service. Any status but success fails the task.</summary>
[TaskType("web.get")]
public sealed class WebGetTask(WebConnections connections) : ITask<WebGetInput, string>
{
    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(WebGetInput input, TaskContext context, CancellationToken cancellationToken) =>
        (await connections.SendAndCheckAsync(
            new WebCall(input.Connection, "GET", input.Path, input.Query, input.Headers), context.Logger, cancellationToken)).Result.Body;
}

/// <summary>How a web service finds the next page.</summary>
public enum WebPagingKind
{
    /// <summary>How many rows to skip.</summary>
    Offset,

    /// <summary>The number of the page.</summary>
    PageNumber,

    /// <summary>The response has the address of the next page, in the JSON or in its <c>Link</c> header.</summary>
    NextLink,

    /// <summary>The response has a value that asks for the next page, often called a cursor or token.</summary>
    Cursor,
}

/// <summary>How to get the next page of a long list.</summary>
/// <param name="Kind">How the service does it.</param>
/// <param name="Parameter">
/// The query value that says where to continue, such as <c>offset</c>, <c>page</c> or <c>cursor</c>. Not for a next link.
/// </param>
/// <param name="First">
/// Its value for the first page: usually 0 for an offset, and 0 or 1 for a page number. Not for a next link or cursor.
/// </param>
/// <param name="SizeParameter">The query value for the number of rows per page, if the service has one.</param>
/// <param name="Size">The number of rows to ask for.</param>
/// <param name="MaxPages">Fails the task if there are more pages than this, in case the list never ends.</param>
/// <param name="NextPath">
/// Where the next link or cursor is in the JSON, such as <c>meta.next</c>. Leave out for a next link in the <c>Link</c> header.
/// </param>
public sealed record WebPaging(
    WebPagingKind Kind,
    string? Parameter = null,
    int? First = null,
    string? SizeParameter = null,
    int Size = 1000,
    int MaxPages = 1000,
    string? NextPath = null);

/// <summary>Input for <see cref="WebGetTableTask"/>.</summary>
/// <param name="Connection">The name under which the application registered the web service.</param>
/// <param name="Path">The address below the connection's base address.</param>
/// <param name="Fields">The fields to read from each JSON object.</param>
/// <param name="RowsPath">Where the list is if it's inside an object, such as <c>data.items</c>.</param>
/// <param name="Query">The values after the question mark. Nulls are left out.</param>
/// <param name="Headers">Extra headers. Logins belong in the connection, not here.</param>
/// <param name="Paging">How to get the next page. Leave out to make one request.</param>
public sealed record WebGetTableInput(
    string Connection,
    string Path,
    IReadOnlyList<JsonField> Fields,
    string? RowsPath = null,
    IReadOnlyDictionary<string, object?>? Query = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    WebPaging? Paging = null);

/// <summary>Gets JSON objects from a web service as a table, page by page if needed.</summary>
/// <remarks>
/// When counting, it stops at the first empty page, not at the first short one: services may give fewer rows than asked
/// for, and stopping there would quietly lose the rest. Otherwise it stops when the service names no next page.
/// </remarks>
[TaskType("web.get-table")]
public sealed class WebGetTableTask(WebConnections connections) : ITask<WebGetTableInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(WebGetTableInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var fields = new JsonFields(input.Fields);
        var rows = new List<IReadOnlyList<object?>>();
        var paging = input.Paging;
        Check(paging);

        var counts = paging?.Kind is WebPagingKind.Offset or WebPagingKind.PageNumber;
        WebCall? next = new(input.Connection, "GET", input.Path, input.Query, input.Headers);
        if (paging is not null)
        {
            next = counts ? WithQuery(next, paging.Parameter, (long)paging.First!) : next;
            next = WithQuery(next, paging.SizeParameter, paging.Size);
        }

        string? previous = null;
        var nextWasThere = false;
        for (var page = 0; next is not null; page++)
        {
            var call = next;
            var response = await connections.SendAndCheckAsync(call, context.Logger, cancellationToken);
            var json = JsonFields.Parse(response.Result.Body);
            var items = JsonFields.GetItems(json, input.RowsPath);
            if (counts && items.Count > 0)
            {
                if (response.Result.Body == previous)
                {
                    throw new InvalidDataException(
                        $"{call} gave the same page twice. The service probably doesn't know the parameter '{paging!.Parameter}'.");
                }

                if (page == paging!.MaxPages)
                {
                    throw TooMany(call);
                }
            }

            fields.ReadInto(rows, items, cancellationToken);
            previous = response.Result.Body;
            next = paging?.Kind switch
            {
                WebPagingKind.Offset when items.Count > 0 => WithQuery(call, paging.Parameter, (long)paging.First! + rows.Count),
                WebPagingKind.PageNumber when items.Count > 0 => WithQuery(call, paging.Parameter, (long)paging.First! + page + 1),
                WebPagingKind.NextLink => FollowLink(call, response, json),
                WebPagingKind.Cursor => FollowCursor(call, json),
                _ => null,
            };
            if (next is null || counts)
            {
                continue;
            }

            // Some services keep giving the last position. With rows, going on would read them again and again.
            if (next == call)
            {
                if (items.Count > 0)
                {
                    throw new InvalidDataException($"{call} gave a next page that is the page itself.");
                }

                break;
            }

            if (page + 1 == paging!.MaxPages)
            {
                throw TooMany(call);
            }
        }

        if (paging?.NextPath is not null && !nextWasThere)
        {
            context.Logger.LogWarning(
                "The response has no {Path}, so only one page was read. That's right if there is only one", paging.NextPath);
        }

        fields.WarnIfNeverFound(context.Logger, rows.Count);
        return Table.FromChecked(fields.Columns, rows);

        InvalidDataException TooMany(WebCall call) => new($"{call} has more than {paging!.MaxPages} pages.");

        WebCall? FollowLink(WebCall call, WebAnswer response, JsonElement json)
        {
            var link = paging!.NextPath is null ? LinkHeader.FindNext(response.Links) : FindNext(json);
            if (link is null)
            {
                return null;
            }

            // It may be relative to the page it's on.
            return Uri.TryCreate(response.Address, link, out var address)
                ? call with { Next = new NextPage(address) }
                : throw new InvalidDataException($"{call} gave a next page that isn't an address.");
        }

        WebCall? FollowCursor(WebCall call, JsonElement json) =>
            FindNext(json) is { } cursor ? WithQuery(call, paging!.Parameter, cursor) : null;

        // Null, false and empty text all mean that this is the last page.
        string? FindNext(JsonElement json)
        {
            if (JsonFields.Find(json, paging!.NextPath!.Split('.')) is not { } value)
            {
                return null;
            }

            nextWasThere = true;
            return value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.False => null,
                JsonValueKind.String => value.GetString() is { Length: > 0 } text ? text : null,
                JsonValueKind.Number => value.GetRawText(),
                _ => throw new InvalidDataException($"'{paging.NextPath}' in the response isn't a next page, but {value.ValueKind}."),
            };
        }
    }

    // The same object if nothing changes, so that calls can be compared.
    private static WebCall WithQuery(WebCall call, string? name, object value)
    {
        if (name is null || (call.Query is not null && call.Query.TryGetValue(name, out var old) && value.Equals(old)))
        {
            return call;
        }

        return call with { Query = new Dictionary<string, object?>(call.Query ?? new Dictionary<string, object?>()) { [name] = value } };
    }

    private static void Check(WebPaging? paging)
    {
        if (paging is null)
        {
            return;
        }

        if (paging is { MaxPages: < 1 } or { Size: < 1 })
        {
            throw new ArgumentException("The page size and the number of pages must be at least 1.");
        }

        var (parameter, first, next) = (paging.Parameter is not null, paging.First is not null, paging.NextPath is not null);
        var problem = paging.Kind switch
        {
            WebPagingKind.Offset or WebPagingKind.PageNumber when !parameter || !first || next => "needs parameter and first, and no nextPath",
            WebPagingKind.NextLink when parameter || first => "takes no parameter and no first, because the link has everything",
            WebPagingKind.Cursor when !parameter || first || !next => "needs parameter and nextPath, and no first",
            _ => Enum.IsDefined(paging.Kind) ? null : "isn't known",
        };
        if (problem is not null)
        {
            throw new ArgumentException($"Paging of the kind {paging.Kind} {problem}.");
        }
    }
}

/// <summary>Reads the <c>Link</c> header, as in <c>&lt;https://example.com/list?page=2&gt;; rel="next"</c>.</summary>
internal static partial class LinkHeader
{
    public static string? FindNext(string? header) => Link().Matches(header ?? "")
        .Where(link => Relation().Match(link.Groups["parameters"].Value) is { Success: true } relation
            && relation.Groups["value"].Value.Split(' ').Contains("next", StringComparer.OrdinalIgnoreCase))
        .Select(link => link.Groups["address"].Value.Trim())
        .FirstOrDefault();

    [GeneratedRegex("""<(?<address>[^<>]*)>(?<parameters>(?:\s*;\s*[^\s=;,]+(?:\s*=\s*(?:"[^"]*"|[^\s",;]*))?)*)""")]
    private static partial Regex Link();

    [GeneratedRegex(""";\s*rel\s*=\s*(?:"(?<value>[^"]*)"|(?<value>[^\s",;]*))""", RegexOptions.IgnoreCase)]
    private static partial Regex Relation();
}

/// <summary>Input for <see cref="WebSendTask"/>.</summary>
/// <param name="Connection">The name under which the application registered the web service.</param>
/// <param name="Path">The address below the connection's base address.</param>
/// <param name="Body">The text to send, if any.</param>
/// <param name="Method">The HTTP method, such as <c>POST</c>, <c>PUT</c> or <c>DELETE</c>.</param>
/// <param name="ContentType">What kind of text the body is.</param>
/// <param name="Query">The values after the question mark. Nulls are left out.</param>
/// <param name="Headers">Extra headers. Logins belong in the connection, not here.</param>
/// <param name="FailOnErrorStatus">Whether any status but success fails the task. If not, check it in the response.</param>
public sealed record WebSendInput(
    string Connection,
    string Path,
    string? Body = null,
    string Method = "POST",
    string ContentType = "application/json",
    IReadOnlyDictionary<string, object?>? Query = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    bool FailOnErrorStatus = true);

/// <summary>Sends one request to a web service and returns the response.</summary>
/// <remarks>Retry it only if the service can take the same request twice: a lost response doesn't mean that nothing happened.</remarks>
[TaskType("web.send")]
public sealed class WebSendTask(WebConnections connections) : ITask<WebSendInput, WebResult>
{
    /// <inheritdoc/>
    public async Task<WebResult> ExecuteAsync(WebSendInput input, TaskContext context, CancellationToken cancellationToken)
    {
        var call = new WebCall(
            input.Connection, input.Method, input.Path, input.Query, input.Headers, input.Body, input.ContentType);
        var response = input.FailOnErrorStatus
            ? await connections.SendAndCheckAsync(call, context.Logger, cancellationToken)
            : await connections.SendAsync(call, context.Logger, cancellationToken);
        return response.Result;
    }
}

/// <summary>Input for <see cref="WebSendRowsTask"/>.</summary>
/// <param name="Connection">The name under which the application registered the web service.</param>
/// <param name="Path">
/// The address below the connection's base address. It can use columns, as in <c>orders/{id}</c>.
/// </param>
/// <param name="Table">The rows. Each is sent as a JSON object.</param>
/// <param name="Method">The HTTP method, such as <c>POST</c> or <c>PUT</c>.</param>
/// <param name="SendBody">Whether to send the row itself. Turn it off for <c>DELETE</c>.</param>
/// <param name="Headers">Extra headers. Logins belong in the connection, not here.</param>
/// <param name="ContinueOnError">
/// Whether to go on with the next row if one fails. The task then succeeds, and the result says which rows failed.
/// </param>
public sealed record WebSendRowsInput(
    string Connection,
    string Path,
    Table Table,
    string Method = "POST",
    bool SendBody = true,
    IReadOnlyDictionary<string, string>? Headers = null,
    bool ContinueOnError = false);

/// <summary>
/// Sends one request per row, in order. Returns the table with two more columns: <c>Status</c>, which is null if there
/// was no response, and <c>Response</c>.
/// </summary>
/// <remarks>To send all rows in one request, use <c>table.to-json</c> and <c>web.send</c>.</remarks>
[TaskType("web.send-rows")]
public sealed partial class WebSendRowsTask(WebConnections connections) : ITask<WebSendRowsInput, Table>
{
    /// <inheritdoc/>
    public async Task<Table> ExecuteAsync(WebSendRowsInput input, TaskContext context, CancellationToken cancellationToken)
    {
        // Every mistake that can be found in advance is, so that nothing has been sent yet.
        var table = input.Table;
        Column[] columns = [.. table.Columns, new Column("Status", ColumnType.Integer), new Column("Response")];
        _ = Table.FromChecked(columns, []);
        var paths = table.Rows.Select((row, i) => FillIn(input.Path, table, row, i)).ToArray();

        var rows = new List<IReadOnlyList<object?>>(paths.Length);
        for (var i = 0; i < paths.Length; i++)
        {
            var row = table.Rows[i];
            var call = new WebCall(
                input.Connection, input.Method, paths[i], null, input.Headers, input.SendBody ? ToJsonTask.RowToJson(table, row) : null);
            try
            {
                var response = input.ContinueOnError
                    ? await connections.SendAsync(call, context.Logger, cancellationToken)
                    : await connections.SendAndCheckAsync(call, context.Logger, cancellationToken);
                rows.Add([.. row, (long)response.Result.Status, response.Result.Body]);
            }
            catch (Exception exception) when (exception is HttpRequestException or TimeoutException or InvalidDataException)
            {
                if (!input.ContinueOnError)
                {
                    throw new HttpRequestException(
                        $"Row {i + 1} of {paths.Length} failed, and the {i} before it were sent. {exception.Message}",
                        exception,
                        (exception as HttpRequestException)?.StatusCode);
                }

                rows.Add([.. row, null, exception.Message]);
            }
        }

        return Table.FromChecked(columns, rows);
    }

    private static string FillIn(string path, Table table, IReadOnlyList<object?> row, int index) =>
        Placeholder().Replace(path, match =>
        {
            var text = Cell.ToText(row[table.IndexOf(match.Groups[1].Value)]);

            // "." and ".." would change which address it is, and can't be escaped.
            return text is "" or "." or ".."
                ? throw new InvalidDataException($"In row {index + 1}, column '{match.Groups[1].Value}' can't be used in the path: it's '{text}'.")
                : Uri.EscapeDataString(text);
        });

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex Placeholder();
}
