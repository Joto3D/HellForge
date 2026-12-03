using System.Diagnostics;

namespace HellForge.Core;

// What a macOS session start needs beyond Linux's: the wrapper's environment (MacPlatform has the names) and the end of
// its process tree. The installation lives in <prefix root>/pfx/drive_c, so the prefix root comes from the install
// path, as on Linux (WinePath.PrefixFromInstallRoot); MacPlatform.DefaultPrefixRoot is where setup puts a new one.
public static class MacSessionStart
{
    public static bool Available => MacPlatform.IsMacHost && MacPlatform.VoileRoot() != null;

    public static string Wrapper(string installRoot) => Path.Combine(installRoot, MacPlatform.WrapperRelativePath);

    // No Proton, STEAM_COMPAT_* or Linux sandbox variables: the engine is Voile's, and the sandbox is not offered.
    // HELLFORGE_NET_POLICY=coop only for a session that asked for co-op over Steam relays (UDP to Valve's relays).
    public static void Configure(ProcessStartInfo start, string installRoot, SessionOptions options, string prefix)
    {
        start.Environment[MacPlatform.InstallEnvVar] = installRoot;
        start.Environment[MacPlatform.PrefixEnvVar] = prefix;
        start.Environment[MacPlatform.VoileEnvVar] = MacPlatform.VoileRoot() ?? "";
        start.Environment[MacPlatform.NetPolicyEnvVar] = options.SteamUdp ? "coop" : "offline";
        // The launcher starts the shared Steam host before PLAY (it can take minutes), so this only copies its ports.
        if (OperatingSystem.IsMacOS()) MacSteamHost.AddTo(start);
        if (!options.SteamUdp) start.Environment.Remove(MacPlatform.RelayFileEnvVar);
        start.Environment.Remove("HELLFORGE_SANDBOX");
        start.Environment.Remove("HELLFORGE_STEAM_UDP");
        start.Environment.Remove("HELLFORGE_STEAM_UDP_PROBLEM");
        // The wrapper has no terminal here: it logs to <install>/logs/wrapper-macos.log.
        start.Environment["HELLFORGE_WRAPPER_LOG"] = "1";
        // The guest has no /etc/machine-id, and the snapshot seal needs the id the launcher sealed with.
        if (SnapshotSeal.MachineData.MacMachineId() is { } machineId) start.Environment[SnapshotSeal.MachineData.MacMachineIdVariable] = machineId;
    }

    // The wrapper's whole tree, as one process-table snapshot (macOS has no /proc): children before parents, so a
    // parent cannot restart a child between kills. fexdarwin-run processes the wrapper started that were reparented to
    // launchd are found by the installation in their environment (ps -E shows it for the user's own processes).
    public static void KillTree(Process wrapper, string installRoot)
    {
        var victims = new List<int>();
        var children = ProcessTable("-axo", "pid=,ppid=")
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 2 && int.TryParse(parts[0], out _) && int.TryParse(parts[1], out _))
            .ToLookup(parts => int.Parse(parts[1]), parts => int.Parse(parts[0]));
        void Walk(int pid)
        {
            foreach (var child in children[pid]) Walk(child);
            victims.Add(pid);
        }
        Walk(wrapper.Id);
        var marker = MacPlatform.InstallEnvVar + "=" + installRoot;
        foreach (var line in ProcessTable("-Eww", "-axo", "pid=,command="))
        {
            var space = line.TrimStart().IndexOf(' ');
            if (space > 0 && int.TryParse(line.TrimStart()[..space], out var pid) && !victims.Contains(pid) &&
                line.Contains("fexdarwin-run", StringComparison.Ordinal) && line.Contains(marker, StringComparison.Ordinal))
                victims.Add(pid);
        }
        foreach (var pid in victims)
        {
            try { Process.GetProcessById(pid).Kill(); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    static List<string> ProcessTable(params string[] arguments)
    {
        var start = new ProcessStartInfo("/bin/ps") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var ps = Process.Start(start);
        if (ps == null) return [];
        var output = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    }
}
