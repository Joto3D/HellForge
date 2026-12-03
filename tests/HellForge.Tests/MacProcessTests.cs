using System.Text;
using HellForge.Core;

// The macOS process scan's pure parts (MacProcesses) and, on macOS, its reads of this test process.
static class MacProcessTests
{
    static byte[] ProcArgs(string executable, string[] arguments, string[] environment)
    {
        var bytes = new List<byte>(BitConverter.GetBytes(arguments.Length));
        bytes.AddRange(Encoding.UTF8.GetBytes(executable + "\0\0\0"));
        foreach (var text in arguments.Concat(environment)) bytes.AddRange(Encoding.UTF8.GetBytes(text + "\0"));
        return [.. bytes];
    }

    public static void Register(Action<string, Action> test, Action<bool, string> check)
    {
        test("macOS process arguments keep a path with a space as one argument and split the environment", () =>
        {
            var raw = ProcArgs("/opt/voile/fexdarwin-run", ["fexdarwin-run", "/Users/me/Library/Application Support/HellForge/prefix/pfx/drive_c/HellForge/app/HellForge.Session.exe"],
                ["HELLFORGE_MAC_INSTALL=/Users/me/x", "A=b"]);
            var parsed = MacProcesses.Parse(raw, out var executable);
            check(parsed is { } && executable == "/opt/voile/fexdarwin-run", "The executable was not read.");
            check(parsed!.Value.Arguments.Count == 2 && parsed.Value.Arguments[1].Contains("Application Support"), "The arguments were split on a space.");
            check(parsed.Value.Environment.SequenceEqual(["HELLFORGE_MAC_INSTALL=/Users/me/x", "A=b"]), "The environment differs.");
            check(MacProcesses.Parse(raw.AsSpan(0, 8), out _) == null, "A cut buffer was accepted.");
            check(MacProcesses.Parse(ProcArgs("/x", ["a"], []).AsSpan(0, 4), out _) == null, "A buffer with no path was accepted.");
        });

        test("macOS process names come from the Windows program of an engine host process", () =>
        {
            check(MacProcesses.DisplayName("fexdarwin-run", "/opt/voile/fexdarwin-run", ["fexdarwin-run", "/p/pfx/drive_c/g/bin/helldivers2.exe"]) == "helldivers2.exe", "The game was not named.");
            check(MacProcesses.DisplayName("HellForge.Launc", "/a/HellForge.Launcher", ["/a/HellForge.Launcher"]) == "HellForge.Launcher", "A cut name was not completed.");
            check(MacProcesses.DisplayName("bash", "/bin/bash", ["bash", "-c", "x.exe"]) == "bash", "A shell was renamed.");
            check(MacProcesses.RunsProgram(new("x", "/v/fexdarwin-run", ["a", @"C:\g\bin\Helldivers2.exe"], [], null), "helldivers2.exe"), "The game's argument was missed.");
        });

        test("macOS: an installation's engine processes are found by the wrapper's variables", () =>
        {
            var root = "/Users/me/Library/Application Support/HellForge/prefix/pfx/drive_c/HellForge";
            var engine = new LinuxProcessInfo("fexdarwin-run", "/opt/voile/fexdarwin-run", ["fexdarwin-run"], [MacPlatform.InstallEnvVar + "=" + root], null);
            check(LinuxInstallProcesses.BelongsTo(engine, root), "The install variable was not matched.");
            check(!LinuxInstallProcesses.BelongsTo(engine, root + "-other"), "Another installation matched.");
            var prefix = "/Users/me/Library/Application Support/HellForge/prefix";
            check(LinuxInstallProcesses.UsesPrefix(new("fexdarwin-run", null, [], [MacPlatform.PrefixEnvVar + "=" + prefix], null), prefix), "The prefix variable was not matched.");
        });

        test("macOS: libproc reads this process", () =>
        {
            if (!OperatingSystem.IsMacOS()) { Console.WriteLine("  (skipped: macOS only)"); return; }
            var me = MacProcesses.Read(Environment.ProcessId);
            check(me != null && me.Arguments.Count > 0 && me.Environment.Count > 0, "This process's arguments or environment were not read.");
            check(me!.WorkingDirectory != null && Path.GetFullPath(me.WorkingDirectory).TrimEnd('/') is var cwd &&
                (cwd == Directory.GetCurrentDirectory() || cwd.EndsWith(Directory.GetCurrentDirectory(), StringComparison.Ordinal) || Directory.GetCurrentDirectory().EndsWith(cwd, StringComparison.Ordinal)), "The working folder differs: " + me.WorkingDirectory);
            check(MacProcesses.Pids().Contains(Environment.ProcessId), "This pid is not listed.");
            var stat = LinuxProcessIdentity.Read(Environment.ProcessId);
            check(stat != null && stat.ParentPid > 0 && LinuxProcessIdentity.Alive(Environment.ProcessId) &&
                LinuxProcessIdentity.Matches(Environment.ProcessId, System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()), "The identity was not read or did not match.");
            check(LinuxProcessIdentity.Read(999_999) == null, "A missing pid was read.");
        });
    }
}
