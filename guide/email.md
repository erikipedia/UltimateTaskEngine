# Email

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

## Reading a mailbox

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

[Back to the overview](../README.md)
