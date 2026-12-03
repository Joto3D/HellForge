using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace HellForge.Core;

// The game's Steam client on macOS: Obelisk's native Steam host (Valve's steamclient.dylib in a sandbox), signed in with
// HellForge's own QR sign-in, never Obelisk's Keychain token. The start mirrors Obelisk's game-runtime
// (steam/host/files.rs prepare and sandbox, host/process.rs host_command, protocol.rs Credentials): the refresh token goes
// only to the host's stdin. The guest reaches the host on two loopback ports, which the LKD offline policy allows.
public sealed class MacSteamHost : IDisposable
{
    public const uint HelldiversAppId = 553850;

    // Turns on the wrapper's Steam binds; Steam3Master is what GuestEnvironment gives a program that was started under a host.
    public const string WrapperEnvVar = "HELLFORGE_MAC_STEAM";
    public const string MasterEnvVar = "Steam3Master";
    static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(190);

    readonly Process process;
    readonly string runDirectory;
    public int Steam3MasterPort { get; }
    public int ClientServicePort { get; }
    public int HostPid => process.Id;

    MacSteamHost(Process process, string runDirectory, int master, int service)
    {
        this.process = process;
        this.runDirectory = runDirectory;
        Steam3MasterPort = master;
        ClientServicePort = service;
    }

    // What the guest needs to reach the host (Obelisk's linux_engine.rs passes exactly these).
    public IReadOnlyDictionary<string, string> GuestEnvironment(uint appId = HelldiversAppId) => new Dictionary<string, string>
    {
        ["SteamAppId"] = appId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["SteamGameId"] = appId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["SteamOS"] = "1",
        ["Steam3Master"] = "127.0.0.1:" + Steam3MasterPort,
        ["SteamClientService"] = "127.0.0.1:" + ClientServicePort,
    };

    public bool HasExited => process.HasExited;

    // One host per launcher (or CLI) run, shared by the ownership check and every session, so Steam is asked once.
    // LoginSource gives HellForge's own QR sign-in; Core does not reference the Steam download library that keeps it.
    public static Func<(string Account, string Token)?>? LoginSource { get; set; }
    static readonly object SharedGate = new();
    static MacSteamHost? shared;

    public static bool SharedReady
    {
        get { lock (SharedGate) return shared is { HasExited: false } || Inherited() != null; }
    }

    // A program started by `HellForge.Cli steam-host run` already has a host: its variables are passed on as they are.
    static IReadOnlyDictionary<string, string>? Inherited()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(MasterEnvVar))) return null;
        var names = new[] { "SteamAppId", "SteamGameId", "SteamOS", MasterEnvVar, "SteamClientService" };
        return names.Where(n => Environment.GetEnvironmentVariable(n) is { Length: > 0 })
            .ToDictionary(n => n, n => Environment.GetEnvironmentVariable(n)!);
    }

    // Blocks up to StartupTimeout on a first start: call it off the UI thread.
    [SupportedOSPlatform("macos")]
    public static IReadOnlyDictionary<string, string> EnsureShared(Action<string>? log = null)
    {
        if (Inherited() is { } inherited) return inherited;
        lock (SharedGate)
        {
            if (shared is { HasExited: false }) return shared.GuestEnvironment();
            shared?.Dispose();
            shared = null;
            var login = LoginSource?.Invoke()
                ?? throw new InvalidOperationException("Sign in to Steam with the QR code first (HellForge.Cli steam-host signin): the game's Steam client on macOS uses HellForge's own sign-in.");
            var runRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "HellForge");
            Directory.CreateDirectory(runRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            shared = Start(login.Account, login.Token, runRoot, log: log);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => StopShared();
            return shared.GuestEnvironment();
        }
    }

    public static void StopShared()
    {
        lock (SharedGate)
        {
            shared?.Dispose();
            shared = null;
        }
    }

    // Copies the host's variables onto a wrapper start, turning on the wrapper's Steam binds.
    [SupportedOSPlatform("macos")]
    public static void AddTo(ProcessStartInfo start, Action<string>? log = null)
    {
        foreach (var (key, value) in EnsureShared(log)) start.Environment[key] = value;
        start.Environment[WrapperEnvVar] = "1";
    }

    // Obelisk's prepared copy of its host and Valve's pinned macOS payload. HellForge reads it and never downloads it.
    public static string? PackageDirectory()
    {
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches",
            "com.zagrios.obelisk", "SteamRuntime");
        if (!Directory.Exists(cache)) return null;
        return Directory.GetDirectories(cache, "runtime-v1-*")
            .Where(d => File.Exists(Path.Combine(d, "obelisk-steam-host")) && File.Exists(Path.Combine(d, "steamclient.dylib")))
            .OrderBy(d => Directory.GetLastWriteTimeUtc(d))
            .LastOrDefault();
    }

    [SupportedOSPlatform("macos")]
    public static MacSteamHost Start(string accountName, string refreshToken, string runRoot, uint appId = HelldiversAppId,
        Action<string>? log = null)
    {
        var steamId = SteamIdFromRefreshToken(refreshToken)
            ?? throw new InvalidOperationException("The saved Steam sign-in has no Steam id. Sign in to Steam with the QR code again.");
        var package = PackageDirectory()
            ?? throw new InvalidOperationException("Obelisk's Steam runtime was not found. Start any Steam game in Obelisk once, then try again.");
        var runDirectory = Path.Combine(runRoot, "steam-host-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(runDirectory, "home");
        var temp = Path.Combine(runDirectory, "tmp");
        foreach (var folder in new[] { runDirectory, home, temp })
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SeedLicenseCache(steamId, home, log);
        var profile = Path.Combine(runDirectory, "host.sb");
        File.WriteAllText(profile, SandboxProfile(package, runDirectory));

        var (master, service) = (FreeLoopbackPort(), FreeLoopbackPort());
        var start = new ProcessStartInfo("/usr/bin/sandbox-exec")
        {
            WorkingDirectory = package,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-f", profile, Path.Combine(package, "obelisk-steam-host"), "engine",
                     Path.Combine(package, "steamclient.dylib"), appId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "com.zagrios.obelisk.discovery." + Guid.NewGuid().ToString("N"), "-nofriendsui" })
            start.ArgumentList.Add(argument);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["HOME"] = home;
        start.Environment["TMPDIR"] = temp;
        start.Environment["Steam3Master"] = "127.0.0.1:" + master;
        start.Environment["SteamClientService"] = "127.0.0.1:" + service;

        var process = Process.Start(start) ?? throw new InvalidOperationException("Obelisk's Steam host did not start.");
        var host = new MacSteamHost(process, runDirectory, master, service);
        try
        {
            var frame = CredentialsFrame(steamId, accountName, refreshToken);
            try
            {
                process.StandardInput.BaseStream.Write(frame);
                process.StandardInput.BaseStream.Flush();
            }
            finally
            {
                Array.Clear(frame);
            }
            host.WaitUntilReady(appId, log);
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    void WaitUntilReady(uint appId, Action<string>? log)
    {
        var deadline = DateTime.UtcNow + StartupTimeout;
        var authenticated = false;
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Steam did not confirm HELLDIVERS 2 within 190 seconds.");
            var read = process.StandardOutput.ReadLineAsync();
            if (!read.Wait(remaining)) throw new TimeoutException("Steam did not confirm HELLDIVERS 2 within 190 seconds.");
            var line = read.Result ?? throw new InvalidOperationException("Obelisk's Steam host stopped before Steam was ready.");
            switch (ParseEvent(line, appId, (uint)process.Id))
            {
                case HostEvent.AuthenticatedEvent when !authenticated:
                    authenticated = true;
                    log?.Invoke("Steam: signed in.");
                    break;
                case HostEvent.ReadyEvent when authenticated:
                    log?.Invoke("Steam: HELLDIVERS 2 confirmed.");
                    return;
                case HostEvent.Failed failed:
                    throw new InvalidOperationException("Steam refused the session: " + failed.Reason +
                        ". If the QR sign-in was revoked, sign in with the QR code again.");
                default:
                    throw new InvalidOperationException("Obelisk's Steam host sent an unexpected message before it was ready.");
            }
        }
    }

    public abstract record HostEvent
    {
        public sealed record AuthenticatedEvent : HostEvent;
        public sealed record ReadyEvent : HostEvent;
        public sealed record Failed(string Reason) : HostEvent;
        public sealed record Other(string Name) : HostEvent;
        public static readonly HostEvent Authenticated = new AuthenticatedEvent();
        public static readonly HostEvent Ready = new ReadyEvent();
    }

    // The host's stdout is one JSON object a line, tagged "event" (protocol.rs Event). A ready event counts only for this
    // app and this host, with a ticket, as Obelisk's wait_for_host requires.
    public static HostEvent ParseEvent(string line, uint appId, uint hostPid)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var name = root.TryGetProperty("event", out var tag) ? tag.GetString() ?? "" : "";
        return name switch
        {
            "authenticated" => HostEvent.Authenticated,
            "ready" when root.TryGetProperty("app_id", out var app) && app.GetUInt32() == appId
                && root.TryGetProperty("host_pid", out var pid) && pid.GetUInt32() == hostPid
                && root.TryGetProperty("ticket_bytes", out var ticket) && ticket.GetUInt32() > 0 => HostEvent.Ready,
            "failed" => new HostEvent.Failed(root.TryGetProperty("reason", out var reason) ? reason.ToString() : "unknown"),
            _ => new HostEvent.Other(name),
        };
    }

    // protocol.rs Credentials::write: u64 Steam id, u32 token length, u32 account length, token, account (little endian).
    public static byte[] CredentialsFrame(ulong steamId, string accountName, string refreshToken)
    {
        var token = Encoding.UTF8.GetBytes(refreshToken);
        var account = Encoding.UTF8.GetBytes(accountName);
        try
        {
            if (steamId == 0 || token.Length is < 1 or > 32768 || account.Length is < 1 or > 64
                || refreshToken.Contains('\0') || accountName.Contains('\0'))
                throw new ArgumentException("The saved Steam sign-in is not valid for Obelisk's Steam host.");
            var frame = new byte[16 + token.Length + account.Length];
            BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(0, 8), steamId);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(8, 4), (uint)token.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12, 4), (uint)account.Length);
            token.CopyTo(frame, 16);
            account.CopyTo(frame, 16 + token.Length);
            return frame;
        }
        finally
        {
            Array.Clear(token);
        }
    }

    // A Steam refresh token is a JWT whose "sub" claim is the 64-bit Steam id. Reading it needs no key: the token is
    // HellForge's own, and Steam checks it when the host signs in.
    public static ulong? SteamIdFromRefreshToken(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.TryGetProperty("sub", out var sub)
                && ulong.TryParse(sub.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                && id != 0 ? id : null;
        }
        catch (Exception error) when (error is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // Obelisk's profile (files.rs sandbox), with HellForge's run folder in place of its private home: no reads of the
    // real Steam or Obelisk data or the rest of the home, no child programs, no Steam mach services.
    public static string SandboxProfile(string package, string runDirectory)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static string Q(string path) => JsonSerializer.Serialize(path);
        var profile = new StringBuilder();
        profile.Append("(version 1)\n(allow default)\n(deny file-write*)\n(allow file-write* (literal \"/dev/null\"))\n");
        profile.Append($"(deny file-read* (subpath {Q(Path.Combine(home, "Library/Application Support/Steam"))}) (subpath {Q(Path.Combine(home, "Library/Application Support/com.zagrios.obelisk"))}))\n");
        profile.Append($"(deny process-exec)\n(allow process-exec (literal {Q(Path.Combine(package, "obelisk-steam-host"))}))\n");
        profile.Append("(deny mach-lookup (global-name-regex \".*[Ss]team.*\") (global-name \"com.apple.coreservices.launchservicesd\") (global-name \"com.apple.lsd.mapdb\"))\n");
        profile.Append($"(deny file-read* (subpath {Q(home)}))\n(allow file-read* (subpath {Q(package)}))\n");
        foreach (var ancestor in Ancestors(package).Concat(Ancestors(runDirectory)).Distinct(StringComparer.Ordinal))
            profile.Append($"(allow file-read-metadata (literal {Q(ancestor)}))\n");
        profile.Append($"(allow file-read* (subpath {Q(runDirectory)}))\n");
        profile.Append($"(allow file-write* (subpath {Q(Path.Combine(runDirectory, "home"))}) (subpath {Q(Path.Combine(runDirectory, "tmp"))}))\n");
        return profile.ToString();
    }

    static IEnumerable<string> Ancestors(string path)
    {
        for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            yield return parent;
    }

    // Obelisk keeps each account's Steam caches (licenses, app and package info) so a cold client confirms ownership
    // sooner. A copy into this run's home is optional: without it the host only takes longer.
    static void SeedLicenseCache(ulong steamId, string home, Action<string>? log)
    {
        try
        {
            var kept = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches",
                "com.zagrios.obelisk", "SteamRuntime", "account-" + steamId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!Directory.Exists(kept)) return;
            var steam = Path.Combine(home, "Library", "Application Support", "Steam");
            var appcache = Path.Combine(steam, "appcache");
            var config = Path.Combine(steam, "userdata", ((uint)steamId).ToString(System.Globalization.CultureInfo.InvariantCulture), "config");
            foreach (var (name, folder) in new[] { ("packageinfo.vdf", appcache), ("appinfo.vdf", appcache), ("licensecache", config) })
            {
                var source = Path.Combine(kept, name);
                if (!File.Exists(source)) continue;
                Directory.CreateDirectory(folder);
                File.Copy(source, Path.Combine(folder, name), overwrite: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("Steam: no kept license cache (" + error.Message + "); the first start may take longer.");
        }
    }

    static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        try
        {
            if (!process.HasExited)
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(5000)) process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or IOException) { }
        process.Dispose();
        try { Directory.Delete(runDirectory, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
