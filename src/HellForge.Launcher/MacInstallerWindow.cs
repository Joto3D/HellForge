using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HellForge.Core;

namespace HellForge.Launcher;

// First start of a macOS package outside a prefix: makes HellForge's Wine prefix on Voile (Obelisk's runtime), copies the
// package's app folder into it and starts the installed launcher, whose setup wizard does the rest. There is no
// version picker: the engine is the Voile runtime Obelisk keeps.
sealed class MacInstallerWindow : Window
{
    readonly string package;
    readonly TextBox prefixPath;
    readonly TextBlock status;
    readonly Button installButton;
    bool installing;

    public MacInstallerWindow(string package)
    {
        this.package = package;
        Title = "HellForge macOS setup";
        Width = 620;
        Height = 480;
        MinWidth = 440;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.Parse("#11141B"));
        Foreground = Brushes.White;
        prefixPath = new TextBox { Text = MacPlatform.DefaultPrefixRoot, HorizontalAlignment = HorizontalAlignment.Stretch };
        status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#B8C0CE")) };
        installButton = new Button { Content = "Install and start setup", HorizontalAlignment = HorizontalAlignment.Right };
        installButton.Click += async (_, _) => await InstallAndLaunch();
        var browse = new Button { Content = "Choose…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += async (_, _) => await ChoosePrefix();
        var row = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(prefixPath);
        var voile = MacPlatform.VoileRoot();
        status.Text = voile == null ? MacPlatform.UnsupportedReason + " Install Obelisk, open it once so its Voile runtime downloads, then reopen this."
            : "Voile runtime: " + Privacy.Scrub(voile);
        installButton.IsEnabled = voile != null;
        var body = new StackPanel
        {
            Margin = new Thickness(32, 32, 32, 0),
            Spacing = 18,
            Children =
            {
                new TextBlock { Text = "HELLFORGE", FontSize = 13, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#E44B4B")) },
                new TextBlock { Text = "Set up on macOS", FontSize = 30, FontWeight = FontWeight.Bold },
                new TextBlock
                {
                    Text = "HellForge runs the game on Obelisk's Voile runtime, in a Wine prefix of its own. Obelisk must be installed and signed in to Steam; HellForge does not write to Obelisk's folders.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.Parse("#B8C0CE"))
                },
                new TextBlock { Text = "Prefix folder", FontWeight = FontWeight.SemiBold },
                row,
                status
            }
        };
        var buttons = new StackPanel
        {
            Margin = new Thickness(32, 18, 32, 32), Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { installButton }
        };
        var layout = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = layout;
    }

    async Task ChoosePrefix()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a folder for HellForge's Wine prefix", AllowMultiple = false
        });
        if (folders.Count > 0) prefixPath.Text = folders[0].Path.LocalPath;
    }

    async Task InstallAndLaunch()
    {
        if (installing) return;
        installing = true;
        installButton.IsEnabled = false;
        try
        {
            var text = prefixPath.Text?.Trim() ?? "";
            if (text.Length == 0) throw new InvalidDataException("Choose a folder for the HellForge prefix.");
            var prefix = Path.GetFullPath(text);
            if (prefix == Path.GetPathRoot(prefix)) throw new InvalidDataException("Choose a folder for the HellForge prefix.");
            if (MacAppInstaller.PrefixProblem(prefix) is { } unusable) throw new InvalidDataException(unusable);
            if (await Task.Run(() => MacAppInstaller.PackageProblem(package)) is { } packageProblem) throw new InvalidDataException(packageProblem);
            var existing = new InstallLayout(MacAppInstaller.InstallRoot(prefix));
            if (!existing.Exists && !Directory.Exists(Path.Combine(prefix, "pfx", "drive_c")))
            {
                status.Text = "Preparing the Wine prefix on Voile (the first start takes a few minutes)...";
                await MacAppInstaller.CreatePrefix(package, prefix, TimeSpan.FromMinutes(5));
            }
            var install = new InstallLayout(MacAppInstaller.InstallRoot(prefix));
            if (!MacAppInstaller.IsCurrent(install, package))
            {
                status.Text = install.Exists ? "Updating HellForge..." : "Copying HellForge...";
                await Task.Run(() => MacAppInstaller.Install(install, package));
            }
            var launcher = Path.Combine(install.App, "launcher-macos", "HellForge.Launcher");
            status.Text = "Starting the installed launcher...";
            _ = Process.Start(new ProcessStartInfo(launcher) { WorkingDirectory = install.Root, UseShellExecute = false }) ??
                throw new InvalidDataException("The installed launcher did not start.");
            installing = false;
            Close();
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception)
        {
            status.Text = Privacy.Scrub(error.Message);
        }
        finally
        {
            installing = false;
            installButton.IsEnabled = MacPlatform.VoileRoot() != null;
        }
    }
}
