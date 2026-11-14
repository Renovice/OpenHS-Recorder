using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Microsoft.Win32;

namespace OpenHSRecorder
{
    /// <summary>Finds Hearthstone and installs / removes the recorder (BepInEx 5 + Doorstop + HsRecorder).</summary>
    internal static class Installer
    {
        /// <summary>The files this tool puts in the game folder; only these are removed by Uninstall (other mods are left alone).</summary>
        private static readonly string[] OwnRootFiles = { "winhttp.dll", "doorstop_config.ini" };
        private const string PluginFile = @"BepInEx\plugins\HsRecorder.dll";

        public static string FindGame()
        {
            foreach (string path in Candidates())
                if (IsGameFolder(path)) return path;
            return null;
        }

        private static IEnumerable<string> Candidates()
        {
            // Battle.net registers the game here (InstallLocation)
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                string location = null;
                try
                {
                    using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using RegistryKey key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone");
                    location = key?.GetValue("InstallLocation") as string;
                }
                catch { }
                if (!string.IsNullOrEmpty(location)) yield return location;
            }
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Path.Combine(pf86, "Hearthstone");
            yield return Path.Combine(pf, "Hearthstone");
            foreach (DriveInfo d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                yield return Path.Combine(d.RootDirectory.FullName, "Hearthstone");
                yield return Path.Combine(d.RootDirectory.FullName, "Games", "Hearthstone");
                yield return Path.Combine(d.RootDirectory.FullName, "Battle.net", "Hearthstone");
            }
        }

        public static bool IsGameFolder(string path) =>
            !string.IsNullOrEmpty(path) && File.Exists(Path.Combine(path, "Hearthstone.exe")) && Directory.Exists(Path.Combine(path, "Hearthstone_Data"));

        public static bool GameRunning() => Process.GetProcessesByName("Hearthstone").Length > 0;

        public static bool IsInstalled(string game) => File.Exists(Path.Combine(game, PluginFile));

        /// <summary>Copies the embedded payload into the game folder. Existing BepInEx config and other plugins stay as they are.</summary>
        public static int Install(string game, Action<string> log)
        {
            using Stream stream = typeof(Installer).Assembly.GetManifestResourceStream("payload.zip")
                                  ?? throw new InvalidOperationException("the installer has no payload (bad build)");
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            int files = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // a folder
                string target = Path.GetFullPath(Path.Combine(game, entry.FullName.Replace('/', '\\')));
                if (!target.StartsWith(Path.GetFullPath(game), StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                entry.ExtractToFile(target, overwrite: true);
                files++;
            }
            log($"Installed {files} files into {game}");
            return files;
        }

        /// <summary>Removes the recorder plugin. The loader (BepInEx, Doorstop) is removed too unless other plugins still use it.
        /// Recordings are kept.</summary>
        public static void Uninstall(string game, Action<string> log)
        {
            string plugin = Path.Combine(game, PluginFile);
            if (File.Exists(plugin)) File.Delete(plugin);
            log("Removed the recorder plugin.");
            string plugins = Path.Combine(game, "BepInEx", "plugins");
            bool otherMods = Directory.Exists(plugins) && Directory.EnumerateFiles(plugins, "*.dll", SearchOption.AllDirectories).Any();
            if (otherMods)
            {
                log("Other BepInEx plugins are installed, so BepInEx itself was left in place.");
                return;
            }
            foreach (string f in OwnRootFiles)
            {
                string p = Path.Combine(game, f);
                if (File.Exists(p)) File.Delete(p);
            }
            foreach (string d in new[] { "core", "unstripped_corlib", "cache" })
            {
                string p = Path.Combine(game, "BepInEx", d);
                if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
            }
            log("Removed BepInEx and Doorstop. Your recordings are still in BepInEx\\HsRecorder.");
        }
    }
}
