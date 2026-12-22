// LanAgent - runs on each controlled PC inside the logged-in user's desktop session.
// Answers UDP discovery broadcasts and serves authenticated JSON-lines requests over TCP:
// run commands, screenshots, mouse/keyboard input, windows, file transfer.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LanRemote
{
    public static partial class Agent
    {
        static string token;
        public static string displayName;
        public static string logPath;
        public static volatile bool Paused;
        public static EventWaitHandle ShowSignal;
        public static string Build = "?";
        public static event Action ExitRequested;
        public static event Action<string> LogAdded;
        public static readonly List<string> RecentLog = new List<string>();
        public static readonly Dictionary<string, ControllerInfo> Controllers = new Dictionary<string, ControllerInfo>();
        public static event Action<ControllerInfo, bool> ControllerChanged; // bool = first time seen
        static readonly object logLock = new object();
        static readonly object inputLock = new object();

        // geometry of the last screenshot, so clicks can be given in image pixels
        static double lastScale = 1.0;
        static int lastOriginX = 0, lastOriginY = 0;
        static bool haveShot = false;

        [STAThread]
        public static int Main(string[] args)
        {
            Native.MakeDpiAware();
            string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote");
            Directory.CreateDirectory(dataDir);
            logPath = Path.Combine(dataDir, "agent.log");

            bool afterUpdate = args.Contains("--after-update");
            var mutex = new Mutex(false, "Local\\LanRemoteAgent");
            bool owned;
            try { owned = mutex.WaitOne(afterUpdate ? 30000 : 0); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned)
            {
                // already running: ask the running instance to show its window
                if (!afterUpdate) try { EventWaitHandle.OpenExisting("Local\\LanRemoteAgentShow").Set(); } catch { }
                return 0;
            }
            string selfExe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            try { Build = Proto.BuildId(File.ReadAllBytes(selfExe)); } catch { }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(5000);
                try { var old = Path.Combine(Path.GetDirectoryName(selfExe), "LanAgent.old.exe"); if (File.Exists(old)) File.Delete(old); } catch { }
            });
            ShowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\LanRemoteAgentShow");

            try
            {
                var cfg = Proto.LoadConfig(Path.Combine(Proto.ExeDir(), "config.json"));
                token = Proto.Str(cfg, "token", null);
                displayName = Proto.Str(cfg, "name", null);
                if (string.IsNullOrEmpty(displayName)) displayName = Environment.MachineName;
            }
            catch (Exception ex) { Log("Blad konfiguracji: " + ex.Message); return 1; }

            Log((afterUpdate ? "Zaktualizowano. " : "") + "Start LanAgent " + Proto.Version + " build " + Build + " jako " + Environment.UserName + " na " + displayName);
            var udp = new Thread(UdpLoop); udp.IsBackground = true; udp.Start();
            var tcp = new Thread(TcpLoop); tcp.IsBackground = true; tcp.Start();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new AgentTray());
            try { mutex.ReleaseMutex(); } catch { }
            Environment.Exit(0);
            return 0;
        }

        static void TcpLoop()
        {
            while (true)
            {
                TcpListener listener = null;
                try
                {
                    listener = new TcpListener(IPAddress.Any, Proto.TcpPort);
                    listener.Start();
                    Native.NoInherit(listener.Server);
                    Log("Nasluch TCP " + Proto.TcpPort);
                    while (true)
                    {
                        var client = listener.AcceptTcpClient();
                        Native.NoInherit(client.Client);
                        var t = new Thread(HandleClient);
                        t.IsBackground = true;
                        t.Start(client);
                    }
                }
                catch (Exception ex)
                {
                    Log("Blad nasluchu TCP: " + ex.Message + " - ponawiam za 2s");
                    try { if (listener != null) listener.Stop(); } catch { }
                    Thread.Sleep(2000);
                }
            }
        }

        public static void Log(string msg)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg;
            try
            {
                lock (RecentLog)
                {
                    RecentLog.Add(line);
                    if (RecentLog.Count > 2000) RecentLog.RemoveRange(0, 500);
                    var fi = new FileInfo(logPath);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024) File.Delete(logPath);
                    File.AppendAllText(logPath, line + Environment.NewLine, Proto.Utf8);
                }
            }
            catch { }
            var h = LogAdded;
            if (h != null) try { h(line); } catch { }
        }

        static void TouchController(string ip, string cmd, bool connected)
        {
            ControllerInfo ci;
            bool first = false;
            lock (Controllers)
            {
                if (!Controllers.TryGetValue(ip, out ci))
                {
                    ci = new ControllerInfo { Ip = ip, First = DateTime.Now };
                    Controllers[ip] = ci;
                    first = true;
                    var ciRef = ci;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { ciRef.Name = Dns.GetHostEntry(ip).HostName; var h2 = ControllerChanged; if (h2 != null) h2(ciRef, false); } catch { }
                    });
                }
                ci.Last = DateTime.Now;
                if (cmd != null) { ci.Commands++; ci.LastCommand = cmd; }
                if (connected) ci.Sessions++;
            }
            var h = ControllerChanged;
            if (h != null) try { h(ci, first); } catch { }
        }

        static string Short(string s, int max)
        {
            if (s == null) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        static string Describe(Dictionary<string, object> r)
        {
            string cmd = Proto.Str(r, "cmd", "");
            switch (cmd)
            {
                case "exec": return "exec [" + Proto.Str(r, "shell", "powershell") + "] " + Short(Proto.Str(r, "command", ""), 120);
                case "click": return "click " + Proto.Str(r, "button", "left") + " @ " + Proto.Str(r, "x", "-") + "," + Proto.Str(r, "y", "-");
                case "move": return "move @ " + Proto.Str(r, "x", "") + "," + Proto.Str(r, "y", "");
                case "drag": return "drag " + Proto.Str(r, "from_x", "") + "," + Proto.Str(r, "from_y", "") + " -> " + Proto.Str(r, "to_x", "") + "," + Proto.Str(r, "to_y", "");
                case "scroll": return "scroll " + Proto.Str(r, "amount", "-3");
                case "type": return "type \"" + Short(Proto.Str(r, "text", ""), 60) + "\"";
                case "keys": return "keys " + Proto.Str(r, "keys", "");
                case "focus": return "focus " + Proto.Str(r, "title", Proto.Str(r, "handle", ""));
                case "read_file": return "read_file " + Proto.Str(r, "path", "");
                case "write_file": return "write_file " + Proto.Str(r, "path", "");
                default: return cmd;
            }
        }

        // ------------------------------------------------------------------ discovery
        static void UdpLoop()
        {
            while (true)
            {
                try
                {
                    using (var udp = new UdpClient())
                    {
                        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        udp.Client.Bind(new IPEndPoint(IPAddress.Any, Proto.UdpPort));
                        Native.NoInherit(udp.Client);
                        Log("Nasluch UDP " + Proto.UdpPort);
                        while (true)
                        {
                            var ep = new IPEndPoint(IPAddress.Any, 0);
                            var data = udp.Receive(ref ep);
                            var msg = Proto.Utf8.GetString(data);
                            if (!msg.StartsWith(Proto.DiscoverMagic + " ")) continue;
                            var nonce = msg.Substring(Proto.DiscoverMagic.Length + 1).Trim();
                            if (nonce.Length < 8 || nonce.Length > 128) continue;
                            var reply = new Dictionary<string, object>();
                            reply["name"] = displayName;
                            reply["host"] = Environment.MachineName;
                            reply["user"] = Environment.UserName;
                            reply["port"] = Proto.TcpPort;
                            reply["version"] = Proto.Version;
                            reply["paused"] = Paused;
                            reply["build"] = Build;
                            reply["macs"] = Macs;
                            reply["proof"] = Proto.Hmac(token, "disc|" + nonce + "|" + Environment.MachineName);
                            var bytes = Proto.Utf8.GetBytes(Proto.Json().Serialize(reply));
                            udp.Send(bytes, bytes.Length, ep);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log("Blad UDP: " + ex.Message + " - ponawiam za 5s");
                    Thread.Sleep(5000);
                }
            }
        }

        // ------------------------------------------------------------------ TCP session
        static void HandleClient(object o)
        {
            var client = (TcpClient)o;
            string peer = "?";
            try
            {
                peer = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                client.NoDelay = true;
                using (client)
                using (var stream = client.GetStream())
                {
                    var reader = new StreamReader(stream, Proto.Utf8);
                    var writer = new StreamWriter(stream, Proto.Utf8);
                    writer.NewLine = "\n";
                    writer.AutoFlush = true;
                    var json = Proto.Json();

                    stream.ReadTimeout = 15000;
                    string nonce = Proto.RandomToken(24);
                    var hello = new Dictionary<string, object>();
                    hello["nonce"] = nonce;
                    hello["name"] = displayName;
                    hello["version"] = Proto.Version;
                    hello["enc"] = 1;
                    writer.WriteLine(json.Serialize(hello));

                    var authMsg = json.DeserializeObject(reader.ReadLine() ?? "") as Dictionary<string, object>;
                    string expected = Proto.Hmac(token, "auth|" + nonce);
                    if (!Proto.SafeEquals(Proto.Str(authMsg, "auth", ""), expected))
                    {
                        Log("Odrzucono polaczenie (zly token) z " + peer);
                        writer.WriteLine(json.Serialize(Err("auth failed")));
                        return;
                    }
                    string cnonce = Proto.Str(authMsg, "cnonce", null);
                    bool enc = cnonce != null && cnonce.Length >= 16 && Proto.Int(authMsg, "enc", 0) == 1;
                    var okMsg = Ok();
                    okMsg["enc"] = enc ? 1 : 0;
                    if (enc) okMsg["proof"] = Proto.Hmac(token, "agent|" + nonce + "|" + cnonce); // agent proves it knows the token too
                    writer.WriteLine(json.Serialize(okMsg));
                    var channel = enc ? new SecureChannel(token, nonce, cnonce, true) : null;
                    stream.ReadTimeout = 600000;
                    TouchController(peer, null, true);

                    while (true)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        if (channel != null) line = channel.Open(line); // throws on tampering -> session closed
                        Dictionary<string, object> resp;
                        try
                        {
                            var req = json.DeserializeObject(line) as Dictionary<string, object>;
                            if (req == null) throw new Exception("niepoprawne zadanie");
                            string desc = Describe(req);
                            TouchController(peer, desc, false);
                            if (Paused)
                            {
                                resp = Err("Agent wstrzymany przez uzytkownika tego komputera.");
                                Log(peer + "  ODRZUCONO (pauza): " + desc);
                            }
                            else
                            {
                                string c0 = Proto.Str(req, "cmd", "");
                                if (c0 != "info" && c0 != "screenshot" && c0 != "windows") Log(peer + "  " + desc);
                                resp = Dispatch(req);
                                if (!Proto.Bool(resp, "ok", false)) Log(peer + "  blad: " + Proto.Str(resp, "error", ""));
                            }
                        }
                        catch (Exception ex) { resp = Err(ex.Message); }
                        string outLine = json.Serialize(resp);
                        writer.WriteLine(channel != null ? channel.Seal(outLine) : outLine);
                    }
                }
            }
            catch (IOException) { }
            catch (Exception ex) { Log("Blad sesji " + peer + ": " + ex.Message); }
        }

        static Dictionary<string, object> Ok()
        {
            var d = new Dictionary<string, object>();
            d["ok"] = true;
            return d;
        }

        static Dictionary<string, object> Err(string msg)
        {
            var d = new Dictionary<string, object>();
            d["ok"] = false;
            d["error"] = msg;
            return d;
        }

        static Dictionary<string, object> Dispatch(Dictionary<string, object> r)
        {
            string cmd = Proto.Str(r, "cmd", "");
            switch (cmd)
            {
                case "info": return Info();
                case "exec": return Exec(r);
                case "screenshot": return Screenshot(r);
                case "click": return Click(r);
                case "move": return Move(r);
                case "drag": return Drag(r);
                case "scroll": return Scroll(r);
                case "type": return TypeText(r);
                case "keys": return PressKeys(r);
                case "windows": return ListWindows();
                case "focus": return Focus(r);
                case "read_file": return ReadFile(r);
                case "write_file": return WriteFile(r);
                case "update": return SelfUpdate(r);
                default: return DispatchExtra(cmd, r);
            }
        }

        // ------------------------------------------------------------------ info
        static Dictionary<string, object> Info()
        {
            var d = Ok();
            d["name"] = displayName;
            d["host"] = Environment.MachineName;
            d["user"] = Environment.UserDomainName + "\\" + Environment.UserName;
            d["os"] = OsName();
            d["is_64bit"] = Environment.Is64BitOperatingSystem;
            d["elevated"] = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            d["version"] = Proto.Version;
            d["build"] = Build;
            d["uptime_min"] = (int)(unchecked((uint)Environment.TickCount) / 60000);
            d["locked"] = Native.IsWorkstationLocked();
            var screens = new List<object>();
            var all = Screen.AllScreens;
            for (int i = 0; i < all.Length; i++)
            {
                var s = new Dictionary<string, object>();
                s["index"] = i;
                s["x"] = all[i].Bounds.X; s["y"] = all[i].Bounds.Y;
                s["width"] = all[i].Bounds.Width; s["height"] = all[i].Bounds.Height;
                s["primary"] = all[i].Primary;
                screens.Add(s);
            }
            d["screens"] = screens;
            return d;
        }

        static string OsName()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    string build = Convert.ToString(k.GetValue("CurrentBuild"));
                    string name = Convert.ToString(k.GetValue("ProductName"));
                    int b;
                    if (int.TryParse(build, out b) && b >= 22000) name = name.Replace("Windows 10", "Windows 11");
                    return name + " " + k.GetValue("DisplayVersion") + " (build " + build + ")";
                }
            }
            catch { return Environment.OSVersion.VersionString; }
        }

        // ------------------------------------------------------------------ exec
        static Dictionary<string, object> Exec(Dictionary<string, object> r)
        {
            string shell = Proto.Str(r, "shell", "powershell").ToLowerInvariant();
            string command = Proto.Str(r, "command", "");
            int timeout = Math.Max(1, Math.Min(3600, Proto.Int(r, "timeout_sec", 120)));
            string cwd = Proto.Str(r, "cwd", null);
            if (command.Length == 0) return Err("pusta komenda");

            var psi = new ProcessStartInfo();
            if (shell == "cmd")
            {
                psi.FileName = "cmd.exe";
                psi.Arguments = "/d /s /c \"chcp 65001>nul & " + command + "\"";
            }
            else
            {
                string script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8;$OutputEncoding=[Text.Encoding]::UTF8;$ProgressPreference='SilentlyContinue';\n" + command;
                psi.FileName = shell == "pwsh" ? "pwsh.exe" : "powershell.exe";
                psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
                                Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            }
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = true;
            psi.StandardOutputEncoding = Proto.Utf8;
            psi.StandardErrorEncoding = Proto.Utf8;
            psi.WorkingDirectory = !string.IsNullOrEmpty(cwd) ? cwd : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            var sw = Stopwatch.StartNew();
            using (var p = Process.Start(psi))
            {
                p.StandardInput.Close();
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                bool exited = p.WaitForExit(timeout * 1000);
                if (!exited) KillTree(p.Id);
                p.WaitForExit(5000);
                System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { outTask, errTask }, 5000);
                var d = Ok();
                d["exit_code"] = exited ? (object)p.ExitCode : null;
                d["timed_out"] = !exited;
                d["stdout"] = Truncate(outTask.IsCompleted ? outTask.Result : "", 150000);
                d["stderr"] = Truncate(errTask.IsCompleted ? errTask.Result : "", 50000);
                d["duration_ms"] = sw.ElapsedMilliseconds;
                return d;
            }
        }

        static void KillTree(int pid)
        {
            try
            {
                var k = Process.Start(new ProcessStartInfo("taskkill.exe", "/T /F /PID " + pid) { CreateNoWindow = true, UseShellExecute = false });
                k.WaitForExit(10000);
            }
            catch { }
        }

        static string Truncate(string s, int max)
        {
            if (s == null) return "";
            if (s.Length <= max) return s;
            return s.Substring(0, max / 2) + "\n...[obcieto " + (s.Length - max) + " znakow]...\n" + s.Substring(s.Length - max / 2);
        }

        // ------------------------------------------------------------------ screenshot
        static Dictionary<string, object> Screenshot(Dictionary<string, object> r)
        {
            int monitor = Proto.Int(r, "monitor", -2); // -2 = primary, -1 = all
            int maxW = Math.Max(200, Proto.Int(r, "max_width", 1600));
            string format = Proto.Str(r, "format", "jpeg").ToLowerInvariant();
            int quality = Math.Max(20, Math.Min(100, Proto.Int(r, "quality", 75)));

            Rectangle bounds;
            var all = Screen.AllScreens;
            if (monitor >= 0 && monitor < all.Length) bounds = all[monitor].Bounds;
            else if (monitor == -1) bounds = SystemInformation.VirtualScreen;
            else bounds = Screen.PrimaryScreen.Bounds;

            // zoom: capture only a region (given in the previous screenshot's pixels, or screen pixels with space=screen)
            bool region = Proto.Dbl(r, "region_w", 0) > 0 && Proto.Dbl(r, "region_h", 0) > 0;
            if (region)
            {
                var p1 = Map(r, "region_x", "region_y");
                double s;
                lock (inputLock) s = Proto.Str(r, "space", "image") == "screen" ? 1.0 : lastScale;
                var want = new Rectangle(p1.X, p1.Y, (int)Math.Round(Proto.Dbl(r, "region_w", 0) / s), (int)Math.Round(Proto.Dbl(r, "region_h", 0) / s));
                bounds = Rectangle.Intersect(want, SystemInformation.VirtualScreen);
                if (bounds.Width < 4 || bounds.Height < 4) return Err("Wybrany fragment jest poza ekranem.");
            }

            using (var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(full))
                {
                    g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                    Native.DrawCursor(g, bounds.X, bounds.Y);
                }
                double scale = bounds.Width > maxW ? (double)maxW / bounds.Width : 1.0;
                if (region) scale = Math.Min((double)maxW / bounds.Width, Math.Max(1.0, Proto.Dbl(r, "zoom", 2.0))); // small regions are enlarged
                int w = (int)Math.Round(bounds.Width * scale), h = (int)Math.Round(bounds.Height * scale);
                Bitmap outBmp = full;
                if (Math.Abs(scale - 1.0) > 0.001)
                {
                    outBmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                    using (var g2 = Graphics.FromImage(outBmp))
                    {
                        g2.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g2.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g2.DrawImage(full, 0, 0, w, h);
                    }
                }
                try
                {
                    byte[] bytes;
                    string mime;
                    using (var ms = new MemoryStream())
                    {
                        if (format == "png") { outBmp.Save(ms, ImageFormat.Png); mime = "image/png"; }
                        else
                        {
                            var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                            var ep = new EncoderParameters(1);
                            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                            outBmp.Save(ms, enc, ep);
                            mime = "image/jpeg";
                        }
                        bytes = ms.ToArray();
                    }
                    if (!Proto.Bool(r, "no_track", false)) // panel previews must not change the coordinate space Claude clicks in
                        lock (inputLock) { lastScale = scale; lastOriginX = bounds.X; lastOriginY = bounds.Y; haveShot = true; }
                    var d = Ok();
                    d["mime"] = mime;
                    d["data"] = Convert.ToBase64String(bytes);
                    d["width"] = w; d["height"] = h;
                    d["screen_x"] = bounds.X; d["screen_y"] = bounds.Y;
                    d["screen_width"] = bounds.Width; d["screen_height"] = bounds.Height;
                    d["scale"] = scale;
                    d["locked"] = Native.IsWorkstationLocked();
                    return d;
                }
                finally { if (!ReferenceEquals(outBmp, full)) outBmp.Dispose(); }
            }
        }

        // map coordinates: "image" = pixels of the last screenshot (default), "screen" = physical desktop pixels
        static Point Map(Dictionary<string, object> r, string kx, string ky)
        {
            double x = Proto.Dbl(r, kx, double.NaN), y = Proto.Dbl(r, ky, double.NaN);
            if (double.IsNaN(x) || double.IsNaN(y)) throw new Exception("brak wspolrzednych " + kx + "/" + ky);
            string space = Proto.Str(r, "space", "image");
            if (space == "screen") return new Point((int)Math.Round(x), (int)Math.Round(y));
            lock (inputLock)
            {
                if (!haveShot)
                {
                    var vs = SystemInformation.VirtualScreen;
                    lastScale = vs.Width > 1600 ? 1600.0 / vs.Width : 1.0;
                    lastOriginX = vs.X; lastOriginY = vs.Y;
                }
                return new Point((int)Math.Round(lastOriginX + x / lastScale), (int)Math.Round(lastOriginY + y / lastScale));
            }
        }

        // ------------------------------------------------------------------ mouse
        static Dictionary<string, object> Click(Dictionary<string, object> r)
        {
            string button = Proto.Str(r, "button", "left").ToLowerInvariant();
            int count = Math.Max(1, Math.Min(3, Proto.Int(r, "count", 1)));
            string mods = Proto.Str(r, "modifiers", "");
            Point p = Point.Empty;
            bool hasPos = Proto.Has(r, "x") && Proto.Has(r, "y");
            if (hasPos) p = Map(r, "x", "y");
            lock (inputLock)
            {
                if (hasPos) { Native.SetCursorPos(p.X, p.Y); Thread.Sleep(40); }
                var modVks = Keys_ParseCombo(mods, true);
                foreach (var vk in modVks) Native.Key(vk, true);
                for (int i = 0; i < count; i++)
                {
                    Native.MouseButton(button, true);
                    Thread.Sleep(20);
                    Native.MouseButton(button, false);
                    if (i + 1 < count) Thread.Sleep(60);
                }
                for (int i = modVks.Count - 1; i >= 0; i--) Native.Key(modVks[i], false);
            }
            var d = Ok();
            var cur = Cursor.Position;
            d["cursor_x"] = cur.X; d["cursor_y"] = cur.Y;
            return d;
        }

        static Dictionary<string, object> Move(Dictionary<string, object> r)
        {
            var p = Map(r, "x", "y");
            lock (inputLock) Native.SetCursorPos(p.X, p.Y);
            return Ok();
        }

        static Dictionary<string, object> Drag(Dictionary<string, object> r)
        {
            var a = Map(r, "from_x", "from_y");
            var b = Map(r, "to_x", "to_y");
            string button = Proto.Str(r, "button", "left").ToLowerInvariant();
            lock (inputLock)
            {
                Native.SetCursorPos(a.X, a.Y); Thread.Sleep(50);
                Native.MouseButton(button, true); Thread.Sleep(80);
                const int steps = 20;
                for (int i = 1; i <= steps; i++)
                {
                    Native.SetCursorPos(a.X + (b.X - a.X) * i / steps, a.Y + (b.Y - a.Y) * i / steps);
                    Native.MouseMoveRelative(0, 0);
                    Thread.Sleep(15);
                }
                Thread.Sleep(60);
                Native.MouseButton(button, false);
            }
            return Ok();
        }

        static Dictionary<string, object> Scroll(Dictionary<string, object> r)
        {
            int amount = Proto.Int(r, "amount", -3); // negative = down
            bool horizontal = Proto.Bool(r, "horizontal", false);
            lock (inputLock)
            {
                if (Proto.Has(r, "x") && Proto.Has(r, "y")) { var p = Map(r, "x", "y"); Native.SetCursorPos(p.X, p.Y); Thread.Sleep(40); }
                Native.Wheel(amount * 120, horizontal);
            }
            return Ok();
        }

        // ------------------------------------------------------------------ keyboard
        static Dictionary<string, object> TypeText(Dictionary<string, object> r)
        {
            string text = Proto.Str(r, "text", "");
            int delay = Math.Max(0, Math.Min(200, Proto.Int(r, "delay_ms", 5)));
            lock (inputLock)
            {
                foreach (char c in text.Replace("\r\n", "\n"))
                {
                    if (c == '\n') { Native.Key(0x0D, true); Native.Key(0x0D, false); }
                    else if (c == '\t') { Native.Key(0x09, true); Native.Key(0x09, false); }
                    else Native.Unicode(c);
                    if (delay > 0) Thread.Sleep(delay);
                }
            }
            return Ok();
        }

        static Dictionary<string, object> PressKeys(Dictionary<string, object> r)
        {
            // "ctrl+shift+esc", or several combos separated by spaces: "ctrl+a ctrl+c"
            string keys = Proto.Str(r, "keys", "");
            int repeat = Math.Max(1, Math.Min(100, Proto.Int(r, "repeat", 1)));
            var combos = keys.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (combos.Length == 0) return Err("brak klawiszy");
            var parsed = combos.Select(c => Keys_ParseCombo(c, false)).ToList();
            lock (inputLock)
            {
                for (int n = 0; n < repeat; n++)
                    foreach (var vks in parsed)
                    {
                        foreach (var vk in vks) { Native.Key(vk, true); Thread.Sleep(10); }
                        for (int i = vks.Count - 1; i >= 0; i--) { Native.Key(vks[i], false); Thread.Sleep(10); }
                        Thread.Sleep(30);
                    }
            }
            return Ok();
        }

        static List<ushort> Keys_ParseCombo(string combo, bool modifiersOnly)
        {
            var list = new List<ushort>();
            foreach (var raw in combo.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string k = raw.Trim().ToLowerInvariant();
                if (k.Length == 0) continue;
                ushort vk = KeyNameToVk(k);
                if (vk == 0) throw new Exception("nieznany klawisz: " + raw);
                list.Add(vk);
            }
            return list;
        }

        static readonly Dictionary<string, ushort> keyNames = new Dictionary<string, ushort>
        {
            {"ctrl",0x11},{"control",0x11},{"alt",0x12},{"shift",0x10},{"win",0x5B},{"windows",0x5B},{"cmd",0x5B},{"super",0x5B},
            {"enter",0x0D},{"return",0x0D},{"esc",0x1B},{"escape",0x1B},{"tab",0x09},{"space",0x20},{"backspace",0x08},
            {"delete",0x2E},{"del",0x2E},{"insert",0x2D},{"ins",0x2D},{"home",0x24},{"end",0x23},{"pageup",0x21},{"pgup",0x21},
            {"pagedown",0x22},{"pgdn",0x22},{"up",0x26},{"down",0x28},{"left",0x25},{"right",0x27},{"capslock",0x14},
            {"printscreen",0x2C},{"prtsc",0x2C},{"menu",0x5D},{"apps",0x5D},{"numlock",0x90},{"scrolllock",0x91},{"pause",0x13},
            {"volumeup",0xAF},{"volumedown",0xAE},{"volumemute",0xAD},{"mediaplay",0xB3},{"medianext",0xB0},{"mediaprev",0xB1},
            {"plus",0xBB},{"minus",0xBD},{"comma",0xBC},{"period",0xBE}
        };

        static ushort KeyNameToVk(string k)
        {
            ushort vk;
            if (keyNames.TryGetValue(k, out vk)) return vk;
            if (k.Length >= 2 && k[0] == 'f')
            {
                int n;
                if (int.TryParse(k.Substring(1), out n) && n >= 1 && n <= 24) return (ushort)(0x70 + n - 1);
            }
            if (k.Length == 1)
            {
                char c = k[0];
                if (c >= 'a' && c <= 'z') return (ushort)char.ToUpperInvariant(c);
                if (c >= '0' && c <= '9') return (ushort)c;
                short s = Native.VkKeyScan(c);
                if (s != -1) return (ushort)(s & 0xFF);
            }
            return 0;
        }

        // ------------------------------------------------------------------ windows
        static Dictionary<string, object> ListWindows()
        {
            var list = new List<object>();
            IntPtr fg = Native.GetForegroundWindow();
            Native.EnumWindows((h, l) =>
            {
                if (!Native.IsWindowVisible(h)) return true;
                int len = Native.GetWindowTextLength(h);
                if (len == 0) return true;
                var sb = new StringBuilder(len + 1);
                Native.GetWindowText(h, sb, sb.Capacity);
                Native.RECT rc;
                Native.GetWindowRect(h, out rc);
                if (rc.Right - rc.Left <= 0 || rc.Bottom - rc.Top <= 0) return true;
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                string pname = "";
                try { pname = Process.GetProcessById((int)pid).ProcessName; } catch { }
                var w = new Dictionary<string, object>();
                w["handle"] = h.ToInt64();
                w["title"] = sb.ToString();
                w["process"] = pname;
                w["pid"] = (int)pid;
                w["x"] = rc.Left; w["y"] = rc.Top; w["width"] = rc.Right - rc.Left; w["height"] = rc.Bottom - rc.Top;
                w["minimized"] = Native.IsIconic(h);
                w["foreground"] = h == fg;
                list.Add(w);
                return true;
            }, IntPtr.Zero);
            var d = Ok();
            d["windows"] = list;
            return d;
        }

        static Dictionary<string, object> Focus(Dictionary<string, object> r)
        {
            IntPtr target = IntPtr.Zero;
            long handle = (long)Proto.Dbl(r, "handle", 0);
            string title = Proto.Str(r, "title", "").ToLowerInvariant();
            if (handle != 0) target = new IntPtr(handle);
            else if (title.Length > 0)
            {
                Native.EnumWindows((h, l) =>
                {
                    if (!Native.IsWindowVisible(h)) return true;
                    int len = Native.GetWindowTextLength(h);
                    if (len == 0) return true;
                    var sb = new StringBuilder(len + 1);
                    Native.GetWindowText(h, sb, sb.Capacity);
                    if (sb.ToString().ToLowerInvariant().Contains(title)) { target = h; return false; }
                    return true;
                }, IntPtr.Zero);
            }
            if (target == IntPtr.Zero) return Err("nie znaleziono okna");
            lock (inputLock)
            {
                if (Native.IsIconic(target)) Native.ShowWindow(target, 9); // SW_RESTORE
                // pressing ALT unlocks SetForegroundWindow restrictions
                Native.Key(0x12, true); Native.Key(0x12, false);
                Native.SetForegroundWindow(target);
                Native.BringWindowToTop(target);
            }
            Thread.Sleep(150);
            var d = Ok();
            d["foreground"] = Native.GetForegroundWindow() == target;
            return d;
        }

        // ------------------------------------------------------------------ self update
        static int updating;

        static Dictionary<string, object> SelfUpdate(Dictionary<string, object> r)
        {
            byte[] data = Convert.FromBase64String(Proto.Str(r, "data", ""));
            string sha = Proto.Sha256Hex(data);
            if (!string.Equals(sha, Proto.Str(r, "sha256", ""), StringComparison.OrdinalIgnoreCase))
                return Err("Suma kontrolna aktualizacji sie nie zgadza.");
            string newBuild = sha.Substring(0, 12);
            if (newBuild == Build) { var same = Ok(); same["status"] = "aktualny"; return same; }
            if (Interlocked.Exchange(ref updating, 1) == 1) return Err("Aktualizacja juz trwa.");

            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string dir = Path.GetDirectoryName(exe);
            string newPath = Path.Combine(dir, "LanAgent.new.exe");
            string oldPath = Path.Combine(dir, "LanAgent.old.exe");
            try
            {
                try { File.WriteAllBytes(newPath, data); }
                catch (UnauthorizedAccessException)
                {
                    throw new Exception("Brak uprawnien do zapisu w " + dir + ". Agent musi dzialac jako administrator - uruchom instalator ponownie na tym komputerze.");
                }
                try { System.Reflection.AssemblyName.GetAssemblyName(newPath); }
                catch { File.Delete(newPath); throw new Exception("Przeslany plik nie jest poprawnym programem."); }
                if (File.Exists(oldPath)) File.Delete(oldPath);
                File.Move(exe, oldPath);           // a running exe can be renamed
                try { File.Move(newPath, exe); }
                catch { File.Move(oldPath, exe); throw; }
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref updating, 0);
                try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
                Log("Aktualizacja nieudana: " + ex.Message);
                return Err(ex.Message);
            }

            Log("Aktualizacja " + Build + " -> " + newBuild + ", restart agenta");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(700); // let the reply reach the controller
                try { Process.Start(new ProcessStartInfo(exe, "--after-update") { WorkingDirectory = dir, UseShellExecute = true }); }
                catch (Exception ex) { Log("Nie udalo sie uruchomic nowej wersji: " + ex.Message); }
                var h = ExitRequested;
                if (h != null) h(); else Environment.Exit(0);
            });
            var d = Ok();
            d["status"] = "zaktualizowano";
            d["from"] = Build; d["to"] = newBuild;
            return d;
        }

        // ------------------------------------------------------------------ files
        const long MaxFile = 200L * 1024 * 1024;

        static Dictionary<string, object> ReadFile(Dictionary<string, object> r)
        {
            string path = Environment.ExpandEnvironmentVariables(Proto.Str(r, "path", ""));
            var fi = new FileInfo(path);
            if (!fi.Exists) return Err("plik nie istnieje: " + path);
            if (fi.Length > MaxFile) return Err("plik za duzy (" + fi.Length + " B, limit " + MaxFile + ")");
            var d = Ok();
            d["path"] = fi.FullName;
            d["size"] = fi.Length;
            d["data"] = Convert.ToBase64String(File.ReadAllBytes(fi.FullName));
            return d;
        }

        static Dictionary<string, object> WriteFile(Dictionary<string, object> r)
        {
            string path = Environment.ExpandEnvironmentVariables(Proto.Str(r, "path", ""));
            if (path.Length == 0) return Err("brak sciezki");
            byte[] data = Convert.FromBase64String(Proto.Str(r, "data", ""));
            string full = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (Proto.Bool(r, "append", false))
                using (var f = new FileStream(full, FileMode.Append)) f.Write(data, 0, data.Length);
            else File.WriteAllBytes(full, data);
            var d = Ok();
            d["path"] = full;
            d["size"] = new FileInfo(full).Length;
            return d;
        }
    }

    public class ControllerInfo
    {
        public string Ip, Name, LastCommand;
        public DateTime First, Last;
        public int Commands, Sessions;
    }

    // ====================================================================== Win32
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint type; public InputUnion U; }

        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT pt; }

        [StructLayout(LayoutKind.Sequential)]
        struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern short VkKeyScan(char ch);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO ci);
        [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr h, out ICONINFO ii);
        [DllImport("user32.dll")] static extern bool DrawIcon(IntPtr hdc, int x, int y, IntPtr icon);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
        [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);

        const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
        const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_UNICODE = 0x4;

        [DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);

        // child processes (commands, the updated agent) must not inherit our sockets, or the port stays busy
        public static void NoInherit(System.Net.Sockets.Socket s)
        {
            try { SetHandleInformation(s.Handle, 1 /* HANDLE_FLAG_INHERIT */, 0); } catch { }
        }

        public static void MakeDpiAware()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        static void Send(INPUT[] inputs)
        {
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        static readonly HashSet<ushort> extended = new HashSet<ushort>
        { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F, 0x90, 0xA3, 0xA5, 0x2C };

        public static void Key(ushort vk, bool down)
        {
            var i = new INPUT { type = INPUT_KEYBOARD };
            i.U.ki.wVk = vk;
            i.U.ki.wScan = (ushort)MapVirtualKey(vk, 0);
            i.U.ki.dwFlags = (down ? 0 : KEYEVENTF_KEYUP) | (extended.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
            Send(new[] { i });
        }

        public static void Unicode(char c)
        {
            var d = new INPUT { type = INPUT_KEYBOARD };
            d.U.ki.wScan = c; d.U.ki.dwFlags = KEYEVENTF_UNICODE;
            var u = new INPUT { type = INPUT_KEYBOARD };
            u.U.ki.wScan = c; u.U.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            Send(new[] { d, u });
        }

        public static void MouseButton(string button, bool down)
        {
            uint flag;
            switch (button)
            {
                case "right": flag = down ? 0x0008u : 0x0010u; break;
                case "middle": flag = down ? 0x0020u : 0x0040u; break;
                default: flag = down ? 0x0002u : 0x0004u; break;
            }
            var i = new INPUT { type = INPUT_MOUSE };
            i.U.mi.dwFlags = flag;
            Send(new[] { i });
        }

        public static void MouseMoveRelative(int dx, int dy)
        {
            var i = new INPUT { type = INPUT_MOUSE };
            i.U.mi.dx = dx; i.U.mi.dy = dy; i.U.mi.dwFlags = 0x0001;
            Send(new[] { i });
        }

        public static void Wheel(int delta, bool horizontal)
        {
            var i = new INPUT { type = INPUT_MOUSE };
            i.U.mi.mouseData = unchecked((uint)delta);
            i.U.mi.dwFlags = horizontal ? 0x1000u : 0x0800u;
            Send(new[] { i });
        }

        public static void DrawCursor(Graphics g, int originX, int originY)
        {
            try
            {
                var ci = new CURSORINFO();
                ci.cbSize = Marshal.SizeOf(typeof(CURSORINFO));
                if (!GetCursorInfo(ref ci) || (ci.flags & 1) == 0) return;
                ICONINFO ii;
                int hx = 0, hy = 0;
                if (GetIconInfo(ci.hCursor, out ii))
                {
                    hx = ii.xHotspot; hy = ii.yHotspot;
                    if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                    if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                }
                IntPtr hdc = g.GetHdc();
                try { DrawIcon(hdc, ci.pt.X - originX - hx, ci.pt.Y - originY - hy, ci.hCursor); }
                finally { g.ReleaseHdc(hdc); }
            }
            catch { }
        }

        public static bool IsWorkstationLocked()
        {
            // when the secure desktop (lock screen / UAC) is active we cannot open the input desktop
            IntPtr h = OpenInputDesktop(0, false, 0x0100 /* DESKTOP_SWITCHDESKTOP */);
            if (h == IntPtr.Zero) return true;
            CloseDesktop(h);
            return false;
        }
    }
}
