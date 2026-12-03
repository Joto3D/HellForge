using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HellForge.Core;

// The macOS side of Sync Inventory. The live game runs in Obelisk on its Linux engine, so the two system changes are
// made to Obelisk's own files and need no administrator: the marked hosts lines go into the engine runtime's Debian root
// (the guest does not read macOS's /etc/hosts), and the proxy's one-day CA goes into the system.reg of Obelisk's
// HELLDIVERS 2 Wine prefix. Wine reads system.reg when its wineserver starts and rewrites it when that exits, so the file
// is changed only while no program of that prefix runs. docs/macos.md has the player's side.
public static class MacCapture
{
    public const string PrefixFolder = "steam-553850-windows-linux";
    const string RecordFile = "mac-capture.json";
    const string RootKey = @"Software\\Microsoft\\SystemCertificates\\Root\\Certificates\\";
    const string Mapping = "127.0.0.1 " + LinuxCapture.ApiHost;
    // Wine's own file is plain ASCII with escapes; Latin-1 keeps every byte of a line this code does not touch.
    static readonly Encoding RegEncoding = Encoding.Latin1;

    public sealed record Record(string Thumbprint, string CaFile, string Backup);

    // Wine's prefix folder, with system.reg, user.reg and drive_c directly inside.
    public static string PrefixPath(string? obeliskData = null) =>
        Path.Combine(obeliskData ?? MacPlatform.ObeliskData, "Prefixes", PrefixFolder, "prefix");

    public static string SystemRegPath(string? obeliskData = null) => Path.Combine(PrefixPath(obeliskData), "system.reg");

    // The Debian root of the runtime Obelisk starts the game with.
    public static string? HostsPath(string? voile = null) =>
        (voile ?? MacPlatform.VoileRoot()) is { } root ? Path.Combine(root, "linux", "root", "etc", "hosts") : null;

    // Why a Mac cannot sync at all, or null when Obelisk's runtime and HELLDIVERS 2 prefix are there.
    public static string? UnavailableReason(string? voile = null, string? obeliskData = null)
    {
        if ((voile ?? MacPlatform.VoileRoot()) is not { } runtime) return MacPlatform.UnsupportedReason;
        if (!File.Exists(SystemRegPath(obeliskData)))
            return "Inventory sync needs Obelisk's HELLDIVERS 2 prefix: start HELLDIVERS 2 once in Obelisk, quit it, then sync.";
        if (!Directory.Exists(Path.GetDirectoryName(HostsPath(runtime))!))
            return "Inventory sync could not find the etc folder of Obelisk's Voile runtime (" + runtime + "). Update Obelisk.";
        return null;
    }

    // Hosts lines

    // The marker comment above a sync's pair carries the sync's id, so one sync's cleanup removes only its own pair; the
    // plain marker of earlier versions still counts as a pair to clean up.
    public static string SyncId(string syncDir) =>
        string.Concat(Path.GetFileName(syncDir.TrimEnd('/', '\\')).Select(character => char.IsWhiteSpace(character) ? '_' : character));

    public static string MarkerFor(string syncId) => CaptureHosts.Marker + " " + syncId;

    // A marker line this sync removes: its own and the plain one; with no id, any HellForge marker.
    static bool IsMarkerOf(string line, string? syncId) =>
        line == CaptureHosts.Marker || (syncId == null ? line.StartsWith(CaptureHosts.Marker + " ", StringComparison.Ordinal) : line == MarkerFor(syncId));

    public static bool HasRedirect(string hostsPath, string? syncId = null)
    {
        try { return File.Exists(hostsPath) && File.ReadAllText(hostsPath).Split('\n').Any(line => IsMarkerOf(line, syncId)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    // The file's lines without the capture's pairs (the sync's own and the plain marker's, or every pair when removeId is
    // null), and with the pair of addId again at the end. Only the exact marker and the mapping directly below it go, so a
    // player's line that merely contains the marker text stays.
    public static string RewriteHosts(string text, string? removeId, string? addId = null)
    {
        var lines = text.Length == 0 ? [] : text.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var kept = new List<string>();
        var pending = false;
        foreach (var line in lines)
        {
            if (IsMarkerOf(line, removeId)) { pending = true; continue; }
            if (pending && line == Mapping) { pending = false; continue; }
            pending = false;
            kept.Add(line);
        }
        if (addId != null) kept.AddRange([MarkerFor(addId), Mapping]);
        return kept.Count == 0 ? "" : string.Join('\n', kept) + "\n";
    }

    // True when the file changed. The new file is made beside the old one and renamed over it, so a kill during the write
    // cannot leave a truncated hosts file; the old file's mode is kept. Adding replaces the sync's own earlier pair.
    public static bool UpdateHosts(string hostsPath, string? syncId, bool add)
    {
        var existed = File.Exists(hostsPath);
        if (!existed && !add) return false;
        var before = existed ? File.ReadAllText(hostsPath) : "";
        var after = RewriteHosts(before, syncId, add ? syncId : null);
        if (existed && after == before) return false;
        ReplaceFile(hostsPath, Encoding.UTF8.GetBytes(after), existed ? ModeOf(hostsPath)
            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return true;
    }

    static UnixFileMode ModeOf(string path) =>
        OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(path);

    static void ReplaceFile(string path, byte[] bytes, UnixFileMode mode)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + ".hf-capture." + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, mode);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    // The certificate in system.reg

    static string SectionKey(string thumbprint) => RootKey + (LinuxCapture.NormalizeThumbprint(thumbprint) ??
        throw new ArgumentException("A certificate thumbprint is exactly 40 hexadecimal characters.", nameof(thumbprint)));

    static bool IsSection(string line, string key) =>
        line.StartsWith('[') && line.IndexOf(']') is > 0 and var end && string.Equals(line[1..end], key, StringComparison.OrdinalIgnoreCase);

    // Wine's section for a Root certificate: the key and a unix time, #time= as a FILETIME in hex, then the Blob in the
    // comma-separated, backslash-continued form (22 bytes on the first line, 25 on the others).
    public static IReadOnlyList<string> SectionLines(string thumbprint, byte[] der, long unixTime)
    {
        var blob = LinuxCapture.CertificateBlob(der).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)).ToArray();
        var lines = new List<string>
        {
            "[" + SectionKey(thumbprint) + "] " + unixTime.ToString(CultureInfo.InvariantCulture),
            "#time=" + (unixTime * 10_000_000 + 116_444_736_000_000_000).ToString("x", CultureInfo.InvariantCulture)
        };
        for (var at = 0; at < blob.Length;)
        {
            var count = Math.Min(at == 0 ? 22 : 25, blob.Length - at);
            var text = string.Join(',', blob.Skip(at).Take(count));
            at += count;
            lines.Add((lines.Count == 2 ? "\"Blob\"=hex:" : "  ") + text + (at < blob.Length ? ",\\" : ""));
        }
        lines.Add("");
        return lines;
    }

    // system.reg's text with the certificate's section, replacing one of the same thumbprint. It goes among the other Root
    // certificates in Wine's order, so the file reads as Wine wrote it.
    public static string AddCertificate(string text, string thumbprint, byte[] der, long unixTime)
    {
        var lines = RemoveSection(text, thumbprint).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var key = SectionKey(thumbprint);
        var at = -1;
        for (var index = 0; index < lines.Count; index++)
        {
            if (!lines[index].StartsWith('[' + RootKey, StringComparison.OrdinalIgnoreCase)) continue;
            var end = lines[index].IndexOf(']');
            if (end > 0 && string.Compare(lines[index][1..end], key, StringComparison.OrdinalIgnoreCase) > 0) { at = index; break; }
            at = NextSection(lines, index);
        }
        if (at < 0) at = lines.Count > 0 && lines[^1].Length == 0 ? lines.Count - 1 : lines.Count;
        lines.InsertRange(at, SectionLines(thumbprint, der, unixTime));
        return string.Join('\n', lines);
    }

    // The text without the certificate's section: its header through the line before the next section.
    public static string RemoveSection(string text, string thumbprint)
    {
        var key = SectionKey(thumbprint);
        var lines = text.Split('\n').ToList();
        var start = lines.FindIndex(line => IsSection(line.TrimEnd('\r'), key));
        if (start < 0) return text;
        lines.RemoveRange(start, NextSection(lines, start) - start);
        return string.Join('\n', lines);
    }

    static int NextSection(List<string> lines, int from)
    {
        var next = lines.FindIndex(from + 1, line => line.StartsWith('['));
        return next < 0 ? lines.Count : next;
    }

    // Processes of Obelisk's HELLDIVERS 2 prefix

    // A guest process (fexdarwin-run, or Wine's own) whose arguments, environment or folder name the prefix. Conservative
    // by design: any such process may hold a wineserver that rewrites system.reg when it exits.
    public static bool UsesPrefix(LinuxProcessInfo process)
    {
        var host = Path.GetFileName(process.Executable ?? "");
        if (!host.StartsWith("fexdarwin", StringComparison.Ordinal) && !host.StartsWith("wine", StringComparison.Ordinal) &&
            !process.Name.StartsWith("fexdarwin", StringComparison.Ordinal) && !process.Name.StartsWith("wine", StringComparison.Ordinal))
            return false;
        var needle = "/Prefixes/" + PrefixFolder;
        return process.Arguments.Concat(process.Environment).Append(process.WorkingDirectory ?? "")
            .Any(text => text.Contains(needle, StringComparison.Ordinal));
    }

    // What is running in the prefix, as pids; empty when nothing is or the process table cannot be read.
    public static IReadOnlyList<int> PrefixProcesses() =>
        MacProcesses.Pids().Where(pid => pid != Environment.ProcessId && MacProcesses.Read(pid) is { } process && UsesPrefix(process)).ToArray();

    public static string? PrefixProblem(Func<IReadOnlyList<int>>? running = null)
    {
        var pids = (running ?? PrefixProcesses)();
        return pids.Count == 0 ? null : "Quit HELLDIVERS 2 in Obelisk first: its prefix is still in use (process " +
            MacProcesses.Describe(pids) + "). HellForge changes it only while nothing runs there.";
    }

    // Starting and removing

    // Why a capture cannot start now. gameRunning and the prefix check are the caller's, so tests need no processes.
    public static string? StartRefusal(bool gameRunning, bool sessionRunning, string? address, Func<IReadOnlyList<int>>? running = null)
    {
        if (LinuxCapture.RunRefusal(gameRunning, sessionRunning) is { } refusal) return refusal;
        if (UnavailableReason() is { } unavailable) return unavailable;
        if (PrefixProblem(running) is { } problem) return problem;
        if (address == null)
            return "The HELLDIVERS 2 API address could not be resolved to a public IPv4 address: check this Mac's network, then sync again.";
        return System.Net.IPAddress.TryParse(address, out var parsed) && LinuxCapture.IsPublicAddress(parsed) ? null
            : "The HELLDIVERS 2 API address resolved to " + address + ", which is not a public IPv4 address: check this Mac's DNS, then sync again.";
    }

    public static string BackupPath(string systemReg) =>
        systemReg + ".hellforge-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".bak";

    // Backs up system.reg, adds the certificate and reads it back. The caller has written the record first, so a kill
    // after this still leaves a way to remove it.
    public static void InstallCertificate(Record record, string? obeliskData = null, Func<IReadOnlyList<int>>? running = null)
    {
        if (PrefixProblem(running) is { } problem) throw new InvalidOperationException(problem);
        var thumbprint = LinuxCapture.NormalizeThumbprint(record.Thumbprint) ??
            throw new InvalidOperationException("The capture CA record has no valid SHA-1 thumbprint.");
        var der = File.ReadAllBytes(record.CaFile);
        if (!string.Equals(LinuxCapture.CertificateThumbprint(der), thumbprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The capture CA file does not match the recorded thumbprint.");
        var path = SystemRegPath(obeliskData);
        var original = File.ReadAllBytes(path);
        File.WriteAllBytes(record.Backup, original);
        LinuxCapture.RestrictPrivateFile(record.Backup);
        var text = AddCertificate(RegEncoding.GetString(original), thumbprint, der, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        ReplaceFile(path, RegEncoding.GetBytes(text), ModeOf(path));
        var found = LinuxCapture.ReadSystemRegCertificate(RegEncoding.GetString(File.ReadAllBytes(path)), thumbprint);
        if (!found.KeyFound || !string.Equals(found.BlobHex, Convert.ToHexString(LinuxCapture.CertificateBlob(der)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The capture CA is not in Obelisk's prefix after writing system.reg; its backup is " + record.Backup + ".");
    }

    // Null when the certificate is gone from system.reg (also when it never was); otherwise why not.
    public static string? RemoveCertificate(Record record, string? obeliskData = null, Func<IReadOnlyList<int>>? running = null)
    {
        if (PrefixProblem(running) is { } problem) return problem;
        var thumbprint = LinuxCapture.NormalizeThumbprint(record.Thumbprint);
        if (thumbprint == null) return "The capture CA record has no valid SHA-1 thumbprint; Obelisk's prefix was not changed.";
        var path = SystemRegPath(obeliskData);
        try
        {
            var text = RegEncoding.GetString(File.ReadAllBytes(path));
            if (LinuxCapture.ReadSystemRegCertificate(text, thumbprint).KeyFound)
                ReplaceFile(path, RegEncoding.GetBytes(RemoveSection(text, thumbprint)), ModeOf(path));
            if (LinuxCapture.ReadSystemRegCertificate(RegEncoding.GetString(File.ReadAllBytes(path)), thumbprint).KeyFound)
                return "The capture CA is still in Obelisk's prefix (" + path + ") after removal.";
            if (Path.GetDirectoryName(record.Backup) == Path.GetDirectoryName(path) && Path.GetFileName(record.Backup).StartsWith("system.reg.hellforge-", StringComparison.Ordinal))
                File.Delete(record.Backup);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "Obelisk's system.reg could not be changed: " + error.Message;
        }
    }

    // The record, which only names what to undo: the files it touches come from this class, never from the record.
    public static string RecordPath(string syncDir) => Path.Combine(syncDir, RecordFile);

    public static void WriteRecord(string syncDir, Record record)
    {
        File.WriteAllText(RecordPath(syncDir), JsonSerializer.Serialize(record) + "\n");
        LinuxCapture.RestrictPrivateFile(RecordPath(syncDir));
    }

    public static Record? ReadRecord(string syncDir)
    {
        try
        {
            var record = JsonSerializer.Deserialize<Record>(File.ReadAllText(RecordPath(syncDir)));
            return record != null && LinuxCapture.NormalizeThumbprint(record.Thumbprint) != null && record.CaFile != null &&
                record.Backup != null ? record : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public static IReadOnlyList<string> PendingFolders(string installRoot) =>
        Directory.Exists(new InstallLayout(installRoot).Logs)
            ? Directory.EnumerateDirectories(new InstallLayout(installRoot).Logs, "sync-*")
                .Where(folder => File.Exists(RecordPath(folder))).Order(StringComparer.Ordinal).ToArray()
            : [];

    // The sync's marked lines (and the plain marker's) out of the runtime's hosts file; every pair when syncId is null.
    // Null when they are gone.
    public static string? RemoveRedirect(string? syncId, string? hostsPath = null)
    {
        hostsPath ??= HostsPath();
        if (hostsPath == null) return null;
        try
        {
            UpdateHosts(hostsPath, syncId, add: false);
            return HasRedirect(hostsPath, syncId) ? "The marked lines are still in " + hostsPath + "." : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "The hosts file " + hostsPath + " could not be changed: " + error.Message;
        }
    }

    public static string? RemoveRecordedCertificate(string syncDir)
    {
        if (ReadRecord(syncDir) is not { } record) return null;
        if (RemoveCertificate(record) is { } problem) return problem;
        try { File.Delete(RecordPath(syncDir)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    // Normal end of a sync, and the launcher closing during one. A failure leaves the record for the next start.
    public static string? Finish(string syncDir)
    {
        var problems = new List<string>();
        if (RemoveRedirect(SyncId(syncDir)) is { } hosts) problems.Add(hosts);
        if (RemoveRecordedCertificate(syncDir) is { } certificate) problems.Add(certificate);
        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    // The launcher's start-up and Clean up action for a sync that was killed. Every pair goes, which is only safe when no
    // capture is running: a running sync's lines are its own.
    public static string? Cleanup(string installRoot, Func<IReadOnlyList<int>>? proxies = null)
    {
        if (RunningSyncRefusal(proxies) is { } running) return running;
        var problems = new List<string>();
        if (RemoveRedirect(null) is { } hosts) problems.Add(hosts);
        foreach (var folder in PendingFolders(installRoot))
            if (RemoveRecordedCertificate(folder) is { } certificate) problems.Add(certificate);
        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    // HellForge capture proxies

    // The capture proxy is its own program; the file name tells it from every other process.
    public static bool IsCaptureProxy(LinuxProcessInfo process) =>
        Path.GetFileName(process.Executable ?? "") == InventorySync.LinuxProxyExe;

    public static IReadOnlyList<int> ProxyProcesses() =>
        MacProcesses.Pids().Where(pid => pid != Environment.ProcessId && MacProcesses.Read(pid) is { } process && IsCaptureProxy(process)).ToArray();

    // One sync at a time: a running proxy's lines and CA are in use, whichever launcher started it.
    public static string? RunningSyncRefusal(Func<IReadOnlyList<int>>? proxies = null)
    {
        var pids = (proxies ?? ProxyProcesses)();
        return pids.Count == 0 ? null : "An inventory sync is still running (capture process " + MacProcesses.Describe(pids) +
            "): cancel it or wait until it ends, then sync again.";
    }

    // Why a new sync cannot start: a capture still runs, or an earlier sync left its record (its CA is still in the prefix).
    public static string? SyncInProgress(string installRoot, Func<IReadOnlyList<int>>? proxies = null) =>
        RunningSyncRefusal(proxies) ?? (PendingFolders(installRoot).Count > 0
            ? "An earlier sync's certificate is still in Obelisk's HELLDIVERS 2 prefix: use Clean up (with HELLDIVERS 2 closed in Obelisk) before syncing again."
            : null);
}
