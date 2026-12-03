using System.Net;

namespace HellForge.Core;

// The decisions of the macOS capture that the proxy and the tests share. The proxy compiles this file in, so it uses
// nothing else from HellForge.Core.
public static class MacCaptureGuard
{
    // A normal user cannot bind 127.0.0.1:443 on macOS but can bind 0.0.0.0:443, so the proxy listens on every
    // interface and must turn away anything that did not come from this Mac itself, before any TLS.
    public static bool IsLocalPeer(IPAddress? remote) =>
        remote != null && IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);

    // `ps -axww -o command=` output: whether a HELLDIVERS 2 guest process is in it. The game is a host process of
    // fexdarwin-run whose arguments name helldivers2.exe.
    public static bool ProcessListHasGame(string processList) =>
        processList.Split('\n').Any(line => line.Contains("fexdarwin", StringComparison.Ordinal) &&
            line.Contains("helldivers2.exe", StringComparison.OrdinalIgnoreCase));

    // The launcher that started the proxy is gone once the proxy's parent is no longer the one it started under (a
    // reparented process belongs to launchd, pid 1). A proxy nobody watches would keep port 443 until its timeout.
    public static bool ParentGone(int parentAtStart, int parentNow) => parentNow != parentAtStart || parentNow == 1;
}
