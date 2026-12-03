namespace HellForge.Launcher;

// The game's Steam client on macOS (MacSteamHost): started once, before the first PLAY.
public partial class MainWindow
{
    // True when PLAY waits for Steam first; StartSteamThenPlay presses it again once Steam is ready.
    bool DeferUntilMacSteam(string? modSync)
    {
        if (!OperatingSystem.IsMacOS() || HellForge.Core.MacSteamHost.SharedReady) return false;
        StartSteamThenPlay(modSync);
        return true;
    }

    // Obelisk's Steam host can take minutes to confirm the game, so it starts before PLAY, away from the UI thread.
    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    async void StartSteamThenPlay(string? modSync)
    {
        SetStatus("Starting Steam for the game (this can take up to three minutes)...", Phase.Busy);
        try
        {
            await Task.Run(() => HellForge.Core.MacSteamHost.EnsureShared(message =>
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Append(message, LauncherLine))));
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or ArgumentException)
        {
            SetStatus("Steam did not start for the game.", Phase.Failed, failure: error.Message);
            return;
        }
        Start(modSync);
    }
}
