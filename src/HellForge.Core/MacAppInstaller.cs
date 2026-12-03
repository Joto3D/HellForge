using System.ComponentModel;
using System.Diagnostics;

namespace HellForge.Core;

// The macOS counterpart of LinuxAppInstaller: where HellForge is installed in a Wine prefix, how that prefix is made,
// and how the package (app/ beside HellForge.app) is copied in. The installation lives in the prefix's drive_c, as on
// Linux, so WinePath maps the paths the Windows programs see. The installed launcher marks the folder as an
// installation when it first starts (FirstStart), as the Linux one does.
public static class MacAppInstaller
{
    // voile-wine (CrossOver's Wine) names the prefix user "crossover"; Obelisk's own prefixes have it too.
    const string DefaultUser = "crossover";

    // What a package must hold before a prefix is prepared for it. The Windows programs come from the engine package.
    static readonly string[] RequiredEntries =
    [
        "app/app-build.json",
        "app/launcher-macos/HellForge.Launcher",
        MacPlatform.WrapperRelativePath
    ];

    public static string InstallRoot(string prefixRoot) =>
        Path.Combine(prefixRoot, "pfx", "drive_c", "users", UserName(prefixRoot), "Documents", "HellForge");

    // The user folder wineboot made in the prefix, else the one Voile's Wine will make.
    static string UserName(string prefixRoot)
    {
        try
        {
            var users = Path.Combine(prefixRoot, "pfx", "drive_c", "users");
            if (Directory.Exists(users))
                foreach (var folder in Directory.EnumerateDirectories(users).Select(Path.GetFileName).Order(StringComparer.Ordinal))
                    if (folder is { Length: > 0 } && !folder.Equals("Public", StringComparison.OrdinalIgnoreCase) &&
                        !folder.Equals("Default", StringComparison.OrdinalIgnoreCase)) return folder;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return DefaultUser;
    }

    // Why HellForge cannot be installed into a prefix folder, or null: the same refusal as Linux (Steam deletes what is in
    // steamapps), and a prefix someone else made is not taken over, because wineboot would change it.
    public static string? PrefixProblem(string prefixRoot)
    {
        var install = new InstallLayout(InstallRoot(prefixRoot));
        if (install.Exists) return null;
        if (InstallLayout.LocationProblem(install.Root) is { } problem) return problem + " This one is inside steamapps: " + prefixRoot;
        var obelisk = LocalInstall.FullPath(MacPlatform.ObeliskData);
        return LocalInstall.Within(LocalInstall.FullPath(prefixRoot), obelisk)
            ? "Choose a folder outside Obelisk's data folder: HellForge does not write there. This one is inside it: " + prefixRoot
            : null;
    }

    // The folder that holds this package's app/ folder, from a program's own folder: the launcher runs from
    // app/launcher-macos (the installation) or from HellForge.app/Contents/MacOS (beside app/). Null when there is none.
    public static string? PackageRoot(string baseDirectory)
    {
        foreach (var up in new[] { "../..", "../../.." })
        {
            var candidate = Path.GetFullPath(Path.Combine(baseDirectory, up));
            if (File.Exists(Path.Combine(candidate, "app", "app-build.json")) && (File.Exists(Path.Combine(candidate, "app", "engine-package.zip")) ||
                File.Exists(Path.Combine(candidate, "app", "engine-package", "engine.json")))) return candidate;
        }
        return null;
    }

    // Whether a folder is inside a Wine prefix (an installation) rather than an unpacked package.
    public static bool InsidePrefix(string folder)
    {
        try { _ = WinePath.PrefixFromInstallRoot(folder); return true; }
        catch (InvalidOperationException) { return false; }
    }

    // The launcher's first start in the installed folder: marks it as an installation. Null, with why in words for a
    // window, when the folder cannot be one.
    public static InstallLayout? FirstStart(string packageRoot, string buildId, out string? problem)
    {
        problem = null;
        var install = new InstallLayout(packageRoot);
        try
        {
            install.Create(buildId);
            return install;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException)
        {
            problem = "HellForge could not prepare its folder (" + install.Root + "): " + error.Message;
        }
        return null;
    }

    // Why a package cannot be installed, or null.
    public static string? PackageProblem(string packageRoot)
    {
        foreach (var required in RequiredEntries)
            if (!File.Exists(Path.Combine(packageRoot, required)))
                return "The macOS package is incomplete; missing " + required + ".";
        if (!File.Exists(Path.Combine(packageRoot, "app", "engine-package.zip")) &&
            !File.Exists(Path.Combine(packageRoot, "app", "engine-package", "engine.json")))
            return "The macOS package is incomplete; missing app/engine-package.zip. It comes from the Windows build.";
        return null;
    }

    // The installation already has this package's app (same build file), so only starting it is left.
    public static bool IsCurrent(InstallLayout install, string packageRoot)
    {
        try
        {
            var installed = Path.Combine(install.App, "app-build.json");
            return File.Exists(Path.Combine(install.App, "launcher-macos", "HellForge.Launcher")) && File.Exists(installed) &&
                File.ReadAllBytes(installed).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(packageRoot, "app", "app-build.json")));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    // Makes the prefix with wineboot, through the package's wrapper (the engine is Voile's). The wrapper runs a bare program
    // name through Wine; wineboot creates <prefix>/pfx when it is missing. The prefix is the player's, so the folder is
    // created but never emptied.
    public static async Task CreatePrefix(string packageRoot, string prefixRoot, TimeSpan timeout, CancellationToken cancellation = default)
    {
        var voile = MacPlatform.VoileRoot() ?? throw new InvalidDataException(MacPlatform.UnsupportedReason);
        var wrapper = Path.Combine(packageRoot, MacPlatform.WrapperRelativePath);
        if (!File.Exists(wrapper)) throw new InvalidDataException("The macOS wrapper is missing: " + wrapper);
        Directory.CreateDirectory(prefixRoot);
        var start = new ProcessStartInfo("bash") { WorkingDirectory = prefixRoot, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(wrapper);
        start.ArgumentList.Add("wineboot");
        start.ArgumentList.Add("-u");
        start.Environment[MacPlatform.PrefixEnvVar] = prefixRoot;
        start.Environment[MacPlatform.InstallEnvVar] = InstallRoot(prefixRoot);
        start.Environment[MacPlatform.VoileEnvVar] = voile;
        start.Environment[MacPlatform.NetPolicyEnvVar] = "offline";
        start.Environment["HELLFORGE_WRAPPER_LOG"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidDataException("The wrapper did not start.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidDataException("Voile took too long to prepare the prefix.");
        }
        if (process.ExitCode != 0)
            throw new InvalidDataException($"Voile could not prepare the prefix (exit code {process.ExitCode}). The wrapper's log is in " +
                Path.Combine(InstallRoot(prefixRoot), "logs", "wrapper-macos.log") + ".");
        if (!Directory.Exists(Path.Combine(prefixRoot, "pfx", "drive_c")))
            throw new InvalidDataException("Voile made no prefix in " + prefixRoot + ".");
    }

    // Copies the package's app/ into the installation (an update replaces it; the game and profiles are not touched), then
    // installs the engine package from it. A link in the package is refused, so nothing outside it is copied.
    public static void Install(InstallLayout install, string packageRoot)
    {
        if (PackageProblem(packageRoot) is { } problem) throw new InvalidDataException(problem);
        var source = Path.Combine(packageRoot, "app");
        var staging = Path.Combine(install.Temp, "app-staging");
        Directory.CreateDirectory(install.Temp);
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Copy(source, staging);
        var previous = Path.Combine(install.Temp, "app-previous");
        if (Directory.Exists(previous)) Directory.Delete(previous, recursive: true);
        var hadApp = Directory.Exists(install.App);
        if (hadApp) Directory.Move(install.App, previous);
        try
        {
            Directory.Move(staging, install.App);
            MakeExecutable(install.App);
            EnginePackageInstaller.Install(install);
        }
        catch
        {
            if (Directory.Exists(install.App)) Directory.Delete(install.App, recursive: true);
            if (hadApp) Directory.Move(previous, install.App);
            throw;
        }
        if (hadApp) Directory.Delete(previous, recursive: true);
    }

    static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
        {
            if (entry.LinkTarget != null) throw new InvalidDataException("The package contains a link: " + entry.FullName);
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo folder) Copy(folder.FullName, destination);
            else File.Copy(entry.FullName, destination);
        }
    }

    // File.Copy keeps the mode on macOS; this only makes sure the programs the launcher starts can run.
    static void MakeExecutable(string app)
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode executable = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        foreach (var folder in new[] { "launcher-macos", "cli-macos", "capture-macos", "macos" })
        {
            var path = Path.Combine(app, folder);
            if (!Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                if (folder == "macos" ? file.EndsWith(".sh", StringComparison.Ordinal) : IsProgram(file))
                    File.SetUnixFileMode(file, File.GetUnixFileMode(file) | executable);
        }
    }

    static bool IsProgram(string file)
    {
        var name = Path.GetFileName(file);
        return name is "HellForge.Launcher" or "HellForge.Cli" or "HellForge.CaptureProxy" || name.EndsWith(".dylib", StringComparison.Ordinal);
    }
}
