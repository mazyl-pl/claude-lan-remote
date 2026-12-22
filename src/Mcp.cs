// LanMcp - stdio MCP server for Claude Code. Discovers LanAgent instances on the LAN (UDP broadcast)
// and exposes tools to run commands, take screenshots, drive mouse/keyboard and move files.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LanRemote
{
    public static partial class Mcp
    {
        static LanClient client;
        static AgentUpdater updater;
        static bool checkUpdates = true;
        static readonly Dictionary<string, Computer> known = new Dictionary<string, Computer>(StringComparer.OrdinalIgnoreCase);
        static readonly object knownLock = new object();
        static StreamWriter stdout;
        static readonly object outLock = new object();

        public static int Main(string[] args)
        {
            stdout = new StreamWriter(Console.OpenStandardOutput(), Proto.Utf8);
            stdout.NewLine = "\n";
            stdout.AutoFlush = true;
            var stdin = new StreamReader(Console.OpenStandardInput(), Proto.Utf8);

            try
            {
                string cfgPath = Path.Combine(Proto.ExeDir(), "config.json");
                client = LanClient.FromConfig(cfgPath);
                var cfg = Proto.LoadConfig(cfgPath);
                updater = new AgentUpdater(client, Proto.Str(cfg, "agent_package", null));
                checkUpdates = Proto.Bool(cfg, "check_updates", true);
                if (checkUpdates) GitHubVersion.Peek(TimeSpan.FromHours(6)); // starts a background check
            }
            catch (Exception ex) { Console.Error.WriteLine("[lan-remote] " + ex.Message); return 1; }

            var json = Proto.Json();
            string line;
            while ((line = stdin.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;
                Dictionary<string, object> msg;
                try { msg = json.DeserializeObject(line) as Dictionary<string, object>; }
                catch { Send(ErrorResponse(null, -32700, "Parse error")); continue; }
                if (msg == null) continue;
                var m = msg;
                ThreadPool.QueueUserWorkItem(_ => HandleMessage(m));
            }
            return 0;
        }

        static void Send(Dictionary<string, object> msg)
        {
            string s = Proto.Json().Serialize(msg);
            lock (outLock) stdout.WriteLine(s);
        }

        static Dictionary<string, object> ErrorResponse(object id, int code, string message)
        {
            var e = new Dictionary<string, object>();
            e["code"] = code; e["message"] = message;
            var r = new Dictionary<string, object>();
            r["jsonrpc"] = "2.0"; r["id"] = id; r["error"] = e;
            return r;
        }

        static void HandleMessage(Dictionary<string, object> msg)
        {
            object id;
            bool hasId = msg.TryGetValue("id", out id) && id != null;
            string method = Proto.Str(msg, "method", "");
            object po;
            msg.TryGetValue("params", out po);
            var p = po as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (!hasId) return; // notification (initialized, cancelled, ...)

            try
            {
                object result;
                switch (method)
                {
                    case "initialize":
                        {
                            var r = new Dictionary<string, object>();
                            r["protocolVersion"] = Proto.Str(p, "protocolVersion", "2025-06-18");
                            var caps = new Dictionary<string, object>();
                            caps["tools"] = new Dictionary<string, object>();
                            r["capabilities"] = caps;
                            var info = new Dictionary<string, object>();
                            info["name"] = "claude-lan-remote"; info["version"] = Proto.Version;
                            r["serverInfo"] = info;
                            r["instructions"] =
                                "Controls Windows PCs on the local network that run LanAgent. Start with list_computers. " +
                                "Commands run in the logged-in user's desktop session (PowerShell by default). " +
                                "For GUI work: take a screenshot, then click/type using coordinates in that screenshot's pixels, " +
                                "then take another screenshot to verify. Prefer run_command over GUI clicking when possible.";
                            result = r;
                            break;
                        }
                    case "ping": result = new Dictionary<string, object>(); break;
                    case "tools/list":
                        {
                            var r = new Dictionary<string, object>();
                            r["tools"] = Tools.Definitions();
                            result = r;
                            break;
                        }
                    case "tools/call":
                        {
                            string name = Proto.Str(p, "name", "");
                            object ao;
                            p.TryGetValue("arguments", out ao);
                            var a = ao as Dictionary<string, object> ?? new Dictionary<string, object>();
                            result = CallTool(name, a);
                            break;
                        }
                    default:
                        Send(ErrorResponse(id, -32601, "Method not found: " + method));
                        return;
                }
                var resp = new Dictionary<string, object>();
                resp["jsonrpc"] = "2.0"; resp["id"] = id; resp["result"] = result;
                Send(resp);
            }
            catch (Exception ex)
            {
                Send(ErrorResponse(id, -32603, ex.Message));
            }
        }

        // ------------------------------------------------------------------ tool results
        static Dictionary<string, object> TextResult(string text, bool isError)
        {
            var c = new Dictionary<string, object>();
            c["type"] = "text"; c["text"] = text;
            var r = new Dictionary<string, object>();
            r["content"] = new List<object> { c };
            if (isError) r["isError"] = true;
            return r;
        }

        static Dictionary<string, object> CallTool(string name, Dictionary<string, object> a)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string target = Proto.Str(a, "computer", "-");
            var res = CallToolInner(name, a);
            bool err = Proto.Bool(res, "isError", false);
            string first = "";
            var content = res["content"] as List<object>;
            if (content != null)
                foreach (Dictionary<string, object> c in content)
                    if (Proto.Str(c, "type", "") == "text")
                    {
                        first = Proto.Str(c, "text", "").Split(new[] { (char)10 }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                        break;
                    }
            if (first.Length > 140) first = first.Substring(0, 140) + "...";
            Activity("[" + target + "] " + Summarize(name, a) + "  ->  " + (err ? "BLAD" : "OK") + " (" + sw.ElapsedMilliseconds + " ms) " + first);
            return res;
        }

        static Dictionary<string, object> CallToolInner(string name, Dictionary<string, object> a)
        {
            try
            {
                switch (name)
                {
                    case "list_computers": return ListComputers(a);
                    case "computer_info": return Simple(a, "info", null, FormatInfo);
                    case "run_command": return RunCommand(a);
                    case "screenshot": return Screenshot(a);
                    case "click": return Simple(a, "click", new[] { "x", "y", "button", "count", "modifiers", "space" }, null);
                    case "move_mouse": return Simple(a, "move", new[] { "x", "y", "space" }, null);
                    case "drag": return Simple(a, "drag", new[] { "from_x", "from_y", "to_x", "to_y", "button", "space" }, null);
                    case "scroll": return Simple(a, "scroll", new[] { "x", "y", "amount", "horizontal", "space" }, null);
                    case "type_text": return Simple(a, "type", new[] { "text", "delay_ms" }, null);
                    case "press_keys": return Simple(a, "keys", new[] { "keys", "repeat" }, null);
                    case "list_windows": return Simple(a, "windows", null, FormatWindows);
                    case "focus_window": return Simple(a, "focus", new[] { "handle", "title" }, null);
                    case "upload_file": return Upload(a);
                    case "download_file": return Download(a);
                    case "update_agents": return UpdateAgents(a);
                    default: return CallToolExtra(name, a);
                }
            }
            catch (Exception ex) { return TextResult("Blad: " + ex.Message, true); }
        }

        static Dictionary<string, object> Simple(Dictionary<string, object> a, string cmd, string[] pass,
            Func<Dictionary<string, object>, string> format)
        {
            var req = new Dictionary<string, object>();
            req["cmd"] = cmd;
            if (pass != null) foreach (var k in pass) if (Proto.Has(a, k)) req[k] = a[k];
            var resp = Request(Proto.Str(a, "computer", ""), req, 60);
            if (format != null) return TextResult(format(resp), false);
            resp.Remove("ok");
            return TextResult(resp.Count == 0 ? "OK" : "OK " + Proto.Json().Serialize(resp), false);
        }

        static string FormatInfo(Dictionary<string, object> r)
        {
            r.Remove("ok");
            return Proto.Json().Serialize(r);
        }

        static string FormatWindows(Dictionary<string, object> r)
        {
            var sb = new StringBuilder();
            var list = r["windows"] as System.Collections.IEnumerable;
            if (list == null) return "Brak widocznych okien.";
            foreach (Dictionary<string, object> w in list)
            {
                sb.Append(Proto.Bool(w, "foreground", false) ? "* " : "  ");
                sb.Append("[").Append(Proto.Str(w, "handle", "")).Append("] ");
                sb.Append(Proto.Str(w, "title", "")).Append("  (").Append(Proto.Str(w, "process", "")).Append(")  ");
                sb.Append(Proto.Str(w, "x", "")).Append(",").Append(Proto.Str(w, "y", "")).Append(" ");
                sb.Append(Proto.Str(w, "width", "")).Append("x").Append(Proto.Str(w, "height", ""));
                if (Proto.Bool(w, "minimized", false)) sb.Append(" [zminimalizowane]");
                sb.Append("\n");
            }
            sb.Append("(* = okno na pierwszym planie; wspolrzedne w pikselach ekranu)");
            return sb.ToString();
        }

        static Dictionary<string, object> RunCommand(Dictionary<string, object> a)
        {
            if (IsMulti(Proto.Str(a, "computer", ""))) return RunMulti(a);
            var req = new Dictionary<string, object>();
            req["cmd"] = "exec";
            req["command"] = Proto.Str(a, "command", "");
            req["shell"] = Proto.Str(a, "shell", "powershell");
            int timeout = Math.Max(1, Math.Min(3600, Proto.Int(a, "timeout_sec", 120)));
            req["timeout_sec"] = timeout;
            if (Proto.Has(a, "cwd")) req["cwd"] = a["cwd"];
            var r = Request(Proto.Str(a, "computer", ""), req, timeout + 30);
            var sb = new StringBuilder();
            bool timedOut = Proto.Bool(r, "timed_out", false);
            sb.Append(timedOut ? "TIMEOUT po " + timeout + "s" : "exit code: " + Proto.Str(r, "exit_code", "?"));
            sb.Append(" (" + Proto.Str(r, "duration_ms", "?") + " ms)\n");
            string so = Proto.Str(r, "stdout", ""), se = Proto.Str(r, "stderr", "");
            if (so.Length > 0) sb.Append("--- stdout ---\n").Append(so.TrimEnd()).Append("\n");
            if (se.Length > 0) sb.Append("--- stderr ---\n").Append(se.TrimEnd()).Append("\n");
            int code = Proto.Int(r, "exit_code", 0);
            return TextResult(sb.ToString(), timedOut || code != 0);
        }

        static Dictionary<string, object> Screenshot(Dictionary<string, object> a)
        {
            var req = new Dictionary<string, object>();
            req["cmd"] = "screenshot";
            foreach (var k in new[] { "monitor", "max_width", "format", "quality", "region_x", "region_y", "region_w", "region_h", "zoom", "space" }) if (Proto.Has(a, k)) req[k] = a[k];
            var r = Request(Proto.Str(a, "computer", ""), req, 60);
            var img = new Dictionary<string, object>();
            img["type"] = "image";
            img["data"] = Proto.Str(r, "data", "");
            img["mimeType"] = Proto.Str(r, "mime", "image/jpeg");
            var txt = new Dictionary<string, object>();
            txt["type"] = "text";
            string note = "Zrzut " + Proto.Str(r, "width", "") + "x" + Proto.Str(r, "height", "") +
                          " px (ekran " + Proto.Str(r, "screen_width", "") + "x" + Proto.Str(r, "screen_height", "") +
                          ", skala " + Proto.Dbl(r, "scale", 1).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "). " +
                          "Wspolrzedne dla click/move/drag/scroll podawaj w pikselach TEGO obrazu.";
            if (Proto.Bool(r, "locked", false)) note += " UWAGA: stacja jest zablokowana (ekran blokady/UAC) - obraz moze byc czarny.";
            txt["text"] = note;
            var res = new Dictionary<string, object>();
            res["content"] = new List<object> { img, txt };
            return res;
        }

        static Dictionary<string, object> Upload(Dictionary<string, object> a)
        {
            string local = Proto.Str(a, "local_path", "");
            string remote = Proto.Str(a, "remote_path", "");
            if (!File.Exists(local)) return TextResult("Brak pliku lokalnego: " + local, true);
            var fi = new FileInfo(local);
            if (fi.Length > 200L * 1024 * 1024) return TextResult("Plik za duzy (limit 200 MB).", true);
            var req = new Dictionary<string, object>();
            req["cmd"] = "write_file";
            req["path"] = remote;
            req["data"] = Convert.ToBase64String(File.ReadAllBytes(local));
            var r = Request(Proto.Str(a, "computer", ""), req, 300);
            return TextResult("Wyslano " + fi.Length + " B -> " + Proto.Str(r, "path", remote), false);
        }

        static Dictionary<string, object> Download(Dictionary<string, object> a)
        {
            string local = Proto.Str(a, "local_path", "");
            string remote = Proto.Str(a, "remote_path", "");
            if (local.Length == 0) return TextResult("Podaj local_path.", true);
            var req = new Dictionary<string, object>();
            req["cmd"] = "read_file";
            req["path"] = remote;
            var r = Request(Proto.Str(a, "computer", ""), req, 300);
            var bytes = Convert.FromBase64String(Proto.Str(r, "data", ""));
            string full = Path.GetFullPath(local);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(full, bytes);
            return TextResult("Pobrano " + bytes.Length + " B: " + Proto.Str(r, "path", remote) + " -> " + full, false);
        }

        // ------------------------------------------------------------------ discovery
        static Dictionary<string, object> ListComputers(Dictionary<string, object> a)
        {
            int timeout = Math.Max(300, Math.Min(10000, Proto.Int(a, "timeout_ms", 1500)));
            var found = Discover(timeout);
            if (found.Count == 0)
                return TextResult("Nie znaleziono zadnych komputerow z LanAgent. Sprawdz: agent uruchomiony, siec 'Prywatna', " +
                                  "reguly zapory (UDP " + Proto.UdpPort + ", TCP " + Proto.TcpPort + "). " +
                                  "Mozesz tez dopisac IP do \"hosts\" w config.json serwera MCP.", false);
            var sb = new StringBuilder();
            foreach (var c in found.OrderBy(c => c.Name))
            {
                sb.Append(c.Trusted ? "" : "[ZLY TOKEN] ");
                if (c.Paused) sb.Append("[WSTRZYMANY] ");
                sb.Append(c.Name).Append("  ip=").Append(c.Ip).Append("  user=").Append(c.User)
                  .Append("  host=").Append(c.Host).Append("  agent=").Append(c.Version).Append(" build ").Append(c.Build)
                  .Append(updater.IsOutdated(c) ? " (nieaktualny)" : "").Append("\n");
            }
            sb.Append("W pozostalych narzedziach jako 'computer' podaj nazwe albo IP.");
            if (checkUpdates)
            {
                var gv = GitHubVersion.Peek(TimeSpan.FromHours(6));
                if (gv != null && gv.Newer) sb.Append("\nUWAGA: " + gv.Describe() + " - powiedz o tym uzytkownikowi.");
                else if (gv != null && gv.Error != null) sb.Append("\nInfo: nie udalo sie pobrac najnowszej dostepnej wersji z GitHub - dziala dalej wersja " + Proto.Version + ".");
            }
            return TextResult(sb.ToString(), false);
        }

        static List<Computer> Discover(int timeoutMs)
        {
            var result = client.Discover(timeoutMs);
            // auto-update agents running an older build, then rediscover so callers see fresh state
            bool updated = false;
            foreach (var c in result)
                if (updater.IsOutdated(c) && updater.Update(c, false) != null) updated = true;
            if (updated) { Thread.Sleep(3500); result = client.Discover(timeoutMs); }
            lock (knownLock)
                foreach (var c in result)
                    if (c.Trusted) { known[c.Name] = c; known[c.Host] = c; }
            return result;
        }

        static Dictionary<string, object> UpdateAgents(Dictionary<string, object> a)
        {
            string only = Proto.Str(a, "computer", "");
            string lb = updater.LocalBuild;
            if (lb == null) return TextResult("Brak paczki agenta: " + updater.PackagePath + " (uruchom build.ps1).", true);
            var found = client.Discover(1500);
            var sb = new StringBuilder("Najnowszy build agenta: " + lb + "\n");
            int n = 0;
            foreach (var c in found)
            {
                if (only.Length > 0 && !string.Equals(only, c.Name, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(only, c.Host, StringComparison.OrdinalIgnoreCase) && only != c.Ip) continue;
                n++;
                sb.Append(updater.Update(c, true) ?? (c.Name + ": bez zmian")).Append("\n");
            }
            if (n == 0) sb.Append("Nie znaleziono pasujacych komputerow.");
            return TextResult(sb.ToString(), false);
        }

        static string Resolve(string computer)
        {
            if (string.IsNullOrWhiteSpace(computer)) throw new Exception("Podaj 'computer' (nazwa albo IP z list_computers).");
            Computer c;
            lock (knownLock) if (known.TryGetValue(computer, out c)) return c.Ip;
            IPAddress ip;
            if (IPAddress.TryParse(computer, out ip)) return computer;
            Discover(1200);
            lock (knownLock) if (known.TryGetValue(computer, out c)) return c.Ip;
            try
            {
                var addr = Dns.GetHostAddresses(computer).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
                if (addr != null) return addr.ToString();
            }
            catch { }
            throw new Exception("Nie znam komputera '" + computer + "'. Uzyj list_computers.");
        }

        // ------------------------------------------------------------------ TCP request to an agent
        static Dictionary<string, object> Request(string computer, Dictionary<string, object> req, int timeoutSec)
        {
            string ip = Resolve(computer);
            return client.Request(ip, req, timeoutSec);
        }

        // ------------------------------------------------------------------ activity log (shown in LanPanel)
        static void Activity(string line) { ActivityLog.Write(line); }

        static string Summarize(string tool, Dictionary<string, object> a)
        {
            var parts = new List<string>();
            foreach (var kv in a)
            {
                if (kv.Key == "computer") continue;
                string v = kv.Value == null ? "" : Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture);
                v = v.Replace("\r", " ").Replace("\n", " ");
                if (v.Length > 100) v = v.Substring(0, 100) + "...";
                parts.Add(kv.Key + "=" + v);
            }
            return tool + (parts.Count > 0 ? " " + string.Join(" ", parts) : "");
        }
    }

    // ====================================================================== tool schemas
    static partial class Tools
    {
        static Dictionary<string, object> Prop(string type, string desc)
        {
            var d = new Dictionary<string, object>();
            d["type"] = type; d["description"] = desc;
            return d;
        }

        static Dictionary<string, object> Tool(string name, string desc, Dictionary<string, object> props, params string[] required)
        {
            var schema = new Dictionary<string, object>();
            schema["type"] = "object";
            schema["properties"] = props;
            schema["required"] = required;
            var t = new Dictionary<string, object>();
            t["name"] = name; t["description"] = desc; t["inputSchema"] = schema;
            return t;
        }

        static Dictionary<string, object> P(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            d["computer"] = Prop("string", "Computer name or IP from list_computers.");
            for (int i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        static Dictionary<string, object> Space()
        {
            var s = Prop("string", "'image' (default): x/y are pixels of the latest screenshot. 'screen': physical desktop pixels.");
            s["enum"] = new[] { "image", "screen" };
            return s;
        }

        public static List<object> Definitions()
        {
            var shell = Prop("string", "powershell (default), pwsh or cmd.");
            shell["enum"] = new[] { "powershell", "pwsh", "cmd" };
            var button = Prop("string", "left (default), right or middle.");
            button["enum"] = new[] { "left", "right", "middle" };
            var fmt = Prop("string", "jpeg (default, smaller) or png (sharper text).");
            fmt["enum"] = new[] { "jpeg", "png" };

            var list = new List<object>();
            var lcProps = new Dictionary<string, object>();
            lcProps["timeout_ms"] = Prop("integer", "How long to wait for replies (default 1500).");
            list.Add(Tool("list_computers", "Discover PCs on the local network running LanAgent (UDP broadcast). Returns name, IP and logged-in user.", lcProps));
            list.Add(Tool("computer_info", "OS, user, elevation, lock state and monitor layout of a computer.", P(), "computer"));
            list.Add(Tool("run_command",
                "Run a command on a remote computer in the logged-in user's session and return stdout/stderr/exit code. " +
                "PowerShell by default. Non-interactive: do not start programs that wait for input; to launch a GUI app use Start-Process. " +
                "computer may also be \"*\" (all online PCs) or a comma-separated list - the command then runs on all of them in parallel.",
                P("command", Prop("string", "Command or script to run."),
                  "shell", shell,
                  "cwd", Prop("string", "Working directory (default: user profile)."),
                  "timeout_sec", Prop("integer", "Kill after this many seconds (default 120, max 3600).")),
                "computer", "command"));
            list.Add(Tool("screenshot",
                "Capture the remote screen (primary monitor by default) with the mouse cursor drawn in. Coordinates of later click/move/drag/scroll calls refer to this image. To read small text or hit small buttons, zoom in by passing region_x/y/w/h from the current screenshot; later clicks then refer to the zoomed image.",
                P("monitor", Prop("integer", "Monitor index from computer_info; omit for the primary monitor, -1 for all monitors."),
                  "max_width", Prop("integer", "Downscale to this width (default 1600)."),
                  "format", fmt,
                  "quality", Prop("integer", "JPEG quality 20-100 (default 75)."),
                  "region_x", Prop("number", "Zoom: left of a region in the previous screenshot's pixels (with region_y/w/h)."),
                  "region_y", Prop("number", "Zoom: top of the region."),
                  "region_w", Prop("number", "Zoom: region width."),
                  "region_h", Prop("number", "Zoom: region height."),
                  "zoom", Prop("number", "Max enlargement of a small region (default 2)."),
                  "space", Space()),
                "computer"));
            list.Add(Tool("click", "Click the mouse. With x/y it moves there first; without, clicks at the current position.",
                P("x", Prop("number", "X in screenshot pixels."), "y", Prop("number", "Y in screenshot pixels."),
                  "button", button, "count", Prop("integer", "1 = click, 2 = double click, 3 = triple."),
                  "modifiers", Prop("string", "Keys held during the click, e.g. 'ctrl' or 'ctrl+shift'."), "space", Space()),
                "computer"));
            list.Add(Tool("move_mouse", "Move the mouse cursor (hover).",
                P("x", Prop("number", "X"), "y", Prop("number", "Y"), "space", Space()), "computer", "x", "y"));
            list.Add(Tool("drag", "Press, drag and release the mouse.",
                P("from_x", Prop("number", "Start X"), "from_y", Prop("number", "Start Y"),
                  "to_x", Prop("number", "End X"), "to_y", Prop("number", "End Y"), "button", button, "space", Space()),
                "computer", "from_x", "from_y", "to_x", "to_y"));
            list.Add(Tool("scroll", "Scroll the mouse wheel, optionally after moving to x/y.",
                P("amount", Prop("integer", "Notches; negative = down/left, positive = up/right (default -3)."),
                  "horizontal", Prop("boolean", "Scroll horizontally."),
                  "x", Prop("number", "X"), "y", Prop("number", "Y"), "space", Space()),
                "computer"));
            list.Add(Tool("type_text", "Type text into the focused window (Unicode, Polish characters OK). '\\n' presses Enter.",
                P("text", Prop("string", "Text to type."), "delay_ms", Prop("integer", "Delay between characters (default 5).")),
                "computer", "text"));
            list.Add(Tool("press_keys",
                "Press key combinations, e.g. 'enter', 'ctrl+c', 'alt+f4', 'win+r', 'ctrl+shift+esc'. Several combos separated by spaces are pressed in order.",
                P("keys", Prop("string", "Combos joined with '+', separated by spaces."),
                  "repeat", Prop("integer", "Repeat the sequence N times (default 1).")),
                "computer", "keys"));
            list.Add(Tool("list_windows", "List visible top-level windows with handle, title, process and position.", P(), "computer"));
            list.Add(Tool("focus_window", "Bring a window to the foreground by handle or title fragment.",
                P("handle", Prop("integer", "Window handle from list_windows."), "title", Prop("string", "Case-insensitive title fragment.")),
                "computer"));
            list.Add(Tool("upload_file", "Copy a file from this PC to the remote computer (max 200 MB). Folders are created.",
                P("local_path", Prop("string", "Path on this PC."), "remote_path", Prop("string", "Destination path on the remote PC (env vars like %USERPROFILE% allowed).")),
                "computer", "local_path", "remote_path"));
            var upProps = new Dictionary<string, object>();
            upProps["computer"] = Prop("string", "Only this computer (name or IP); omit for all.");
            list.Add(Tool("update_agents", "Push the newest LanAgent build from this PC to agents (normally automatic during discovery).", upProps));
            list.Add(Tool("download_file", "Copy a file from the remote computer to this PC (max 200 MB).",
                P("remote_path", Prop("string", "Path on the remote PC."), "local_path", Prop("string", "Destination path on this PC.")),
                "computer", "remote_path", "local_path"));
            list.AddRange(ExtraDefinitions());
            return list;
        }
    }
}
