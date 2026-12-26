# PDF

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

[Back to the overview](../README.md)
