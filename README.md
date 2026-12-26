# UltimateTaskEngine

A task engine and data-pipeline library for .NET 10. It runs inside your own application, needs no server or account, and isn't tied to any vendor.

- **Small, typed steps.** Each task does one thing, with a declared input and output type. Tasks chain into pipelines, which are JSON or C# and are checked before they run.
- **Ready-made tasks.** Tables, formulas, templates, files, databases, web services, email, MongoDB, SFTP and PDF. Your own tasks work the same way.
- **Robust execution.** Time limits, retries, cancellation, and a choice per task type of what happens when it fails. Tasks that might crash can run in processes of their own.
- **Jobs.** Pipelines run on a schedule, when files arrive or when your application asks, with a history of every run.
- **Agents.** Other computers can take part of the work, step by step.

> Status: before version 1.0. Everything described here works and is tested on Windows and Linux, but names and settings can still change. The packages aren't on NuGet yet.

## Packages

| Package | What's in it |
|---|---|
| `UltimateTaskEngine` | The engine: tasks, pipelines, worker processes and agents |
| `UltimateTaskEngine.Hosting` | Jobs: schedules, watched folders, queued runs, run history and a read-only status API |
| `UltimateTaskEngine.Tasks` | Tasks for tables, text, files, databases, web services and sending email |
| `UltimateTaskEngine.Tasks.Mail` | Reads mailboxes over IMAP, and sends email with MailKit |
| `UltimateTaskEngine.Tasks.MongoDb` | MongoDB |
| `UltimateTaskEngine.Tasks.Pdf` | Makes PDF reports |
| `UltimateTaskEngine.Tasks.Sftp` | Files on SFTP servers |

Start with `UltimateTaskEngine.Tasks`, which brings the engine along, and add the others when you need them.

The [samples](samples) folder has programs to start from:

- `UltimateTaskEngine.Samples.Service`: a Windows service, or a program on any system, that runs jobs
- `UltimateTaskEngine.Samples.Agent`: an agent for another computer
- `UltimateTaskEngine.Samples.AccountingDemo`: tasks for a system of your own (see [below](#tasks-for-your-own-systems))

## Example

```csharp
[TaskType("text.word-count")]
public sealed class WordCountTask : ITask<string, int>
{
    public Task<int> ExecuteAsync(string input, TaskContext context, CancellationToken cancellationToken) =>
        Task.FromResult(input.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
}

// At startup:
services.AddLogging();
services.AddUltimateTaskEngine(engine => engine.AddTasksFrom(typeof(WordCountTask).Assembly));

// Then, with the TaskEngine service:
engine.Start();
var result = await engine.Submit("text.word-count", "one two three").Completion;
Console.WriteLine(result.GetOutput<int>()); // 3
await engine.StopAsync();
```

### Tasks for your own systems

There are no ready-made tasks for particular business systems, such as accounting or sales. If `web.get-table` and `web.send-rows` aren't enough for yours, write tasks for it. [`samples/UltimateTaskEngine.Samples.Accounting`](samples/UltimateTaskEngine.Samples.Accounting) shows how, for an accounting service that's made up:

- **Settings** come from configuration, and are checked when the application starts.
- **The login** belongs to the application, which hands the tasks something that sends requests. The demo keeps an OAuth refresh token and renews it. The tasks never see a token.
- **Reading** goes page by page and always gives a `Table` with the same typed columns, so that the ready-made table tasks work on it.
- **Writing** says for each row whether it worked, and is safe to repeat: every payment has a number of its own, so none is made twice.
- **Errors** say what went wrong. Only trouble that can pass, such as a busy service, is tried again.

To see it work, with a stand-in for the service on your own computer:

```
dotnet run --project samples/UltimateTaskEngine.Samples.AccountingDemo
```

### Pipelines

Steps run as soon as what they need is ready, so independent steps run in parallel. Types are checked before anything runs.

```csharp
var definition = new PipelineBuilder("compare")
    .Step("first", "text.word-count", StepInput.Pipeline)
    .Step("second", "text.word-count", StepInput.Value("only three words"))
    .Step("larger", "math.max", StepInput.Fields(
        ("left", StepInput.From("first")),
        ("right", StepInput.From("second"))))
    .Returns("larger")
    .Build();

var pipeline = engine.CreatePipeline(definition);
var result = await engine.Submit(pipeline, "this text has five words").Completion;
```

The same pipeline as JSON, read with `PipelineJson.Parse`:

```json
{
  "name": "compare",
  "steps": [
    { "id": "first", "task": "text.word-count", "input": { "from": "$input" } },
    { "id": "second", "task": "text.word-count", "input": { "value": "only three words" } },
    {
      "id": "larger",
      "task": "math.max",
      "input": { "fields": { "left": { "from": "first" }, "right": { "from": "second" } } }
    }
  ],
  "output": "larger"
}
```

`from` can also reach inside a value: `"order.customer.name"` takes one member of step `order`'s output, and `"$input.lastSuccessAt"` one member of the pipeline's input. Names ignore case, and members of a step's output are checked when the pipeline is created. A step whose input has named fields can also take a dictionary, so `fields` can fill a template's values.

### Lists

In a list, each item can have a source of its own. Use `list` instead of `value`, and give each item `from`, `value`, `fields` or `list`:

```json
{ "id": "mine", "task": "table.filter", "input": { "fields": {
    "table": { "from": "orders" },
    "conditions": { "list": [
      { "value": { "column": "status", "operator": "equals", "value": "paid" } },
      { "fields": {
          "column": { "value": "region" },
          "operator": { "value": "equals" },
          "value": { "from": "$input.region" } } }] } } } }
```

In C#: `StepInput.List(StepInput.Value(...), StepInput.Fields(...))`. Everything inside `value` is taken as it is, so a `from` in there isn't looked up.

### The time of a run

A task that needs "now" should use `context.RunStartedAt`, not the clock. It's when the whole pipeline's run started, in UTC, and the same for every step, item and retry, also in other processes and on agents. So a file name and the rows in the file agree, even if the run passes midnight.

### For each

A step with `forEach` runs its task once for each item of a list, and `$item` in its input is the item. Its output is the list of the task's outputs, in the items' order. `table.split` turns a table into groups, and `table.rows` into rows, for this.

```json
{ "id": "regions", "task": "table.split", "input": { "fields": {
    "table": { "from": "sales" }, "groupBy": { "value": ["region"] } } } },
{ "id": "report", "task": "text.template", "forEach": { "from": "regions" }, "parallel": 4, "input": { "fields": {
    "template": { "value": "{{ region }}:{% for row in rows %} {{ row.name }}{% endfor %}" },
    "values": { "from": "$item.key" },
    "table": { "from": "$item.rows" } } } }
```

In C#: `.Step("report", "text.template", ...).ForEach(StepInput.From("regions"), parallel: 4)`, with `StepInput.Item` or `StepInput.From("$item.rows")` in the input.

A later `forEach` step over the same list can use what an earlier one made for the same item: `$matching.report` is the output of step `report` for this item, and `$matching.report.length` a member of it. Here each region's report goes into a file named after the region:

```json
{ "id": "save", "task": "file.write-text", "forEach": { "from": "regions" }, "input": { "fields": {
    "path": { "from": "$matching.name" },
    "text": { "from": "$matching.report" } } } }
```

That needs a step `name` that makes the file names, again with a `forEach` over `regions`. Whether both go through the same list is checked when the pipeline is created. A `forEach` over another `forEach` step's output counts as the same list, because the order is kept.

- Items run one at a time unless `parallel` says more; each task type's own limits still apply.
- Each item is a run of its own, with its own retries and time limit, named like `report[3]` under the step's run.
- If an item fails, the items that haven't ended are cancelled and the step fails, naming the item. An empty list succeeds with an empty list; a missing one fails.
- Types are checked when the pipeline is created, including `$item` members, wherever the list's type is known.
- A list may have at most 10,000 items (`TaskEngineOptions.MaxForEachItems`), so a mistake can't start runs without end.

### Conditional steps

`When` and `Unless` take any true/false value, usually the output of another step:

```csharp
var definition = new PipelineBuilder("route")
    .Step("is-urgent", "message.is-urgent", StepInput.Pipeline)
    .Step("page", "message.page", StepInput.Pipeline).When(StepInput.From("is-urgent"))
    .Step("email", "message.email", StepInput.Pipeline).Unless(StepInput.From("is-urgent"))
    .Build();
```

`table.has-rows` answers for a table: whether it has any rows, or `atLeast` and `atMost` so many, of all rows or of those that meet conditions or a formula.

In JSON, add `"when": { "from": "is-urgent" }` or `"unless": { "from": "is-urgent" }` to the step. Skipping a step also skips every step that depends on it. A condition that turns out empty, neither true nor false, fails the step. The others carry on, and the pipeline can still succeed.

### When tasks fail

By default a failed task isn't retried and has no time limit. Set a policy per task type at startup:

```csharp
services.AddUltimateTaskEngine(engine => engine
    .AddTasksFrom(typeof(WordCountTask).Assembly)
    .ConfigureTask("text.word-count", policy =>
    {
        policy.Timeout = TimeSpan.FromSeconds(30);
        policy.MaxAttempts = 3;                      // Waits 1 s, then 2 s.
        policy.MaxConcurrent = 4;
        policy.RetryWhen = error => error is IOException or TimeoutException;
        policy.OnFailure = FailureAction.StopEngine; // Or FailRun, the default.
    }));
```

With `StopEngine`, a final failure stops everything and `engine.Completion` throws. Await it in the host to end the process. Tasks must honor their cancellation token: .NET can't kill one that doesn't, unless it runs in a separate process.

### Ready-made tasks

The `UltimateTaskEngine.Tasks` package has tasks for tables, CSV, text templates, files and folders, databases, web services and email. Optional packages add MongoDB, SFTP, reading mailboxes and PDF. Register them with `AddTableTasks()`, `AddFileTasks("data")` and so on. This pipeline adds up the paid amounts in a CSV text per shop:

```json
{
  "name": "sales-per-shop",
  "steps": [
    { "id": "sales", "task": "table.from-csv", "input": { "fields": {
        "text": { "from": "$input" },
        "columns": { "value": [{ "name": "amount", "type": "decimal" }] } } } },
    { "id": "paid", "task": "table.filter", "input": { "fields": {
        "table": { "from": "sales" },
        "conditions": { "value": [{ "column": "status", "operator": "equals", "value": "paid" }] } } } },
    { "id": "totals", "task": "table.aggregate", "input": { "fields": {
        "table": { "from": "paid" },
        "groupBy": { "value": ["shop"] },
        "aggregations": { "value": [{ "function": "sum", "column": "amount", "name": "total" }] } } } },
    { "id": "csv", "task": "table.to-csv", "input": { "fields": { "table": { "from": "totals" } } } }
  ],
  "output": "csv"
}
```

Text files are UTF-8 unless `encoding` says otherwise, such as `windows-1252`. To write a CSV file that Excel opens with its accented letters intact, use `utf-8-bom`.

For a file with text from people you don't trust, set `safeForSpreadsheets` in `table.to-csv`: text that starts with `=`, `+`, `-` or `@` then gets a `'` in front, so that a spreadsheet program doesn't run it as a formula. `quoteAll` puts quotes around every field.

### Files and folders

`AddFileTasks` adds steps for files on this computer and on network shares. Say which folders pipelines may use:

```csharp
engine.AddFileTasks("data", @"\\server\share\orders");
```

| Task | What it does |
|---|---|
| `file.list` | Lists a folder as a table: name, path, size, time and whether it's a folder. `pattern` picks names, such as `*.pdf` |
| `file.read` | Reads a file of any kind, for a step that takes a file, such as `email.send` |
| `file.read-text` | Reads a text file, to work with its text |
| `file.write`, `file.write-text` | Writes a file from another step, or a text |
| `file.copy`, `file.move` | Copies a file, or moves a file or folder |
| `file.delete` | Deletes a file for good. It doesn't delete folders |

This emails every PDF in a folder as one message:

```json
{ "id": "list", "task": "file.list", "input": { "value": { "path": "data/out", "pattern": "*.pdf" } } },
{ "id": "found", "task": "table.rows", "input": { "fields": { "table": { "from": "list" } } } },
{ "id": "files", "task": "file.read", "forEach": { "from": "found" }, "input": { "fields": { "path": { "from": "$item.Path" } } } },
{ "id": "send", "task": "email.send", "input": { "fields": {
    "sender": { "value": "shop" }, "to": { "value": ["boss@example.com"] },
    "subject": { "value": "Reports" }, "body": { "value": "Attached." },
    "files": { "from": "files" } } } }
```

- **Only the folders you name** can be used, with everything below them. `..` and links that lead outside are refused. For pipelines that you trust completely, `AddFileTasks(files => files.AllowAnyFolder = true)` allows every file that the application can use.
- A path that ends with `/` means into that folder, under the file's own name. Missing folders are an error unless `createFolders` is set.
- Nothing is replaced unless you ask: `overwrite` for copying and moving, `ifExists` for writing.
- Nobody ever sees half a file: it's written under a temporary name first. Only appending text is different.
- For a date in a file name, make the path with `text.template`: `data/out/orders-{{ now | date: 'yyyy-MM-dd' }}.csv`.

### Working with tables

| Task | What it does |
| --- | --- |
| `table.filter` | Keeps the rows that meet conditions or a formula. Conditions compare a column with a value, a list (`in`, `notIn`) or another column (`otherColumn`) |
| `table.sort`, `table.limit` | Sorts rows, takes the first ones |
| `table.distinct` | Removes duplicates, by all columns or some. The first of each stays |
| `table.select` | Picks, renames and converts columns. With `keepOthers`, all columns stay where they are; `drop` names the ones to remove |
| `table.add-column`, `table.calculate` | Adds a column from other columns, or from a formula |
| `table.round` | Rounds number columns; without `columns`, all that can have decimals |
| `table.join` | Combines two tables by keys: `inner`, `left`, `right`, `full`, or only the left rows without a match (`exclude`) or with one (`exists`). `several` says what happens if a row has several matches: `all`, the `first`, or `fail` |
| `table.union` | Puts the rows of two tables together, or of a list of `tables`, such as a `forEach` step's output |
| `table.difference` | The rows of the first table that aren't in the second |
| `table.compare` | What was added, removed and changed between two versions of a table. `changesColumn` lists the changed columns, and `ignore` names the ones that don't matter |
| `table.aggregate`, `table.pivot` | One row per group, and a cross table |
| `table.expand-list`, `table.expand-object` | One row per item of a list of values, and one column per field of a JSON object |
| `table.children` | A table of its own from the lists of objects in a column, such as an order's lines |
| `table.split`, `table.rows` | Groups or rows for `forEach` |
| `table.has-rows` | Yes or no, for `when` |
| `table.date-part`, `table.date-add` | The month's number and so on, and a date moved by an amount |
| `table.period-start` | The first day of each date's year, quarter, month or week, or the start of its day or hour. Group by this to keep December 2025 and December 2026 apart |
| `table.change-time-zone` | Times from one zone in another. The zones are fixed or in a column |
| `date.range` | The start and end of `lastMonth`, `last7Days` and so on |

**Aggregates.** `table.aggregate` and `table.pivot` have `count`, `countDistinct`, `sum`, `average` (or `mean`), `median`, `mode`, `modes`, `min`, `max`, `first`, `last`, `concatenate`, `jsonArray`, and the standard deviation of a sample (`standardDeviationSample`) or of everything there is (`standardDeviationPopulation`). In `table.aggregate`, each one can have conditions of its own, and `jsonArray` can take several columns, which gives an object per row:

```json
{ "id": "totals", "task": "table.aggregate", "input": { "fields": {
    "table": { "from": "orders" },
    "groupBy": { "value": ["shop"] },
    "aggregations": { "value": [
      { "function": "count", "name": "orders" },
      { "function": "sum", "column": "amount", "name": "unpaid",
        "where": [{ "column": "status", "operator": "in", "values": ["open", "late"] }] },
      { "function": "jsonArray", "columns": ["id", "amount"], "name": "list" }] } } } }
```

**Lists of objects.** Web services often return orders with their lines inside. `table.children` makes a second table of them, with the order's key in every row. Tables stay flat, and `table.join` can put the two together:

```json
{ "id": "lines", "task": "table.children", "input": { "fields": {
    "table": { "from": "orders" }, "column": { "value": "lines" }, "keys": { "value": ["orderId"] },
    "fields": { "value": [{ "name": "sku" }, { "name": "price", "path": "price.net", "type": "decimal" }] },
    "positionColumn": { "value": "line" } } } }
```

**Ranges of dates.** The output of `date.range` has `start` and `end` in UTC for times (`>= start` and `< end`), and `firstDay` and `lastDay` for dates. All follow the days of the time zone you name, also when clocks change:

```json
{ "id": "range", "task": "date.range", "input": { "value": { "range": "lastMonth", "timeZone": "America/Chicago" } } },
{ "id": "recent", "task": "table.filter", "input": { "fields": {
    "table": { "from": "orders" },
    "conditions": { "list": [
      { "fields": { "column": { "value": "ordered" }, "operator": { "value": "greaterThanOrEqual" }, "value": { "from": "range.start" } } },
      { "fields": { "column": { "value": "ordered" }, "operator": { "value": "lessThan" }, "value": { "from": "range.end" } } }] } } } }
```

- `last7Days` and `last30Days` include today. `last12Months` is this month so far and the 11 before it. The ranges that start with `this` end today.
- Weeks start on Monday, unless `weekStart` says otherwise.
- "Today" is the day on which the run started.

### Formulas

`table.calculate` adds a column from an Excel-style formula, and `table.filter` takes one instead of conditions:

```json
{ "id": "priced", "task": "table.calculate", "input": { "fields": {
    "table": { "from": "orders" },
    "name": { "value": "total" },
    "formula": { "value": "ROUND(qty * price * IF(qty >= minimum, 0.9, 1), 2)" },
    "values": { "fields": { "minimum": { "from": "$input.minimum" } } } } } },
{ "id": "late", "task": "table.filter", "input": { "fields": {
    "table": { "from": "priced" },
    "formula": { "value": "not paid and DATEDIFF(ordered, TODAY(), 'day') > 30" } } } }
```

- A formula sees one row: its columns, and the `values` you give it. Names ignore case. Put names with spaces, dots or accents in square brackets, such as `[Order total]`.
- Operators: `+ - * /`, `**` for powers, `= <> < <= > >=`, `and or not`, and `in (1, 2)`. Text goes in single or double quotes, and a backslash starts an escape such as `\'` or `\n`, so write `\\` for a backslash.
- Choices: `IF`, `IFS`, `SWITCH`, `AND`, `OR`, `NOT`, `ISNULL`, `COALESCE`.
- Numbers: `ABS`, `ROUND`, `FLOOR`, `CEILING`, `TRUNC`, `MIN`, `MAX`, `MOD`, `POWER`, `SQRT`. The second argument of the rounding functions is the number of decimals, also in `FLOOR` and `CEILING`, where Excel has a multiple. `table.round` can go the same ways, with `direction`.
- Text: `CONCAT`, `LEFT`, `RIGHT`, `MID`, `LEN`, `UPPER`, `LOWER`, `TRIM`, `SUBSTITUTE`, `CONTAINS`, `STARTSWITH`, `ENDSWITH`.
- Types: `TEXT(value, format, region)`, `NUMBER`, `INTEGER`, `DATE(text, format)`, `DATE(year, month, day)`, `DATETIME(text, format)`. Formats are .NET's, so months are `MM`; `mm` is minutes.
- Dates: `NOW`, `TODAY`, `YEAR` to `SECOND`, `DATEADD(date, 3, 'month')`, `DATEDIFF(start, end, 'day')`, which counts whole units, and `WITHTIME(date, '14:30')`, which puts a date and a time together; the time can be text, with a format if needed, or another column's time. `NOW` and `TODAY` are when the run started, in UTC, so every row and step agrees.
- Nulls work as in SQL: arithmetic and comparisons with a null give null, and a filter leaves such rows out. Use `ISNULL` or `COALESCE`.
- Text comparisons see capital and small letters as different. Use `LOWER` on both sides if they shouldn't.
- Decimals are exact: `0.1 + 0.2` is `0.3`. Powers and square roots are approximate, as doubles.
- Types and names are checked before the first row. `&`, `^` and `%` are refused, with a message that names what to use.

### Templates

`text.template` and the email tasks fill in templates in the [Liquid](https://shopify.github.io/liquid/) language, which many web tools use. The library [Fluid](https://github.com/sebastienros/fluid) runs them:

```json
{ "id": "report", "task": "text.template", "input": { "fields": {
    "template": { "value": "Hi {{ name }},\n{% for order in orders %}Order {{ order.id }}, {{ order.total | money }}:\n{% assign mine = lines | where: 'orderId', order.id %}{% for line in mine %}- {{ line.item }}\n{% endfor %}{% endfor %}" },
    "values": { "value": { "name": "Ann" } },
    "tables": { "fields": { "orders": { "from": "orders" }, "lines": { "from": "lines" } } },
    "region": { "value": "en-US" } } } }
```

- **Values:** `{{ name }}`. Capital and small letters in names don't matter. For a name with spaces, write `{{ values['Order total'] }}`.
- **Tables:** `table` is called `rows` in the template, and `tables` have the names you give them. Loop with `{% for row in rows %} … {% endfor %}`, and use `{{ row.price }}` or `{{ row['Order total'] }}` for a column. `{{ orders.first.total }}` and `{{ orders[0].total }}` take one row, `orders.size` is the number of rows, and `orders.columns` has the column names, for tables such as pivots: `{{ row[column] }}`.
- **Inner loops:** `lines | where: 'orderId', order.id` finds the rows that belong together, quickly also in large tables. `table.children` makes such tables.
- **Conditions:** `{% if row.total > 100 %} … {% else %} … {% endif %}`, and `{% if row.note == nil %}` for an empty cell. Empty text counts as true, so use `row.note == blank` for both.
- **Now:** `{{ now | date: 'yyyy-MM-dd' }}` is when the run started, in UTC. For another place: `{{ now | time_zone: 'America/Chicago' | date: 'yyyy-MM-dd' }}`.

Without a format, values are written as in CSV: `1234.50`, `2026-12-31`. Formats follow the `region`, never the computer's settings:

| Format | With `en-US` |
| --- | --- |
| `{{ 1234.5 \| number: 2 }}` | `1,234.50` |
| `{{ 1234.5 \| money }}`, `{{ 1234.5 \| money: 'EUR', 0 }}` | `$1,234.50`, `EUR 1,235` |
| `{{ 0.125 \| percent }}`, `{{ 0.125 \| percent: 0 }}` | `12.5%`, `13%` |
| `{{ row.day \| date }}`, `{{ row.day \| date: 'd MMMM yyyy' }}` | `12/31/2026`, `31 December 2026` |
| `{{ 125 \| duration: 'minutes' }}` | `2h 5m` |
| `{{ 7 \| format: '000' }}` | `007` |

Date formats are .NET's, as in formulas, and not Liquid's own `%Y-%m-%d`. Liquid's other [filters](https://shopify.github.io/liquid/filters/abs/), such as `upcase`, `default`, `sort` and `sum`, work as usual.

`format` says what the template makes, so that values can't break it:

- `text`, the default, puts values in as they are.
- `html` escapes them. `{{ row.body | raw }}` doesn't, so use it only for HTML you trust.
- `json` escapes them for use between quotes: `"name": "{{ row.name }}"`. `{{ row.name | json }}` adds the quotes itself and writes `null` for an empty cell. It also takes a whole row or table. `{{ orders | table }}` writes a table with its column types, for the tables in a [PDF](#pdf).
- `xml` escapes them, and refuses characters that XML can't hold.

An unknown name, column or filter is an error, not a blank, and the message lists the names there are. Templates can't read files or run code, and one that never ends is stopped. A tag on a line of its own leaves an empty line behind; `{%-` and `-%}` remove the spaces and line breaks next to them.

### Databases and web services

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

It's tested with SQLite, SQL Server, PostgreSQL, MySQL and Oracle. Other SQL databases with a .NET library may work too. For MongoDB, see below.

Pass `DatabaseSyntax.SqlServer`, `DatabaseSyntax.MySql` or `DatabaseSyntax.Oracle` to `AddDatabase` for those; the others need nothing. Table and column names are case-sensitive in PostgreSQL and Oracle. Oracle also stores empty text as null.

To run the server tests yourself (databases, SFTP and mail), start Docker and run `./eng/test-servers.ps1`. SQL Server is only included if you add `-AcceptSqlServerLicense`, which accepts Microsoft's license for its free Developer edition. The normal tests skip them.

A pipeline can do whatever the database account can, so give that account only the rights it needs.

#### More about web services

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

### Email

`AddMessageTasks()` adds `email.send` and `email.send-rows`. The application registers each sender under a name, with its From address and settings that pipelines can't change:

```csharp
services.AddUltimateTaskEngine(engine => engine
    .AddMessageTasks()
    .AddEmailSender("shop", "orders@example.com", _ => new SmtpEmailSender(new SmtpOptions
    {
        Host = "smtp.example.com",
        Credentials = new NetworkCredential("orders", Environment.GetEnvironmentVariable("SMTP_PASSWORD")),
    }), options =>
    {
        options.FromName = "Example Shop";
        options.TestRecipient = Environment.GetEnvironmentVariable("TEST_EMAIL"); // on test systems
    }));
```

This step sends each shop one email with its own orders attached:

```json
{ "id": "notify", "task": "email.send-rows", "input": { "fields": {
    "sender": { "value": "shop" },
    "table": { "from": "orders" },
    "toColumn": { "value": "shopEmail" },
    "groupBy": { "value": ["shop", "sellerEmail"] },
    "subject": { "value": "Orders for {{ shop }}" },
    "body": { "value": "Today's orders:\n{% for row in rows %}- {{ row.item }}: {{ row.total | money }}\n{% endfor %}" },
    "region": { "value": "en-US" },
    "replyTo": { "value": "{{ sellerEmail }}" },
    "attachRowsAs": { "value": "orders-{{ shop }}.csv" },
    "csv": { "value": { "columns": ["item", "total"], "encoding": "utf-8-bom" } } } } }
```

- Every email is made and checked before the first one is sent: addresses, templates and the sender's limit (1000 per task unless set). A mistake in row 50 sends nothing.
- A test recipient replaces every recipient, copies included, and drops the reply-to address, so a test system never reaches real people.
- `replyTo` says where replies go, such as the salesperson. The From address stays the registered one. It and the attachment's name are templates, like the subject.
- `csv` says how the table is attached: which `columns`, and `delimiter`, `includeHeader`, `quoteAll`, `safeForSpreadsheets` and `encoding`, as in `table.to-csv` and `file.write-text`.
- `email.send` sends one email, with a table (`attachTableAs`) and any number of `files` from other steps. Either take a list, such as the output of a "for each" step, or name them one by one: `"files": { "list": [{ "from": "report" }, { "from": "photo" }] }`.
- Emails that were sent can't be called back. If one fails, the error says how many went before it. Don't give these tasks retries unless your provider ignores repeats.
- A row without a recipient is an error unless `skipRowsWithoutRecipient` is set; then it's skipped with a warning.
- `SmtpEmailSender` uses .NET's own mail client, with STARTTLS. For anything else, implement `IEmailSender`.
- There's no task for text messages, because they always go through a third-party provider. Send them with `web.send-rows` if your provider takes JSON, or write a task of your own that calls it.

### MongoDB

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

### SFTP

The optional package `UltimateTaskEngine.Tasks.Sftp` adds `sftp.list`, `sftp.read`, `sftp.read-file`, `sftp.read-all`, `sftp.write`, `sftp.move` and `sftp.delete`. It uses SSH.NET.

```csharp
services.AddUltimateTaskEngine(engine => engine
    .AddSftpTasks()
    .AddSftpServer("partner", _ => new SftpServerOptions
    {
        Host = "sftp.example.com",
        Username = "shop",
        Password = Environment.GetEnvironmentVariable("PARTNER_SFTP_PASSWORD"),
        HostKeyFingerprint = "SHA256:...", // from ssh-keygen -lf, or what the partner tells you
        RootPath = "/exchange",
    }));
```

- The server's host key is checked against the fingerprint, so an impostor never gets the password or the files. Leaving it out is an error. `AcceptAnyHostKey` exists for tests only.
- Paths are below `RootPath`, and `..` is refused, so a pipeline can't reach other folders.
- A file is uploaded under a temporary name and then renamed, so nobody sees half a file and a failed upload leaves nothing behind. Writing and moving don't replace a file unless `overwrite` is set.
- Listing, reading, moving and deleting are separate tasks. Reading never changes anything, and deleting only deletes files.
- `sftp.read` and `sftp.read-all` read text, and `sftp.read-file` reads any kind of file, such as a PDF to email or save.
- Text is read and written as UTF-8 unless `encoding` says otherwise, as for files on disk. Files are read up to `MaxFileBytes` (50 MB unless set).

### Reading a mailbox

The optional package `UltimateTaskEngine.Tasks.Mail` reads mailboxes over IMAP with MailKit. It adds `mailbox.find`, `mailbox.read`, `mailbox.attachment` and `mailbox.mark`, and `MailKitEmailSender`, which can send with TLS from the start or an OAuth 2.0 token, as Microsoft 365 and Gmail need.

```json
{ "id": "mail", "task": "mailbox.find", "input": { "value": { "mailbox": "orders", "unreadOnly": true, "subject": "Daily orders", "newest": 1 } } },
{ "id": "csv", "task": "mailbox.attachment", "input": { "fields": {
    "mailbox": { "value": "orders" }, "messages": { "from": "mail" }, "fileName": { "value": "*.csv" } } } },
{ "id": "orders", "task": "table.from-csv", "input": { "fields": { "text": { "from": "csv" } } } },
{ "id": "done", "task": "mailbox.mark", "after": ["orders"], "input": { "fields": {
    "mailbox": { "value": "orders" }, "messages": { "from": "mail" }, "moveTo": { "value": "Processed" } } } }
```

- Finding mail returns its headers as a table; reading it and taking an attachment are separate steps. None of them marks mail as read. `mailbox.mark` does that, and files it in another folder, once the pipeline has dealt with it.
- `mailbox.attachment` returns exactly one attachment's text. None, or more than one that matches, is an error, so the wrong file is never read.
- A message's `Id` includes the folder's validity number, so an old id never points at another message.
- The connection is encrypted unless `AllowUnencrypted` is set, which is meant for tests.
- Pipelines can't delete mail.

### PDF

The optional package `UltimateTaskEngine.Tasks.Pdf` adds `pdf.create`, which makes a report from a title, text and a table. A long table runs over several pages with its headings at the top of each. It uses [PdfPig](https://github.com/UglyToad/PdfPig) (Apache-2.0) and needs no browser.

```json
{ "id": "report", "task": "pdf.create", "input": { "fields": {
    "fileName": { "value": "sales.pdf" },
    "title": { "value": "Sales per shop" },
    "table": { "from": "totals" },
    "totalRow": { "value": true },
    "region": { "value": "en-US" },
    "columns": { "value": [
        { "name": "shop", "heading": "Shop", "widthMm": 60 },
        { "name": "total", "heading": "Total", "format": "money" },
        { "name": "day", "pattern": "d MMM yyyy", "align": "center" }] },
    "orientation": { "value": "landscape" },
    "margins": { "value": { "top": 30 } },
    "footer": { "value": "Page {page} of {pages}" } } } },
{ "id": "send", "task": "email.send", "input": { "fields": {
    "sender": { "value": "reports" }, "to": { "value": ["boss@example.com"] },
    "subject": { "value": "Sales" }, "body": { "value": "Attached." },
    "files": { "list": [{ "from": "report" }] } } } }
```

- A PDF is a file that the next step takes: `file.write` saves it, `email.send` attaches it and `sftp.write` uploads it.
- **Columns:** `format` is `number`, `money`, `percent` or `date`, with `decimals` and `currency`, written the way `region` does. `pattern` is a .NET format instead. Without either, values are written as in CSV, with dates as yyyy-MM-dd. Columns that you don't list are shown too, and get their width from how long their values are.
- **`totalRow`** shows the table's last row in bold, such as the total row that `table.pivot` adds.
- **`margins`** changes single sides of `marginMm`, which is 20 on every side.
- Windows has the fonts it needs. Elsewhere, give TrueType files: `AddPdfTasks(o => o.FontFiles = new("DejaVuSans.ttf", "DejaVuSans-Bold.ttf"))`. A font only has some characters: Arial has no Chinese, for example. A missing one is an error that names the row and column. Emoji and writing from right to left aren't supported.
- 300,000 rows took about 12 seconds and 800 MB of memory on a desktop computer.
- It can't turn HTML into a PDF.

**For longer reports, give `blocks`**, from top to bottom: `heading`, `paragraph`, `table`, `image` and `pageBreak`. A template can write them as JSON. This makes a chapter per shop, with that shop's orders:

```json
{
  "name": "shop-report",
  "steps": [
    { "id": "blocks", "task": "text.template", "input": { "fields": {
        "format": { "value": "json" },
        "tables": { "fields": { "shops": { "from": "$input.shops" }, "orders": { "from": "$input.orders" } } },
        "template": { "value": "[{ \"type\": \"image\", \"imageName\": \"logo\", \"widthMm\": 40, \"align\": \"right\" },\n{% for shop in shops %}{ \"type\": \"heading\", \"level\": 2, \"text\": {{ shop.name | json }} },\n{ \"type\": \"table\", \"table\": {{ orders | where: 'shop', shop.name | table }},\n  \"columns\": [{ \"name\": \"total\", \"format\": \"money\" }] },\n{% endfor %}{ \"type\": \"paragraph\", \"text\": \"Prices include tax.\", \"bold\": true, \"color\": \"#C00000\" }]" } } } },
    { "id": "report", "task": "pdf.create", "input": { "fields": {
        "title": { "value": "Orders per shop" },
        "region": { "value": "en-US" },
        "images": { "fields": { "logo": { "from": "$input.logo" } } },
        "blocksJson": { "from": "blocks" } } } }
  ],
  "output": "report"
}
```

- A block has the settings of its kind: `text`, `level`, `bold`, `fontSize`, `align`, `color` and `background` for text; `table` or `tableName`, `columns`, `totalRow` and `fontSize` for tables; `image` or `imageName`, `widthMm` and `align` for images. Any other is an error, so a typing mistake doesn't go unnoticed.
- `tableName` and `imageName` pick from the input's `tables` and `images`, which keeps large ones out of the JSON.
- Images are PNG or JPEG. Without a width, they're shown at 96 pixels to an inch, or smaller if they don't fit.
- In C#, give `Blocks` as a list: `new PdfBlock(PdfBlockType.Heading, "Findings", Level: 2)`.

### Tasks that might crash or hang

A task type can run in a separate process. If it crashes, runs out of memory or ignores its time limit, only that process is lost, and the engine starts a new one. If the operating system can't end a process, the log says so, and its task isn't tried again while it may still be running.

The worker process is your own application, started a second time. So check for that right after building the services:

```csharp
var services = new ServiceCollection();
services.AddLogging();
services.AddUltimateTaskEngine(engine =>
{
    engine.AddTask<WordCountTask>(policy =>
    {
        policy.Worker = WorkerKind.ChildProcess;
        policy.Timeout = TimeSpan.FromSeconds(30);
        policy.MaxAttempts = 2;
    });
    engine.Options.WorkerProcesses.MemoryLimit = 500_000_000;
});
await using var provider = services.BuildServiceProvider();

if (WorkerProcess.IsCurrent)
{
    await WorkerProcess.RunAsync(provider);
    return;
}

// The application itself starts here.
```

The task's input and output travel as JSON, so use plain data types for them.

A process is used again for the next task. `engine.Options.WorkerProcesses.MaxTasksPerProcess = 100` replaces it after 100 tasks, which keeps slow memory leaks small; 1 gives every task a process of its own. It's off unless set, because starting a process takes time.

## Running jobs

`UltimateTaskEngine.Hosting` runs pipelines by themselves in a .NET host, such as a Windows service: on a schedule, whenever a file arrives in a folder, or when the application asks. It keeps the history of every run in a SQLite file, and it can answer questions about it on this computer.

```csharp
builder.Services.AddUltimateTaskEngine(engine => engine.AddFileTasks("data").AddTableTasks());
builder.Services.AddTaskEngineHost(host =>
{
    host.UseSqliteHistory("data/history.db");
    host.AddJob("nightly", PipelineJson.Parse(File.ReadAllText("nightly.json")))
        .OnSchedule("0 2 * * *", TimeZoneInfo.FindSystemTimeZoneById("Europe/Oslo"));
    host.AddJob("incoming", "pipelines/import.json")
        .OnFileArrival("data/inbox", "*.csv", o => (o.DoneFolder, o.FailedFolder) = ("data/done", "data/failed"));
    host.AddStatusApi(5088);
});
```

Jobs can also come from configuration with `host.AddJobs(configuration.GetSection("Jobs"))`; see the example in `samples/UltimateTaskEngine.Samples.Service`.

- **What a job's pipeline gets.** Its input is a `JobRun`: the job's name, what started it, when, the file's path for a file, and when the job last succeeded with the same data. `"from": "$input.lastSuccessAt"` gives a database query only what changed since then. It's empty the first time, and again after a change in the job's data.
- **Schedules** are cron, with a time zone and daylight saving time. A run that falls due while the last one is still going is skipped, and the log says so. A run missed while the engine wasn't running is logged, but not made up unless the job says `runMissed`.
- **Files** are taken one at a time, oldest first, once they've stayed unchanged for a while and nothing has them open. Each file is handled once, for as long as it's there; a file that changes counts as new, also if that happens while the old version is being handled. It can be moved to a done or failed folder afterwards. If the application stops halfway through a file, the file stays where it is and is taken again after the next start, so let its pipeline write all or nothing, or in a way that's safe to repeat.
- **Restarts.** Runs that were going when the engine stopped are marked `Interrupted` and logged when it starts again. They aren't run again by themselves, except for files.
- **One copy at a time.** A second copy of the application with the same history file doesn't start, because both would run the same jobs. The first one keeps a file next to the history open for this, `history.db.lock`. Another program that locks the history, such as a backup, makes jobs wait until it's done. Copies with different history files don't know about each other, so don't let them watch the same folder.
- **Mistakes stop the start.** Every job is checked before anything starts, and the error lists every problem: an unknown task, a wrong type, a missing folder, a bad schedule, an unknown setting.
- **A fatal error stops the application,** with exit code 1, so a service manager can restart it.
- **Status API.** Read-only JSON on 127.0.0.1: `GET /status` (the jobs, their next and last runs), `GET /agents` (connected agents: their computers, load, task types and learned run times), `GET /runs?job=…&limit=…` and `GET /runs/{id}` (a run and its steps, with their errors). It answers only requests addressed to `localhost` or `127.0.0.1`, and has no login because it can't change anything and other computers can't reach it.
- Runs are kept for 30 days unless told otherwise. Older ones are deleted at the start and once a day.

### Data for a job

A job can have values of its own, so that two jobs share a pipeline. The pipeline uses them as `$input.data.` and the name:

```csharp
host.AddJob("sales-west", "pipelines/sales.json").WithData("region", "West").OnSchedule("0 6 * * *");
host.AddJob("sales-east", "pipelines/sales.json").WithData("region", "East").OnSchedule("0 6 * * *");
```

In configuration: `"data": { "region": "West", "days": 7 }`, with single values only. They're read as the type the steps need.

The application can also give data when it starts a job, through the `TaskEngineHost` service. `RunNowAsync` waits for the run, and gives null if the job is busy:

```csharp
var result = await host.RunNowAsync("sales-west", new Dictionary<string, object?> { ["region"] = "North" });
```

- If both have a name, the value given at the start counts. So a job's own values are what it uses when nobody says otherwise.
- A name that no step uses is an error, and so is a value of the wrong type or a missing one. For a job's own values that stops the start, like any other mistake in the setup.

### Queued runs

`host.QueueRun(job, data)` puts a run in line and returns its id at once. A job's waiting runs go one after another, instead of being skipped while the job is busy. With it, a web application of your own can start jobs. This is an endpoint in ASP.NET Core, with a login rule of the application's own:

```csharp
app.MapPost("/reports", (ReportRequest request, TaskEngineHost host) =>
{
    try
    {
        var id = host.QueueRun("report", new Dictionary<string, object?> { ["region"] = request.Region });
        return Results.Accepted(value: new { id });
    }
    catch (JobQueueFullException)
    {
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }
})
.RequireAuthorization("can-run-reports");

record ReportRequest(string Region);
```

- At most 100 runs of a job wait, unless the job says `WithQueueLimit(…)` (`queueLimit` in configuration). One more is a `JobQueueFullException`.
- **Runs that are still waiting when the application stops are lost.** The log lists their ids. The run that's going finishes as usual.
- The status API shows how many are waiting, and `GET /runs/{id}` says `Waiting` until the run starts. A run that can't be started ends up in the history as `Failed`.
- A schedule that falls due while queued runs are going is skipped, as always.

### When a job fails

A job can name another job that runs each time it fails, for example one that sends an email:

```csharp
host.AddJob("nightly", "pipelines/nightly.json").OnSchedule("0 2 * * *").OnFailure("tell-us", alsoIfSkipped: true);
host.AddJob("tell-us", "pipelines/tell-us.json");
```

In configuration: `"onFailure": "tell-us", "alsoIfSkipped": true`. The other job's pipeline gets `$input.failure`, with `job`, `reason` (`failed`, `skipped` or `missed`), `at`, `error`, `step`, `runId` and `filePath`:

```json
{ "id": "message", "task": "text.template", "input": { "fields": {
    "template": { "value": "{{ job }} {{ reason }} at {{ at }}, step {{ step }}: {{ error }}" },
    "values": { "fields": {
        "job": { "from": "$input.failure.job" }, "reason": { "from": "$input.failure.reason" },
        "at": { "from": "$input.failure.at" }, "step": { "from": "$input.failure.step" },
        "error": { "from": "$input.failure.error" } } } } } }
```

- With `alsoIfSkipped`, it also runs when a scheduled run was skipped because the job was busy, or missed because the engine wasn't running. Without it, those are only logged.
- These runs wait in line like queued ones, so several failures at once are all told about.
- If that job fails too, it's only logged. So two jobs that name each other can't go on forever.
- Nothing can be told while the application is stopping, or after a fatal error has stopped the engine. The log and the history still have the failure.

## Agents on other computers

The engine can hand runs to **agents**: other programs, usually on other computers, that have the same task types installed and connect to the engine. A busy machine's work goes to an idle one, step by step. The engine never sends code; an agent runs only the task types it has.

On the engine (the server), say which task types run on agents, and which agents may connect:

```csharp
builder.Services.AddUltimateTaskEngine(engine =>
{
    engine.AddTableTasks().AddPdfTasks();
    engine.ConfigureTask("pdf.create", policy =>
    {
        policy.Worker = WorkerKind.Agent;
        policy.MaxAttempts = 3;        // a lost agent's run is tried again on another
    });
    engine.Options.AgentServer = new AgentServerOptions
    {
        Port = 7300,
        Certificate = X509CertificateLoader.LoadPkcs12FromFile("server.pfx", password),
    }
    .AddAgent("reports-1", "sha256:…")
    .AddAgent("reports-2", "sha256:…");
});
```

On each agent, register the same task types and say where the server is:

```csharp
builder.Services.AddUltimateTaskEngine(engine => engine.AddTableTasks().AddPdfTasks());
builder.Services.AddTaskAgentService(agent =>
{
    agent.Server = "engine.example.local";
    agent.ServerFingerprint = "3F:A0:…";   // the server certificate's SHA-256 fingerprint
    agent.AgentId = "reports-1";
    agent.Key = builder.Configuration["Agent:Key"]!;
    agent.Slots = 4;
});
```

`AgentKeys.New()` makes an agent's key and the hash the server keeps; `AgentCertificates.CreateSelfSigned(name)` makes a server certificate and `AgentCertificates.Fingerprint(certificate)` gives its fingerprint.

- **Security.** Connections use TLS. An agent connects only to the server whose certificate has the fingerprint it was given, so a self-signed certificate is fine and nobody can pose as the server. Each agent has its own key; the server keeps only its hash, and removing an agent's line locks it out. A wrong id or key is refused after a pause, and the answer doesn't say which was wrong. An agent that's refused stops (with exit code 1 as a service) instead of retrying forever.
- **Who gets what.** A run waits until an agent that has its task type, with the same input and output types, has a free slot. `policy.AgentTags` limits a type to agents with those tags (such as `can-reach-db`). The time limit includes the wait.
- **Choosing among agents.** Each agent reports its computer when it connects (processors, memory, operating system, and a speed score from a quarter-second test), and how busy it is with every heartbeat (CPU in use, free memory, tasks running). The server also learns how long each task type takes on each agent. In order, it prefers: an agent that hasn't tried the run yet, for retries; one with at least 256 MB of memory free; and the one expected to finish soonest, from its own past runs, other agents' past runs scaled by speed, or speed alone before any runs, all made longer by how busy its CPU is. Agents within 20% (or half a second) of the best count as equal and take turns, most free slots first. So a slow computer still gets work, but only when faster ones are busy. Learned times are kept in memory until the server restarts. The server's debug log says why each run went where it did.
- **On the agent.** Each agent logs when a task starts and how it ended, with how long it took, so its own console shows what it's doing.
- **Tasks that might crash or hang.** Tasks run in the agent's own process, unless the agent's registration says `policy.Worker = WorkerKind.ChildProcess` for the type. Then a crash ends only that run, as `WorkerLost`, and a stuck task is killed and its slot is free again. The server needn't know: there the type still says `WorkerKind.Agent`. The agent's application must check `WorkerProcess.IsCurrent` as [described above](#tasks-that-might-crash-or-hang), and `MaxTasksPerProcess` works there too.
- **Lost agents.** The server checks each agent every 5 seconds; one that's silent for 15 seconds, or whose connection closes, is lost. Its runs end as `WorkerLost`, which the policy can retry on another agent. Every assignment has a lease id, so a result that arrives late from a lost agent is ignored. Agents reconnect by themselves, and notice a silent server too.
- **Cancelling** a run asks its agent to cancel the task. If the agent doesn't confirm within the grace period, the run ends anyway, isn't retried (it may still be going), and the agent's slot stays taken until it confirms.
- **Draining.** `agent.DrainAsync()` takes no more work and waits for what's running; stopping the service does the same within the host's shutdown time. Runs an agent cancels because it's stopping count as lost, so they're retried elsewhere.
- **Data** travels through the server, up to 256 MB per input or output, as JSON. Use the policy's `Worker = WorkerKind.Agent` only for tasks whose input and output survive that.
- **One server.** If it restarts, the runs it was running are marked `Interrupted` (with the hosting package) and aren't run again by themselves. The agents reconnect when it's back.
- `engine.Agents` lists the connected agents; with the hosting package, so does `GET /agents`.
- **Examples.** `samples/UltimateTaskEngine.Samples.Service` turns agents on with its `TaskEngine:Agents` settings and has two commands: `new-agent-key <id>` prints a key for an agent and the hash for the server, and `fingerprint` prints what agents need. `samples/UltimateTaskEngine.Samples.Agent` is an agent that runs as a console program or a Windows service; its key can come from the environment variable `Agent__Key` instead of its settings file. Task types listed under its `WorkerProcesses:TaskTypes` setting run in separate processes.

## Build

Requires the .NET 10 SDK (see `global.json`).

```
dotnet build
dotnet test
```

The tests use only your own computer. Those for database, MongoDB, SFTP and mail servers are skipped unless there are servers to test against; `eng/test-servers.ps1` starts them in Docker.

If you keep a list of words that must never be in the repository, the build checks for them (`eng/check-denylist.ps1`). See the comments in `Directory.Build.targets`.

## License

Apache-2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).
