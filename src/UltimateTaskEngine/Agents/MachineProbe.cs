using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace UltimateTaskEngine;

/// <summary>What an agent's computer has, as the agent reports it when it connects.</summary>
/// <param name="Processors">Logical processors.</param>
/// <param name="MemoryBytes">Memory the agent may use, which inside a container can be less than the computer has.</param>
/// <param name="OperatingSystem">The operating system, as .NET describes it.</param>
/// <param name="Architecture">The processor architecture, such as X64 or Arm64.</param>
/// <param name="SpeedScore">
/// How fast one processor is, measured with a short test when the agent starts. Only comparisons between agents
/// mean anything; a computer that scores twice as much is about twice as fast at that kind of work.
/// </param>
public sealed record AgentCapabilities(
    int Processors, long MemoryBytes, string OperatingSystem, string Architecture, double SpeedScore);

/// <summary>How busy an agent's computer is, as the agent reported it last.</summary>
/// <param name="CpuBusy">How busy all its processors are, from 0 to 1, or null if the agent can't tell.</param>
/// <param name="FreeMemoryBytes">Memory free for new work, or null if the agent can't tell.</param>
/// <param name="Running">How many tasks the agent is running.</param>
/// <param name="ReportedAt">When the server received it.</param>
public sealed record AgentLoad(double? CpuBusy, long? FreeMemoryBytes, int Running, DateTimeOffset ReportedAt);

/// <summary>Measures the computer an agent runs on. Replaceable so that tests can make up computers.</summary>
internal interface IMachineProbe
{
    AgentCapabilities Capabilities();

    /// <summary>CPU busy since the last call, and free memory. Either can be null where it can't be measured.</summary>
    (double? CpuBusy, long? FreeMemoryBytes) Load();
}

/// <summary>Measures with what the operating system offers: <c>/proc</c> on Linux, system calls on Windows.</summary>
internal sealed class MachineProbe : IMachineProbe
{
    private static readonly TimeSpan SpeedTestTime = TimeSpan.FromMilliseconds(250);
    private readonly Lock _gate = new();
    private AgentCapabilities? _capabilities;
    private (ulong Idle, ulong Total)? _lastCpu;

    public AgentCapabilities Capabilities()
    {
        lock (_gate)
        {
            return _capabilities ??= new AgentCapabilities(
                Environment.ProcessorCount,
                GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                RuntimeInformation.OSDescription,
                RuntimeInformation.OSArchitecture.ToString(),
                MeasureSpeed(SpeedTestTime));
        }
    }

    public (double? CpuBusy, long? FreeMemoryBytes) Load()
    {
        lock (_gate)
        {
            double? busy = null;
            if (CpuTimes() is { } now)
            {
                if (_lastCpu is { } last && now.Total > last.Total)
                {
                    busy = Math.Clamp(1 - ((double)(now.Idle - last.Idle) / (now.Total - last.Total)), 0, 1);
                }

                _lastCpu = now;
            }

            return (busy, FreeMemory());
        }
    }

    /// <summary>
    /// Sorts the same pseudo-random numbers again and again on one thread: ordinary work for the processor and its
    /// memory, with no special instructions that some processors have and others don't.
    /// </summary>
    /// <returns>Sorts per second, divided by 10 for a friendlier number.</returns>
    internal static double MeasureSpeed(TimeSpan time)
    {
        var source = new int[10_000];
        var state = 12345u;
        for (var i = 0; i < source.Length; i++)
        {
            state = (state * 1103515245) + 12345;
            source[i] = (int)(state >> 1);
        }

        var work = new int[source.Length];
        var watch = Stopwatch.StartNew();
        var sorts = 0;
        while (watch.Elapsed < time)
        {
            source.CopyTo(work, 0);
            Array.Sort(work);
            sorts++;
        }

        return Math.Round(sorts / watch.Elapsed.TotalSeconds / 10, 1);
    }

    private static (ulong Idle, ulong Total)? CpuTimes()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Kernel time includes idle time.
                return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null;
            }

            if (OperatingSystem.IsLinux())
            {
                // cpu  user nice system idle iowait irq softirq steal ...
                var fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var values = fields.Skip(1).Take(8).Select(f => ulong.Parse(f, CultureInfo.InvariantCulture)).ToArray();
                return (values[3] + values[4], values.Aggregate(0UL, (sum, v) => sum + v));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            // Unknown, not wrong.
        }

        return null;
    }

    /// <summary>What's free on the computer, or less if this process, or the container or service it's in, may not use it all.</summary>
    private static long? FreeMemory()
    {
        if (FreeOnComputer() is not { } free)
        {
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            free = LimitToControlGroup(free, "/sys/fs/cgroup", "/proc/self/cgroup");
        }

        return Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes - Environment.WorkingSet, 0, free);
    }

    /// <summary>
    /// Linux limits containers and services with control groups, each inside another. What's free is the least that any
    /// of them has left. Only version 2 is read, which every current Linux uses.
    /// </summary>
    internal static long LimitToControlGroup(long free, string root, string membership)
    {
        try
        {
            // "0::/system.slice/agent.service", or "0::/" in most containers.
            var line = File.ReadLines(membership).FirstOrDefault(l => l.StartsWith("0::/", StringComparison.Ordinal)) ?? "0::/";
            var groups = line[4..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var depth = groups.Length; depth >= 0; depth--)
            {
                var folder = Path.Combine([root, .. groups[..depth]]);
                var limitFile = Path.Combine(folder, "memory.max");
                if (File.Exists(limitFile) && long.TryParse(File.ReadAllText(limitFile), CultureInfo.InvariantCulture, out var limit))
                {
                    // Linux takes back cached files that aren't in use, so they count as free.
                    var used = long.Parse(File.ReadAllText(Path.Combine(folder, "memory.current")), CultureInfo.InvariantCulture);
                    var cached = File.ReadLines(Path.Combine(folder, "memory.stat")).FirstOrDefault(l => l.StartsWith("inactive_file ", StringComparison.Ordinal));
                    used -= cached is null ? 0 : long.Parse(cached.Split(' ')[1], CultureInfo.InvariantCulture);
                    free = Math.Clamp(limit - used, 0, free);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            // Without them, what's free on the computer is the best there is.
        }

        return free;
    }

    private static long? FreeOnComputer()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                return GlobalMemoryStatusEx(ref status) ? (long)status.AvailablePhysical : null;
            }

            if (OperatingSystem.IsLinux())
            {
                // "MemAvailable:   1234567 kB"
                var line = File.ReadLines("/proc/meminfo").FirstOrDefault(l => l.StartsWith("MemAvailable:", StringComparison.Ordinal));
                return line is null ? null : long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) * 1024;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
        {
            // Unknown, not wrong.
        }

        return null;
    }

    private static bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)
    {
        var ok = NativeMethods.GetSystemTimes(out var i, out var k, out var u);
        (idle, kernel, user) = (i, k, u);
        return ok;
    }

    private static bool GlobalMemoryStatusEx(ref MemoryStatus status) => NativeMethods.GlobalMemoryStatusEx(ref status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    // DllImport rather than LibraryImport, which would need the whole library compiled with unsafe code.
    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    }
}
