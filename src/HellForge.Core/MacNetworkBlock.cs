using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace HellForge.Core;

// macOS stand-in for the Windows Filtering Platform block: LKD's offline policy refuses every outside connect and send
// of every guest process with EACCES, which Wine reports as WSAEACCES (10013). Like LinuxNetworkBlock, this never trusts
// the wrapper's HELLFORGE_MAC alone: the session runner proves the block by probing, at setup and before every session.
public static class MacNetworkBlock
{
    public const int Refused = NetworkBlockProbe.Refused;
    public const string WrapperRequired = "On macOS, HellForge's game runs only under the offline policy: start HellForge with app/macos/hellforge-macos.sh.";
    public const string CoopPolicy = "coop";

    // The wrapper started this process; the proof below is still required.
    public static bool Requested => MacPlatform.UnderMacWrapper;
    public static bool Coop => Environment.GetEnvironmentVariable(MacPlatform.NetPolicyEnvVar) == CoopPolicy;

    // The marker's kind: the "emulated" value of the JSON the installer wrote; Windows' script writes none and the Linux
    // namespace writes "linux-netns". Pure, so each platform's acceptance is tested without a Wine prefix.
    public static string? MarkerKind(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("emulated", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    public static bool MarkerIsLkd(string installRoot)
    {
        try
        {
            var path = LinuxNetworkBlock.MarkerPath(installRoot);
            return File.Exists(path) && MarkerKind(File.ReadAllText(path)) == MacPlatform.NetworkBlockKind;
        }
        catch (IOException) { return false; }
    }

    // Inside the wrapper (Wine on the engine): the marker setup left is ours. Anywhere else a "voile-lkd" marker means
    // nothing, and a Windows or Linux marker never counts here.
    public static bool InPlace(string installRoot) => Requested && MarkerIsLkd(installRoot);

    // For the native launcher, which cannot probe from outside the engine: only reads the marker. The session proves it.
    public static bool MarkerInPlace(string installRoot) => MarkerIsLkd(installRoot);

    // 0: connected, -1: still waiting after the timeout, else the Winsock error.
    public static async Task<int> TcpCode(IPAddress address, int port, int timeoutMs = 3000)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(address, port, cts.Token);
            return 0;
        }
        catch (OperationCanceledException) { return -1; }
        catch (SocketException error) { return error.ErrorCode; }
        catch (IOException) { return -2; }
    }

    // One datagram; the policy refuses it at once, so no answer is waited for. 0: sent.
    public static int UdpCode(IPAddress address, int port)
    {
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.SendTo([0], new IPEndPoint(address, port));
            return 0;
        }
        catch (SocketException error) { return error.ErrorCode; }
    }

    // Null when an outside TCP connect's result shows the block. The policy gives WSAEACCES; an IPv6 connect may instead
    // fail before it for want of an IPv6 stack or route (10047, 10051), which also keeps it inside. A success or a wait
    // never counts.
    public static string? OutsideTcpProblem(string target, int code, bool ipv6)
    {
        if (code == Refused || ipv6 && code is 10047 or 10051) return null;
        return code == 0 ? $"An outside connection to {target} succeeded, so this is not an offline environment."
            : code == -1 ? $"The outside connection to {target} was not refused (it timed out), so the offline policy is not in effect."
            : $"The outside connection to {target} failed with error {code}, not the policy's {Refused}.";
    }

    // Null when an outside datagram was refused by the policy.
    public static string? OutsideUdpProblem(string target, int code) =>
        code == Refused ? null : code == 0 ? $"A datagram to {target} was sent, so this is not an offline environment."
            : $"The datagram to {target} failed with error {code}, not the policy's {Refused}.";

    // Null when the datagram to an allowed co-op relay went out.
    public static string? RelayUdpProblem(string relay, int code) =>
        code == 0 ? null : $"A datagram to the co-op relay {relay} failed with error {code}; co-op needs UDP to the relays.";

    // One line of the relay allow-list ("a.b.c.d/32 lo-hi"); false for blank, comment and malformed lines.
    public static bool TryParseRelay(string line, out IPAddress address, out int low, out int high)
    {
        address = IPAddress.None; low = high = 0;
        var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[0].StartsWith('#')) return false;
        var net = parts[0].Split('/');
        var ports = parts[1].Split('-');
        return net.Length == 2 && net[1] == "32" && IPAddress.TryParse(net[0], out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork &&
            ports.Length == 2 && int.TryParse(ports[0], out low) && int.TryParse(ports[1], out high) && low is > 0 and <= 65535 && high >= low && high <= 65535 &&
            (address = parsed) != null;
    }

    // Loopback must work (the local backend needs it), every outside connection and datagram must be refused by the
    // policy and, under co-op, a datagram to a relay must go out.
    public static async Task<(bool Ok, string Detail)> Probe()
    {
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            if (await TcpCode(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port) != 0)
                return (false, "Loopback does not work in this environment (the local backend needs it). Are sessions being started through hellforge-macos.sh?");
        }
        foreach (var target in new[] { "1.1.1.1", "8.8.8.8", "2606:4700:4700::1111" })
        {
            var address = IPAddress.Parse(target);
            if (OutsideTcpProblem(target, await TcpCode(address, 443), address.AddressFamily == AddressFamily.InterNetworkV6) is { } tcp) return (false, tcp);
        }
        if (OutsideUdpProblem("1.1.1.1", UdpCode(IPAddress.Parse("1.1.1.1"), 3478)) is { } udp) return (false, udp);
        if (Coop && CoopProblem() is { } coop) return (false, coop);
        return (true, "Outside connections are refused; loopback works.");
    }

    // Co-op: the relay list exists and its first relay takes a datagram (the policy let it through).
    static string? CoopProblem()
    {
        var file = Environment.GetEnvironmentVariable(MacPlatform.RelayFileEnvVar);
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return "Co-op is on, but the relay list is missing.";
        foreach (var line in File.ReadLines(file))
            if (TryParseRelay(line, out var address, out var low, out _))
                return RelayUdpProblem(address.ToString(), UdpCode(address, low));
        return "Co-op is on, but the relay list has no relays.";
    }

    // The session's live check for a co-op policy or the offline one; null when it holds. The in-process probe
    // (PlaySession.NetworkProbeInProcess) proves the TCP side; this adds the datagram side.
    public static string? SessionProblem()
    {
        if (OutsideUdpProblem("1.1.1.1", UdpCode(IPAddress.Parse("1.1.1.1"), 3478)) is { } udp) return udp;
        return Coop ? CoopProblem() : null;
    }

    // Setup: prove the policy, then leave the marker the rest of setup and the session runner look for.
    public static async Task Install(InstallLayout install)
    {
        if (!Requested) throw new InvalidOperationException("The macOS network block is installed from inside the engine: run setup through hellforge-macos.sh.");
        var (ok, detail) = await Probe();
        if (!ok) throw new InvalidOperationException("The network block was not installed: " + detail);
        var path = LinuxNetworkBlock.MarkerPath(install.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            block = "wfp", provider = MacPlatform.NetworkBlockKind, emulated = MacPlatform.NetworkBlockKind, filters = 0, programs = 0,
            installedUtc = DateTime.UtcNow.ToString("o")
        }));
    }

    // Inside the wrapper the policy is proved live; on the native macOS host only the wrapper and the marker are checked.
    public static void GuardSession(string installRoot)
    {
        if (!Requested)
        {
            if (!File.Exists(Path.Combine(installRoot, MacPlatform.WrapperRelativePath)))
                throw new InvalidOperationException("The macOS session wrapper is missing. Reinstall HellForge.");
            if (!MarkerInPlace(installRoot))
                throw new InvalidOperationException("The network block is not set up. Run setup from the launcher (Settings, Check and repair) first.");
            return;
        }
        var (ok, detail) = Task.Run(Probe).GetAwaiter().GetResult();
        if (!ok) throw new InvalidOperationException("Not starting the session: " + detail);
    }
}
