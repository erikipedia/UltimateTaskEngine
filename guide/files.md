# Files and SFTP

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
- **The check isn't a wall against other programs.** It's made just before the file is opened. Someone who can already change the allowed folders could swap a folder for a link in between, and so point a step at another place. Give untrusted people no write access there, and run the application with an account that can only reach the files it needs.
- A path that ends with `/` means into that folder, under the file's own name. Missing folders are an error unless `createFolders` is set.
- Nothing is replaced unless you ask: `overwrite` for copying and moving, `ifExists` for writing.
- Nobody ever sees half a file: it's written under a temporary name first. Only appending text is different.
- For a date in a file name, make the path with `text.template`: `data/out/orders-{{ now | date: 'yyyy-MM-dd' }}.csv`.

## SFTP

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

[Back to the overview](../README.md)
