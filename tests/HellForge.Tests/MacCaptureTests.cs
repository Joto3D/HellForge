using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HellForge.Core;

// The macOS capture's changes to Obelisk's files, on copies in the test folder: the hosts lines, the certificate in
// system.reg, the proxy's refusal of other hosts and the check for a running prefix.
static class MacCaptureTests
{
    const string Marker = "# HellForge-CaptureProxy";
    const string Mapping = "127.0.0.1 api.live.prod.thehelldiversgame.com";

    static byte[] NewCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=HellForge Capture CA test", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)).Export(X509ContentType.Cert);
    }

    static UnixFileMode ModeOf(string path) => OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(path);

    static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode);
    }

    static string Section(string thumbprint, string time) =>
        "[Software\\\\Microsoft\\\\SystemCertificates\\\\Root\\\\Certificates\\\\" + thumbprint + "] 1793347913\n#time=" + time + "\n\"Blob\"=hex:03,00,00,00,\\\n  01,00\n\n";

    const string Before = "WINE REGISTRY Version 2\n;; All keys relative to REGISTRY\\\\Machine\n\n#arch=win64\n\n" +
        "[Software\\\\Microsoft\\\\SystemCertificates\\\\My\\\\Certificates] 1793347913\n#time=1\n\n";
    static readonly string Aaa = Section("0000000000000000000000000000000000000001", "2");
    static readonly string Zzz = Section("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF", "3");
    const string Tail = "[Software\\\\Microsoft\\\\Windows\\\\CurrentVersion] 1793347914\n#time=4\n\n";

    public static void Register(Action<string, Action> test, Action<bool, string> check, string root)
    {
        // File modes are Unix; the capture itself exists on macOS only.
        if (OperatingSystem.IsWindows()) return;

        test("macOS hosts lines: added once, other lines kept, only the exact marker pair removed", () =>
        {
            var folder = Path.Combine(root, "mac-hosts");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "hosts");
            var own = "127.0.0.1 localhost hl\n::1 localhost hl\n# not " + Marker + " but mentions it\n" + Mapping + " # theirs\n";
            File.WriteAllText(path, own);
            SetMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            const string id = "sync-20261202-200603";
            var pair = Marker + " " + id + "\n" + Mapping + "\n";
            check(!MacCapture.HasRedirect(path), "A file without the lines has a redirect.");
            check(MacCapture.UpdateHosts(path, id, add: true), "Adding changed nothing.");
            var added = File.ReadAllText(path);
            check(added == own + pair, "The pair is not appended as two lines with the sync's id in the marker.");
            check(MacCapture.HasRedirect(path) && MacCapture.HasRedirect(path, id), "The redirect is not seen.");
            check(!MacCapture.UpdateHosts(path, id, add: true) && File.ReadAllText(path) == added, "A second add changed the file.");
            check(ModeOf(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead), "The mode was not kept.");
            check(MacCapture.UpdateHosts(path, id, add: false) && File.ReadAllText(path) == own, "Removing did not give back the player's lines.");
            check(!MacCapture.UpdateHosts(path, id, add: false), "Removing twice changed the file.");
            check(Directory.GetFileSystemEntries(folder).Length == 1, "A temporary file was left.");
            File.WriteAllText(path, "a\n" + Marker + "\nunrelated\n" + Marker + "\n" + Mapping);
            check(MacCapture.RewriteHosts(File.ReadAllText(path), id) == "a\nunrelated\n", "A marker without its mapping took another line, or the last legacy pair stayed.");
            check(MacCapture.RewriteHosts("a", id, id) == "a\n" + pair, "A file without a final newline was joined to the marker.");
            check(MacCapture.RewriteHosts("", id) == "", "An empty file changed.");
            var missing = Path.Combine(folder, "none");
            check(!MacCapture.UpdateHosts(missing, id, add: false) && !File.Exists(missing), "Removing created a file.");
        });

        test("macOS hosts lines: each sync's pair is its own, so removing sync A keeps sync B", () =>
        {
            var folder = Path.Combine(root, "mac-hosts-two");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "hosts");
            const string a = "sync-20261202-200603", b = "sync-20261202-200839";
            File.WriteAllText(path, "127.0.0.1 localhost\n");
            MacCapture.UpdateHosts(path, a, add: true);
            MacCapture.UpdateHosts(path, b, add: true);
            var both = File.ReadAllText(path);
            check(both == "127.0.0.1 localhost\n" + Marker + " " + a + "\n" + Mapping + "\n" + Marker + " " + b + "\n" + Mapping + "\n", "The two pairs are not both there.");
            check(MacCapture.RemoveRedirect(a, path) == null, "Removing A failed.");
            check(File.ReadAllText(path) == "127.0.0.1 localhost\n" + Marker + " " + b + "\n" + Mapping + "\n", "Removing A took B's pair or left its own.");
            check(MacCapture.HasRedirect(path, b) && !MacCapture.HasRedirect(path, a), "A's pair is still seen, or B's is not.");
            MacCapture.UpdateHosts(path, a, add: true);
            check(MacCapture.UpdateHosts(path, b, add: false) && File.ReadAllText(path).Contains(a, StringComparison.Ordinal) && !File.ReadAllText(path).Contains(b, StringComparison.Ordinal), "Removing B took A's pair.");
            // the plain marker of an earlier version goes with any sync's removal, and with a full cleanup every pair goes
            File.WriteAllText(path, "x\n" + Marker + "\n" + Mapping + "\n" + Marker + " " + a + "\n" + Mapping + "\n");
            check(MacCapture.RewriteHosts(File.ReadAllText(path), a) == "x\n", "A's removal left the plain marker's pair or its own.");
            check(MacCapture.RewriteHosts(File.ReadAllText(path), null) == "x\n", "A full cleanup left a pair.");
            check(MacCapture.SyncId("/logs/sync-1/") == "sync-1" && MacCapture.SyncId("/logs/a b") == "a_b", "The sync id is not the folder name without spaces.");
        });

        test("macOS capture CA: system.reg section is added in order, read back and removed to the original bytes", () =>
        {
            var der = NewCertificate();
            var thumbprint = LinuxCapture.CertificateThumbprint(der);
            var original = Before + Aaa + Zzz + Tail;
            var added = MacCapture.AddCertificate(original, thumbprint, der, 1793400000);
            var found = LinuxCapture.ReadSystemRegCertificate(added, thumbprint);
            check(found.KeyFound && found.BlobHex == Convert.ToHexString(LinuxCapture.CertificateBlob(der)), "The Blob read back differs.");
            check(added.IndexOf(Aaa, StringComparison.Ordinal) < added.IndexOf("Certificates\\\\" + thumbprint, StringComparison.Ordinal) &&
                added.IndexOf("Certificates\\\\" + thumbprint, StringComparison.Ordinal) < added.IndexOf(Zzz, StringComparison.Ordinal),
                "The section is not between its neighbours.");
            check(added.Contains("[Software\\\\Microsoft\\\\SystemCertificates\\\\Root\\\\Certificates\\\\" + thumbprint + "] 1793400000\n#time=", StringComparison.Ordinal),
                "The section header is not Wine's.");
            check(added.Split('\n').Where(line => line.StartsWith("  ")).All(line => line.Length <= 78), "A continuation line is too long.");
            check(MacCapture.AddCertificate(added, thumbprint, der, 1793400001).Split(new[] { "Certificates\\\\" + thumbprint }, StringSplitOptions.None).Length == 2,
                "Adding twice left two sections.");
            check(MacCapture.RemoveSection(added, thumbprint) == original, "Removal did not restore the original text.");
            check(!LinuxCapture.ReadSystemRegCertificate(MacCapture.RemoveSection(added, thumbprint), thumbprint).KeyFound, "The key is still found.");
            check(MacCapture.RemoveSection(original, thumbprint) == original, "Removing an absent key changed the text.");
            var bare = MacCapture.AddCertificate(Before, thumbprint, der, 1);
            check(LinuxCapture.ReadSystemRegCertificate(bare, thumbprint).KeyFound, "A file without Root certificates did not take the section.");
        });

        test("macOS capture CA: install backs up and verifies, removal refuses a running prefix and cleans up", () =>
        {
            var data = Path.Combine(root, "mac-obelisk");
            var prefix = MacCapture.PrefixPath(data);
            Directory.CreateDirectory(prefix);
            var systemReg = MacCapture.SystemRegPath(data);
            File.WriteAllText(systemReg, Before + Aaa + Tail);
            SetMode(systemReg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var der = NewCertificate();
            var caFile = Path.Combine(data, "capture-ca.cer");
            File.WriteAllBytes(caFile, der);
            var record = new MacCapture.Record(LinuxCapture.CertificateThumbprint(der), caFile, MacCapture.BackupPath(systemReg));
            IReadOnlyList<int> busy = [4242];
            var threw = false;
            try { MacCapture.InstallCertificate(record, data, () => busy); }
            catch (InvalidOperationException error) { threw = error.Message.Contains("Quit HELLDIVERS 2 in Obelisk first", StringComparison.Ordinal); }
            check(threw && File.ReadAllText(systemReg) == Before + Aaa + Tail, "A running prefix was changed.");
            MacCapture.InstallCertificate(record, data, () => []);
            check(File.ReadAllText(record.Backup) == Before + Aaa + Tail, "The backup is not the original.");
            check(ModeOf(record.Backup) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "The backup is not private.");
            check(ModeOf(systemReg).HasFlag(UnixFileMode.OtherRead), "system.reg lost its mode.");
            check(LinuxCapture.ReadSystemRegCertificate(File.ReadAllText(systemReg), record.Thumbprint).KeyFound, "The certificate is not in system.reg.");
            check(MacCapture.RemoveCertificate(record, data, () => busy) is { } refused && refused.Contains("Quit HELLDIVERS 2"), "Removal ran in a busy prefix.");
            check(LinuxCapture.ReadSystemRegCertificate(File.ReadAllText(systemReg), record.Thumbprint).KeyFound, "A refused removal changed the file.");
            check(MacCapture.RemoveCertificate(record, data, () => []) == null, "Removal failed.");
            check(File.ReadAllText(systemReg) == Before + Aaa + Tail && !File.Exists(record.Backup), "Removal left a change or the backup.");
            check(MacCapture.RemoveCertificate(record, data, () => []) == null, "Removing twice failed.");
            var folder = Path.Combine(root, "mac-record");
            Directory.CreateDirectory(folder);
            MacCapture.WriteRecord(folder, record);
            check(MacCapture.ReadRecord(folder) == record, "The record did not round-trip.");
            File.WriteAllText(MacCapture.RecordPath(folder), "{\"Thumbprint\":\"zz\",\"CaFile\":\"a\",\"Backup\":\"b\"}");
            check(MacCapture.ReadRecord(folder) == null, "A record with a bad thumbprint was read.");
        });

        test("macOS capture proxy: only this Mac is let in", () =>
        {
            foreach (var local in new[] { "127.0.0.1", "127.8.9.10", "::1", "::ffff:127.0.0.1" })
                check(MacCaptureGuard.IsLocalPeer(IPAddress.Parse(local)), local + " was refused.");
            foreach (var other in new[] { "192.168.1.20", "10.0.0.5", "8.8.8.8", "fe80::1", "::ffff:192.168.1.20", "0.0.0.0" })
                check(!MacCaptureGuard.IsLocalPeer(IPAddress.Parse(other)), other + " was let in.");
            check(!MacCaptureGuard.IsLocalPeer(null), "An unknown peer was let in.");
        });

        test("macOS Obelisk prefix check: only an engine process that names the prefix counts", () =>
        {
            var prefix = "/Users/me/Library/Application Support/com.zagrios.obelisk/Prefixes/" + MacCapture.PrefixFolder + "/prefix";
            LinuxProcessInfo Process(string name, string executable, string[] arguments, string[] environment, string? folder = null) =>
                new(name, executable, arguments, environment, folder);
            check(MacCapture.UsesPrefix(Process("fexdarwin-run", "/v/fexdarwin-run", ["fexdarwin-run", "wineserver"], ["WINEPREFIX=" + prefix])), "A guest with the prefix in its environment was missed.");
            check(MacCapture.UsesPrefix(Process("wineserver", "/v/wineserver", ["wineserver", "-p"], [], prefix)), "A wineserver in the prefix folder was missed.");
            check(MacCapture.UsesPrefix(Process("fexdarwin-run", "/v/fexdarwin-run", ["fexdarwin-run", prefix + "/drive_c/game.exe"], [])), "A program path in the prefix was missed.");
            check(!MacCapture.UsesPrefix(Process("fexdarwin-run", "/v/fexdarwin-run", ["fexdarwin-run", "a.exe"], ["WINEPREFIX=/Users/me/Library/Application Support/HellForge/prefix/pfx"])), "HellForge's own prefix counted.");
            check(!MacCapture.UsesPrefix(Process("Obelisk", "/Applications/Obelisk.app/Contents/MacOS/Obelisk", [prefix], [prefix])), "A program that is not an engine process counted.");
            check(!MacCapture.UsesPrefix(Process("fexdarwin-run", "/v/fexdarwin-run", ["x"], ["WINEPREFIX=/Users/me/Library/Application Support/com.zagrios.obelisk/Prefixes/steam-553850-windows/prefix"])), "The other Obelisk prefix counted.");
            check(MacCapture.PrefixProblem(() => []) == null, "An idle prefix was refused.");
            check(MacCapture.PrefixProblem(() => [7, 9]) is { } text && text.Contains("Quit HELLDIVERS 2 in Obelisk first") && text.Contains("7,9"), "A busy prefix was not refused with the reason.");
            check(MacCaptureGuard.ProcessListHasGame("/bin/zsh\n/v/fexdarwin-run fexdarwin-run Z:\\\\x\\\\Helldivers2.exe\n") && !MacCaptureGuard.ProcessListHasGame("tail helldivers2.exe.log\n/v/fexdarwin-run a.exe"), "The game was misread in the process list.");
        });

        test("macOS sync: one at a time, refused while a capture proxy runs or a record exists", () =>
        {
            var install = Path.Combine(root, "mac-one-sync");
            var logs = new InstallLayout(install).Logs;
            Directory.CreateDirectory(Path.Combine(logs, "sync-20261202-200603"));
            check(MacCapture.SyncInProgress(install, () => []) == null, "A quiet install was refused.");
            check(MacCapture.SyncInProgress(install, () => [321]) is { } proxy && proxy.Contains("still running") && proxy.Contains("321"), "A running proxy was not refused.");
            check(MacCapture.Cleanup(install, () => [321]) is { } cleanup && cleanup.Contains("still running"), "A cleanup ran beside a running capture.");
            MacCapture.WriteRecord(Path.Combine(logs, "sync-20261202-200603"), new MacCapture.Record(new string('A', 40), "ca.cer", "system.reg.bak"));
            check(MacCapture.SyncInProgress(install, () => []) is { } record && record.Contains("Clean up"), "A pending record was not refused.");
            check(InventorySync.HasPendingMacCleanup(install), "A pending record is not a pending cleanup.");
            LinuxProcessInfo Process(string executable) => new(Path.GetFileName(executable), executable, [executable], [], null);
            check(MacCapture.IsCaptureProxy(Process("/App/capture-macos/HellForge.CaptureProxy")) && !MacCapture.IsCaptureProxy(Process("/bin/zsh")) &&
                !MacCapture.IsCaptureProxy(Process("/x/HellForge.CaptureProxy.log")), "A capture proxy was misread.");
        });

        test("macOS capture proxy: it leaves when its launcher is gone", () =>
        {
            check(!MacCaptureGuard.ParentGone(500, 500), "A proxy with its launcher left.");
            check(MacCaptureGuard.ParentGone(500, 1), "A reparented proxy stayed.");
            check(MacCaptureGuard.ParentGone(500, 612), "A proxy under another parent stayed.");
            check(MacCaptureGuard.ParentGone(1, 1), "A proxy started without a launcher stayed.");
            check(!MacCaptureGuard.ParentGone(-1, -1), "An unreadable parent made the proxy leave.");
        });

        test("macOS capture start: the refusals come in the order the player can act on them", () =>
        {
            check(MacCapture.StartRefusal(true, false, "203.0.113.5") is { } running && running.Contains("Close HELLDIVERS 2"), "A running game was not refused first.");
            check(MacCapture.StartRefusal(false, true, "203.0.113.5") is { } session && session.Contains("session"), "A running session was not refused.");
            check(SnapshotSeal.MachineData.ParseMacMachineId("    | \"IOPlatformUUID\" = \"01234567-89AB-CDEF-0123-456789ABCDEF\"\n") == "0123456789abcdef0123456789abcdef", "The machine id was not read.");
            check(SnapshotSeal.MachineData.ParseMacMachineId("\"IOPlatformUUID\" = \"short\"") == null && SnapshotSeal.MachineData.ParseMacMachineId("") == null, "A bad id was read.");
        });
    }
}
