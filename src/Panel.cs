// LanPanel - controller-side window: computers on the LAN running LanAgent, live screen preview,
// and the activity log of what Claude Code does through the lan-remote MCP server.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LanRemote
{
    public static class PanelProgram
    {
        [STAThread]
        public static int Main()
        {
            Native2.MakeDpiAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool created;
            using (var m = new Mutex(true, "Local\\LanRemotePanel", out created))
            {
                if (!created) return 0;
                LanClient client;
                try { client = LanClient.FromConfig(Path.Combine(Proto.ExeDir(), "config.json")); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "LanRemote Panel", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
                Application.Run(new PanelForm(client));
            }
            return 0;
        }
    }

    static class Native2
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        public static void MakeDpiAware() { try { SetProcessDPIAware(); } catch { } }
    }

    public class PanelForm : Form
    {
        readonly LanClient client;
        readonly AgentUpdater updater;
        readonly CheckBox autoUpdate;
        readonly LinkLabel versionLink;
        GitHubVersion gh;
        bool checkUpdates = true;
        readonly Dictionary<string, Computer> computers = new Dictionary<string, Computer>(StringComparer.OrdinalIgnoreCase);
        readonly ListView list;
        readonly PictureBox preview;
        readonly Label previewInfo;
        readonly Label statusLabel;
        readonly TextBox activity;
        readonly CheckBox autoPreview;
        readonly System.Windows.Forms.Timer discoverTimer, previewTimer, logTimer;
        readonly string activityPath = ActivityLog.Path;
        long logPos = -1;
        int discovering, previewing, sysBusy;
        // remote control from the preview
        readonly CheckBox controlBox;
        readonly TextBox typeBox, keysBox, cmdBox;
        readonly Label sysLabel;
        readonly System.Windows.Forms.Timer clickTimer, sysTimer;
        double shotX, shotY, shotW, shotH, imgW, imgH;
        string shotIp;
        Point pendingClick;
        MouseButtons pendingButton;

        public PanelForm(LanClient client)
        {
            this.client = client;
            string cfgPath = Path.Combine(Proto.ExeDir(), "config.json");
            var cfg = Proto.LoadConfig(cfgPath);
            updater = new AgentUpdater(client, Proto.Str(cfg, "agent_package", null));
            checkUpdates = Proto.Bool(cfg, "check_updates", true);
            Text = "LanRemote Panel " + Proto.Version;
            Icon = Ui.MakeIcon(Ui.Blue, false, 32);
            Size = new Size(1300, 820);
            MinimumSize = new Size(900, 560);
            StartPosition = FormStartPosition.CenterScreen;
            Font = Ui.Body;

            // ---- toolbar
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 4, 6, 2), WrapContents = true };
            bar.Controls.Add(Ui.Btn("Odśwież listę", (s, e) => DiscoverAsync()));
            bar.Controls.Add(Ui.Btn("Podgląd ekranu", (s, e) => PreviewAsync()));
            bar.Controls.Add(Ui.Btn("Info o komputerze", (s, e) => InfoAsync()));
            autoPreview = new CheckBox { Text = "Podgląd na żywo (co 2 s)", AutoSize = true, Margin = new Padding(12, 8, 3, 3) };
            bar.Controls.Add(autoPreview);
            bar.Controls.Add(Ui.Btn("Aktualizuj agenta", (s, e) => UpdateSelectedAsync()));
            autoUpdate = new CheckBox { Text = "Auto-aktualizacja agentów", AutoSize = true, Checked = true, Margin = new Padding(8, 8, 3, 3) };
            bar.Controls.Add(autoUpdate);
            bar.Controls.Add(Ui.Btn("Folder logów", (s, e) =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", Path.GetDirectoryName(activityPath)); } catch { }
            }));
            statusLabel = new Label { AutoSize = true, Margin = new Padding(16, 9, 3, 3), ForeColor = Color.DimGray };
            versionLink = new LinkLabel { AutoSize = true, Margin = new Padding(16, 9, 3, 3), Text = "v" + Proto.Version };
            versionLink.LinkClicked += (s, e) =>
            {
                if (gh != null && gh.Newer) { try { System.Diagnostics.Process.Start(gh.Url); } catch { } }
                else CheckGitHubAsync(true);
            };
            bar.Controls.Add(versionLink);
            bar.Controls.Add(statusLabel);

            // ---- left: computers
            list = Ui.DetailsList("Komputer", 140, "IP", 105, "Użytkownik", 100, "Status", 95, "Wersja agenta", 150, "Widziany", 80);
            list.SelectedIndexChanged += (s, e) => { preview.Image = null; previewInfo.Text = SelectedText(); sysLabel.Text = ""; if (Selected() != null) { PreviewAsync(); SysAsync(); } };
            var left = new Panel { Dock = DockStyle.Fill };
            left.Controls.Add(list);
            left.Controls.Add(Ui.Header("Komputery w sieci z LanAgent"));

            // ---- right: preview
            preview = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(30, 32, 38) };
            previewInfo = new Label { Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(4, 4, 4, 0), Text = "Wybierz komputer z listy." };
            sysLabel = new Label { Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(4, 2, 4, 0), ForeColor = Color.DimGray };

            // ---- remote control bar
            var ctl = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = true, Padding = new Padding(2) };
            controlBox = new CheckBox { Text = "Sterowanie myszą (klik w podgląd)", AutoSize = true, Margin = new Padding(4, 7, 8, 3) };
            ctl.Controls.Add(controlBox);
            typeBox = new TextBox { Width = 170 };
            ctl.Controls.Add(typeBox);
            ctl.Controls.Add(Ui.Btn("Wpisz tekst", (s, e) => SendType()));
            keysBox = new TextBox { Width = 90, Text = "enter" };
            ctl.Controls.Add(keysBox);
            ctl.Controls.Add(Ui.Btn("Naciśnij", (s, e) => SendKeys()));
            cmdBox = new TextBox { Width = 200 };
            ctl.Controls.Add(cmdBox);
            ctl.Controls.Add(Ui.Btn("Uruchom komendę", (s, e) => RunQuickCommand()));
            ctl.Controls.Add(Ui.Btn("Zablokuj", (s, e) => PowerSelected("lock")));
            ctl.Controls.Add(Ui.Btn("Obudź (WoL)", (s, e) => WakeSelected()));
            typeBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { SendType(); e.SuppressKeyPress = true; } };
            keysBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { SendKeys(); e.SuppressKeyPress = true; } };
            cmdBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { RunQuickCommand(); e.SuppressKeyPress = true; } };

            var right = new Panel { Dock = DockStyle.Fill };
            right.Controls.Add(preview);
            right.Controls.Add(sysLabel);
            right.Controls.Add(previewInfo);
            right.Controls.Add(ctl);
            right.Controls.Add(Ui.Header("Podgląd ekranu"));

            var topSplit = new SplitContainer { Dock = DockStyle.Fill, SplitterWidth = 6 };
            topSplit.Panel1.Controls.Add(left);
            topSplit.Panel2.Controls.Add(right);

            // ---- bottom: Claude activity
            activity = Ui.LogBox();
            var bottom = new Panel { Dock = DockStyle.Fill };
            bottom.Controls.Add(activity);
            bottom.Controls.Add(Ui.Header("Działania Claude Code (MCP lan-remote)"));

            var mainSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 6 };
            mainSplit.Panel1.Controls.Add(topSplit);
            mainSplit.Panel2.Controls.Add(bottom);
            Controls.Add(mainSplit);
            Controls.Add(bar);

            // remembered PCs (also offline ones) so they can be woken up
            foreach (var k in KnownComputers.All()) computers[k.Host] = k;

            clickTimer = new System.Windows.Forms.Timer { Interval = SystemInformation.DoubleClickTime };
            clickTimer.Tick += (s, e) => { clickTimer.Stop(); SendClick(pendingClick, pendingButton, 1); };
            preview.MouseClick += (s, e) =>
            {
                if (!controlBox.Checked) return;
                pendingClick = e.Location; pendingButton = e.Button;
                if (e.Button == MouseButtons.Left) clickTimer.Start(); else SendClick(e.Location, e.Button, 1);
            };
            preview.MouseDoubleClick += (s, e) =>
            {
                if (!controlBox.Checked || e.Button != MouseButtons.Left) return;
                clickTimer.Stop();
                SendClick(e.Location, e.Button, 2);
            };
            preview.MouseWheel += (s, e) =>
            {
                if (!controlBox.Checked) return;
                var p = ToRemote(e.Location);
                if (p == null) return;
                var req = new Dictionary<string, object>();
                req["cmd"] = "scroll"; req["x"] = p.Value.X; req["y"] = p.Value.Y; req["space"] = "screen"; req["amount"] = e.Delta / 120 * 3;
                Act("scroll " + req["amount"], req, true);
            };
            preview.MouseEnter += (s, e) => { if (controlBox.Checked) preview.Focus(); };
            controlBox.CheckedChanged += (s, e) =>
            {
                preview.Cursor = controlBox.Checked ? Cursors.Hand : Cursors.Default;
                if (controlBox.Checked) autoPreview.Checked = true;
            };
            sysTimer = new System.Windows.Forms.Timer { Interval = 10000 };
            sysTimer.Tick += (s, e) => SysAsync();
            sysTimer.Start();

            Shown += (s, e) =>
            {
                mainSplit.SplitterDistance = (int)(mainSplit.Height * 0.62);
                topSplit.SplitterDistance = 650;
                DiscoverAsync();
            };

            discoverTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            discoverTimer.Tick += (s, e) => DiscoverAsync();
            discoverTimer.Start();
            previewTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            previewTimer.Tick += (s, e) => { if (autoPreview.Checked && Visible && WindowState != FormWindowState.Minimized) PreviewAsync(); };
            previewTimer.Start();
            logTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            logTimer.Tick += (s, e) => TailLog();
            logTimer.Start();
            TailLog();

            if (checkUpdates)
            {
                var ghTimer = new System.Windows.Forms.Timer { Interval = 6 * 3600 * 1000 };
                ghTimer.Tick += (s, e) => CheckGitHubAsync(false);
                ghTimer.Start();
                Shown += (s, e) => CheckGitHubAsync(false);
            }
        }

        void CheckGitHubAsync(bool userAsked)
        {
            versionLink.Text = "v" + Proto.Version + " (sprawdzam GitHub...)";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                GitHubVersion r;
                try { r = GitHubVersion.Check(8000); }
                catch (Exception ex) { r = new GitHubVersion { Error = ex.Message, Checked = DateTime.Now }; }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        gh = r;
                        if (r.Newer)
                        {
                            versionLink.Text = "⬆ Nowa wersja " + r.Latest + " na GitHub (masz " + Proto.Version + ")";
                            versionLink.LinkColor = Ui.Orange;
                            ActivityLog.Write("[panel] " + r.Describe());
                        }
                        else if (r.Error != null)
                        {
                            versionLink.Text = "v" + Proto.Version + " – nie udało się pobrać najnowszej dostępnej wersji (kliknij, aby ponowić)";
                            versionLink.LinkColor = Color.Gray;
                        }
                        else
                        {
                            versionLink.Text = "v" + Proto.Version + " ✔ aktualna";
                            versionLink.LinkColor = Ui.Green;
                        }
                        if (userAsked) MessageBox.Show(this, r.Describe(), "Wersja", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }));
                }
                catch { }
            });
        }

        Computer Selected()
        {
            if (list.SelectedItems.Count == 0) return null;
            Computer c;
            return computers.TryGetValue((string)list.SelectedItems[0].Tag, out c) ? c : null;
        }

        string SelectedText()
        {
            var c = Selected();
            return c == null ? "Wybierz komputer z listy." : c.Name + "  (" + c.Ip + ", " + c.User + ")";
        }

        // ------------------------------------------------------------------ discovery
        void DiscoverAsync()
        {
            if (Interlocked.Exchange(ref discovering, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<Computer> found = null;
                string err = null;
                bool auto = false;
                try { Invoke(new Action(() => auto = autoUpdate.Checked)); } catch { }
                try
                {
                    found = client.Discover(1200);
                    if (auto)
                    {
                        bool updated = false;
                        foreach (var c in found)
                            if (c.Paused == false && updater.IsOutdated(c) && updater.Update(c, false) != null) updated = true;
                        if (updated) { Thread.Sleep(3500); found = client.Discover(1200); }
                    }
                }
                catch (Exception ex) { err = ex.Message; }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        Interlocked.Exchange(ref discovering, 0);
                        if (found != null) foreach (var c in found) computers[c.Host] = c;
                        RefreshList();
                        statusLabel.Text = err != null ? "Błąd wykrywania: " + err
                            : "Online: " + computers.Values.Count(IsOnline) + "   (ostatnie skanowanie " + DateTime.Now.ToString("HH:mm:ss") + ")";
                    }));
                }
                catch { Interlocked.Exchange(ref discovering, 0); }
            });
        }

        static bool IsOnline(Computer c) { return (DateTime.Now - c.Seen).TotalSeconds < 15; }

        void RefreshList()
        {
            var sorted = computers.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            string selected = list.SelectedItems.Count > 0 ? (string)list.SelectedItems[0].Tag : null;
            list.BeginUpdate();
            while (list.Items.Count > sorted.Count) list.Items.RemoveAt(list.Items.Count - 1);
            for (int i = 0; i < sorted.Count; i++)
            {
                var c = sorted[i];
                bool online = IsOnline(c);
                string status = !online ? "offline" : !c.Trusted ? "ZŁY TOKEN" : c.Paused ? "wstrzymany" : "online";
                string lb = updater.LocalBuild;
                string ver = string.IsNullOrEmpty(c.Build) ? c.Version + " (stara)" :
                             lb == null ? c.Build : c.Build == lb ? c.Build + " ✔" : c.Build + " → " + lb;
                string[] cells = { c.Name, c.Ip, c.User, status, ver, Ui.Ago(c.Seen) };
                ListViewItem item;
                if (i < list.Items.Count) item = list.Items[i];
                else { item = new ListViewItem(new string[cells.Length]); list.Items.Add(item); }
                item.Tag = c.Host;
                for (int k = 0; k < cells.Length; k++) if (item.SubItems[k].Text != cells[k]) item.SubItems[k].Text = cells[k];
                item.ForeColor = !online ? Color.Gray : !c.Trusted ? Ui.Red : c.Paused ? Ui.Orange : Ui.Green;
                bool sel = c.Host == selected;
                if (item.Selected != sel) item.Selected = sel;
            }
            if (list.SelectedItems.Count == 0 && list.Items.Count > 0) list.Items[0].Selected = true;
            list.EndUpdate();
        }

        void UpdateSelectedAsync()
        {
            var c = Selected();
            if (c == null) return;
            statusLabel.Text = "Aktualizuję " + c.Name + "...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg;
                try { msg = updater.Update(c, true); }
                catch (Exception ex) { msg = ex.Message; }
                try { BeginInvoke(new Action(() => { statusLabel.Text = msg; })); } catch { }
                Thread.Sleep(3500);
                try { BeginInvoke(new Action(DiscoverAsync)); } catch { }
            });
        }

        // ------------------------------------------------------------------ preview / info
        void PreviewAsync()
        {
            var c = Selected();
            if (c == null || !c.Trusted) return;
            if (!IsOnline(c)) { previewInfo.Text = c.Name + " jest offline (ostatnio " + Ui.Ago(c.Seen) + ") - możesz spróbować go obudzić."; return; }
            if (Interlocked.Exchange(ref previewing, 1) == 1) return;
            string ip = c.Ip, name = c.Name;
            double gx = 0, gy = 0, gw = 0, gh = 0, iw = 0, ih = 0;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Image img = null;
                string text;
                try
                {
                    var req = new Dictionary<string, object>();
                    req["cmd"] = "screenshot"; req["max_width"] = 1400; req["quality"] = 70; req["no_track"] = true;
                    var r = client.Request(ip, req, 30);
                    img = Image.FromStream(new MemoryStream(Convert.FromBase64String(Proto.Str(r, "data", ""))));
                    gx = Proto.Dbl(r, "screen_x", 0); gy = Proto.Dbl(r, "screen_y", 0);
                    gw = Proto.Dbl(r, "screen_width", 0); gh = Proto.Dbl(r, "screen_height", 0);
                    iw = img.Width; ih = img.Height;
                    text = name + "  (" + ip + ")   ekran " + Proto.Str(r, "screen_width", "") + "x" + Proto.Str(r, "screen_height", "") +
                           "   " + DateTime.Now.ToString("HH:mm:ss") + (Proto.Bool(r, "locked", false) ? "   [ZABLOKOWANY]" : "");
                }
                catch (Exception ex) { text = name + ": " + ex.Message; }
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        Interlocked.Exchange(ref previewing, 0);
                        var sel = Selected();
                        if (sel == null || sel.Ip != ip) { if (img != null) img.Dispose(); return; }
                        if (img != null)
                        {
                            var old = preview.Image; preview.Image = img; if (old != null) old.Dispose();
                            shotX = gx; shotY = gy; shotW = gw; shotH = gh; imgW = iw; imgH = ih; shotIp = ip;
                        }
                        previewInfo.Text = text;
                    }));
                }
                catch { Interlocked.Exchange(ref previewing, 0); }
            });
        }

        // ------------------------------------------------------------------ remote control
        Point? ToRemote(Point p)
        {
            var c = Selected();
            if (c == null || preview.Image == null || imgW <= 0 || shotIp != c.Ip) return null;
            double ratio = Math.Min(preview.ClientSize.Width / imgW, preview.ClientSize.Height / imgH);
            double offX = (preview.ClientSize.Width - imgW * ratio) / 2, offY = (preview.ClientSize.Height - imgH * ratio) / 2;
            double ix = (p.X - offX) / ratio, iy = (p.Y - offY) / ratio;
            if (ix < 0 || iy < 0 || ix >= imgW || iy >= imgH) return null;
            return new Point((int)Math.Round(shotX + ix * shotW / imgW), (int)Math.Round(shotY + iy * shotH / imgH));
        }

        void SendClick(Point at, MouseButtons button, int count)
        {
            var p = ToRemote(at);
            if (p == null) return;
            var req = new Dictionary<string, object>();
            req["cmd"] = "click"; req["x"] = p.Value.X; req["y"] = p.Value.Y; req["space"] = "screen"; req["count"] = count;
            req["button"] = button == MouseButtons.Right ? "right" : button == MouseButtons.Middle ? "middle" : "left";
            Act("click " + req["button"] + (count == 2 ? " x2" : "") + " @ " + p.Value.X + "," + p.Value.Y, req, true);
        }

        void SendType()
        {
            if (typeBox.Text.Length == 0) return;
            var req = new Dictionary<string, object>();
            req["cmd"] = "type"; req["text"] = typeBox.Text;
            Act("type \"" + typeBox.Text + "\"", req, true);
            typeBox.Clear();
        }

        void SendKeys()
        {
            if (keysBox.Text.Trim().Length == 0) return;
            var req = new Dictionary<string, object>();
            req["cmd"] = "keys"; req["keys"] = keysBox.Text.Trim();
            Act("keys " + keysBox.Text.Trim(), req, true);
        }

        void PowerSelected(string action)
        {
            var req = new Dictionary<string, object>();
            req["cmd"] = "power"; req["action"] = action;
            Act("power " + action, req, true);
        }

        // runs a request for the selected PC in the background, logs it in the activity log, refreshes the preview
        void Act(string desc, Dictionary<string, object> req, bool refresh)
        {
            var c = Selected();
            if (c == null) return;
            if (!IsOnline(c)) { statusLabel.Text = c.Name + " jest offline."; return; }
            string ip = c.Ip, name = c.Name;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err = null;
                try { client.Request(ip, req, 60); }
                catch (Exception ex) { err = ex.Message; }
                ActivityLog.Write("[panel -> " + name + "] " + desc + (err != null ? "  ->  BLAD " + err : ""));
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (err != null) statusLabel.Text = name + ": " + err;
                        if (refresh)
                        {
                            var t = new System.Windows.Forms.Timer { Interval = 400 };
                            t.Tick += (s, e) => { t.Stop(); t.Dispose(); PreviewAsync(); };
                            t.Start();
                        }
                    }));
                }
                catch { }
            });
        }

        void RunQuickCommand()
        {
            var c = Selected();
            string command = cmdBox.Text.Trim();
            if (c == null || command.Length == 0) return;
            string ip = c.Ip, name = c.Name;
            statusLabel.Text = "Uruchamiam na " + name + "...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string output;
                try
                {
                    var req = new Dictionary<string, object>();
                    req["cmd"] = "exec"; req["command"] = command; req["timeout_sec"] = 120;
                    var r = client.Request(ip, req, 150);
                    output = "exit code: " + Proto.Str(r, "exit_code", "?") + "\r\n\r\n" + Proto.Str(r, "stdout", "") +
                             (Proto.Str(r, "stderr", "").Length > 0 ? "\r\n--- stderr ---\r\n" + Proto.Str(r, "stderr", "") : "");
                }
                catch (Exception ex) { output = "Błąd: " + ex.Message; }
                ActivityLog.Write("[panel -> " + name + "] run_command " + command);
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        statusLabel.Text = "";
                        var f = new Form { Text = name + ": " + command, Size = new Size(800, 500), StartPosition = FormStartPosition.CenterParent, Icon = Icon };
                        var box = Ui.LogBox();
                        box.Text = output.Replace("\r\n", "\n").Replace("\n", "\r\n");
                        f.Controls.Add(box);
                        f.Show(this);
                    }));
                }
                catch { }
            });
        }

        void WakeSelected()
        {
            var c = Selected();
            if (c == null) return;
            var known = KnownComputers.Find(c.Host);
            var macs = c.Macs.Count > 0 ? c.Macs : known != null ? known.Macs : new List<string>();
            if (macs.Count == 0) { statusLabel.Text = c.Name + ": brak adresu MAC (agent starszy niż 1.1)."; return; }
            int sent = client.Wake(macs);
            ActivityLog.Write("[panel -> " + c.Name + "] wake-on-lan " + string.Join(",", macs));
            statusLabel.Text = "Wysłano Wake-on-LAN do " + c.Name + " (" + sent + " pakietów). Start trwa zwykle 20-90 s.";
        }

        void SysAsync()
        {
            var c = Selected();
            if (c == null || !IsOnline(c) || !c.Trusted) return;
            if (Interlocked.Exchange(ref sysBusy, 1) == 1) return;
            string ip = c.Ip;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string text;
                try
                {
                    var req = new Dictionary<string, object>();
                    req["cmd"] = "sysinfo";
                    var r = client.Request(ip, req, 15);
                    int idle = Proto.Int(r, "user_idle_sec", -1);
                    text = "CPU " + Proto.Str(r, "cpu_pct", "?") + "%   RAM " + Proto.Str(r, "ram_pct", "?") + "%" +
                           (Proto.Has(r, "battery_pct") ? "   bateria " + Proto.Str(r, "battery_pct", "") + "%" : "") +
                           "   użytkownik: " + (idle < 0 ? "?" : idle < 60 ? "AKTYWNY" : "bezczynny " + idle / 60 + " min") +
                           "   okno: " + Proto.Str(r, "active_window", "-") +
                           (LanClient.LastEncrypted ? "   🔒 szyfrowane" : "   ⚠ nieszyfrowane (stary agent)");
                }
                catch (Exception ex) { text = ex.Message.Contains("nieznane polecenie") ? "Stan systemu: agent starszy niż 1.1 - zaktualizuj." : ""; }
                try { BeginInvoke(new Action(() => { Interlocked.Exchange(ref sysBusy, 0); var s = Selected(); if (s != null && s.Ip == ip) sysLabel.Text = text; })); }
                catch { Interlocked.Exchange(ref sysBusy, 0); }
            });
        }

        void InfoAsync()
        {
            var c = Selected();
            if (c == null) return;
            string ip = c.Ip;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string text;
                try
                {
                    var req = new Dictionary<string, object>();
                    req["cmd"] = "info";
                    var r = client.Request(ip, req, 15);
                    var sb = new StringBuilder();
                    sb.AppendLine("Nazwa: " + Proto.Str(r, "name", ""));
                    sb.AppendLine("Host: " + Proto.Str(r, "host", "") + "   IP: " + ip);
                    sb.AppendLine("Użytkownik: " + Proto.Str(r, "user", "") + (Proto.Bool(r, "elevated", false) ? " (administrator)" : ""));
                    sb.AppendLine("System: " + Proto.Str(r, "os", ""));
                    sb.AppendLine("Czas pracy: " + (Proto.Int(r, "uptime_min", 0) / 60) + " h " + (Proto.Int(r, "uptime_min", 0) % 60) + " min");
                    sb.AppendLine("Zablokowany: " + (Proto.Bool(r, "locked", false) ? "tak" : "nie"));
                    sb.AppendLine("Agent: " + Proto.Str(r, "version", ""));
                    var screens = r["screens"] as System.Collections.IEnumerable;
                    if (screens != null)
                        foreach (Dictionary<string, object> s in screens)
                            sb.AppendLine("Monitor " + Proto.Str(s, "index", "") + ": " + Proto.Str(s, "width", "") + "x" + Proto.Str(s, "height", "") +
                                          " @ " + Proto.Str(s, "x", "") + "," + Proto.Str(s, "y", "") + (Proto.Bool(s, "primary", false) ? " (główny)" : ""));
                    text = sb.ToString();
                }
                catch (Exception ex) { text = "Błąd: " + ex.Message; }
                BeginInvoke(new Action(() => MessageBox.Show(this, text, "Info o komputerze", MessageBoxButtons.OK, MessageBoxIcon.Information)));
            });
        }

        // ------------------------------------------------------------------ activity log tail
        void TailLog()
        {
            try
            {
                if (!File.Exists(activityPath))
                {
                    if (logPos == -1) { Ui.AppendLog(activity, "(brak działań - log pojawi się, gdy Claude Code użyje narzędzi lan-remote)\n"); logPos = 0; }
                    return;
                }
                using (var fs = new FileStream(activityPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (logPos < 0) logPos = Math.Max(0, fs.Length - 64 * 1024);
                    if (fs.Length < logPos) logPos = 0; // rotated
                    if (fs.Length == logPos) return;
                    fs.Seek(logPos, SeekOrigin.Begin);
                    var buf = new byte[fs.Length - logPos];
                    int read = fs.Read(buf, 0, buf.Length);
                    logPos += read;
                    Ui.AppendLog(activity, Proto.Utf8.GetString(buf, 0, read));
                }
            }
            catch { }
        }
    }
}
