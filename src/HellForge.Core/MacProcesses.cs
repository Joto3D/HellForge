using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace HellForge.Core;

// What /proc gives Linux, read through libproc and sysctl(KERN_PROCARGS2) on macOS. ps would not do: it joins the
// arguments with spaces, and HellForge's own folder is "Application Support", so a path in a command line could not be
// told from two arguments; it also has no environment and no working folder, which the installation match uses. Another
// user's process, and one the kernel hides, is simply not readable and is skipped, as an unreadable /proc entry is.
// On macOS the Windows programs are host processes of fexdarwin-run: the guest's command line is the host's arguments.
public static class MacProcesses
{
    const uint AllPids = 1;
    const int BsdInfo = 3, VnodePathInfo = 9;
    const int BsdInfoSize = 136, VnodePathInfoSize = 4096, PathMax = 1024;
    const int ProcessZombie = 5, VnodeInfoSize = 152;

    public static IReadOnlyList<int> Pids()
    {
        if (!OperatingSystem.IsMacOS()) return [];
        try
        {
            var size = proc_listpids(AllPids, 0, IntPtr.Zero, 0);
            if (size <= 0) return [];
            var buffer = Marshal.AllocHGlobal(size + 4096);
            try
            {
                var used = proc_listpids(AllPids, 0, buffer, size + 4096);
                var pids = new List<int>(Math.Max(used, 0) / 4);
                for (var offset = 0; offset + 4 <= used; offset += 4)
                    if (Marshal.ReadInt32(buffer, offset) is > 0 and var pid) pids.Add(pid);
                return pids;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return []; }
    }

    // The process as LinuxInstallProcesses matches it, or null when it is gone or the kernel will not tell.
    public static LinuxProcessInfo? Read(int pid)
    {
        if (!OperatingSystem.IsMacOS() || pid <= 0) return null;
        try
        {
            var executable = Executable(pid);
            var raw = ProcArgs(pid);
            var (arguments, environment) = raw == null ? ([], []) : Parse(raw, out _) ?? ([], []);
            var name = DisplayName(ShortName(pid), executable, arguments);
            if (name.Length == 0) return null;
            return new(name, executable, arguments, environment, WorkingDirectory(pid));
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    // pid's parent, start time and state, as /proc/<pid>/stat gives them; null for a pid that does not exist.
    public static LinuxProcessIdentity.ProcessStat? Stat(int pid)
    {
        if (!OperatingSystem.IsMacOS() || pid <= 0) return null;
        try
        {
            var buffer = new byte[BsdInfoSize];
            return Info(pid, BsdInfo, buffer) >= BsdInfoSize ? ParseBsdInfo(buffer) : null;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    // The game's host process: Wine's helldivers2.exe under fexdarwin-run is not named so in the process list, but its
    // arguments name the program.
    public static bool GameRunning(string program = "helldivers2.exe") =>
        Pids().Any(pid => pid != Environment.ProcessId && Read(pid) is { } process && RunsProgram(process, program));

    // A process whose executable or one of its arguments is the program (a host path or a Windows path).
    public static bool RunsProgram(LinuxProcessInfo process, string program) =>
        FileName(process.Executable ?? "").Equals(program, StringComparison.OrdinalIgnoreCase) ||
        process.Arguments.Any(argument => FileName(argument).Equals(program, StringComparison.OrdinalIgnoreCase));

    // struct proc_bsdinfo: pbi_status at 4, pbi_ppid at 16, pbi_start_tvsec and pbi_start_tvusec (uint64) at 120 and 128.
    internal static LinuxProcessIdentity.ProcessStat? ParseBsdInfo(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < BsdInfoSize) return null;
        var status = BitConverter.ToUInt32(buffer[4..]);
        var parent = BitConverter.ToUInt32(buffer[16..]);
        var pid = BitConverter.ToUInt32(buffer[12..]);
        var seconds = BitConverter.ToUInt64(buffer[120..]);
        var micro = BitConverter.ToUInt64(buffer[128..]);
        if (pid == 0 || seconds == 0 || seconds > long.MaxValue / 2) return null;
        var state = status switch { 1 => 'I', 2 => 'R', 3 => 'S', 4 => 'T', ProcessZombie => 'Z', _ => 'S' };
        return new((int)pid, (int)parent, state, DateTime.UnixEpoch.AddSeconds(seconds).AddTicks((long)(micro % 1_000_000) * 10));
    }

    // KERN_PROCARGS2: an int argc, the executable's path and its NUL padding, argc arguments, then the environment, every
    // string ending in NUL. Null when the buffer is not that (too short, or fewer arguments than argc says).
    internal static (IReadOnlyList<string> Arguments, IReadOnlyList<string> Environment)? Parse(ReadOnlySpan<byte> raw, out string? executable)
    {
        executable = null;
        if (raw.Length < 5) return null;
        var count = BitConverter.ToInt32(raw);
        if (count < 0) return null;
        var at = 4;
        var end = raw[at..].IndexOf((byte)0);
        if (end < 0) return null;
        executable = Encoding.UTF8.GetString(raw.Slice(at, end));
        at += end;
        while (at < raw.Length && raw[at] == 0) at++;
        var arguments = new List<string>(count);
        while (arguments.Count < count && at < raw.Length)
        {
            var next = raw[at..].IndexOf((byte)0);
            var length = next < 0 ? raw.Length - at : next;
            arguments.Add(Encoding.UTF8.GetString(raw.Slice(at, length)));
            at += length + 1;
        }
        if (arguments.Count < count) return null;
        var environment = new List<string>();
        while (at < raw.Length)
        {
            var next = raw[at..].IndexOf((byte)0);
            var length = next < 0 ? raw.Length - at : next;
            if (length == 0) break;
            environment.Add(Encoding.UTF8.GetString(raw.Slice(at, length)));
            at += length + 1;
        }
        return (arguments, environment);
    }

    // What a player calls the process: its command name, except that every Windows program here is a host process of the
    // engine (fexdarwin-run, wine, a preloader), so the first argument that names a Windows program stands for it, as
    // LinuxInstallProcesses.DisplayName does for Wine on Linux. A name macOS cut (it keeps 31 bytes) is completed from
    // the file name it starts.
    internal static string DisplayName(string name, string? executable, IReadOnlyList<string> arguments)
    {
        var hostFile = FileName(executable ?? "");
        if (hostFile.StartsWith("fexdarwin", StringComparison.Ordinal) || hostFile.StartsWith("wine", StringComparison.Ordinal))
            if (arguments.Skip(1).Select(FileName).FirstOrDefault(IsProgram) is { } program) return program;
        if (name.Length == 0) return arguments.Count > 0 ? FileName(arguments[0]) : hostFile;
        return name.Length >= 15 ? Completed(name, executable, arguments) : name;
    }

    static bool IsProgram(string file) => file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".sh", StringComparison.Ordinal);

    static string Completed(string name, string? executable, IReadOnlyList<string> arguments) =>
        arguments.Prepend(executable).Where(path => !string.IsNullOrEmpty(path)).Select(path => FileName(path!))
            .FirstOrDefault(file => file.Length > name.Length && file.StartsWith(name, StringComparison.Ordinal)) ?? name;

    static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    static string? Executable(int pid)
    {
        var buffer = Marshal.AllocHGlobal(4096);
        try
        {
            var length = proc_pidpath(pid, buffer, 4096);
            return length > 0 ? Marshal.PtrToStringUTF8(buffer, length) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static string ShortName(int pid)
    {
        var buffer = Marshal.AllocHGlobal(64);
        try
        {
            var length = proc_name(pid, buffer, 64);
            return length > 0 ? Marshal.PtrToStringUTF8(buffer, length) ?? "" : "";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // struct proc_vnodepathinfo is the current folder's vnode_info_path, then the root's; each is a vnode_info (152
    // bytes) and a path of 1024. Read by looking for the path after the first vnode_info.
    static string? WorkingDirectory(int pid)
    {
        var buffer = new byte[VnodePathInfoSize];
        if (Info(pid, VnodePathInfo, buffer) < VnodeInfoSize + PathMax) return null;
        var path = buffer.AsSpan(VnodeInfoSize, PathMax);
        var end = path.IndexOf((byte)0);
        return end <= 0 ? null : Encoding.UTF8.GetString(path[..end]);
    }

    static int Info(int pid, int flavor, byte[] buffer)
    {
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try { return proc_pidinfo(pid, flavor, 0, handle.AddrOfPinnedObject(), buffer.Length); }
        finally { handle.Free(); }
    }

    static byte[]? ProcArgs(int pid)
    {
        int[] name = [1, 49, pid]; // CTL_KERN, KERN_PROCARGS2
        nuint size = 0;
        if (sysctl(name, 3, IntPtr.Zero, ref size, IntPtr.Zero, 0) != 0 || size == 0) return null;
        var buffer = new byte[size];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            if (sysctl(name, 3, handle.AddrOfPinnedObject(), ref size, IntPtr.Zero, 0) != 0) return null;
            return buffer.AsSpan(0, (int)size).ToArray();
        }
        finally { handle.Free(); }
    }

    internal static string Describe(IEnumerable<int> pids) => string.Join(",", pids.Select(pid => pid.ToString(CultureInfo.InvariantCulture)));

    [DllImport("libproc")]
    static extern int proc_listpids(uint type, uint typeinfo, IntPtr buffer, int bufferSize);

    [DllImport("libproc")]
    static extern int proc_pidpath(int pid, IntPtr buffer, uint bufferSize);

    [DllImport("libproc")]
    static extern int proc_name(int pid, IntPtr buffer, uint bufferSize);

    [DllImport("libproc")]
    static extern int proc_pidinfo(int pid, int flavor, ulong argument, IntPtr buffer, int bufferSize);

    [DllImport("libSystem")]
    static extern int sysctl(int[] name, uint nameLength, IntPtr old, ref nuint oldLength, IntPtr replacement, nuint replacementLength);
}
