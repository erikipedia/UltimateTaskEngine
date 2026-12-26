// An example agent: runs tasks for an engine on another computer, from the console or as a Windows service.
//
//   dotnet run                                   runs it in the console; Ctrl+C stops it
//   sc.exe create UltimateTaskEngine.Agent binPath= "<folder>\UltimateTaskEngine.Samples.Agent.exe"
//                                                installs the published program as a service
//
// Fill in the Agent section of appsettings.json first. The server's sample program makes the key
// (new-agent-key <id>) and shows the fingerprint (fingerprint). The key can also come from the
// environment variable Agent__Key, so it needn't be in the file.
using UltimateTaskEngine;
using UltimateTaskEngine.Hosting;
using UltimateTaskEngine.Tasks;

// A service starts in the system folder, so relative paths are made relative to the program's own.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "UltimateTaskEngine.Agent");

// The same task types as the server, registered the same way, so that their inputs and outputs match.
builder.Services.AddUltimateTaskEngine(engine =>
{
    engine.AddFileTasks("data").AddTableTasks().AddPdfTasks(PdfSettings);

    // These run in processes of their own, so one that crashes or hangs doesn't take the agent with it.
    var processes = builder.Configuration.GetSection("WorkerProcesses");
    foreach (var taskType in processes.GetSection("TaskTypes").Get<string[]>() ?? [])
    {
        engine.ConfigureTask(taskType, policy => policy.Worker = WorkerKind.ChildProcess);
    }

    engine.Options.WorkerProcesses.MaxTasksPerProcess = processes.GetValue<int?>("MaxTasksPerProcess");
});

// A misspelled setting is an error, not silently ignored.
builder.Services.AddTaskAgentService(agent =>
    builder.Configuration.GetSection("Agent").Bind(agent, o => o.ErrorOnUnknownConfiguration = true));

// Give running tasks a minute to finish when the service is stopped.
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMinutes(1));

var host = builder.Build();
if (WorkerProcess.IsCurrent)
{
    // The agent started this program a second time, to run tasks in it.
    await WorkerProcess.RunAsync(host.Services);
    return;
}

await host.RunAsync();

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
