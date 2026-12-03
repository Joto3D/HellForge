using System.Buffers.Binary;
using System.Text;
using HellForge.Core;

// What HellForge sends to and reads from Obelisk's Steam host (MacSteamHost). Starting the host needs Steam and is
// not run here.
static class MacSteamHostTests
{
    static string Base64Url(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static string FakeToken(string payload) => Base64Url("""{"alg":"none"}""") + "." + Base64Url(payload) + ".sig";

    public static void Register(Action<string, Action> test, Action<bool, string> check, string root)
    {
        if (!OperatingSystem.IsMacOS()) return;

        test("macOS Steam host: the Steam id is the token's sub claim", () =>
        {
            check(MacSteamHost.SteamIdFromRefreshToken(FakeToken("""{"sub":"76561190000000001","aud":["client"]}""")) == 76561190000000001UL, "The sub claim was not read.");
            check(MacSteamHost.SteamIdFromRefreshToken(FakeToken("""{"aud":["client"]}""")) == null, "A token without sub gave an id.");
            check(MacSteamHost.SteamIdFromRefreshToken(FakeToken("""{"sub":"0"}""")) == null, "A zero id was accepted.");
            check(MacSteamHost.SteamIdFromRefreshToken(FakeToken("""{"sub":"-5"}""")) == null, "A negative id was accepted.");
            check(MacSteamHost.SteamIdFromRefreshToken("not-a-jwt") == null && MacSteamHost.SteamIdFromRefreshToken("a.!!!.c") == null, "A broken token gave an id.");
        });

        test("macOS Steam host: the credentials frame matches Obelisk's protocol", () =>
        {
            var frame = MacSteamHost.CredentialsFrame(0x0110000100000001UL, "player", "tok.en.x");
            check(frame.Length == 16 + 8 + 6, "The frame length is wrong.");
            check(BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(0, 8)) == 0x0110000100000001UL, "The Steam id is wrong.");
            check(BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(8, 4)) == 8 && BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(12, 4)) == 6, "The lengths are wrong.");
            check(Encoding.UTF8.GetString(frame, 16, 8) == "tok.en.x" && Encoding.UTF8.GetString(frame, 24, 6) == "player", "Token then account was not kept.");
            foreach (var (id, account, token) in new[] { (0UL, "a", "t"), (1UL, "", "t"), (1UL, "a", ""), (1UL, new string('a', 65), "t"), (1UL, "a\0", "t") })
            {
                var refused = false;
                try { MacSteamHost.CredentialsFrame(id, account, token); }
                catch (ArgumentException) { refused = true; }
                check(refused, "An invalid credential was framed.");
            }
        });

        test("macOS Steam host: only a ready event for this app and host counts", () =>
        {
            check(MacSteamHost.ParseEvent("""{"event":"authenticated"}""", 553850, 42) is MacSteamHost.HostEvent.AuthenticatedEvent, "authenticated was not read.");
            check(MacSteamHost.ParseEvent("""{"event":"ready","app_id":553850,"host_pid":42,"ticket_bytes":240}""", 553850, 42) is MacSteamHost.HostEvent.ReadyEvent, "ready was not read.");
            check(MacSteamHost.ParseEvent("""{"event":"ready","app_id":1,"host_pid":42,"ticket_bytes":240}""", 553850, 42) is MacSteamHost.HostEvent.Other, "Another app's ready counted.");
            check(MacSteamHost.ParseEvent("""{"event":"ready","app_id":553850,"host_pid":7,"ticket_bytes":240}""", 553850, 42) is MacSteamHost.HostEvent.Other, "Another host's ready counted.");
            check(MacSteamHost.ParseEvent("""{"event":"ready","app_id":553850,"host_pid":42,"ticket_bytes":0}""", 553850, 42) is MacSteamHost.HostEvent.Other, "A ready without a ticket counted.");
            check(MacSteamHost.ParseEvent("""{"event":"failed","reason":"not_owned"}""", 553850, 42) is MacSteamHost.HostEvent.Failed { Reason: "not_owned" }, "failed lost its reason.");
        });

        test("macOS Steam host: the sandbox keeps the host out of the real Steam and Obelisk data", () =>
        {
            var package = Path.Combine(root, "steam-runtime");
            var run = Path.Combine(root, "steam-run");
            var profile = MacSteamHost.SandboxProfile(package, run);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            check(profile.Contains("(deny file-write*)") && profile.Contains("(deny process-exec)"), "Writes or programs are not denied by default.");
            check(profile.Contains($"(deny file-read* (subpath \"{home}\"))"), "The home is readable.");
            check(profile.Contains("com.zagrios.obelisk") && profile.Contains("Application Support/Steam"), "Obelisk's or Steam's data is not denied.");
            check(profile.Contains($"(allow file-write* (subpath \"{Path.Combine(run, "home")}\") (subpath \"{Path.Combine(run, "tmp")}\"))"), "Writes are not limited to the run folder.");
        });
    }
}
