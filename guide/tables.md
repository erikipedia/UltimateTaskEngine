# Tables and formulas

`AddTableTasks()` adds these tasks. A table has rows of typed columns, and never changes once it's made. The whole table is held in memory; see [how much data fits](../README.md#how-much-data).

## CSV

This pipeline adds up the paid amounts in a CSV text per shop:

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

## The tasks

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
| `table.extract-text` | Values from texts, such as emails: one column per value |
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

**Values from texts.** `table.extract-text` finds values in a column with texts, such as the `text` of the emails from `mailbox.read`. Write the words around a value, with `{text}`, `{number}` or `{date}` in its place:

```json
{ "id": "requests", "task": "table.extract-text", "input": { "fields": {
    "table": { "from": "messages" }, "column": { "value": "text" }, "region": { "value": "en-US" },
    "values": { "value": [
      { "name": "orderId", "find": "Order Id: {number}", "type": "text" },
      { "name": "ordered", "find": "Order date: {date}" },
      { "name": "total", "find": "Total: ${number}" },
      { "name": "customer", "find": "Customer: {text}" }] } } } }
```

- Each text gives one row. The new columns take the place of the text, unless you set `keepColumn`. A value that isn't there is null, so `table.filter` can set incomplete ones apart. If no text has it, the log says so. An email that only has HTML has no `text`, so all its values are null.
- Extra spaces don't matter, nor do capital and small letters. `{text}` goes on until the words after it, or else the end of the line. If the value is on the next line, put `\n` in the words: `Customer:\n{text}`.
- A `{number}` is a decimal and a `{date}` a date, unless `type` says otherwise. Ids are best kept as `text`, so that `00123` keeps its zeros. An id with letters or dashes, such as `A-123`, needs `{text}` or a pattern.
- `region` says how numbers and dates are written: `1,234` is a thousand in `en-US` and a bit more than one in `de-DE`. Without it, only `1234.5` and `2026-12-31` are read. For dates in one fixed style, give the value a `format` such as `dd/MM/yyyy`.
- A value that's there but can't be read, such as 31 February, is an error. With `"unreadable": "null"` it's null, and the log says why.
- If a value is in the text more than once, the first counts. `"which": "last"` takes the last, and `"which": "fail"` makes it an error.
- For harder cases, use `pattern` instead of `find`: a .NET regular expression, such as `"pattern": "ref ([A-Z]{2}-\\d+)"`. The value is its first group. A search that takes more than 2 seconds is an error.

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

## Formulas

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

[Back to the overview](../README.md)
