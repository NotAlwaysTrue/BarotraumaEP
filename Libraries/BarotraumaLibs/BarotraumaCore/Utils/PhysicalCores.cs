using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Barotrauma;

// Id names a physical core, while LogicalCpus contains the allowed SMT siblings.
internal sealed record PhysicalCore(int Id, int Performance, int[] LogicalCpus)
{
    internal static (PhysicalCore[] Cores, string? Option) Select(string[] args, out string? warning)
    {
        warning = null;
        int index = Array.FindLastIndex(args, arg => arg.Equals("-corecount", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("-forceusephysiccore", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("-forceuselogiccore", StringComparison.OrdinalIgnoreCase));
        string? option = index < 0 ? null : args[index].ToLowerInvariant();
        PhysicalCore[] available;
        try
        {
            available = OperatingSystem.IsWindows() ? WindowsCores.Discover() :
                OperatingSystem.IsLinux() ? LinuxCores.Discover(requireGlobalIds: option == "-forceusephysiccore") : MacCores.Discover();
            if (available.Length == 0) { throw new InvalidOperationException("No available physical CPU cores."); }
        }
        catch (Exception error) when (option == null && (IsAffinityError(error) ||
            error is IOException or UnauthorizedAccessException or FormatException or OverflowException or InvalidOperationException))
        {
            warning = $"CPU topology unavailable. Using the runtime scheduler without affinity: {error.Message}";
            return (Array.Empty<PhysicalCore>(), null);
        }
        if (option == null) { return (available, null); }

        if (index + 1 >= args.Length) { throw new ArgumentException($"Missing value for {option}."); }
        string value = args[index + 1];
        if (option == "-corecount")
        {
            int count = ParseNumber(value, option);
            if (count < 1 || count > available.Length)
            {
                throw new ArgumentException($"Requested {count} cores; available physical core count is {available.Length}.");
            }
            return (available.Take(count).ToArray(), option);
        }

        int[] ids = value.Split(',').Select(s => ParseNumber(s.Trim(), option)).ToArray();
        if (ids.Distinct().Count() != ids.Length) { throw new ArgumentException($"Duplicate ID in {option}."); }
        bool logical = option == "-forceuselogiccore";
        if (OperatingSystem.IsMacOS())
        {
            int count = logical
                ? MacCores.PhysicalBudget(ids.Length, available.Length, MacCores.LogicalCpuCount)
                : Math.Min(ids.Length, available.Length);
            warning = $"{option} selects a budget of {count} physical cores on macOS; macOS chooses the actual CPUs.";
            return (available.Take(count).ToArray(), option);
        }

        if (logical)
        {
            var byCpu = available.SelectMany(core => core.LogicalCpus.Select(cpu => (cpu, core)))
                .ToDictionary(pair => pair.cpu, pair => pair.core);
            // Group in request order so client reservations still operate on whole physical cores.
            var groups = ids.GroupBy(cpu => byCpu.TryGetValue(cpu, out var core) ? core :
                throw new ArgumentException($"Logical CPU {cpu} is unavailable. Available IDs: {string.Join(",", byCpu.Keys)}."));
            return (groups.Select(group => group.Key with { LogicalCpus = group.ToArray() }).ToArray(), option);
        }

        var byId = available.ToDictionary(core => core.Id);
        return (ids.Select(id => byId.TryGetValue(id, out var core) ? core :
            throw new ArgumentException($"Physical core {id} is unavailable. Available IDs: {string.Join(",", byId.Keys)}.")).ToArray(), option);
    }

    private static int ParseNumber(string text, string option) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
            ? number : throw new ArgumentException($"Invalid integer '{text}' for {option}.");

    internal static bool IsAffinityError(Exception error) =>
        error is Win32Exception or EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException;

    internal static int CurrentNativeThreadId => OperatingSystem.IsWindows() ? WindowsCores.GetCurrentThreadId() :
        OperatingSystem.IsLinux() ? LinuxCores.gettid() : 0;

    internal void Bind(int threadId = 0) => Bind(LogicalCpus, threadId);

    internal static void Bind(int[] cpus, int threadId = 0)
    {
        if (OperatingSystem.IsWindows()) { WindowsCores.Bind(cpus, threadId); }
        else if (OperatingSystem.IsLinux()) { LinuxCores.Bind(cpus, threadId); }
    }

    internal static void BindWithinBudget(int[] cpus)
    {
        if (OperatingSystem.IsWindows())
        {
            // A hard affinity mask spans one processor group. Use the widest permitted group.
            var group = cpus.GroupBy(cpu => cpu / 64).MaxBy(group => group.Count())!;
            WindowsCores.Bind(group.ToArray(), threadId: 0);
        }
        else if (OperatingSystem.IsLinux())
        {
            LinuxCores.Bind(cpus, threadId: 0);
        }
    }

    internal Action BindTemporarily()
    {
        if (OperatingSystem.IsWindows()) { return WindowsCores.BindTemporarily(LogicalCpus); }
        if (OperatingSystem.IsLinux()) { return LinuxCores.BindTemporarily(LogicalCpus); }
        return static () => { };
    }
}

internal static class MacCores
{
    internal static int LogicalCpuCount => Read("hw.logicalcpu");

    internal static int PhysicalBudget(int requestedLogical, int physical, int logical)
    {
        if (logical < physical) { throw new InvalidOperationException("Invalid macOS logical CPU count."); }
        // macOS chooses CPU placement. Round a partial physical core up and cap the budget.
        return (int)(((long)Math.Min(requestedLogical, logical) * physical + logical - 1) / logical);
    }

    [DllImport("libSystem.B.dylib")]
    private static extern int sysctlbyname(string name, out int value, ref nuint size, IntPtr newValue, nuint newSize);

    private static int Read(string name)
    {
        nuint size = sizeof(int);
        return sysctlbyname(name, out int value, ref size, IntPtr.Zero, 0) == 0 ? value : 0;
    }

    internal static PhysicalCore[] Discover()
    {
        int count = Read("hw.physicalcpu");
        if (count == 0) { throw new InvalidOperationException("Could not read hw.physicalcpu."); }
        int fast = Read("hw.nperflevels") > 1 ? Read("hw.perflevel0.physicalcpu") : count;
        return Enumerable.Range(0, count).Select(i => new PhysicalCore(i, i < fast ? 1 : 0, Array.Empty<int>())).ToArray();
    }
}

internal static class LinuxCores
{
    [DllImport("libc")]
    internal static extern int gettid();
    [DllImport("libc", SetLastError = true)]
    private static extern int sched_getaffinity(int pid, nuint size, [Out] byte[] mask);
    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setaffinity(int pid, nuint size, byte[] mask);

    private static IEnumerable<int> CpuList(string path)
    {
        foreach (string range in File.ReadAllText(path).Trim().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = range.Split('-');
            int first = int.Parse(parts[0], CultureInfo.InvariantCulture);
            int last = int.Parse(parts[^1], CultureInfo.InvariantCulture);
            for (int cpu = first; cpu <= last; cpu++) { yield return cpu; }
        }
    }

    internal static PhysicalCore[] Discover(bool requireGlobalIds)
    {
        const string sys = "/sys/devices/system/cpu";
        byte[] mask = GetAffinity();
        const string pCoreFile = "/sys/bus/event_source/devices/cpu_core/cpus";
        var fast = File.Exists(pCoreFile) ? CpuList(pCoreFile).ToHashSet() : null;
        var result = new List<PhysicalCore>();
        var seen = new HashSet<int>();
        int id = 0;
        bool IsAllowed(int cpu) => cpu / 8 < mask.Length && (mask[cpu / 8] & (1 << (cpu % 8))) != 0;
        // Only explicit IDs need the numbering of cores outside the process's CPU mask.
        var cpus = requireGlobalIds ? CpuList(sys + "/online").Order() : Enumerable.Range(0, mask.Length * 8).Where(IsAllowed);
        foreach (int cpu in cpus)
        {
            string dir = $"{sys}/cpu{cpu}";
            int[] siblings = CpuList(dir + "/topology/thread_siblings_list").ToArray();
            if (!seen.Add(siblings.Min())) { continue; }
            int[] allowed = siblings.Where(IsAllowed).ToArray();
            if (allowed.Length > 0)
            {
                int performance = 0;
                if (fast != null) { performance = fast.Contains(cpu) ? 1 : 0; }
                else if (File.Exists(dir + "/cpu_capacity"))
                {
                    performance = int.Parse(File.ReadAllText(dir + "/cpu_capacity").Trim(), CultureInfo.InvariantCulture);
                }
                result.Add(new PhysicalCore(id, performance, allowed));
            }
            id++;
        }
        return result.ToArray();
    }

    internal static void Bind(int[] cpus, int threadId)
    {
        var mask = new byte[(cpus.Max() / 64 + 1) * 8];
        foreach (int cpu in cpus) { mask[cpu / 8] |= (byte)(1 << (cpu % 8)); }
        SetAffinity(threadId, mask);
    }

    internal static Action BindTemporarily(int[] cpus)
    {
        int threadId = gettid();
        byte[] previous = GetAffinity();
        Bind(cpus, threadId);
        return () => SetAffinity(threadId, previous);
    }

    private static byte[] GetAffinity()
    {
        byte[] mask = new byte[128];
        while (sched_getaffinity(0, (nuint)mask.Length, mask) != 0)
        {
            if (Marshal.GetLastPInvokeError() != 22) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }
            Array.Resize(ref mask, checked(mask.Length * 2));
        }
        return mask;
    }

    private static void SetAffinity(int threadId, byte[] mask)
    {
        if (sched_setaffinity(threadId, (nuint)mask.Length, mask) != 0) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }
    }
}
