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
        private readonly TextBox path = new TextBox { Dock = DockStyle.Fill };
        private readonly TextBox output = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill };
        private readonly Label status = new Label { AutoSize = true, Margin = new Padding(3, 6, 3, 6) };
        private readonly Button install = new Button { Text = "Install recorder", AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
        private readonly Button pack = new Button { Text = "Make the file to send (zip)", AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
        private readonly Button uninstall = new Button { Text = "Uninstall", AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
        private readonly Button openFolder = new Button { Text = "Show recordings folder", AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
        private readonly CheckBox everything = new CheckBox { Text = "Include games I already sent", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };

        public MainForm()
        {
            Text = "OpenHS Recorder";
            Font = new Font("Segoe UI", 9.5f);
            AutoScaleMode = AutoScaleMode.Dpi; // laid out by size, not by pixel position: nothing is cut off at any display scaling
            ClientSize = new Size(720, 460);
            MinimumSize = new Size(620, 400);
            StartPosition = FormStartPosition.CenterScreen;

            var intro = new Label
            {
                Text = "Records your Hearthstone games (cards, effects, animations) so the OpenHS project can rebuild them.\r\n" +
                       "1. Install the recorder.   2. Play normally.   3. Press \"Make the file to send\" and send the zip it puts on your Desktop.\r\n" +
                       "The zip has every game you played since the last one, with all BattleTags removed.",
                AutoSize = true, MaximumSize = new Size(690, 0), Margin = new Padding(3, 3, 3, 9),
            };
            var browse = new Button { Text = "Browse...", AutoSize = true, Padding = new Padding(6, 0, 6, 0) };
            var pathRow = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Fill, AutoSize = true };
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathRow.Controls.Add(new Label { Text = "Hearthstone folder:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) }, 0, 0);
            pathRow.Controls.Add(path, 1, 0);
            pathRow.Controls.Add(browse, 2, 0);
            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            buttons.Controls.AddRange(new Control[] { install, pack, openFolder, uninstall });

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(9) };
            foreach (Control c in new Control[] { intro, pathRow, status, buttons, everything })
            {
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(c);
            }
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(output);
            Controls.Add(layout);

            browse.Click += (s, e) =>
            {
                string picked = FolderPicker.Pick(this, "Choose the Hearthstone folder (the one with Hearthstone.exe)", Directory.Exists(path.Text) ? path.Text : null);
                if (picked != null) path.Text = picked;
            };
            path.TextChanged += (s, e) => RefreshState();
            install.Click += async (s, e) => await Run(Install);
            uninstall.Click += async (s, e) => await Run(() => Installer.Uninstall(path.Text, Log));
            pack.Click += async (s, e) => await Run(Pack);
            openFolder.Click += (s, e) =>
            {
                string dir = Packer.RecordingsDir(path.Text);
                if (Directory.Exists(dir)) Process.Start("explorer.exe", "\"" + dir + "\"");
                else MessageBox.Show(this, "No recordings yet. Install the recorder, then play a game: the recordings folder appears when the game starts.",
                    "OpenHS Recorder", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            path.Text = Installer.FindGame() ?? "";
            Log(path.Text.Length > 0 ? $"Found Hearthstone in {path.Text}" : "Hearthstone wasn't found automatically: press Browse and pick its folder.");
            RefreshState();
        }

        private void RefreshState()
        {
            bool game = Installer.IsGameFolder(path.Text);
            bool installed = game && Installer.IsInstalled(path.Text);
            status.Text = !game ? "Not a Hearthstone folder (pick the one with Hearthstone.exe)." : installed ? "Recorder installed. Play some games, then make the file to send." : "Recorder not installed yet.";
            status.ForeColor = !game ? Color.Firebrick : installed ? Color.DarkGreen : Color.DarkGoldenrod;
            install.Enabled = game;
            install.Text = installed ? "Reinstall / update" : "Install recorder";
            pack.Enabled = installed;
            uninstall.Enabled = installed;
            openFolder.Enabled = game;
        }

        private void Install()
        {
            var warning =
                "Before you install:\r\n\r\n" +
                "• This adds a game mod (BepInEx + the OpenHS recorder) to your Hearthstone.\r\n" +
                "• This is a plugin logger. Technically it's against Blizzard's terms of service, but it isn't invasive\r\n" +
                "  and doesn't change the game: it only logs the game, like HSReplay. The ban risk is rather small.\r\n" +
                "  If you don't mind the risk, use it on your main account; if you'd rather not, use a second account.\r\n" +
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
