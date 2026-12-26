// An example host: runs the jobs in appsettings.json, from the console or as a Windows service.
//
//   dotnet run                                   runs it in the console; Ctrl+C stops it
//   sc.exe create UltimateTaskEngine binPath= "<folder>\UltimateTaskEngine.Samples.Service.exe"
//                                                installs the published program as a service
//
// Drop a CSV file into data\inbox and a PDF report appears in data\reports.
// While it runs, http://127.0.0.1:5088/status shows the jobs and their last runs.
//
// Agents (optional; see the Agents section in appsettings.json and the agent sample):
//
//   UltimateTaskEngine.Samples.Service new-agent-key <id>    makes a key for an agent, and the hash for this server
//   UltimateTaskEngine.Samples.Service fingerprint           shows the fingerprint that agents need
using System.Net;
using System.Security.Cryptography.X509Certificates;
using UltimateTaskEngine;
using UltimateTaskEngine.Hosting;
using UltimateTaskEngine.Tasks;

// A service starts in the system folder, so relative paths are made relative to the program's own.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
foreach (var folder in new[] { "data", "data/inbox", "data/done", "data/failed", "data/reports" })
{
    Directory.CreateDirectory(folder);
}

var builder = Host.CreateApplicationBuilder(args);
var settings = builder.Configuration.GetSection("TaskEngine");
var agents = settings.GetSection("Agents");
var certificateFile = agents["Certificate"] ?? "data/agent-server.pfx";

switch (args.FirstOrDefault())
{
    case "new-agent-key" when args.Length == 2:
        var (key, hash) = AgentKeys.New();
        Console.WriteLine($"For agent '{args[1]}' (Agent:Key in its settings; keep it secret):");
        Console.WriteLine($"  {key}");
        Console.WriteLine("For this server (TaskEngine:Agents:Allowed in its settings):");
        Console.WriteLine($"  \"{args[1]}\": \"{hash}\"");
        return 0;

    case "fingerprint":
        Console.WriteLine(AgentCertificates.Fingerprint(ServerCertificate(certificateFile, agents["Name"])));
        return 0;

    case "new-agent-key" or "fingerprint":
        Console.Error.WriteLine("Usage: new-agent-key <agent id> | fingerprint");
        return 2;
}

builder.Services.AddWindowsService(o => o.ServiceName = "UltimateTaskEngine");

// The engine and the tasks the pipelines may use. Only these can run.
builder.Services.AddUltimateTaskEngine(engine =>
{
    // Pipelines can only reach files in the data folder.
    engine.AddFileTasks("data").AddTableTasks().AddPdfTasks(PdfSettings);
    if (agents.GetValue<bool>("Enabled"))
    {
        UseAgents(engine);
    }
});

builder.Services.AddTaskEngineHost(host =>
{
    host.UseSqliteHistory(settings["History"] ?? "data/history.db");
    host.AddJobs(settings.GetSection("Jobs"));
    if (settings.GetValue<int?>("StatusPort") is { } port)
    {
        host.AddStatusApi(port);
    }
});

// Give running work a minute to finish when the service is stopped.
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMinutes(1));

await builder.Build().RunAsync();
return 0;

// Lets agents run the task types listed under Agents:TaskTypes.
void UseAgents(TaskEngineBuilder engine)
{
    var certificate = ServerCertificate(certificateFile, agents["Name"]);
    var options = new AgentServerOptions
    {
        Address = IPAddress.Parse(agents["Address"] ?? "127.0.0.1"),
        Port = agents.GetValue("Port", 7300),
        Certificate = certificate,
    };
    foreach (var agent in agents.GetSection("Allowed").GetChildren())
    {
        options.AddAgent(agent.Key, agent.Value ?? "");
    }

    engine.Options.AgentServer = options;
    foreach (var taskType in agents.GetSection("TaskTypes").Get<string[]>() ?? [])
    {
        engine.ConfigureTask(taskType, policy =>
        {
            policy.Worker = WorkerKind.Agent;

            // A run whose agent is lost is tried again on another.
            policy.MaxAttempts = Math.Max(policy.MaxAttempts, 3);
        });
    }

    Console.WriteLine($"Agents connect on {options.Address}:{options.Port}. Server certificate fingerprint: {AgentCertificates.Fingerprint(certificate)}");
}

// PDFs need font files outside Windows. They come from the Pdf settings, or else the usual DejaVu fonts are used.
void PdfSettings(PdfOptions pdf)
{
    builder.Configuration.GetSection("Pdf").Bind(pdf, o => o.ErrorOnUnknownConfiguration = true);
    if (pdf.FontFiles is not null || OperatingSystem.IsWindows())
    {
        return;
    }

    string[] folders = ["/usr/share/fonts/truetype/dejavu", "/usr/share/fonts/TTF", "/usr/share/fonts/dejavu", "/usr/share/fonts/truetype"];
    var folder = folders.FirstOrDefault(f => File.Exists(Path.Combine(f, "DejaVuSans.ttf")))
        ?? throw new InvalidOperationException(
            "PDFs need font files. Install the DejaVu fonts, or set Pdf:FontFamily and Pdf:FontFiles:Regular in appsettings.json.");
    pdf.FontFamily = "DejaVu Sans";
    var bold = Path.Combine(folder, "DejaVuSans-Bold.ttf");
    pdf.FontFiles = new PdfFontFiles(Path.Combine(folder, "DejaVuSans.ttf"), File.Exists(bold) ? bold : null);
}

// The agent server's certificate. The first time, a self-signed one is made and kept in the data folder.
static X509Certificate2 ServerCertificate(string file, string? name)
{
    if (!File.Exists(file))
    {
        using var created = AgentCertificates.CreateSelfSigned(name ?? Environment.MachineName);

        // Readable by anyone who can read the data folder. Protect that folder like the program itself.
        File.WriteAllBytes(file, created.Export(X509ContentType.Pfx));
    }

    return X509CertificateLoader.LoadPkcs12FromFile(file, null);
}
