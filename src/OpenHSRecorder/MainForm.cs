using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OpenHSRecorder
{
    internal sealed class MainForm : Form
    {
        private readonly TextBox path = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top };
        private readonly TextBox output = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top | AnchorStyles.Bottom };
        private readonly Label status = new Label { AutoSize = false, Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top };
        private readonly Button install = new Button { Text = "Install recorder", Width = 150, Height = 32 };
        private readonly Button pack = new Button { Text = "Pack my recordings to send", Width = 210, Height = 32 };
        private readonly Button uninstall = new Button { Text = "Uninstall", Width = 100, Height = 32 };
        private readonly CheckBox everything = new CheckBox { Text = "Pack everything again (not only new games)", AutoSize = true };

        public MainForm()
        {
            Text = "OpenHS Recorder";
            ClientSize = new Size(640, 430);
            MinimumSize = new Size(560, 380);
            Font = new Font("Segoe UI", 9.5f);
            StartPosition = FormStartPosition.CenterScreen;

            var intro = new Label
            {
                Text = "Records your Hearthstone games (cards, effects, animations) so the OpenHS project can rebuild them.\r\n" +
                       "Play normally after installing, then press \"Pack my recordings\" and send the zip it puts on your Desktop.",
                AutoSize = false, Location = new Point(12, 10), Size = new Size(616, 40), Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top,
            };
            var pathLabel = new Label { Text = "Hearthstone folder:", AutoSize = true, Location = new Point(12, 60) };
            path.Location = new Point(140, 57);
            path.Width = 400;
            var browse = new Button { Text = "Browse...", Location = new Point(548, 55), Width = 80, Anchor = AnchorStyles.Right | AnchorStyles.Top };
            status.Location = new Point(12, 88);
            status.Size = new Size(616, 22);
            install.Location = new Point(12, 116);
            pack.Location = new Point(170, 116);
            uninstall.Location = new Point(388, 116);
            var openFolder = new Button { Text = "Open recordings", Location = new Point(496, 116), Width = 132, Height = 32, Anchor = AnchorStyles.Right | AnchorStyles.Top };
            everything.Location = new Point(12, 156);
            output.Location = new Point(12, 184);
            output.Size = new Size(616, 234);
            Controls.AddRange(new Control[] { intro, pathLabel, path, browse, status, install, pack, uninstall, openFolder, everything, output });

            browse.Click += (s, e) =>
            {
                using var dialog = new FolderBrowserDialog { Description = "Choose the Hearthstone folder (the one with Hearthstone.exe)" };
                if (dialog.ShowDialog(this) == DialogResult.OK) path.Text = dialog.SelectedPath;
            };
            path.TextChanged += (s, e) => RefreshState();
            install.Click += async (s, e) => await Run(Install);
            uninstall.Click += async (s, e) => await Run(() => Installer.Uninstall(path.Text, Log));
            pack.Click += async (s, e) => await Run(Pack);
            openFolder.Click += (s, e) =>
            {
                string dir = Packer.RecordingsDir(path.Text);
                if (Directory.Exists(dir)) Process.Start("explorer.exe", "\"" + dir + "\"");
            };

            path.Text = Installer.FindGame() ?? "";
            Log(path.Text.Length > 0 ? $"Found Hearthstone in {path.Text}" : "Hearthstone wasn't found automatically: press Browse and pick its folder.");
            RefreshState();
        }

        private void RefreshState()
        {
            bool game = Installer.IsGameFolder(path.Text);
            bool installed = game && Installer.IsInstalled(path.Text);
            status.Text = !game ? "Not a Hearthstone folder." : installed ? "Recorder installed. Play some games, then pack them." : "Recorder not installed yet.";
            status.ForeColor = !game ? Color.Firebrick : installed ? Color.DarkGreen : Color.DarkGoldenrod;
            install.Enabled = game;
            install.Text = installed ? "Reinstall / update" : "Install recorder";
            pack.Enabled = installed;
            uninstall.Enabled = installed;
        }

        private void Install()
        {
            var warning =
                "Before you install:\r\n\r\n" +
                "• This adds a game mod (BepInEx + the OpenHS recorder) to your Hearthstone.\r\n" +
                "• Mods are against Blizzard's terms of service. Please do NOT use it on your main account.\r\n" +
                "  Use a second account you don't mind risking.\r\n" +
                "• The recorder only writes files on your PC. Nothing is sent anywhere until you send the zip yourself.\r\n\r\n" +
                "Install it?";
            if ((DialogResult)Invoke(new Func<DialogResult>(() => MessageBox.Show(this, warning, "OpenHS Recorder", MessageBoxButtons.YesNo, MessageBoxIcon.Warning))) != DialogResult.Yes)
            {
                Log("Install cancelled.");
                return;
            }
            Installer.Install(path.Text, Log);
            Log("Start Hearthstone normally. The first launch takes a bit longer while the mod loader starts.");
        }

        private void Pack()
        {
            string zip = Packer.Pack(path.Text, everything.Checked, Log);
            Log("Send this file to the OpenHS project:");
            Log("  " + zip);
            Process.Start("explorer.exe", "/select,\"" + zip + "\"");
        }

        private async Task Run(Action action)
        {
            if (Installer.GameRunning())
            {
                MessageBox.Show(this, "Please close Hearthstone first.", "OpenHS Recorder", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            UseWaitCursor = true;
            Enabled = false;
            try { await Task.Run(action); }
            catch (Exception ex) { Log("Error: " + ex.Message); }
            finally
            {
                Enabled = true;
                UseWaitCursor = false;
                RefreshState();
            }
        }

        private void Log(string line)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(Log), line); return; }
            output.AppendText(line + Environment.NewLine);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
