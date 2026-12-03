using System.Diagnostics;
using System.Security.Principal;
using HellForge.Core;

namespace HellForge.CaptureProxy;

// What differs between the Windows capture proxy and the native Linux one. The capture logic stays in Program.cs; this file
// keeps Windows' hosts path, root store, access checks and process names out of the Linux build.
static class CapturePlatform
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool ManagesSystemTrustStore => IsWindows;

    // The native Linux supervisor starts the proxy with --no-hosts, so this path is used only by plumbing runs and
    // --cleanup. Wine's prefix hosts file is not the game's resolver (review-C3.md section 3).
    public static string HostsPath => IsWindows
        ? Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts")
        : "/etc/hosts";

    // Where Windows reads its hosts file when that is not the usual folder (CaptureHosts.MovedHostsFolder), else null.
    public static string? MovedHostsFolder()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            return CaptureHosts.MovedHostsFolder(
                Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "DataBasePath", null) as string,
                Environment.SystemDirectory);
        }
        catch (Exception error) when (error is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    // macOS only: the proxy listens on every interface's port 443 and refuses a peer that is not this Mac.
    public static bool ListensOnAllInterfaces => OperatingSystem.IsMacOS();
    public static System.Net.IPAddress ListenAddress => ListensOnAllInterfaces ? System.Net.IPAddress.Any : System.Net.IPAddress.Loopback;

    // The pid of the process that started this one, or -1 when it cannot be read (then it never changes, so the proxy stays).
    public static int MacParentProcessId()
    {
        try { return getppid(); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return -1; }
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    static extern int getppid();

    // The game there is a host process of Obelisk's engine, so a process-name lookup never finds it: its arguments do.
    public static bool MacGameRunning()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("/bin/ps", ["-axww", "-o", "command="])
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
            if (process == null) return false;
            var list = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            return MacCaptureGuard.ProcessListHasGame(list);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    // Wine reports the game with its Windows executable name, while Linux's /proc comm is limited to 15 bytes and may
    // expose it with or without ".exe". Ask for both forms.
    static readonly string[] WindowsProcessNames = ["helldivers2", "EasyAntiCheat_EOS", "EasyAntiCheat", "start_protected_game"];
    static readonly string[] LinuxProcessNames =
        ["helldivers2.exe", "helldivers2", "EasyAntiCheat_EOS.exe", "EasyAntiCheat_EOS", "EasyAntiCheat", "start_protected_game.exe"];
    public static IReadOnlyList<string> ProcessNames => IsWindows ? WindowsProcessNames : LinuxProcessNames;

    public static IReadOnlyList<Process> FindProcesses(IEnumerable<string> names)
    {
        var found = new Dictionary<int, Process>();
        foreach (var name in names.Distinct(StringComparer.Ordinal))
            foreach (var process in Process.GetProcessesByName(name))
                if (!found.TryAdd(process.Id, process)) process.Dispose();
        return [.. found.Values];
    }

    public static bool IsProcessRunning(string name)
    {
        var found = Process.GetProcessesByName(name);
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }

    // The sync folder and everything the proxy writes there stay private to the player. Windows keeps the icacls call in
    // Program.cs; Linux gets the same guarantee from the directory and file modes.
    public static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static void RestrictFile(string path)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) || !File.Exists(path)) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public static void FlushDns()
    {
        if (IsWindows) { Run("ipconfig", "/flushdns"); return; }
        // Only the capture's own check reads DNS on macOS; the game's resolver is the engine's hosts file, read per lookup.
        if (OperatingSystem.IsMacOS()) return;
        // Wine's lookups end in the host resolver. systemd-resolved is the only common cache on the supported systems;
        // a missing or different resolver needs no action because /etc/hosts is read per lookup.
        foreach (var resolvectl in new[] { "/usr/bin/resolvectl", "/bin/resolvectl" })
            if (File.Exists(resolvectl)) { Run(resolvectl, "flush-caches"); return; }
    }

    static void Run(string file, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true });
            process?.WaitForExit(8000);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // A DNS cache flush is best effort; the hosts file itself is what the next lookup reads.
        }
    }
}
