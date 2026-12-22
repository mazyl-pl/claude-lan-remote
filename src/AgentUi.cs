// Tray icon and status window of LanAgent.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace LanRemote
{
    public class AgentTray : ApplicationContext
    {
        readonly NotifyIcon tray;
        readonly ToolStripMenuItem pauseItem;
        readonly Icon iconIdle, iconActive, iconPaused;
        readonly Timer timer;
        readonly Control invoker;
        AgentForm form;
        Icon current;

        public AgentTray()
        {
            invoker = new Control();
            invoker.CreateControl();
            iconIdle = Ui.MakeIcon(Ui.Green, false, 32);
            iconActive = Ui.MakeIcon(Ui.Green, true, 32);
            iconPaused = Ui.MakeIcon(Ui.Orange, false, 32);

            var menu = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Pokaż okno", null, (s, e) => ShowForm());
            open.Font = new Font(open.Font, FontStyle.Bold);
            menu.Items.Add(open);
            pauseItem = new ToolStripMenuItem("Wstrzymaj sterowanie", null, (s, e) => TogglePause());
            menu.Items.Add(pauseItem);
            menu.Items.Add(new ToolStripMenuItem("Otwórz folder logów", null, (s, e) => OpenLogFolder()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("Zakończ agenta", null, (s, e) => ExitAgent()));

            tray = new NotifyIcon { Icon = iconIdle, Visible = true, ContextMenuStrip = menu, Text = "LanRemote Agent" };
            tray.DoubleClick += (s, e) => ShowForm();
            Agent.UiInvoker = invoker;
            Agent.Balloon = (t, m) => { try { invoker.BeginInvoke(new Action(() => tray.ShowBalloonTip(10000, t, m, ToolTipIcon.Info))); } catch { } };
            tray.BalloonTipClicked += (s, e) => ShowForm();
            current = iconIdle;

            Agent.ControllerChanged += (ci, first) =>
            {
                if (!first) return;
                invoker.BeginInvoke(new Action(() =>
                    tray.ShowBalloonTip(5000, "LanRemote: nowe połączenie",
                        "Komputer " + ci.Ip + " steruje tym komputerem. Kliknij, aby zobaczyć szczegóły.", ToolTipIcon.Info)));
            };

            Agent.ExitRequested += () => invoker.BeginInvoke(new Action(() =>
            {
                tray.Visible = false;
                Application.ExitThread();
            }));

            timer = new Timer { Interval = 1000 };
            timer.Tick += (s, e) => UpdateIcon();
            timer.Start();

            var waiter = new System.Threading.Thread(() =>
            {
                while (true)
                {
                    Agent.ShowSignal.WaitOne();
                    try { invoker.BeginInvoke(new Action(ShowForm)); } catch { }
                }
            });
            waiter.IsBackground = true;
            waiter.Start();
            if (Environment.GetCommandLineArgs().Contains("--show")) invoker.BeginInvoke(new Action(ShowForm));
        }

        bool ActiveNow()
        {
            lock (Agent.Controllers) return Agent.Controllers.Values.Any(c => (DateTime.Now - c.Last).TotalSeconds < 5);
        }

        void UpdateIcon()
        {
            bool active = ActiveNow();
            var want = Agent.Paused ? iconPaused : active ? iconActive : iconIdle;
            if (!ReferenceEquals(want, current)) { tray.Icon = want; current = want; }
            string state = Agent.Paused ? "wstrzymany" : active ? "sterowany teraz" : "aktywny";
            int n;
            lock (Agent.Controllers) n = Agent.Controllers.Count;
            string text = "LanRemote Agent - " + state + " (" + n + " kontroler" + (n == 1 ? "" : "y") + ")";
            tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
            pauseItem.Checked = Agent.Paused;
        }

        public void TogglePause()
        {
            Agent.Paused = !Agent.Paused;
            Agent.Log(Agent.Paused ? "Sterowanie WSTRZYMANE przez uzytkownika" : "Sterowanie WZNOWIONE przez uzytkownika");
            UpdateIcon();
            if (form != null && !form.IsDisposed) form.RefreshInfo();
        }

        public static void OpenLogFolder()
        {
            try { Process.Start("explorer.exe", "/select,\"" + Agent.logPath + "\""); } catch { }
        }

        void ShowForm()
        {
            if (form == null || form.IsDisposed) form = new AgentForm(this, iconIdle);
            form.Show();
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Activate();
        }

        void ExitAgent()
        {
            var r = MessageBox.Show("Zakończyć LanRemote Agent?\nClaude Code nie będzie mógł sterować tym komputerem do następnego logowania.",
                "LanRemote Agent", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;
            Agent.Log("Agent zakonczony przez uzytkownika");
            tray.Visible = false;
            Environment.Exit(0);
        }
    }

    public class AgentForm : Form
    {
        readonly AgentTray owner;
        readonly Label info;
        readonly Label status;
        readonly Button pauseBtn;
        readonly ListView controllers;
        readonly TextBox log;
        readonly Timer timer;

        public AgentForm(AgentTray owner, Icon icon)
        {
            this.owner = owner;
            Text = "LanRemote Agent - " + Agent.displayName;
            Icon = icon;
            Size = new Size(1000, 640);
            MinimumSize = new Size(700, 420);
            StartPosition = FormStartPosition.CenterScreen;
            Font = Ui.Body;

            // --- top: info + buttons
            var top = new Panel { Dock = DockStyle.Top, Height = 78, Padding = new Padding(10, 8, 10, 4) };
            status = new Label { AutoSize = true, Font = new Font("Segoe UI", 12f, FontStyle.Bold), Location = new Point(10, 8) };
            info = new Label { AutoSize = true, Location = new Point(12, 36) };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
            pauseBtn = Ui.Btn("Wstrzymaj", (s, e) => owner.TogglePause());
            buttons.Controls.Add(pauseBtn);
            buttons.Controls.Add(Ui.Btn("Folder logów", (s, e) => AgentTray.OpenLogFolder()));
            buttons.Controls.Add(Ui.Btn("Wyczyść log", (s, e) => log.Clear()));
            top.Controls.Add(status);
            top.Controls.Add(info);
            top.Controls.Add(buttons);

            // --- middle: controllers, bottom: log
            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 170, SplitterWidth = 6 };
            controllers = Ui.DetailsList("Kontroler", 180, "IP", 120, "Pierwsze połączenie", 140, "Ostatnia aktywność", 120,
                                         "Polecenia", 75, "Ostatnie polecenie", 330);
            split.Panel1.Controls.Add(controllers);
            split.Panel1.Controls.Add(Ui.Header("Komputery, które łączyły się z tym agentem"));
            log = Ui.LogBox();
            split.Panel2.Controls.Add(log);
            split.Panel2.Controls.Add(Ui.Header("Log (na żywo)"));

            Controls.Add(split);
            Controls.Add(top);

            string[] lines;
            lock (Agent.RecentLog) lines = Agent.RecentLog.ToArray();
            Ui.AppendLog(log, string.Join("\n", lines) + (lines.Length > 0 ? "\n" : ""));

            Agent.LogAdded += OnLog;
            Agent.ControllerChanged += OnController;
            timer = new Timer { Interval = 1000 };
            timer.Tick += (s, e) => { RefreshInfo(); RefreshControllers(); };
            timer.Start();
            RefreshInfo();
            RefreshControllers();
        }

        void OnLog(string line)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action(() => Ui.AppendLog(log, line + "\n"))); } catch { }
        }

        void OnController(ControllerInfo ci, bool first)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(new Action(RefreshControllers)); } catch { }
        }

        public void RefreshInfo()
        {
            bool admin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            bool active;
            lock (Agent.Controllers) active = Agent.Controllers.Values.Any(c => (DateTime.Now - c.Last).TotalSeconds < 5);
            if (Agent.Paused) { status.Text = "● WSTRZYMANY - polecenia są odrzucane"; status.ForeColor = Ui.Orange; pauseBtn.Text = "Wznów"; }
            else if (active) { status.Text = "● STEROWANY TERAZ"; status.ForeColor = Ui.Red; pauseBtn.Text = "Wstrzymaj"; }
            else { status.Text = "● AKTYWNY - czeka na polecenia"; status.ForeColor = Ui.Green; pauseBtn.Text = "Wstrzymaj"; }
            info.Text = "Nazwa: " + Agent.displayName + "    Host: " + Environment.MachineName +
                        "    Użytkownik: " + Environment.UserName + (admin ? " (administrator)" : "") +
                        "\nIP: " + Ui.LocalIps() + "    Porty: TCP " + Proto.TcpPort + ", UDP " + Proto.UdpPort +
                        "    Wersja: " + Proto.Version + " (build " + Agent.Build + ")";
        }

        void RefreshControllers()
        {
            ControllerInfo[] list;
            lock (Agent.Controllers) list = Agent.Controllers.Values.OrderByDescending(c => c.Last).ToArray();
            controllers.BeginUpdate();
            while (controllers.Items.Count > list.Length) controllers.Items.RemoveAt(controllers.Items.Count - 1);
            for (int i = 0; i < list.Length; i++)
            {
                var c = list[i];
                string[] cells =
                {
                    string.IsNullOrEmpty(c.Name) ? "?" : c.Name, c.Ip, c.First.ToString("yyyy-MM-dd HH:mm:ss"),
                    Ui.Ago(c.Last), c.Commands.ToString(), c.LastCommand ?? ""
                };
                ListViewItem item;
                if (i < controllers.Items.Count) item = controllers.Items[i];
                else { item = new ListViewItem(new string[cells.Length]); controllers.Items.Add(item); }
                for (int k = 0; k < cells.Length; k++)
                    if (item.SubItems[k].Text != cells[k]) item.SubItems[k].Text = cells[k];
                item.ForeColor = (DateTime.Now - c.Last).TotalSeconds < 5 ? Ui.Red : SystemColors.WindowText;
            }
            controllers.EndUpdate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            Agent.LogAdded -= OnLog;
            Agent.ControllerChanged -= OnController;
            if (disposing && timer != null) timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
