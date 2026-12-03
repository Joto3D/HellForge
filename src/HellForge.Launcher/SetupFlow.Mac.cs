using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using HellForge.Core;

namespace HellForge.Launcher;

// macOS setup, the counterpart of the Linux one: Voile (Obelisk's Linux engine) takes the place of the chosen Proton, the
// game may already be in Obelisk's library, and the Windows programs it runs (the ownership probe, the network block's
// proof) go through app/macos/hellforge-macos.sh. The rest of the steps are the Linux ones.
public partial class MainWindow
{
    static bool SetupSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    // Linux and macOS set up through their own flows, which end the run; false on Windows.
    async Task<bool> RunNativeSetup(InstallLayout install, ProtonVersion? proton, Action<SetupStep> reportStep)
    {
        if (OperatingSystem.IsMacOS())
        {
            await RunMacSetup(install, reportStep);
            return true;
        }
        if (!OperatingSystem.IsLinux()) return false;
        if (proton == null) throw new SetupStopped("Choose an installed Proton version before continuing setup.");
        SteamLocator.SaveProtonSelection(install, proton.ScriptPath);
        await RunLinuxSetup(install, proton.ScriptPath, reportStep);
        return true;
    }

    void InitializeMacSetup(InstallLayout install)
    {
        InstallCard.IsVisible = true;
        string? recoveryError = null;
        try { SdkShimRecovery.Recover(install); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { recoveryError = error.Message; }
        var problem = SupportedBuild.Current.FirstCompletenessProblem(install.Game);
        var complete = problem == null;
        InstallText.Text = complete
            ? $"{Privacy.Scrub(install.Root)}  ·  HELLDIVERS 2 build {SupportedBuild.Current.BuildId}. Setup and repair are available."
            : $"{Privacy.Scrub(install.Root)}  ·  Complete setup with Obelisk's Voile runtime.";
        UninstallButton.IsVisible = true;
        UninstallConfirmButton.Content = "Uninstall this installation";
        DesktopShortcutBox.IsVisible = StartMenuShortcutBox.IsVisible = ImportBox.IsVisible = false;
        SetupIntro.Text = "Setup checks Obelisk's Voile runtime, finds the supported game files (Obelisk's library, Steam or a download), " +
            "confirms Steam ownership through Obelisk's Steam host, copies the game if needed and checks Voile's offline policy.";
        if (!complete) EnterSetupFor(install, problem!, recoveryError);
    }

    // The runtime card: no picker on a Mac, only whether Voile is there and which one.
    void ShowMacRuntime()
    {
        var voile = MacPlatform.VoileRoot();
        ProtonChoiceCard.IsVisible = true;
        ProtonCombo.IsVisible = false;
        ProtonChoiceHint.Text = voile == null
            ? MacPlatform.UnsupportedReason + " Install Obelisk in /Applications, open it once so its Voile runtime downloads and sign in to Steam, then reopen setup."
            : "Games run on Obelisk's Voile runtime: " + Privacy.Scrub(voile) + ". Obelisk's folders are only read.";
        SetupStartButton.IsEnabled = voile != null;
    }

    ProcessStartInfo MacWrapperStart(InstallLayout install, string wrapper, string program, params string[] arguments)
    {
        var start = new ProcessStartInfo("bash") { WorkingDirectory = install.Root, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(wrapper);
        start.ArgumentList.Add(program);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment[MacPlatform.InstallEnvVar] = install.Root;
        start.Environment[MacPlatform.PrefixEnvVar] = WinePath.PrefixFromInstallRoot(install.Root);
        start.Environment[MacPlatform.VoileEnvVar] = MacPlatform.VoileRoot() ?? "";
        start.Environment[MacPlatform.NetPolicyEnvVar] = "offline";
        start.Environment["HELLFORGE_WRAPPER_LOG"] = "1";
        return start;
    }

    async Task RunMacSetup(InstallLayout install, Action<SetupStep> reportStep)
    {
        void SetStep(SetupStep current) => reportStep(current);
        var (steamRoot, wrapper, probe) = await CheckMacSetupFiles(install);
        var build = SupportedBuild.Current;
        var game = await FindLinuxGame(install, steamRoot, build);
        if (game.Download is { } download)
        {
            SetStep(SetupStep.Copy);
            var copied = await SteamDownloadStep(install, download);
            game = game with { ExistingGame = true, Download = null, Downloaded = copied,
                SteamApi = Path.Combine(install.Game, "bin", "steam_api64.dll") };
        }

        SetStep(SetupStep.Ownership);
        await CheckMacOwnership(install, wrapper, probe, game);
        // The pinned mod tools are Zig for macOS, which the Mods page fetches on demand.
        SetRow(SetupStep.Ownership, true, "Steam confirmed ownership through Obelisk's Steam host.");

        setupCancel = new();
        SetStep(SetupStep.Copy);
        await CopyLinuxGame(install, game);

        SetStep(SetupStep.NetworkBlock);
        await CheckMacNetworkBlock(install, wrapper);

        SetRow(SetupStep.Import, true, "Skipped on macOS.");
        SetRow(SetupStep.Shortcuts, true, "Skipped on macOS: open HellForge.app, or the launcher in the installation's app folder.");
        await SyncBundledMods(install);
        ReadyToPlay(install);
    }

    // Checks Voile, the setup files and the engine package. Steam's own folder is optional here: the game's Steam client is
    // Obelisk's, and the folder only matters when the Steam app downloaded or holds the build.
    async Task<(string SteamRoot, string Wrapper, string Probe)> CheckMacSetupFiles(InstallLayout install)
    {
        SetRow(SetupStep.Find, null, "Checking Obelisk's Voile runtime and the engine package...", running: true);
        if (MacPlatform.VoileRoot() == null) throw new SetupStopped(MacPlatform.UnsupportedReason + " Install Obelisk, open it once so its Voile runtime downloads, then try again.");
        var steamRoot = SteamLocator.SteamRoot(install) ?? MacPlatform.SteamRoot;
        var wrapper = Path.Combine(install.Root, MacPlatform.WrapperRelativePath);
        var package = Path.Combine(install.App, "engine-package.zip");
        if (!File.Exists(wrapper) || !File.Exists(package))
            throw new SetupStopped("The macOS setup files are missing. Update HellForge so app/macos and app/engine-package.zip are installed.");
        await Task.Run(() => EnginePackageInstaller.Install(install));
        var probe = Path.Combine(install.App, "steamprobe", "HellForge.SteamProbe.exe");
        if (!File.Exists(probe)) throw new SetupStopped("The Steam ownership probe is missing (" + probe + "): update HellForge.");
        return (steamRoot, wrapper, probe);
    }

    async Task CheckMacOwnership(InstallLayout install, string wrapper, string probe, LinuxSetupSource game)
    {
        SetRow(SetupStep.Ownership, null, "Confirming Steam ownership through Voile...", running: true);
        var evidence = Path.Combine(install.Logs, "setup-ownership.json");
        var privateAccount = Path.Combine(install.Temp, "ownership", Guid.NewGuid().ToString("N") + ".account.json");
        var wrapperLog = Path.Combine(install.Logs, "wrapper-macos.log");
        var checkStarted = DateTime.UtcNow;
        if (File.Exists(evidence)) File.Delete(evidence);
        var steamApi = game.SteamApi ?? throw new InvalidDataException("The supported build's Steam API library was not found.");
        var request = new SteamOwnershipCheck.MacProbeRequest(wrapper, install.Root, WinePath.PrefixFromInstallRoot(install.Root), probe,
            steamApi, Path.Combine(install.Temp, "ownership"), evidence, SteamOwnershipCheck.LinuxProbeTimeout, privateAccount);
        var (exit, errorMessage) = await Task.Run(() => RunMacProbe(request));
        if (exit == 0 && SteamOwnershipCheck.Problem(evidence, checkStarted) is { } problem) (exit, errorMessage) = (1, problem + ".");
        if (exit == 0) return;
        var wrapperProblem = errorMessage.Length > 0 ? null : SteamOwnershipCheck.ReadMacWrapperProblem(wrapperLog, checkStarted);
        throw new SetupStopped("The ownership check did not pass: " + (errorMessage.Length > 0 ? errorMessage : $"exit code {exit}.") +
            (wrapperProblem is null ? "" : $" The wrapper log says: \"{wrapperProblem}\".") +
            " Make sure Obelisk is installed and signed in to a Steam account that owns HELLDIVERS 2.");
    }

    static (int Exit, string Error) RunMacProbe(SteamOwnershipCheck.MacProbeRequest request)
    {
        try { return (SteamOwnershipCheck.RunProbeThroughMacWrapper(request), ""); }
        catch (InvalidDataException error) { return (1, error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return (1, error.Message.EndsWith('.') ? error.Message : error.Message + ".");
        }
    }

    // The policy can only be proved from inside the engine, so setup runs the session runner's installer for it there and
    // looks for the marker it leaves. A marker already in place is enough here; every session proves the policy again.
    async Task CheckMacNetworkBlock(InstallLayout install, string wrapper)
    {
        SetRow(SetupStep.NetworkBlock, null, "Checking Voile's offline policy...", running: true);
        if (MacNetworkBlock.MarkerInPlace(install.Root)) { SetRow(SetupStep.NetworkBlock, true, "The offline policy marker is already in place."); return; }
        var start = MacWrapperStart(install, wrapper, paths.Session, "network-block", "install", WinePath.ToWinePath(install.Root, WinePath.PrefixFromInstallRoot(install.Root)));
        using var process = Process.Start(start) ?? throw new SetupStopped("The offline policy check did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw new SetupStopped("The offline policy check took too long.");
        }
        if (process.ExitCode != 0 || !MacNetworkBlock.MarkerInPlace(install.Root))
            throw new SetupStopped($"The offline policy was not proved (exit code {process.ExitCode}): " +
                (SteamOwnershipCheck.ReadMacWrapperProblem(Path.Combine(install.Logs, "wrapper-macos.log"), DateTime.UtcNow.AddMinutes(-4)) ??
                    "see logs/wrapper-macos.log") + ". Update Obelisk, then try again.");
        SetRow(SetupStep.NetworkBlock, true, "Voile's offline policy refused every outside connection; sessions run under it.");
    }

    // Removes the installation once this launcher has exited. The Wine prefix around it, Obelisk and the Steam library are
    // left as they are.
    void UninstallMac(InstallLayout install)
    {
        try { UninstallSafety(install.Root); }
        catch (InvalidDataException refused) { UninstallText.Text = Privacy.Scrub(refused.Message); return; }
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() };
        foreach (var argument in new[] { "-c", "while kill -0 \"$1\" 2>/dev/null; do sleep 1; done; rm -rf \"$2\"", "sh",
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), install.Root })
            start.ArgumentList.Add(argument);
        try { _ = Process.Start(start); }
        catch (Win32Exception error) { UninstallText.Text = Privacy.Scrub(error.Message); return; }
        UninstallButton.IsEnabled = false;
        Close();
    }
}
