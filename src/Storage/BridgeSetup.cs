using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace PaperBridge;

internal static class BridgeSetup
{
    private static string Programs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
    private static string Installation => Path.Combine(Programs, "PaperPrint Bridge");
    internal static string InstalledExecutable => Path.Combine(Installation, "PaperBridge.exe");

    internal static void UpgradeInstalled()
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!File.Exists(InstalledExecutable) || string.Equals(source, Installation, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the replacement installer to upgrade an existing installation.");
        InstallPayload(source, StationStartup.Registration is not null);
    }

    internal static string? Install()
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (string.Equals(source, Installation, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("To update Bridge, run setup from the freshly extracted release.", "PaperBridge");
            return null;
        }
        var panel = new StackPanel { Margin = new Thickness(24) };
        var window = new Window
        {
            Title = "Install PaperBridge", Width = 540, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize, Content = panel
        };
        panel.Children.Add(new TextBlock
        {
            Text = "Install PaperBridge for this Windows account. Use the same app to print local files and connect to your shop dashboard. Setup adds a Desktop shortcut and keeps your existing settings.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14)
        });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) };
        panel.Children.Add(status);
        var consent = new CheckBox
        {
            Content = "Start Bridge silently when I sign in to Windows",
            IsChecked = StationStartup.Registration is not null
        };
        panel.Children.Add(consent);
        var install = new Button { Content = "Install PaperBridge", IsDefault = true, Margin = new Thickness(0, 16, 0, 0) };
        panel.Children.Add(install);
        install.Click += (_, _) =>
        {
            try
            {
                InstallPayload(source, consent.IsChecked == true);
                window.DialogResult = true;
            }
            catch (Exception error) { status.Text = $"Installation failed. {error.Message}"; }
        };
        return window.ShowDialog() == true ? InstalledExecutable : null;
    }

    private static void InstallPayload(string source, bool autoStart)
    {
        Directory.CreateDirectory(Programs);
        RejectLink(Programs);
        if (Directory.Exists(Installation)) RejectLink(Installation);
        var transaction = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(Programs, $".paperprint-setup-{transaction}");
        var backup = Path.Combine(Programs, $".paperprint-backup-{transaction}");
        var previous = StationStartup.Registration;
        var committed = false;
        var promoted = false;
        try
        {
            CopyPayload(source, staging);
            foreach (var required in new[] { "PaperBridge.exe", "PaperBridge.dll", "coreclr.dll" })
                if (!File.Exists(Path.Combine(staging, required)))
                    throw new InvalidOperationException("Extract the complete Windows release before installing.");
            var previousSigner = Path.Combine(Installation, SignerConfiguration.FileName);
            if (File.Exists(previousSigner))
            {
                RejectLink(previousSigner);
                File.Copy(previousSigner, Path.Combine(staging, SignerConfiguration.FileName));
            }
            if (Directory.Exists(Installation)) Directory.Move(Installation, backup);
            Directory.Move(staging, Installation);
            promoted = true;
            StationStartup.Set(autoStart, InstalledExecutable);
            WriteShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), InstalledExecutable);
            committed = true;
        }
        catch
        {
            if (promoted) Directory.Move(Installation, staging);
            if (Directory.Exists(backup)) Directory.Move(backup, Installation);
            StationStartup.Write(previous);
            throw;
        }
        finally
        {
            Recycle(staging);
            if (committed) Recycle(backup);
        }
    }

    internal static void WriteShortcut(string desktop, string executable)
    {
        if (!Directory.Exists(desktop)) throw new IOException("Windows could not find your Desktop folder.");
        var temporaryLink = Path.Combine(desktop, $".paperprint-{Guid.NewGuid():N}.lnk");
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(temporaryLink);
            shortcut.TargetPath = executable;
            shortcut.WorkingDirectory = Path.GetDirectoryName(executable)!;
            shortcut.Description = "Print documents and connect to PaperPrint";
            shortcut.Save();
            File.Move(temporaryLink, Path.Combine(desktop, "PaperBridge.lnk"), overwrite: true);
        }
        finally { if (File.Exists(temporaryLink)) File.Delete(temporaryLink); }
    }

    private static void CopyPayload(string source, string destination)
    {
        RejectLink(source);
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (name.Equals(SignerConfiguration.FileName, StringComparison.OrdinalIgnoreCase)) continue;
            RejectLink(file);
            File.Copy(file, Path.Combine(destination, name));
        }
        foreach (var folder in Directory.EnumerateDirectories(source))
            CopyPayload(folder, Path.Combine(destination, Path.GetFileName(folder)));
    }

    private static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Setup requires regular files and directories.");
    }

    private static void Recycle(string path)
    {
        if (!Directory.Exists(path)) return;
        RejectLink(path);
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
        }
        catch (IOException) { /* Keep the uniquely named setup folder if Windows cannot recycle it. */ }
        catch (UnauthorizedAccessException) { }
    }
}
