using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace UltimateTaskEngine.Tasks;

/// <summary>How to reach an SFTP server, and what pipelines may do there.</summary>
public sealed class SftpServerOptions
{
    /// <summary>The server's name or address.</summary>
    public required string Host { get; set; }

    /// <summary>Its port. 22 if not set.</summary>
    public int Port { get; set; } = 22;

    /// <summary>The account.</summary>
    public required string Username { get; set; }

    /// <summary>The password, if the account uses one. Read it from a secret store.</summary>
    public string? Password { get; set; }

    /// <summary>A private key file, if the account uses keys.</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>The private key's passphrase, if it has one.</summary>
    public string? PrivateKeyPassphrase { get; set; }

    /// <summary>
    /// The server's host key fingerprint, as <c>ssh-keygen -lf</c> shows it, such as <c>SHA256:abc...</c>. It proves
    /// that the server is the right one. Required, unless <see cref="AcceptAnyHostKey"/> is on.
    /// </summary>
    public string? HostKeyFingerprint { get; set; }

    /// <summary>Accepts any server that answers. Only for tests: anyone in between could read the files and the password.</summary>
    public bool AcceptAnyHostKey { get; set; }

    /// <summary>The folder that pipelines work in. They can't reach anything outside it. The account's home folder if not set.</summary>
    public string RootPath { get; set; } = ".";

    /// <summary>How long connecting and each step may take. 30 seconds if not set.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The largest file a task may read. 50 MB if not set.</summary>
    public long MaxFileBytes { get; set; } = 50 * 1024 * 1024;
}

/// <summary>Registers the SFTP tasks.</summary>
public static class SftpTasks
{
    /// <summary>
    /// Registers the tasks that use SFTP servers. Their names start with <c>sftp.</c>. Add the servers themselves
    /// with <see cref="AddSftpServer"/>.
    /// </summary>
    /// <param name="engine">The builder.</param>
    /// <returns>The same builder.</returns>
    public static TaskEngineBuilder AddSftpTasks(this TaskEngineBuilder engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        engine.Services.TryAddSingleton(services => new SftpServers(services, services.GetServices<NamedSftpServer>()));
        return engine
            .AddTask<SftpListTask>()
            .AddTask<SftpReadTask>()
            .AddTask<SftpReadFileTask>()
            .AddTask<SftpReadAllTask>()
            .AddTask<SftpWriteTask>()
            .AddTask<SftpMoveTask>()
            .AddTask<SftpDeleteTask>();
    }

    /// <summary>Makes an SFTP server available to pipelines. They can only use files below its root folder.</summary>
    /// <param name="engine">The builder.</param>
    /// <param name="name">What pipelines call it.</param>
    /// <param name="options">Makes the settings. It's called each time a task connects, so a password can come from a secret store.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentException">The name is missing or taken.</exception>
    public static TaskEngineBuilder AddSftpServer(this TaskEngineBuilder engine, string name, Func<IServiceProvider, SftpServerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (engine.Services.Select(s => s.IsKeyedService ? null : s.ImplementationInstance as NamedSftpServer)
            .Any(other => other is not null && other.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"The name '{name}' is already taken.", nameof(name));
        }

        engine.Services.AddSingleton(new NamedSftpServer(name, options));
        return engine;
    }
}

/// <summary>The SFTP servers that the application registered with <see cref="SftpTasks.AddSftpServer"/>.</summary>
public sealed class SftpServers
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, NamedSftpServer> _servers;

    internal SftpServers(IServiceProvider services, IEnumerable<NamedSftpServer> servers)
    {
        _services = services;
        _servers = servers.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Connects to a server. The caller disposes the connection.</summary>
    internal async Task<SftpConnection> ConnectAsync(string name, CancellationToken cancellationToken)
    {
        if (!_servers.TryGetValue(name, out var server))
        {
            throw new ArgumentException($"There is no SFTP server '{name}'. The registered ones are: {string.Join(", ", _servers.Keys)}.");
        }

        var options = server.Options(_services);
        if (options.HostKeyFingerprint is null && !options.AcceptAnyHostKey)
        {
            throw new InvalidOperationException(
                $"SFTP server '{name}' has no host key fingerprint, so it can't be told apart from an impostor. Set HostKeyFingerprint.");
        }

        List<AuthenticationMethod> logins = [];
        if (options.Password is not null)
        {
            logins.Add(new PasswordAuthenticationMethod(options.Username, options.Password));
        }

        if (options.PrivateKeyPath is not null)
        {
            logins.Add(new PrivateKeyAuthenticationMethod(options.Username, new PrivateKeyFile(options.PrivateKeyPath, options.PrivateKeyPassphrase)));
        }

        if (logins.Count == 0)
        {
            throw new InvalidOperationException($"SFTP server '{name}' has neither a password nor a private key.");
        }

        var client = new SftpClient(new ConnectionInfo(options.Host, options.Port, options.Username, [.. logins]) { Timeout = options.Timeout })
        {
            OperationTimeout = options.Timeout,
        };
        string? received = null;
        client.HostKeyReceived += (_, key) =>
        {
            received = key.FingerPrintSHA256;
            key.CanTrust = options.AcceptAnyHostKey || SftpPaths.SameFingerprint(key.FingerPrintSHA256, options.HostKeyFingerprint!);
        };

        try
        {
            await client.ConnectAsync(cancellationToken);
            return new SftpConnection(client, SftpPaths.Root(options.RootPath), options.MaxFileBytes);
        }
        catch (SshConnectionException exception) when (received is not null && !options.AcceptAnyHostKey
            && !SftpPaths.SameFingerprint(received, options.HostKeyFingerprint!))
        {
            client.Dispose();
            throw new InvalidOperationException(
                $"SFTP server '{name}' has the host key SHA256:{received}, not the registered one. It may be an impostor, or its key changed. Nothing was sent.",
                exception);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

/// <summary>An open connection, and the folder it may use.</summary>
internal sealed class SftpConnection(SftpClient client, string root, long maxFileBytes) : IDisposable
{
    public SftpClient Client => client;

    public long MaxFileBytes => maxFileBytes;

    /// <summary>Turns a path from a pipeline into one on the server, inside the root folder.</summary>
    public string Resolve(string path) => SftpPaths.Combine(root, path);

    /// <summary>The path as a pipeline sees it, relative to the root folder.</summary>
    public string Relative(string fullPath) => SftpPaths.Relative(root, fullPath);

    public void Dispose()
    {
        if (client.IsConnected)
        {
            client.Disconnect();
        }

        client.Dispose();
    }
}

internal sealed record NamedSftpServer(string Name, Func<IServiceProvider, SftpServerOptions> Options);
