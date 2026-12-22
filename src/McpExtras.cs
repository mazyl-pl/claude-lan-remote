// MCP tools added in 1.1: system status, processes, clipboard, notify/ask the user, power, Wake-on-LAN, multi-PC commands.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace LanRemote
{
    public static partial class Mcp
    {
        static Dictionary<string, object> CallToolExtra(string name, Dictionary<string, object> a)
        {
            switch (name)
            {
                case "system_status": return SystemStatus(a);
                case "list_processes": return ListProcesses(a);
                case "kill_process": return Simple(a, "kill", new[] { "pid", "name" }, null);
                case "get_clipboard": return GetClipboard(a);
                case "set_clipboard": return Simple(a, "clipboard_set", new[] { "text" }, null);
                case "notify_user":
                    {
                        var req = new Dictionary<string, object>();
                        req["cmd"] = "message"; req["text"] = Proto.Str(a, "text", ""); req["title"] = Proto.Str(a, "title", "Claude Code");
                        Request(Proto.Str(a, "computer", ""), req, 30);
                        return TextResult("Powiadomienie wyswietlone.", false);
                    }
                case "ask_user": return AskUser(a);
                case "power": return Power(a);
                case "wake_computer": return Wake(a);
                default: return TextResult("Nieznane narzedzie: " + name, true);
            }
        }

        static string Fmt(object v) { return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture); }

        static Dictionary<string, object> SystemStatus(Dictionary<string, object> a)
        {
            var req = new Dictionary<string, object>();
            req["cmd"] = "sysinfo";
            var r = Request(Proto.Str(a, "computer", ""), req, 30);
            var sb = new StringBuilder();
            sb.Append("CPU: ").Append(Fmt(r["cpu_pct"])).Append("%   RAM: ").Append(Proto.Str(r, "ram_used_gb", "?")).Append("/")
              .Append(Proto.Str(r, "ram_total_gb", "?")).Append(" GB (").Append(Proto.Str(r, "ram_pct", "?")).Append("%)\n");
            var disks = r["disks"] as System.Collections.IEnumerable;
            if (disks != null)
                foreach (Dictionary<string, object> d in disks)
                    sb.Append("Dysk ").Append(Proto.Str(d, "drive", "")).Append(" ").Append(Proto.Str(d, "label", "")).Append(": wolne ")
                      .Append(Proto.Str(d, "free_gb", "")).Append(" z ").Append(Proto.Str(d, "total_gb", "")).Append(" GB\n");
            if (Proto.Has(r, "battery_pct"))
                sb.Append("Bateria: ").Append(Proto.Str(r, "battery_pct", "")).Append("%").Append(Proto.Bool(r, "on_ac_power", false) ? " (ladowanie/zasilacz)" : " (na baterii)").Append("\n");
            int idle = Proto.Int(r, "user_idle_sec", -1);
            sb.Append("Uzytkownik ").Append(Proto.Str(r, "user", "")).Append(": ")
              .Append(idle < 0 ? "?" : idle < 60 ? "AKTYWNY (ostatnia aktywnosc " + idle + " s temu) - uwazaj z klikaniem" : "bezczynny od " + (idle / 60) + " min").Append("\n");
            sb.Append("Aktywne okno: ").Append(Proto.Str(r, "active_window", "-")).Append(" (").Append(Proto.Str(r, "active_process", "")).Append(")\n");
            sb.Append("Zablokowany: ").Append(Proto.Bool(r, "locked", false) ? "tak" : "nie").Append("   Czas pracy: ")
              .Append(Proto.Int(r, "uptime_min", 0) / 60).Append(" h ").Append(Proto.Int(r, "uptime_min", 0) % 60).Append(" min");
            return TextResult(sb.ToString(), false);
        }

        static Dictionary<string, object> ListProcesses(Dictionary<string, object> a)
        {
            var req = new Dictionary<string, object>();
            req["cmd"] = "processes";
            foreach (var k in new[] { "filter", "sort", "top" }) if (Proto.Has(a, k)) req[k] = a[k];
            var r = Request(Proto.Str(a, "computer", ""), req, 30);
            var sb = new StringBuilder("Procesow: " + Proto.Str(r, "count", "?") + "\n   PID   CPU%  RAM MB  Nazwa / okno\n");
            foreach (Dictionary<string, object> p in (System.Collections.IEnumerable)r["processes"])
                sb.Append(Proto.Str(p, "pid", "").PadLeft(6)).Append(Fmt(p["cpu_pct"]).PadLeft(7)).Append(Proto.Str(p, "mem_mb", "").PadLeft(8))
                  .Append("  ").Append(Proto.Str(p, "name", "")).Append(Proto.Has(p, "window") ? "  [" + Proto.Str(p, "window", "") + "]" : "").Append("\n");
            return TextResult(sb.ToString(), false);
        }

        static Dictionary<string, object> GetClipboard(Dictionary<string, object> a)
        {
            var req = new Dictionary<string, object>();
            req["cmd"] = "clipboard_get";
            var r = Request(Proto.Str(a, "computer", ""), req, 30);
            string kind = Proto.Str(r, "kind", "empty");
            if (kind == "image")
            {
                var img = new Dictionary<string, object>();
                img["type"] = "image"; img["data"] = Proto.Str(r, "data", ""); img["mimeType"] = "image/png";
                var res = new Dictionary<string, object>();
                res["content"] = new List<object> { img };
                return res;
            }
            if (kind == "text") return TextResult(Proto.Str(r, "text", ""), false);
            if (kind == "files") return TextResult("Schowek zawiera pliki:\n" + string.Join("\n", ((System.Collections.IEnumerable)r["files"]).Cast<object>()), false);
            return TextResult("Schowek jest pusty.", false);
        }

        static Dictionary<string, object> AskUser(Dictionary<string, object> a)
        {
            int timeout = Math.Max(5, Math.Min(3600, Proto.Int(a, "timeout_sec", 120)));
            var req = new Dictionary<string, object>();
            req["cmd"] = "message";
            req["text"] = Proto.Str(a, "question", Proto.Str(a, "text", ""));
            req["title"] = Proto.Str(a, "title", "Pytanie od Claude Code");
            req["timeout_sec"] = timeout;
            req["input"] = Proto.Bool(a, "input", false);
            object buttons;
            req["buttons"] = a.TryGetValue("buttons", out buttons) && buttons != null ? buttons : new[] { "Tak", "Nie" };
            var r = Request(Proto.Str(a, "computer", ""), req, timeout + 30);
            if (!Proto.Bool(r, "answered", false)) return TextResult("Brak odpowiedzi (minal czas " + timeout + " s albo okno zamknieto).", false);
            string text = Proto.Str(r, "text", null);
            return TextResult("Odpowiedz: " + Proto.Str(r, "answer", "") + (string.IsNullOrEmpty(text) ? "" : "\nWpisany tekst: " + text), false);
        }

        static Dictionary<string, object> Power(Dictionary<string, object> a)
        {
            var req = new Dictionary<string, object>();
            req["cmd"] = "power";
            req["action"] = Proto.Str(a, "action", "");
            if (Proto.Has(a, "delay_sec")) req["delay_sec"] = a["delay_sec"];
            var r = Request(Proto.Str(a, "computer", ""), req, 30);
            string act = Proto.Str(r, "action", "");
            return TextResult("Wykonano: " + act + (Proto.Has(r, "delay_sec") ? " za " + Proto.Str(r, "delay_sec", "") + " s (anulowanie: power action=cancel)" : ""), false);
        }

        static Dictionary<string, object> Wake(Dictionary<string, object> a)
        {
            string name = Proto.Str(a, "computer", "");
            var c = KnownComputers.Find(name);
            if (c == null) return TextResult("Nie znam komputera '" + name + "' - musi byc choc raz wykryty, gdy byl wlaczony.", true);
            if (c.Macs.Count == 0) return TextResult(c.Name + ": brak zapisanego adresu MAC (agent starszy niz 1.1 albo brak karty Ethernet/Wi-Fi).", true);
            int sent = client.Wake(c.Macs);
            return TextResult("Wyslano pakiety Wake-on-LAN do " + c.Name + " (MAC " + string.Join(", ", c.Macs) + ", " + sent + " pakietow). " +
                              "Komputer zwykle startuje 20-90 s - sprawdz list_computers. WoL musi byc wlaczony w BIOS/UEFI i karcie sieciowej.", false);
        }

        // run_command with computer="*" (all) or "pc1,pc2"
        static bool IsMulti(string computer) { return computer == "*" || computer.Contains(","); }

        static Dictionary<string, object> RunMulti(Dictionary<string, object> a)
        {
            string spec = Proto.Str(a, "computer", "");
            List<string> targets;
            if (spec == "*") targets = Discover(1500).Where(c => c.Trusted && !c.Paused).Select(c => c.Name).ToList();
            else targets = spec.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            if (targets.Count == 0) return TextResult("Brak komputerow do wykonania komendy.", true);

            var results = new string[targets.Count];
            var errors = new bool[targets.Count];
            var threads = new List<Thread>();
            for (int i = 0; i < targets.Count; i++)
            {
                int idx = i;
                var t = new Thread(() =>
                {
                    var one = new Dictionary<string, object>(a);
                    one["computer"] = targets[idx];
                    Dictionary<string, object> res;
                    try { res = RunCommand(one); } catch (Exception ex) { res = TextResult("Blad: " + ex.Message, true); }
                    errors[idx] = Proto.Bool(res, "isError", false);
                    var content = res["content"] as List<object>;
                    results[idx] = content != null && content.Count > 0 ? Proto.Str((Dictionary<string, object>)content[0], "text", "") : "";
                });
                t.Start();
                threads.Add(t);
            }
            foreach (var t in threads) t.Join();
            var sb = new StringBuilder();
            for (int i = 0; i < targets.Count; i++)
                sb.Append("===== ").Append(targets[i]).Append(errors[i] ? "  [BLAD]" : "").Append(" =====\n").Append(results[i].TrimEnd()).Append("\n\n");
            return TextResult(sb.ToString().TrimEnd(), errors.All(e => e));
        }
    }

    static partial class Tools
    {
        static List<object> ExtraDefinitions()
        {
            var list = new List<object>();
            list.Add(Tool("system_status",
                "CPU, RAM, disks, battery, how long the user has been idle and the active window. Check this before GUI actions to see whether someone is using the PC.",
                P(), "computer"));
            var sort = Prop("string", "cpu (default), memory or name.");
            sort["enum"] = new[] { "cpu", "memory", "name" };
            list.Add(Tool("list_processes", "Running processes with CPU %, memory and window titles.",
                P("filter", Prop("string", "Only names containing this text."), "sort", sort, "top", Prop("integer", "How many to return (default 30)."))
                , "computer"));
            list.Add(Tool("kill_process", "Force-close a process (and its children) by pid or by name, e.g. 'notepad'.",
                P("pid", Prop("integer", "Process id."), "name", Prop("string", "Process name (without .exe).")), "computer"));
            list.Add(Tool("get_clipboard", "Read the remote clipboard (text, image or file list).", P(), "computer"));
            list.Add(Tool("set_clipboard", "Put text on the remote clipboard (then press ctrl+v to paste long text quickly).",
                P("text", Prop("string", "Text to copy.")), "computer", "text"));
            list.Add(Tool("notify_user", "Show a short notification (tray balloon) to the person at the remote PC.",
                P("text", Prop("string", "Message."), "title", Prop("string", "Title (optional).")), "computer", "text"));
            var buttons = Prop("array", "Answer buttons, default [\"Tak\", \"Nie\"].");
            buttons["items"] = new Dictionary<string, object> { { "type", "string" } };
            list.Add(Tool("ask_user",
                "Ask the person at the remote PC a question in a pop-up and wait for the answer. Use it before disruptive actions (closing apps, restarting) when someone may be working.",
                P("question", Prop("string", "The question."), "buttons", buttons,
                  "input", Prop("boolean", "Also show a text box for a typed answer."),
                  "timeout_sec", Prop("integer", "How long to wait (default 120).")),
                "computer", "question"));
            var action = Prop("string", "lock, sleep, logoff, restart, shutdown or cancel (cancels a pending restart/shutdown).");
            action["enum"] = new[] { "lock", "sleep", "logoff", "restart", "shutdown", "cancel" };
            list.Add(Tool("power", "Lock, sleep, log off, restart or shut down the remote PC. Restart/shutdown wait delay_sec (default 30) and show a warning so they can be cancelled.",
                P("action", action, "delay_sec", Prop("integer", "Delay for restart/shutdown in seconds (default 30).")), "computer", "action"));
            list.Add(Tool("wake_computer", "Wake a sleeping/powered-off PC with Wake-on-LAN (it must have been discovered once before and support WoL).",
                P(), "computer"));
            return list;
        }
    }
}
