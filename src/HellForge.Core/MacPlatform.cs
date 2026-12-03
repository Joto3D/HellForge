namespace HellForge.Core;

// macOS (Apple silicon) support, experimental: the native launcher runs on macOS, and the Windows parts (session runner,
// local backend, game) run on Obelisk's Linux engine (Voile: voile-lkd + voile-wine + Neptune), started by
// app/macos/hellforge-macos.sh. The network block is LKD's offline policy (FEXDARWIN_NET_POLICY), which refuses every
// outside connection of every guest process with EACCES, so Wine reports WSAEACCES (10013) as the Windows block does.
// The wrapper sets HELLFORGE_MAC=1 for the programs it starts; like HELLFORGE_LINUX_NETNS, that variable is never
// trusted alone: the session runner proves the block by probing (MacNetworkBlock).
//
// Shared contract for every macOS branch. Change it here, not in callers.
public static class MacPlatform
{
    // The launcher, CLI and setup run natively on macOS.
    public static bool IsMacHost => OperatingSystem.IsMacOS();

    // Set by hellforge-macos.sh for every program it starts inside the engine (session runner, backend, probes).
    public const string WrapperEnvVar = "HELLFORGE_MAC";
    public static bool UnderMacWrapper => Environment.GetEnvironmentVariable(WrapperEnvVar) == "1";

    // Marker kind written to network-block/wfp-block.json for the LKD offline policy (the Linux namespace writes
    // "linux-netns").
    public const string NetworkBlockKind = "voile-lkd";

    // The wrapper, relative to the installation root (Linux: app/linux/hellforge-linux.sh).
    public const string WrapperRelativePath = "app/macos/hellforge-macos.sh";

    // Wrapper environment (set by SessionRunner.ConfigureMacStart, read by hellforge-macos.sh):
    //   HELLFORGE_MAC_PREFIX   the Wine prefix root; the prefix itself is <root>/pfx, as with Proton, so
    //                          WinePath.ToWinePath works unchanged and the installation lives in <root>/pfx/drive_c.
    //   HELLFORGE_MAC_INSTALL  the installation root (inside the prefix's drive_c).
    //   HELLFORGE_VOILE        the Voile runtime folder (default: VoileRoot()).
    //   HELLFORGE_NET_POLICY   "offline" (default) or "coop" (UDP to Valve's SDR relays only).
    //   HELLFORGE_RELAY_FILE   with "coop": the relay allow-list, one "a.b.c.d/32 lo-hi" per line.
    //   HELLFORGE_WRAPPER_LOG  "1": the wrapper logs to <install>/logs/wrapper-macos.log.
    // Arguments: <Windows program path, as a host path inside the prefix> [program arguments...]. Exit code: the program's.
    public const string PrefixEnvVar = "HELLFORGE_MAC_PREFIX";
    public const string InstallEnvVar = "HELLFORGE_MAC_INSTALL";
    public const string VoileEnvVar = "HELLFORGE_VOILE";
    public const string NetPolicyEnvVar = "HELLFORGE_NET_POLICY";
    public const string RelayFileEnvVar = "HELLFORGE_RELAY_FILE";

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // HellForge's own data on macOS. The default prefix root is <AppSupport>/prefix (the Wine prefix is prefix/pfx).
    public static string AppSupport => Path.Combine(Home, "Library", "Application Support", "HellForge");
    public static string DefaultPrefixRoot => Path.Combine(AppSupport, "prefix");

    // Obelisk's data: its Voile runtimes and its Steam library.
    public static string ObeliskData => Path.Combine(Home, "Library", "Application Support", "com.zagrios.obelisk");
    public static string ObeliskApp => "/Applications/Obelisk.app";

    // Steam for macOS (only used for locating libraries and steam:// links; the game's Steam client is Obelisk's host).
    public static string SteamRoot => Path.Combine(Home, "Library", "Application Support", "Steam");

    // The Voile runtime to run on: HELLFORGE_VOILE, else Obelisk's Voile/current (a dev overlay), else its newest release.
    public static string? VoileRoot()
    {
        var chosen = Environment.GetEnvironmentVariable(VoileEnvVar);
        if (!string.IsNullOrWhiteSpace(chosen)) return Directory.Exists(chosen) ? chosen : null;
        var library = Path.Combine(ObeliskData, "Voile");
        if (!Directory.Exists(library)) return null;
        var current = Path.Combine(library, "current");
        if (Directory.Exists(current)) return current;
        return Directory.GetDirectories(library, "v*")
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .LastOrDefault();
    }

    public static string UnsupportedReason =>
        "HellForge on macOS needs Obelisk (with its Voile runtime) installed and signed in to Steam.";
}
