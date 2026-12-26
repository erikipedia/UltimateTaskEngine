using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace UltimateTaskEngine;

/// <summary>
/// Lets agents on other computers connect to this engine and run the task types whose policy is
/// <see cref="WorkerKind.Agent"/>. Connections are encrypted with TLS, and each agent proves who it is with its
/// own key.
/// </summary>
public sealed class AgentServerOptions
{
    private readonly Dictionary<string, string> _agents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The address to listen on. All of this computer's addresses if not set.</summary>
    public IPAddress Address { get; set; } = IPAddress.Any;

    /// <summary>The port to listen on. 0 picks a free one; see <see cref="TaskEngine.AgentServerPort"/>.</summary>
    public int Port { get; set; } = 7300;

    /// <summary>
    /// The server's certificate, with its private key. A self-signed one is fine: agents check it by its
    /// fingerprint, not by who issued it. See <see cref="AgentCertificates"/>.
    /// </summary>
    public X509Certificate2? Certificate { get; set; }

    /// <summary>How often the server checks that each agent is still there. 5 seconds if not set.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long an agent may be silent before it counts as lost and its tasks end as
    /// <see cref="TaskRunState.WorkerLost"/>. 15 seconds if not set.
    /// </summary>
    public TimeSpan LostAfter { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The agents that may connect, by id, with the hash of each one's key.</summary>
    public IReadOnlyDictionary<string, string> Agents => _agents;

    /// <summary>Lets an agent connect. Only the key's hash is kept, so this setting doesn't hold the key itself.</summary>
    /// <param name="agentId">The agent's id, as in its <see cref="AgentOptions.AgentId"/>. Case is ignored.</param>
    /// <param name="keyHash">The hash of its key, from <see cref="AgentKeys.Hash"/>.</param>
    /// <returns>These options.</returns>
    public AgentServerOptions AddAgent(string agentId, string keyHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (!AgentKeys.IsHash(keyHash))
        {
            throw new ArgumentException($"The key hash for agent '{agentId}' isn't one made by AgentKeys.Hash.", nameof(keyHash));
        }

        _agents[agentId] = keyHash;
        return this;
    }

    internal void Validate()
    {
        if (Certificate is not { HasPrivateKey: true })
        {
            throw new InvalidOperationException("The agent server needs a certificate with its private key.");
        }

        if (Port is < 0 or > 65535)
        {
            throw new InvalidOperationException($"The agent server's port can't be {Port}.");
        }

        if (HeartbeatInterval <= TimeSpan.Zero || LostAfter <= HeartbeatInterval)
        {
            throw new InvalidOperationException("The heartbeat interval must be positive, and shorter than the time after which an agent counts as lost.");
        }

        if (_agents.Count == 0)
        {
            throw new InvalidOperationException("The agent server lets no agent connect. Add each one with AddAgent.");
        }
    }
}

/// <summary>How an agent finds its server and what it offers. The agent's task types are the ones registered with it.</summary>
public sealed class AgentOptions
{
    /// <summary>The server's host name or address.</summary>
    public string Server { get; set; } = "";

    /// <summary>The server's port.</summary>
    public int Port { get; set; } = 7300;

    /// <summary>
    /// The SHA-256 fingerprint of the server's certificate, from <see cref="AgentCertificates.Fingerprint"/>.
    /// The agent connects to no other server, so nobody can pose as the server to get its key or its work.
    /// </summary>
    public string ServerFingerprint { get; set; } = "";

    /// <summary>This agent's id, as the server knows it.</summary>
    public string AgentId { get; set; } = "";

    /// <summary>This agent's key, from <see cref="AgentKeys.New"/>. Keep it out of source control.</summary>
    public string Key { get; set; } = "";

    /// <summary>How many tasks the agent runs at once. The number of processors if not set.</summary>
    public int Slots { get; set; } = Environment.ProcessorCount;

    /// <summary>What the agent offers, such as <c>can-reach-db</c>. Task types can require tags; see <see cref="TaskPolicy.AgentTags"/>.</summary>
    public IList<string> Tags { get; } = [];

    /// <summary>The longest wait between attempts to reach the server. 30 seconds if not set.</summary>
    public TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Server) || Port is < 1 or > 65535)
        {
            throw new InvalidOperationException("The agent needs the server's name and a port.");
        }

        if (AgentCertificates.Normalize(ServerFingerprint) is null)
        {
            throw new InvalidOperationException("The agent needs the server certificate's SHA-256 fingerprint.");
        }

        if (string.IsNullOrWhiteSpace(AgentId) || string.IsNullOrWhiteSpace(Key))
        {
            throw new InvalidOperationException("The agent needs its id and key.");
        }

        if (Slots < 1 || MaxReconnectDelay <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("The agent needs at least one slot, and a positive reconnect delay.");
        }
    }
}

/// <summary>Makes the keys that agents prove who they are with.</summary>
public static class AgentKeys
{
    private const string HashPrefix = "sha256:";

    /// <summary>Makes a new random key, and its hash for the server.</summary>
    /// <returns>The key, for the agent, and its hash, for <see cref="AgentServerOptions.AddAgent"/>.</returns>
    public static (string Key, string Hash) New()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (key, Hash(key));
    }

    /// <summary>Hashes a key, for the server's settings.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The hash.</returns>
    public static string Hash(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return HashPrefix + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    }

    internal static bool IsHash(string? hash) =>
        hash is { Length: 71 } && hash.StartsWith(HashPrefix, StringComparison.Ordinal) && hash[HashPrefix.Length..].All(Uri.IsHexDigit);

    /// <summary>Compares in constant time, so the time taken says nothing about the hash.</summary>
    internal static bool Matches(string key, string hash) =>
        CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(Hash(key)), System.Text.Encoding.ASCII.GetBytes(hash.ToLowerInvariant()));
}

/// <summary>Helps with the agent server's certificate.</summary>
public static class AgentCertificates
{
    /// <summary>
    /// Makes a self-signed certificate for the agent server. Save it with its private key, for example with
    /// <c>Export(X509ContentType.Pfx, password)</c>, and give agents its <see cref="Fingerprint"/>.
    /// </summary>
    /// <param name="hostName">The server's name.</param>
    /// <param name="validFor">How long it's valid. 5 years if not set.</param>
    /// <returns>The certificate, with its private key.</returns>
    public static X509Certificate2 CreateSelfSigned(string hostName, TimeSpan? validFor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostName);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={hostName}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(hostName);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now + (validFor ?? TimeSpan.FromDays(5 * 365)));

        // Through PFX, so the private key works with TLS on Windows too.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>The certificate's SHA-256 fingerprint, for <see cref="AgentOptions.ServerFingerprint"/>.</summary>
    /// <param name="certificate">The certificate.</param>
    /// <returns>The fingerprint, as hexadecimal digits in pairs.</returns>
    public static string Fingerprint(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return string.Join(':', Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).Chunk(2).Select(c => new string(c)));
    }

    /// <summary>Hexadecimal digits only, in capitals, or null if it isn't a SHA-256 fingerprint.</summary>
    internal static string? Normalize(string? fingerprint)
    {
        var digits = new string((fingerprint ?? "").Where(c => c is not (':' or ' ' or '-')).ToArray()).ToUpperInvariant();
        return digits.Length == 64 && digits.All(Uri.IsHexDigit) ? digits : null;
    }
}
