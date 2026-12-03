using System.Net;
using HellForge.Core;

// The macOS network block's decisions (MacNetworkBlock): which marker each platform accepts and how the probe's
// results are judged. The live probing needs the LKD offline policy and is not run here.
static class MacNetworkBlockTests
{
    public static void Register(Action<string, Action> test, Action<bool, string> check, string root)
    {
        test("macOS network block: the marker kind is read from the emulated field alone", () =>
        {
            check(MacNetworkBlock.MarkerKind("""{"block":"wfp","provider":"voile-lkd","emulated":"voile-lkd"}""") == MacPlatform.NetworkBlockKind, "The LKD marker was not read.");
            check(MacNetworkBlock.MarkerKind("""{"block":"wfp","provider":"linux-netns","emulated":"linux-netns"}""") == "linux-netns", "The Linux marker was misread.");
            check(MacNetworkBlock.MarkerKind("""{"block":"wfp","provider":"voile-lkd"}""") == null, "A provider alone made a kind.");
            check(MacNetworkBlock.MarkerKind("not json") == null && MacNetworkBlock.MarkerKind(null) == null && MacNetworkBlock.MarkerKind("[1]") == null, "A broken marker had a kind.");
        });

        test("macOS network block: only the wrapper accepts an LKD marker, and no platform accepts another's", () =>
        {
            var install = new InstallLayout(Path.Combine(root, "mac-inplace"));
            void Write(string json)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(install.NetworkBlockMarker)!);
                File.WriteAllText(install.NetworkBlockMarker, json);
            }
            var before = Environment.GetEnvironmentVariable(MacPlatform.WrapperEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(MacPlatform.WrapperEnvVar, "1");
                check(!MacNetworkBlock.InPlace(install.Root), "No marker was in place.");
                Write("""{"block":"wfp","provider":"voile-lkd","emulated":"voile-lkd"}""");
                check(MacNetworkBlock.InPlace(install.Root), "The LKD marker was refused under the wrapper.");
                check(LinuxNetworkBlock.InPlace(install.Root), "The LKD marker was refused by InPlace under the wrapper.");
                Write("""{"block":"wfp","provider":"linux-netns","emulated":"linux-netns"}""");
                check(!MacNetworkBlock.InPlace(install.Root), "A Linux marker was accepted on macOS.");
                Write("""{"block":"wfp","provider":"{x}","filters":8,"programs":1,"port":1}""");
                check(!MacNetworkBlock.InPlace(install.Root), "A Windows marker was accepted on macOS.");
                Write("""{"block":"wfp","provider":"voile-lkd","emulated":"voile-lkd"}""");
                Environment.SetEnvironmentVariable(MacPlatform.WrapperEnvVar, null);
                check(!MacNetworkBlock.InPlace(install.Root), "The LKD marker was accepted outside the wrapper.");
                if (!OperatingSystem.IsMacOS()) check(!LinuxNetworkBlock.InPlace(install.Root), "The LKD marker was accepted off macOS.");
            }
            finally { Environment.SetEnvironmentVariable(MacPlatform.WrapperEnvVar, before); }
        });

        test("macOS network block: an outside connect counts as refused only with the policy's error", () =>
        {
            check(MacNetworkBlock.OutsideTcpProblem("1.1.1.1", 10013, false) == null, "WSAEACCES was not accepted.");
            check(MacNetworkBlock.OutsideTcpProblem("1.1.1.1", 0, false) != null, "A connection that succeeded was accepted.");
            check(MacNetworkBlock.OutsideTcpProblem("1.1.1.1", -1, false) != null, "A timeout was accepted.");
            check(MacNetworkBlock.OutsideTcpProblem("1.1.1.1", 10061, false) != null, "Another error was accepted for IPv4.");
            check(MacNetworkBlock.OutsideTcpProblem("2606:4700:4700::1111", 10047, true) == null, "No IPv6 stack was not accepted for IPv6.");
            check(MacNetworkBlock.OutsideTcpProblem("2606:4700:4700::1111", 0, true) != null, "An IPv6 connection that succeeded was accepted.");
            check(MacNetworkBlock.OutsideTcpProblem("2606:4700:4700::1111", -1, true) != null, "An IPv6 timeout was accepted.");
        });

        test("macOS network block: the in-process probe needs loopback and WSAEACCES, nothing else", () =>
        {
            check(NetworkBlockProbe.InProcessPasses(true, 10013), "A holding block failed.");
            check(!NetworkBlockProbe.InProcessPasses(false, 10013), "A block that stops the backend passed.");
            check(!NetworkBlockProbe.InProcessPasses(true, -1), "A timeout passed.");
            check(!NetworkBlockProbe.InProcessPasses(true, 0), "A connection that went out passed.");
            check(!NetworkBlockProbe.InProcessPasses(true, 10051), "Another error passed.");
        });

        test("macOS network block: datagrams and the co-op relay list", () =>
        {
            check(MacNetworkBlock.OutsideUdpProblem("1.1.1.1", 10013) == null, "A refused datagram was a problem.");
            check(MacNetworkBlock.OutsideUdpProblem("1.1.1.1", 0) != null, "A datagram that went out was accepted.");
            check(MacNetworkBlock.OutsideUdpProblem("1.1.1.1", 10051) != null, "Another error was accepted for a datagram.");
            check(MacNetworkBlock.RelayUdpProblem("155.133.246.1", 0) == null, "A datagram to a relay was refused.");
            check(MacNetworkBlock.RelayUdpProblem("155.133.246.1", 10013) != null, "A refused relay datagram passed.");
            check(MacNetworkBlock.TryParseRelay("155.133.246.0/32 27015-27060", out var address, out var low, out var high) &&
                  address.Equals(IPAddress.Parse("155.133.246.0")) && low == 27015 && high == 27060, "A relay line was not read.");
            check(!MacNetworkBlock.TryParseRelay("", out _, out _, out _) && !MacNetworkBlock.TryParseRelay("# relays", out _, out _, out _) &&
                  !MacNetworkBlock.TryParseRelay("155.133.246.0/24 1-2", out _, out _, out _) && !MacNetworkBlock.TryParseRelay("1.2.3.4/32 9-1", out _, out _, out _),
                "A malformed relay line was read.");
        });
    }
}
