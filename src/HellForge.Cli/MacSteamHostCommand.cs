using System.Diagnostics;
using System.Runtime.Versioning;
using HellForge.Core;
using HellForge.SteamDownload;

// The game's Steam client on macOS (docs/macos-engine.md "How the game reaches Steam"): signin keeps HellForge's own QR
// sign-in, check starts Obelisk's Steam host with it and stops once Steam confirms the game, and run keeps the host up
// for one wrapper run and passes its ports to the guest. The token only ever goes to the host's stdin.
[SupportedOSPlatform("macos")]
static class MacSteamHostCommand
{
    public static int Run(string[] args)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Console.Error.WriteLine("HellForge: steam-host runs on macOS only.");
            return 1;
        }
        if (args.Length < 2) { Usage(); return 2; }
        try
        {
            return args[1] switch
            {
                "signin" when args.Length == 2 => SignIn(),
                "check" when args.Length == 2 => Check(),
                "run" when args.Length >= 4 && args[2] == "--" => RunWithHost(args[3..]),
                _ => Usage(),
            };
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or SteamSignInException or IOException)
        {
            Console.Error.WriteLine("HellForge: " + error.Message);
            return 1;
        }
    }

    static int Usage()
    {
        Console.Error.WriteLine("Usage: HellForge.Cli steam-host signin | check | run -- <program> [arguments...]");
        return 2;
    }

    // Reuses HellForge's saved sign-in when Steam still takes it, else shows the QR code for the Steam phone app.
    static int SignIn()
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        var session = SteamDepotSession.SignInAsync(new SteamDownloadCommand.TerminalPrompt(), cancel.Token, SteamLogins.Default)
            .GetAwaiter().GetResult();
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Console.Error.WriteLine("HellForge: signed in to Steam; the sign-in is kept for sessions.");
        return 0;
    }

    // HellForge's own QR sign-in, never another program's: the asset migrator's read-only sign-ins are left out.
    public static void UseSavedSignIn() => MacSteamHost.LoginSource = () =>
        SteamLogins.Default.Read().FirstOrDefault(l => l.Own) is { } own ? (own.AccountName, own.RefreshToken) : null;

    static MacSteamHost StartHost()
    {
        var login = SteamLogins.Default.Read().FirstOrDefault(l => l.Own)
            ?? throw new InvalidOperationException("Sign in to Steam with the QR code first: HellForge.Cli steam-host signin");
        var runRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "HellForge");
        Directory.CreateDirectory(runRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Console.Error.WriteLine("HellForge: starting Steam for " + login.AccountName + " (this can take up to three minutes)...");
        return MacSteamHost.Start(login.AccountName, login.RefreshToken, runRoot, log: message => Console.Error.WriteLine("HellForge: " + message));
    }

    static int Check()
    {
        using var host = StartHost();
        Console.WriteLine($"ready host_pid={host.HostPid} Steam3Master=127.0.0.1:{host.Steam3MasterPort} SteamClientService=127.0.0.1:{host.ClientServicePort}");
        return 0;
    }

    // The wrapper's Steam binds turn on with HELLFORGE_MAC_STEAM=1, and it passes these variables into the guest.
    static int RunWithHost(string[] command)
    {
        using var host = StartHost();
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false };
        foreach (var argument in command[1..]) start.ArgumentList.Add(argument);
        foreach (var (key, value) in host.GuestEnvironment()) start.Environment[key] = value;
        start.Environment[MacSteamHost.WrapperEnvVar] = "1";
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start " + command[0] + ".");
        Console.CancelKeyPress += (_, e) => e.Cancel = true;
        var warned = false;
        while (!child.WaitForExit(1000))
            if (host.HasExited && !warned)
            {
                warned = true;
                Console.Error.WriteLine("HellForge: Steam stopped during the session; the game may lose Steam.");
            }
        return child.ExitCode;
    }
}
