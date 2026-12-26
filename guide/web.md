# Web services

`AddWebTasks()` adds these tasks, and `AddWebConnection` registers a service under a name. Pipelines only use the name, so a definition never holds a password and can't reach any other address. [Databases](databases.md) has a complete example, which copies orders from a web service to a database.

| Task | What it does |
|---|---|
| `web.get` | Gets a text |
| `web.get-table` | Gets JSON objects as a table, page by page if needed |
| `web.send` | Sends one request, and gives the status and the answer |
| `web.send-rows` | Sends one request per row of a table |

**Logins** are set on the connection: `WebLogin.Basic(user, password)`, `WebLogin.Bearer(token)` or `WebLogin.ApiKey("X-Api-Key", key)`. Read the secrets from your configuration. Pass a function, as in `WebLogin.Bearer(() => ...)`, to read them again for each request, so that a changed secret needs no restart. For anything else, such as OAuth, change the request yourself in `web.PrepareRequest`. Use `https` addresses, because `http` sends logins unprotected.

**Paging** can work in four ways:

| `kind` | How the next page is found | Settings |
|---|---|---|
| `offset`, `pageNumber` | By counting rows or pages, until a page is empty | `parameter` and `first`, the value for the first page |
| `nextLink` | The response has its address, in the JSON or in the `Link` header | `nextPath` for the JSON, or nothing for the header |
| `cursor` | The response has a value to send back | `parameter` and `nextPath` |

```json
{ "id": "customers", "task": "web.get-table", "input": { "value": {
    "connection": "orders",
    "path": "customers",
    "rowsPath": "data",
    "fields": [{ "name": "id", "type": "integer" }, { "name": "name" }],
    "paging": { "kind": "cursor", "parameter": "cursor", "nextPath": "meta.next", "sizeParameter": "limit", "size": 200 } } } }
```

- A next page outside the connection's base address is an error, so a login never goes to another server.
- More than `maxPages` pages (1000 unless you change it) is an error, in case a list never ends.

**Busy services** are waited for. When one answers 429 (too many requests), the request is sent again after as long as it asks, or after 1, 2, 4... seconds if it doesn't say. When it answers 503 (unavailable), that only happens if it says how long, and only for requests that read (GET, HEAD and OPTIONS): the service may already have handled a change, such as a payment. For a service that ignores what it has already had, `web.ResendChangesWhenUnavailable = true` sends changes again too. `web.MaxBusyWait` limits the waiting for each request, and is 2 minutes unless you change it; zero turns it off.

[Back to the overview](../README.md)
