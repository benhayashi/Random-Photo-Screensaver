using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;

namespace RPS_Launcher
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            const string appName = "Random Photo Screensaver";
            string[] regPaths =
            {
                @"HKEY_LOCAL_MACHINE\Software\RandomPhotoScreensaver",
                @"HKEY_CURRENT_USER\Software\RandomPhotoScreensaver",
                @"HKEY_LOCAL_MACHINE\Software\abScreensavers.com\" + appName,
                @"HKEY_CURRENT_USER\Software\abScreensavers.com\" + appName
            };

            string installDir = regPaths
                .Select(p => Registry.GetValue(p, "installFolder", null) as string)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && Directory.Exists(v));

            if (installDir == null)
            {
                MessageBox.Show(
                    $"Could not locate {appName} installation folder in the registry.",
                    $"{appName} Not Found",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 3;
            }

            var targetExe = Directory.GetFiles(installDir, "RPS*.exe")
                .Where(f => !Path.GetFileName(f).StartsWith("RPSLauncher", StringComparison.OrdinalIgnoreCase))
                .Select(fn => new FileInfo(fn))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();

            if (targetExe == null)
            {
                MessageBox.Show(
                    $"No {appName} executable found in:\n{installDir}",
                    $"{appName} Not Found",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 2;
            }

            var psi = new ProcessStartInfo
            {
                FileName = targetExe.FullName,
                UseShellExecute = false
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using Process proc = Process.Start(psi);
            proc?.WaitForExit();
            return proc?.ExitCode ?? 0;
        }
    }
}
