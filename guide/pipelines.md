# Pipelines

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

## Where a step gets its input

Every input in a pipeline is one of four things:

| In JSON | In C# | Meaning |
|---|---|---|
| `{ "value": … }` | `StepInput.Value(…)` | This, exactly as written. Nothing inside it is looked up |
| `{ "from": "orders" }` | `StepInput.From("orders")` | The output of step `orders`, which then runs first |
| `{ "fields": { … } }` | `StepInput.Fields(…)` | An object, in which each field is again one of these four |
| `{ "list": [ … ] }` | `StepInput.List(…)` | A list, in which each item is again one of these four |

So a step whose whole input is fixed needs only `value`. As soon as one part of it comes from somewhere else, use `fields`, and say for each part whether it's a `value` or `from` somewhere:

```json
{ "id": "all", "task": "database.query", "input": { "value": { "database": "shop", "sql": "SELECT * FROM orders" } } },
{ "id": "first", "task": "table.limit", "input": { "fields": {
    "table": { "from": "all" },
    "count": { "value": 10 } } } }
```

`from` can name these:

| `from` | What it is |
|---|---|
| `orders` | The output of step `orders` |
| `$input` | What the pipeline was given. For a job, that's its [`JobRun`](jobs.md) |
| `$item` | In a step with `forEach`, the item |
| `$matching.report` | In a step with `forEach`, what step `report` made for the same item |

Each can go on with a dot and a member, such as `$input.lastSuccessAt`.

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

## The time of a run

A task that needs "now" should use `context.RunStartedAt`, not the clock. It's when the whole pipeline's run started, in UTC, and the same for every step, item and retry, also in other processes and on agents. So a file name and the rows in the file agree, even if the run passes midnight.

## For each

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

## Conditional steps

`When` and `Unless` take any true/false value, usually the output of another step:

```csharp
var definition = new PipelineBuilder("route")
    .Step("is-urgent", "message.is-urgent", StepInput.Pipeline)
    .Step("page", "message.page", StepInput.Pipeline).When(StepInput.From("is-urgent"))
    .Step("email", "message.email", StepInput.Pipeline).Unless(StepInput.From("is-urgent"))
    .Build();
```

`table.has-rows` answers for a table: whether it has any rows, or `atLeast` and `atMost` so many, of all rows or of those that meet conditions or a formula.

In JSON, add `"when": { "from": "is-urgent" }` or `"unless": { "from": "is-urgent" }` to the step. Skipping a step also skips every step that depends on it. The others carry on, and the pipeline can still succeed.

A condition that turns out empty, neither true nor false, is an error and fails the pipeline.

[Back to the overview](../README.md)
