using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

internal static class SetupLauncher
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool verify = args.Length == 2 && args[0] == "--verify";
        bool upgrade = args.Length >= 1 && args.Length <= 2 && args[0] == "--upgrade";
        if (args.Length != 0 && !verify && !upgrade) return 2;
        string directory = Path.Combine(Path.GetTempPath(), "PaperPrint-Setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            string archive = Path.Combine(directory, "payload.zip");
            using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("PaperPrint.Payload"))
            using (var output = new FileStream(archive, FileMode.CreateNew))
                payload.CopyTo(output);
            string app = Path.Combine(directory, "app");
            ZipFile.ExtractToDirectory(archive, app);
            string arguments = verify ? "--self-test \"" + Path.GetFullPath(args[1]) + "\"" :
                upgrade ? "--upgrade-installed" + (args.Length == 2 ? " \"" + Path.GetFullPath(args[1]) + "\"" : "") : "--install";
            using (var process = Process.Start(new ProcessStartInfo(Path.Combine(app, "PaperBridge.exe"), arguments)
            {
                WorkingDirectory = app,
                UseShellExecute = false
            }))
            {
                process.WaitForExit();
                return process.ExitCode;
            }
        }
        catch (Exception error)
        {
            if (!verify && !upgrade) MessageBox.Show(error.Message, "PaperBridge Setup");
            else Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
