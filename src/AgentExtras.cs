// LanAgent 1.1 commands: system status, processes, clipboard, messages/questions to the user, power actions.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LanRemote
{
    public static partial class Agent
    {
        // set by AgentTray: runs code on the UI (STA) thread and shows tray balloons
        public static Control UiInvoker;
        public static Action<string, string> Balloon;

        public static readonly List<string> Macs = PhysicalMacs();

        static List<string> PhysicalMacs()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType != NetworkInterfaceType.Ethernet && ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 &&
                        ni.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet) continue;
                    string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
                    if (new[] { "virtual", "hyper-v", "vmware", "virtualbox", "tap-", "wan miniport", "bluetooth", "loopback", "vpn", "tailscale", "zerotier" }
                        .Any(d.Contains)) continue;
                    var b = ni.GetPhysicalAddress().GetAddressBytes();
                    if (b.Length != 6 || b.All(x => x == 0)) continue;
                    list.Add(string.Join("-", b.Select(x => x.ToString("X2"))));
                }
            }
            catch { }
            return list.Distinct().ToList();
        }

        static Dictionary<string, object> DispatchExtra(string cmd, Dictionary<string, object> r)
        {
            switch (cmd)
            {
                case "sysinfo": return SysInfo();
                case "processes": return Processes(r);
                case "kill": return Kill(r);
                case "clipboard_get": return ClipboardGet();
                case "clipboard_set": return ClipboardSet(r);
                case "message": return Message(r);
                case "power": return Power(r);
                default: return Err("nieznane polecenie: " + cmd);
            }
        }

        static T OnUi<T>(Func<T> f)
        {
            var inv = UiInvoker;
            if (inv != null && inv.IsHandleCreated) return (T)inv.Invoke(f);
            T result = default(T);
            Exception error = null;
            var t = new Thread(() => { try { result = f(); } catch (Exception ex) { error = ex; } });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (error != null) throw error;
            return result;
        }

        // ------------------------------------------------------------------ system status
        static Dictionary<string, object> SysInfo()
        {
            var d = Ok();
            // CPU: sample system times twice
            long idle1, kern1, user1, idle2, kern2, user2;
            X.GetSystemTimes(out idle1, out kern1, out user1);
            Thread.Sleep(400);
            X.GetSystemTimes(out idle2, out kern2, out user2);
            long total = (kern2 - kern1) + (user2 - user1);
            d["cpu_pct"] = total > 0 ? Math.Round(100.0 * (total - (idle2 - idle1)) / total, 1) : 0.0;

            var mem = new X.MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(X.MEMORYSTATUSEX));
            if (X.GlobalMemoryStatusEx(ref mem))
            {
                d["ram_total_gb"] = Math.Round(mem.ullTotalPhys / 1073741824.0, 1);
                d["ram_used_gb"] = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0, 1);
                d["ram_pct"] = (int)mem.dwMemoryLoad;
            }

            var disks = new List<object>();
            foreach (var di in DriveInfo.GetDrives())
            {
                try
                {
                    if (di.DriveType != DriveType.Fixed || !di.IsReady) continue;
                    var x = new Dictionary<string, object>();
                    x["drive"] = di.Name.TrimEnd('\\');
                    x["label"] = di.VolumeLabel;
                    x["total_gb"] = Math.Round(di.TotalSize / 1073741824.0, 1);
                    x["free_gb"] = Math.Round(di.AvailableFreeSpace / 1073741824.0, 1);
                    disks.Add(x);
                }
                catch { }
            }
            d["disks"] = disks;

            var ps = SystemInformation.PowerStatus;
            if (ps.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery && ps.BatteryChargeStatus != BatteryChargeStatus.Unknown)
            {
                d["battery_pct"] = (int)Math.Round(ps.BatteryLifePercent * 100);
                d["on_ac_power"] = ps.PowerLineStatus == PowerLineStatus.Online;
            }

            var lii = new X.LASTINPUTINFO();
            lii.cbSize = (uint)Marshal.SizeOf(typeof(X.LASTINPUTINFO));
            if (X.GetLastInputInfo(ref lii)) d["user_idle_sec"] = (int)(unchecked((uint)Environment.TickCount - lii.dwTime) / 1000);
            d["uptime_min"] = (long)(X.GetTickCount64() / 60000);
            d["locked"] = Native.IsWorkstationLocked();

            IntPtr fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                var sb = new StringBuilder(512);
                Native.GetWindowText(fg, sb, sb.Capacity);
                uint pid;
                Native.GetWindowThreadProcessId(fg, out pid);
                d["active_window"] = sb.ToString();
                try { d["active_process"] = Process.GetProcessById((int)pid).ProcessName; } catch { }
            }
            d["user"] = Environment.UserName;
            return d;
        }

        // ------------------------------------------------------------------ processes
        static Dictionary<string, object> Processes(Dictionary<string, object> r)
        {
            string filter = Proto.Str(r, "filter", "").ToLowerInvariant();
            int top = Math.Max(1, Math.Min(500, Proto.Int(r, "top", 30)));
            string sort = Proto.Str(r, "sort", "cpu");

            var first = new Dictionary<int, TimeSpan>();
            foreach (var p in Process.GetProcesses()) { try { first[p.Id] = p.TotalProcessorTime; } catch { } }
            var sw = Stopwatch.StartNew();
            Thread.Sleep(500);
            double elapsedMs = sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount;

            var rows = new List<Dictionary<string, object>>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (filter.Length > 0 && !p.ProcessName.ToLowerInvariant().Contains(filter)) continue;
                    var x = new Dictionary<string, object>();
                    x["pid"] = p.Id;
                    x["name"] = p.ProcessName;
                    x["mem_mb"] = (int)(p.WorkingSet64 / 1048576);
                    double cpu = 0;
                    TimeSpan t0;
                    try { if (first.TryGetValue(p.Id, out t0)) cpu = (p.TotalProcessorTime - t0).TotalMilliseconds / elapsedMs * 100; } catch { }
                    x["cpu_pct"] = Math.Round(cpu, 1);
                    string title = "";
                    try { title = p.MainWindowTitle; } catch { }
                    if (title.Length > 0) x["window"] = title;
                    rows.Add(x);
                }
                catch { }
            }
            var ordered = sort == "memory" ? rows.OrderByDescending(x => (int)x["mem_mb"]) :
                          sort == "name" ? rows.OrderBy(x => (string)x["name"]) :
                          rows.OrderByDescending(x => (double)x["cpu_pct"]).ThenByDescending(x => (int)x["mem_mb"]);
            var d = Ok();
            d["count"] = rows.Count;
            d["processes"] = ordered.Take(top).Cast<object>().ToList();
            return d;
        }

        static Dictionary<string, object> Kill(Dictionary<string, object> r)
        {
            int pid = Proto.Int(r, "pid", 0);
            string name = Proto.Str(r, "name", "");
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            var targets = pid > 0 ? new[] { Process.GetProcessById(pid) } : Process.GetProcessesByName(name);
            if (targets.Length == 0) return Err("Nie znaleziono procesu.");
            int self = Process.GetCurrentProcess().Id;
            var killed = new List<object>();
            foreach (var p in targets)
            {
                if (p.Id == self || p.ProcessName.Equals("LanAgent", StringComparison.OrdinalIgnoreCase)) continue;
                var k = Process.Start(new ProcessStartInfo("taskkill.exe", "/T /F /PID " + p.Id) { CreateNoWindow = true, UseShellExecute = false });
                k.WaitForExit(10000);
                killed.Add(p.ProcessName + " (" + p.Id + ")");
            }
            if (killed.Count == 0) return Err("Nie mozna zamknac samego agenta LanRemote.");
            Log("Zamknieto procesy: " + string.Join(", ", killed));
            var d = Ok();
            d["killed"] = killed;
            return d;
        }

        // ------------------------------------------------------------------ clipboard
        static Dictionary<string, object> ClipboardGet()
        {
            return OnUi(() =>
            {
                var d = Ok();
                if (Clipboard.ContainsText()) { d["kind"] = "text"; d["text"] = Clipboard.GetText(); }
                else if (Clipboard.ContainsImage())
                {
                    using (var img = Clipboard.GetImage())
                    using (var ms = new MemoryStream())
                    {
                        img.Save(ms, ImageFormat.Png);
                        d["kind"] = "image"; d["mime"] = "image/png"; d["data"] = Convert.ToBase64String(ms.ToArray());
                        d["width"] = img.Width; d["height"] = img.Height;
                    }
                }
                else if (Clipboard.ContainsFileDropList()) { d["kind"] = "files"; d["files"] = Clipboard.GetFileDropList().Cast<string>().ToList(); }
                else d["kind"] = "empty";
                return d;
            });
        }

        static Dictionary<string, object> ClipboardSet(Dictionary<string, object> r)
        {
            string text = Proto.Str(r, "text", "");
            return OnUi(() =>
            {
                if (text.Length == 0) Clipboard.Clear(); else Clipboard.SetText(text);
                return Ok();
            });
        }

        // ------------------------------------------------------------------ message / question to the person at this PC
        static Dictionary<string, object> Message(Dictionary<string, object> r)
        {
            string text = Proto.Str(r, "text", "");
            string title = Proto.Str(r, "title", "Wiadomość od Claude Code");
            int timeout = Math.Max(5, Math.Min(3600, Proto.Int(r, "timeout_sec", 120)));
            bool input = Proto.Bool(r, "input", false);
            var buttons = new List<string>();
            object bo;
            if (r.TryGetValue("buttons", out bo) && bo is System.Collections.IEnumerable && !(bo is string))
                foreach (var b in (System.Collections.IEnumerable)bo) if (b != null && b.ToString().Length > 0) buttons.Add(b.ToString());
            Log("Wiadomosc do uzytkownika: " + text.Replace("\n", " "));

            if (buttons.Count == 0 && !input)
            {
                var bal = Balloon;
                if (bal != null) bal(title, text);
                var ok = Ok();
                ok["shown"] = "notification";
                return ok;
            }
            if (buttons.Count == 0) buttons.Add("OK");
            if (Native.IsWorkstationLocked()) return Err("Komputer jest zablokowany - nikt nie zobaczy pytania.");

            var done = new ManualResetEvent(false);
            string answer = null, typed = null;
            Form form = null;
            var inv = UiInvoker;
            if (inv == null) return Err("Interfejs agenta niedostepny.");
            inv.BeginInvoke(new Action(() =>
            {
                form = new AskForm(title, text, buttons, input, timeout, (btn, txt) => { answer = btn; typed = txt; done.Set(); });
                form.Show();
                form.Activate();
            }));
            bool answered = done.WaitOne(timeout * 1000 + 2000);
            if (!answered) try { inv.BeginInvoke(new Action(() => { if (form != null && !form.IsDisposed) form.Close(); })); } catch { }
            var d = Ok();
            d["answered"] = answered && answer != null;
            d["answer"] = answer;
            if (input) d["text"] = typed;
            Log("Odpowiedz uzytkownika: " + (answer ?? "(brak - minal czas)") + (typed != null ? " / " + typed : ""));
            return d;
        }

        // ------------------------------------------------------------------ power
        static Dictionary<string, object> Power(Dictionary<string, object> r)
        {
            string action = Proto.Str(r, "action", "").ToLowerInvariant();
            int delay = Math.Max(0, Math.Min(3600, Proto.Int(r, "delay_sec", 30)));
            string note = "Claude Code (LanRemote): " + action;
            Log("Zasilanie: " + action + (action == "restart" || action == "shutdown" ? " za " + delay + " s" : ""));
            switch (action)
            {
                case "lock":
                    X.LockWorkStation();
                    break;
                case "sleep":
                    Later(() => Application.SetSuspendState(PowerState.Suspend, false, false));
                    break;
                case "logoff":
                    Later(() => Run("shutdown.exe", "/l"));
                    break;
                case "restart":
                    Run("shutdown.exe", "/r /t " + delay + " /c \"" + note + "\"");
                    break;
                case "shutdown":
                    Run("shutdown.exe", "/s /t " + delay + " /c \"" + note + "\"");
                    break;
                case "cancel":
                    Run("shutdown.exe", "/a");
                    break;
                default:
                    return Err("Nieznana akcja. Dostepne: lock, sleep, logoff, restart, shutdown, cancel.");
            }
            var d = Ok();
            d["action"] = action;
            if (action == "restart" || action == "shutdown") d["delay_sec"] = delay;
            return d;
        }

        static void Later(Action a)
        {
            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(1500); try { a(); } catch (Exception ex) { Log("Blad: " + ex.Message); } });
        }

        static void Run(string exe, string args)
        {
            var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false });
            p.WaitForExit(10000);
        }

        static class X
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct MEMORYSTATUSEX
            {
                public uint dwLength, dwMemoryLoad;
                public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct LASTINPUTINFO { public uint cbSize, dwTime; }

            [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
            [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
            [DllImport("kernel32.dll")] public static extern ulong GetTickCount64();
            [DllImport("user32.dll")] public static extern bool GetLastInputInfo(ref LASTINPUTINFO lii);
            [DllImport("user32.dll")] public static extern bool LockWorkStation();
        }
    }

    // Topmost question window shown to the person at the controlled PC.
    public class AskForm : Form
    {
        readonly Action<string, string> onAnswer;
        readonly TextBox input;
        readonly Label countdown;
        readonly System.Windows.Forms.Timer timer;
        int left;
        bool answered;

        public AskForm(string title, string text, List<string> buttons, bool withInput, int timeoutSec, Action<string, string> onAnswer)
        {
            this.onAnswer = onAnswer;
            left = timeoutSec;
            Text = title;
            TopMost = true;
            ShowInTaskbar = true;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 10f);
            Icon = Ui.MakeIcon(Ui.Green, true, 32);
            Width = 520;

            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16), AutoSize = true };
            panel.Controls.Add(new Label { Text = "Claude Code (zdalnie) pyta:", AutoSize = true, ForeColor = Color.DimGray });
            panel.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(470, 0), Font = new Font("Segoe UI", 11f), Margin = new Padding(0, 6, 0, 10) });
            if (withInput)
            {
                input = new TextBox { Width = 470 };
                panel.Controls.Add(input);
            }
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(480, 0), Margin = new Padding(0, 10, 0, 0) };
            foreach (var b in buttons)
            {
                var btn = new Button { Text = b, AutoSize = true, Padding = new Padding(10, 3, 10, 3) };
                string val = b;
                btn.Click += (s, e) => Answer(val);
                row.Controls.Add(btn);
            }
            panel.Controls.Add(row);
            countdown = new Label { AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(0, 8, 0, 0) };
            panel.Controls.Add(countdown);
            Controls.Add(panel);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (s, e) => { left--; UpdateCountdown(); if (left <= 0) Close(); };
            timer.Start();
            UpdateCountdown();
            System.Media.SystemSounds.Asterisk.Play();
        }

        void UpdateCountdown() { countdown.Text = "Okno zamknie się za " + left + " s"; }

        void Answer(string val)
        {
            if (answered) return;
            answered = true;
            onAnswer(val, input != null ? input.Text : null);
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            if (!answered) { answered = true; onAnswer(null, null); }
            base.OnFormClosed(e);
        }
    }
}
