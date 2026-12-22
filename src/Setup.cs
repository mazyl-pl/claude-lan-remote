// LanRemoteSetup - single-file installer for LanAgent. LanAgent.exe and config.json (with the token) are embedded.
// Runs elevated (manifest), installs to Program Files, adds firewall rules, a logon task and a Start menu shortcut.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LanRemote
{
    public static class SetupProgram
    {
        public const string TaskName = "LanRemote Agent";
        public static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LanRemote");
        public static readonly string AgentExe = Path.Combine(InstallDir, "LanAgent.exe");
        public static readonly string StartMenuLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "LanRemote Agent.lnk");
        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LanRemoteAgent";

        [STAThread]
        public static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool uninstall = args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase));
            Application.Run(new SetupForm(uninstall));
            return 0;
        }

        // ------------------------------------------------------------------ helpers
        public static string Run(string exe, string args, Action<string> log)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 && log != null) log("  (" + Path.GetFileName(exe) + " kod " + p.ExitCode + ") " + o.Trim());
                return o;
            }
        }

        public static string PowerShell(string script, Action<string> log)
        {
            return Run("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
                       Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), log);
        }

        static byte[] Resource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) throw new Exception("Brak zasobu " + name + " w instalatorze.");
                var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        public static string LoggedOnUser()
        {
            string u = PowerShell("(Get-CimInstance Win32_ComputerSystem).UserName", null).Trim();
            if (string.IsNullOrEmpty(u) || u.Contains("\n")) u = Environment.UserDomainName + "\\" + Environment.UserName;
            return u;
        }

        public static bool PublicNetwork()
        {
            return PowerShell("(Get-NetConnectionProfile | Where-Object NetworkCategory -eq 'Public' | Measure-Object).Count", null).Trim() != "0";
        }

        static void StopAgent(Action<string> log)
        {
            Run("schtasks.exe", "/end /tn \"" + TaskName + "\"", null);
            foreach (var p in Process.GetProcessesByName("LanAgent"))
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            Thread.Sleep(300);
        }

        static void RemoveFirewall()
        {
            Run("netsh.exe", "advfirewall firewall delete rule name=\"LanRemote Agent TCP\"", null);
            Run("netsh.exe", "advfirewall firewall delete rule name=\"LanRemote Agent UDP\"", null);
        }

        static string Xml(string s) { return System.Security.SecurityElement.Escape(s); }

        // ------------------------------------------------------------------ install
        public static void Install(string displayName, string user, bool makePrivate, Action<string> log)
        {
            log("Zatrzymuję poprzednią wersję (jeśli jest)...");
            StopAgent(log);

            log("Kopiuję pliki do " + InstallDir);
            Directory.CreateDirectory(InstallDir);
            File.WriteAllBytes(AgentExe, Resource("LanAgent.exe"));
            var cfg = Proto.Json().DeserializeObject(Proto.Utf8.GetString(Resource("config.json"))) as System.Collections.Generic.Dictionary<string, object>;
            cfg["name"] = displayName ?? "";
            string cfgPath = Path.Combine(InstallDir, "config.json");
            if (File.Exists(cfgPath)) File.SetAttributes(cfgPath, FileAttributes.Normal);
            File.WriteAllText(cfgPath, Proto.Json().Serialize(cfg), Proto.Utf8);
            Run("icacls.exe", "\"" + cfgPath + "\" /inheritance:r /grant *S-1-5-32-544:F /grant *S-1-5-18:F /grant *S-1-5-32-545:R", log);
            string self = Assembly.GetExecutingAssembly().Location;
            string setupCopy = Path.Combine(InstallDir, "LanRemoteSetup.exe");
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(setupCopy), StringComparison.OrdinalIgnoreCase))
                File.Copy(self, setupCopy, true);

            log("Dodaję reguły zapory (sieci prywatne i domenowe)...");
            RemoveFirewall();
            Run("netsh.exe", "advfirewall firewall add rule name=\"LanRemote Agent TCP\" dir=in action=allow program=\"" + AgentExe +
                "\" protocol=TCP localport=" + Proto.TcpPort + " profile=private,domain", log);
            Run("netsh.exe", "advfirewall firewall add rule name=\"LanRemote Agent UDP\" dir=in action=allow program=\"" + AgentExe +
                "\" protocol=UDP localport=" + Proto.UdpPort + " profile=private,domain", log);

            if (makePrivate)
            {
                log("Ustawiam sieć jako Prywatną...");
                PowerShell("Get-NetConnectionProfile | Where-Object NetworkCategory -eq 'Public' | Set-NetConnectionProfile -NetworkCategory Private", log);
            }

            log("Tworzę autostart przy logowaniu użytkownika " + user + "...");
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
                "  <RegistrationInfo><Description>LanRemote Agent - zdalne sterowanie przez Claude Code w sieci lokalnej</Description></RegistrationInfo>\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + Xml(user) + "</UserId></LogonTrigger></Triggers>\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + Xml(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n" +
                "  <Settings>\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n" +
                "    <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>\n" +
                "    <Priority>7</Priority>\n" +
                "  </Settings>\n" +
                "  <Actions Context=\"Author\"><Exec><Command>\"" + Xml(AgentExe) + "\"</Command><WorkingDirectory>" + Xml(InstallDir) + "</WorkingDirectory></Exec></Actions>\n" +
                "</Task>\n";
            string tmp = Path.Combine(Path.GetTempPath(), "lanremote-task.xml");
            File.WriteAllText(tmp, xml, Encoding.Unicode);
            Run("schtasks.exe", "/create /tn \"" + TaskName + "\" /xml \"" + tmp + "\" /f", log);
            try { File.Delete(tmp); } catch { }

            log("Dodaję skrót w menu Start i wpis w Aplikacjach...");
            CreateShortcut(StartMenuLnk, AgentExe, "LanRemote Agent - status i log");
            using (var k = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "LanRemote Agent");
                k.SetValue("DisplayVersion", Proto.Version);
                k.SetValue("Publisher", "LanRemote");
                k.SetValue("DisplayIcon", AgentExe);
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("UninstallString", "\"" + setupCopy + "\" /uninstall");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            log("Uruchamiam agenta...");
            Run("schtasks.exe", "/run /tn \"" + TaskName + "\"", log);
            for (int i = 0; i < 20 && Process.GetProcessesByName("LanAgent").Length == 0; i++) Thread.Sleep(250);
        }

        public static void Uninstall(Action<string> log)
        {
            log("Zatrzymuję agenta...");
            StopAgent(log);
            log("Usuwam autostart, zaporę, skrót i wpis w Aplikacjach...");
            Run("schtasks.exe", "/delete /tn \"" + TaskName + "\" /f", null);
            RemoveFirewall();
            try { if (File.Exists(StartMenuLnk)) File.Delete(StartMenuLnk); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false); } catch { }
            log("Usuwam pliki z " + InstallDir + "...");
            string self = Assembly.GetExecutingAssembly().Location;
            bool runningFromInstallDir = self.StartsWith(InstallDir, StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(InstallDir))
            {
                foreach (var f in Directory.GetFiles(InstallDir))
                {
                    if (runningFromInstallDir && string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } catch (Exception ex) { log("  " + ex.Message); }
                }
                if (runningFromInstallDir)
                    // the installer cannot delete itself while running - remove the folder a moment after exit
                    Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 >nul & rd /s /q \"" + InstallDir + "\"")
                    { CreateNoWindow = true, UseShellExecute = false });
                else
                    try { Directory.Delete(InstallDir, true); } catch { }
            }
        }

        static void CreateShortcut(string lnk, string target, string desc)
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                var t = sc.GetType();
                t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
                t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(target) });
                t.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { desc });
                t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            }
            catch { }
        }
    }

    public class SetupForm : Form
    {
        readonly TextBox nameBox, log;
        readonly Label userLabel, stateLabel;
        readonly CheckBox privateBox;
        readonly Button installBtn, uninstallBtn, closeBtn;
        string user;

        public SetupForm(bool uninstallMode)
        {
            Text = "LanRemote Agent " + Proto.Version + " - instalator";
            Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            Size = new Size(640, 520);
            MinimumSize = new Size(560, 440);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9.5f);

            var title = new Label { Text = "LanRemote Agent", Font = new Font("Segoe UI", 15f, FontStyle.Bold), AutoSize = true, Location = new Point(16, 12) };
            var sub = new Label
            {
                Text = "Pozwala Claude Code z innego komputera w tej sieci sterować tym komputerem:\nuruchamiać polecenia, robić zrzuty ekranu, klikać i przesyłać pliki.",
                AutoSize = true, Location = new Point(18, 48), ForeColor = Color.DimGray
            };
            var nameLbl = new Label { Text = "Nazwa komputera w sieci:", AutoSize = true, Location = new Point(18, 100) };
            nameBox = new TextBox { Text = Environment.MachineName, Location = new Point(190, 97), Width = 250 };
            userLabel = new Label { Text = "Autostart dla użytkownika: (sprawdzam...)", AutoSize = true, Location = new Point(18, 130) };
            privateBox = new CheckBox { Text = "Ustaw sieć jako Prywatną (wymagane, żeby inne komputery widziały agenta)", AutoSize = true, Location = new Point(18, 156), Visible = false };
            stateLabel = new Label { AutoSize = true, Location = new Point(18, 184), Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };

            log = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9f),
                Location = new Point(18, 210), Size = new Size(588, 210), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(10, 6, 10, 6) };
            closeBtn = new Button { Text = "Zamknij", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
            closeBtn.Click += (s, e) => Close();
            installBtn = new Button { Text = "Zainstaluj", AutoSize = true, Padding = new Padding(8, 2, 8, 2), Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
            installBtn.Click += (s, e) => DoInstall();
            uninstallBtn = new Button { Text = "Odinstaluj", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
            uninstallBtn.Click += (s, e) => DoUninstall();
            buttons.Controls.Add(closeBtn);
            buttons.Controls.Add(installBtn);
            buttons.Controls.Add(uninstallBtn);

            Controls.AddRange(new Control[] { title, sub, nameLbl, nameBox, userLabel, privateBox, stateLabel, log, buttons });
            AcceptButton = installBtn;

            UpdateState();
            Shown += (s, e) =>
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    string u = SetupProgram.LoggedOnUser();
                    bool pub = SetupProgram.PublicNetwork();
                    BeginInvoke(new Action(() =>
                    {
                        user = u;
                        userLabel.Text = "Autostart dla użytkownika: " + u;
                        privateBox.Visible = pub;
                        privateBox.Checked = pub;
                        if (pub) Log("UWAGA: sieć jest ustawiona jako Publiczna - zapora zablokuje agenta.");
                        if (uninstallMode) DoUninstall();
                    }));
                });
            };
            // preserve a custom name from an existing install
            try
            {
                string cfg = Path.Combine(SetupProgram.InstallDir, "config.json");
                if (File.Exists(cfg))
                {
                    var d = Proto.Json().DeserializeObject(File.ReadAllText(cfg)) as System.Collections.Generic.Dictionary<string, object>;
                    string n = Proto.Str(d, "name", "");
                    if (n.Length > 0) nameBox.Text = n;
                }
            }
            catch { }
        }

        void UpdateState()
        {
            bool installed = File.Exists(SetupProgram.AgentExe);
            bool running = Process.GetProcessesByName("LanAgent").Length > 0;
            stateLabel.Text = !installed ? "Stan: nie zainstalowany" : running ? "Stan: zainstalowany i działa ✔" : "Stan: zainstalowany, nie działa";
            stateLabel.ForeColor = installed && running ? Color.FromArgb(46, 160, 67) : installed ? Color.FromArgb(219, 137, 20) : Color.DimGray;
            installBtn.Text = installed ? "Zainstaluj ponownie" : "Zainstaluj";
            uninstallBtn.Enabled = installed;
        }

        void Log(string s)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(Log), s); return; }
            log.AppendText(s + "\r\n");
        }

        void Busy(bool busy)
        {
            installBtn.Enabled = !busy; uninstallBtn.Enabled = !busy && File.Exists(SetupProgram.AgentExe);
            closeBtn.Enabled = !busy; nameBox.Enabled = !busy;
            UseWaitCursor = busy;
        }

        void DoInstall()
        {
            string name = nameBox.Text.Trim();
            bool priv = privateBox.Visible && privateBox.Checked;
            string u = user ?? SetupProgram.LoggedOnUser();
            Busy(true);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err = null;
                try { SetupProgram.Install(name, u, priv, Log); }
                catch (Exception ex) { err = ex.Message; }
                BeginInvoke(new Action(() =>
                {
                    Busy(false);
                    UpdateState();
                    if (err != null) { Log("BŁĄD: " + err); MessageBox.Show(this, err, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
                    bool ok = Process.GetProcessesByName("LanAgent").Length > 0;
                    Log(ok ? "GOTOWE. Agent działa - ikona jest w zasobniku obok zegara." : "Zainstalowano, ale agent nie wystartował. Sprawdź %LOCALAPPDATA%\\LanRemote\\agent.log");
                    if (ok) MessageBox.Show(this, "Zainstalowano. Agent działa (zielona ikona obok zegara).\nKomputer pojawi się w LanRemote Panel na komputerze sterującym.",
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }));
            });
        }

        void DoUninstall()
        {
            if (MessageBox.Show(this, "Odinstalować LanRemote Agent z tego komputera?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Busy(true);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err = null;
                try { SetupProgram.Uninstall(Log); }
                catch (Exception ex) { err = ex.Message; }
                BeginInvoke(new Action(() =>
                {
                    Busy(false);
                    UpdateState();
                    Log(err == null ? "Odinstalowano." : "BŁĄD: " + err);
                }));
            });
        }
    }
}
