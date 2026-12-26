# Databases and MongoDB

The application registers them under a name. Pipelines only use the name, so a definition never holds a password or connection string, and can't reach any other address.

```csharp
services.AddUltimateTaskEngine(engine => engine
    .AddDatabaseTasks()
    .AddDatabase("shop", _ => new SqliteConnection("Data Source=shop.db"))
    .AddWebTasks()
    .AddWebConnection("orders", "https://example.com/api/", web =>
        web.Login = WebLogin.Bearer(builder.Configuration["Orders:Token"]!)));
```

This pipeline copies orders from the web service to the database. Orders that are already there are updated:

```json
{
  "name": "copy-orders",
  "steps": [
    { "id": "orders", "task": "web.get-table", "input": { "value": {
        "connection": "orders",
        "path": "orders",
        "rowsPath": "items",
        "fields": [
          { "name": "id", "type": "integer" },
          { "name": "customer", "path": "customer.name" },
          { "name": "total", "type": "decimal" }
        ],
        "paging": { "kind": "offset", "parameter": "skip", "first": 0 } } } },
    { "id": "save", "task": "database.write", "input": { "fields": {
        "database": { "value": "shop" },
        "rows": { "from": "orders" },
        "tableName": { "value": "orders" },
        "mode": { "value": "upsert" },
        "keys": { "value": ["id"] } } } }
  ],
  "output": "save"
}
```

| Task | What it does |
|---|---|
| `database.query` | Runs a query and gives a table. `maxRows` fails the step when there are more, since the whole table is held in memory |
| `database.execute` | Runs a statement that gives no rows, such as an `UPDATE` or a stored procedure, and gives the number of rows it changed |
| `database.write` | Writes a table. `mode` is `insert`, `update`, `upsert` or `insertMissing`, which leaves existing rows alone |
| `database.delete` | Deletes the rows with the same keys as a table's rows. `maxRows` fails the step and deletes nothing when there are more |

Put values into `parameters`, never into the SQL. A parameter can also be a list, or a table with one column:

```json
{ "id": "ship", "task": "database.execute", "input": { "value": {
    "database": "shop",
    "sql": "UPDATE orders SET status = @status WHERE id IN (@ids)",
    "parameters": { "status": "shipped", "ids": [17, 18, 21] } } } }
```

- Each value in a list is still sent as a parameter, and databases limit how many there can be: a thousand is safe everywhere. An empty list is an error, because SQL has none; skip the step with `when` and `table.has-rows`.
- Writing and deleting happen completely or not at all. `database.execute` has no transaction of its own.
- Rows are written up to 500 at a time. If one fails, the log names the row, or the group it was in if the database doesn't say which.

It's tested with SQLite, SQL Server, PostgreSQL, MySQL and Oracle. Other SQL databases with a .NET library may work too. For MongoDB, see [below](#mongodb).

Pass `DatabaseSyntax.SqlServer`, `DatabaseSyntax.MySql` or `DatabaseSyntax.Oracle` to `AddDatabase` for those; the others need nothing. Table and column names are case-sensitive in PostgreSQL and Oracle. Oracle also stores empty text as null.

To run the server tests yourself (databases, SFTP and mail), start Docker and run `./eng/test-servers.ps1`. SQL Server is only included if you add `-AcceptSqlServerLicense`, which accepts Microsoft's license for its free Developer edition. The normal tests skip them.

A pipeline can do whatever the database account can, so give that account only the rights it needs.

## MongoDB

The optional package `UltimateTaskEngine.Tasks.MongoDb` adds `mongodb.find`, `mongodb.aggregate`, `mongodb.write` and `mongodb.delete`. It's separate so that only applications that use MongoDB download its library.

```csharp
services.AddUltimateTaskEngine(engine => engine
    .AddMongoDbTasks()
    .AddMongoDatabase("shop", _ => new MongoClient(Environment.GetEnvironmentVariable("SHOP_MONGODB")), "shop"));
```

Documents become tables through a list of fields, as with JSON, so nothing is guessed. Values go into a filter with `{"$param": "name"}`, never into its text:

```json
{ "id": "big", "task": "mongodb.find", "input": { "value": {
    "database": "shop",
    "collection": "orders",
    "filter": { "total": { "$gte": { "$param": "min" } } },
    "parameters": { "min": 100 },
    "sort": { "total": -1 },
    "fields": [
      { "name": "_id" },
      { "name": "customer", "path": "customer.name" },
      { "name": "total", "type": "decimal" }
    ] } } }
```

- Code that runs on the server (`$where`, `$function`, `$accumulator`) is refused, and so are stages that write (`$out`, `$merge`).
- Writes are all or nothing, so they need a server that can do transactions: a replica set or a sharded cluster. A replica set can have a single server. A standalone server gets an error, not half a write. A transaction may last 60 seconds unless the server allows more.
- A column named `customer.name` is a field in a nested document. List text columns that hold ObjectIds, such as `_id`, in `objectIds`.
- MongoDB keeps times to the millisecond, so finer times are an error rather than being cut. It has no type for dates alone, so they're stored as midnight UTC.

[Back to the overview](../README.md)
