# Templates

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
- `json` escapes them for use between quotes: `"name": "{{ row.name }}"`. `{{ row.name | json }}` adds the quotes itself and writes `null` for an empty cell. It also takes a whole row or table. `{{ orders | table }}` writes a table with its column types, for the tables in a [PDF](pdf.md).
- `xml` escapes them, and refuses characters that XML can't hold.

An unknown name, column or filter is an error, not a blank, and the message lists the names there are. Templates can't read files or run code, and one that never ends is stopped. A tag on a line of its own leaves an empty line behind; `{%-` and `-%}` remove the spaces and line breaks next to them.

[Back to the overview](../README.md)
