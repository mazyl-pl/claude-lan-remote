// Controller-side networking shared by LanMcp and LanPanel: UDP discovery and authenticated TCP requests.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace LanRemote
{
    public class Computer
    {
        public string Name, Host, User, Version, Ip, Build;
        public List<string> Macs = new List<string>();
        public int Port;
        public bool Trusted, Paused;
        public DateTime Seen;
    }

    // Shared activity log (%LOCALAPPDATA%\LanRemote\mcp.log) written by LanMcp and LanPanel, shown in LanPanel.
    public static class ActivityLog
    {
        public static readonly string Path = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "mcp.log");

        public static void Write(string line)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                    var fi = new FileInfo(Path);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024) File.Delete(Path);
                    using (var fs = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    {
                        var b = Proto.Utf8.GetBytes(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + "\n");
                        fs.Write(b, 0, b.Length);
                    }
                    return;
                }
                catch (IOException) { System.Threading.Thread.Sleep(30); }
                catch { return; }
            }
        }
    }

    // Pushes the newest built agent (..\agent\LanAgent.exe next to this program) to agents running another build.
    public class AgentUpdater
    {
        readonly LanClient client;
        readonly string package;
        readonly Dictionary<string, DateTime> lastAttempt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        byte[] bytes;
        string sha, build;
        DateTime stamp;

        public AgentUpdater(LanClient client, string packagePath)
        {
            this.client = client;
            package = packagePath ?? System.IO.Path.GetFullPath(System.IO.Path.Combine(Proto.ExeDir(), "..", "agent", "LanAgent.exe"));
        }

        public string PackagePath { get { return package; } }

        // build id of the newest agent on this PC, or null if the package is missing
        public string LocalBuild
        {
            get
            {
                lock (this)
                {
                    try
                    {
                        var fi = new FileInfo(package);
                        if (!fi.Exists) return null;
                        if (fi.LastWriteTimeUtc != stamp || bytes == null)
                        {
                            bytes = File.ReadAllBytes(package);
                            sha = Proto.Sha256Hex(bytes);
                            build = sha.Substring(0, 12);
                            stamp = fi.LastWriteTimeUtc;
                        }
                        return build;
                    }
                    catch { return build; }
                }
            }
        }

        public bool IsOutdated(Computer c)
        {
            string lb = LocalBuild;
            return c.Trusted && lb != null && !string.Equals(c.Build ?? "", lb, StringComparison.OrdinalIgnoreCase);
        }

        // returns a status message, or null when nothing was done (up to date / attempted recently)
        public string Update(Computer c, bool force)
        {
            if (!IsOutdated(c)) return force ? c.Name + ": agent jest aktualny (" + c.Build + ")." : null;
            lock (lastAttempt)
            {
                DateTime t;
                if (!force && lastAttempt.TryGetValue(c.Host, out t) && (DateTime.Now - t).TotalMinutes < 10) return null;
                lastAttempt[c.Host] = DateTime.Now;
            }
            byte[] data; string hash, target;
            lock (this) { LocalBuild.ToString(); data = bytes; hash = sha; target = build; }
            var req = new Dictionary<string, object>();
            req["cmd"] = "update";
            req["data"] = Convert.ToBase64String(data);
            req["sha256"] = hash;
            string msg;
            try
            {
                client.Request(c.Ip, req, 120);
                msg = c.Name + ": zaktualizowano agenta " + (string.IsNullOrEmpty(c.Build) ? "?" : c.Build) + " -> " + target;
            }
            catch (Exception ex) { msg = c.Name + ": aktualizacja nieudana - " + ex.Message; }
            ActivityLog.Write("[" + c.Name + "] auto-update  ->  " + msg);
            return msg;
        }
    }

    // Compares this build with the newest version published on GitHub (latest release, else the VERSION file on main).
    public class GitHubVersion
    {
        public string Latest, Url, Error;
        public bool Newer;
        public DateTime Checked;

        static GitHubVersion cached;
        static readonly object cacheLock = new object();

        static int refreshing;

        // Never blocks and never throws: returns the last result (or null) and refreshes it in the background when stale.
        public static GitHubVersion Peek(TimeSpan maxAge)
        {
            GitHubVersion c;
            lock (cacheLock) c = cached;
            if ((c == null || DateTime.Now - c.Checked > maxAge) && System.Threading.Interlocked.Exchange(ref refreshing, 1) == 0)
            {
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { var r = Check(6000); lock (cacheLock) cached = r; }
                    catch { }
                    finally { System.Threading.Interlocked.Exchange(ref refreshing, 0); }
                });
            }
            return c;
        }

        public static GitHubVersion Check(int timeoutMs)
        {
            var r = new GitHubVersion { Checked = DateTime.Now, Url = Proto.RepoUrl };
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                string tag = null;
                try
                {
                    var d = Proto.Json().DeserializeObject(Get("https://api.github.com/repos/" + Proto.RepoPath + "/releases/latest", timeoutMs))
                            as Dictionary<string, object>;
                    tag = Proto.Str(d, "tag_name", null);
                    if (tag != null) r.Url = Proto.Str(d, "html_url", Proto.RepoUrl);
                }
                catch (WebException) { } // no releases yet / rate limited - fall back to the VERSION file
                if (string.IsNullOrEmpty(tag))
                    tag = Get("https://raw.githubusercontent.com/" + Proto.RepoPath + "/main/VERSION", timeoutMs).Trim();
                r.Latest = tag.TrimStart('v', 'V');
                r.Newer = Compare(r.Latest, Proto.Version) > 0;
            }
            catch (Exception ex) { r.Error = ex.Message; r.Newer = false; }
            return r;
        }

        static string Get(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "claude-lan-remote/" + Proto.Version;
            req.Accept = "application/vnd.github+json";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return sr.ReadToEnd();
        }

        public static int Compare(string a, string b)
        {
            Version va, vb;
            if (!Version.TryParse(Clean(a), out va) || !Version.TryParse(Clean(b), out vb)) return 0;
            return va.CompareTo(vb);
        }

        static string Clean(string s)
        {
            // "v1.2" -> "1.2.0": skip a leading prefix, stop at a suffix like "-beta", pad to 3 parts
            var sb = new StringBuilder();
            bool started = false;
            foreach (char ch in s ?? "")
            {
                if (char.IsDigit(ch) || (started && ch == '.')) { sb.Append(ch); started = true; }
                else if (started) break;
            }
            var parts = sb.ToString().Trim('.').Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            while (parts.Count < 3) parts.Add("0");
            return string.Join(".", parts.Take(4));
        }

        public string Describe()
        {
            if (Error != null) return "Nie udalo sie pobrac najnowszej dostepnej wersji z GitHub (" + Error + "). Uzywana wersja: " + Proto.Version + ".";
            return Newer ? "Na GitHub jest nowsza wersja " + Latest + " (masz " + Proto.Version + "): " + Url
                         : "Wersja " + Proto.Version + " jest aktualna (GitHub: " + Latest + ").";
        }
    }

    // Remembers computers seen on the LAN (%LOCALAPPDATA%\LanRemote\computers.json) so offline PCs stay listed and can be woken.
    public static class KnownComputers
    {
        static readonly string FilePath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanRemote", "computers.json");
        static readonly object fileLock = new object();

        public static List<Computer> All()
        {
            lock (fileLock)
            {
                var list = new List<Computer>();
                try
                {
                    if (!File.Exists(FilePath)) return list;
                    var arr = Proto.Json().DeserializeObject(File.ReadAllText(FilePath, Proto.Utf8)) as System.Collections.IEnumerable;
                    if (arr == null) return list;
                    foreach (Dictionary<string, object> d in arr)
                    {
                        var c = new Computer
                        {
                            Name = Proto.Str(d, "name", "?"), Host = Proto.Str(d, "host", "?"), User = Proto.Str(d, "user", ""),
                            Ip = Proto.Str(d, "ip", ""), Version = Proto.Str(d, "version", ""), Build = Proto.Str(d, "build", ""),
                            Trusted = true, Seen = DateTime.Parse(Proto.Str(d, "seen", "2000-01-01"), System.Globalization.CultureInfo.InvariantCulture)
                        };
                        var macs = d.ContainsKey("macs") ? d["macs"] as System.Collections.IEnumerable : null;
                        if (macs != null) foreach (var m in macs) c.Macs.Add(m.ToString());
                        list.Add(c);
                    }
                }
                catch { }
                return list;
            }
        }

        public static void Remember(IEnumerable<Computer> seen)
        {
            var fresh = seen.Where(c => c.Trusted).ToList();
            if (fresh.Count == 0) return;
            lock (fileLock)
            {
                try
                {
                    var all = All().ToDictionary(c => c.Host, StringComparer.OrdinalIgnoreCase);
                    foreach (var c in fresh)
                    {
                        Computer old;
                        if (c.Macs.Count == 0 && all.TryGetValue(c.Host, out old)) c.Macs = old.Macs; // older agents do not report MACs
                        all[c.Host] = c;
                    }
                    var arr = all.Values.Select(c => new Dictionary<string, object>
                    {
                        { "name", c.Name }, { "host", c.Host }, { "user", c.User }, { "ip", c.Ip }, { "version", c.Version },
                        { "build", c.Build }, { "macs", c.Macs }, { "seen", c.Seen.ToString("s", System.Globalization.CultureInfo.InvariantCulture) }
                    }).ToList();
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath));
                    string tmp = FilePath + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
                    File.WriteAllText(tmp, Proto.Json().Serialize(arr), Proto.Utf8);
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
                }
                catch { }
            }
        }

        public static Computer Find(string nameOrHostOrIp)
        {
            return All().FirstOrDefault(c => string.Equals(c.Name, nameOrHostOrIp, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(c.Host, nameOrHostOrIp, StringComparison.OrdinalIgnoreCase) || c.Ip == nameOrHostOrIp);
        }
    }

    public class LanClient
    {
        readonly string token;
        readonly List<string> staticHosts;
        [ThreadStatic] public static bool LastEncrypted;

        public LanClient(string token, IEnumerable<string> hosts)
        {
            this.token = token;
            staticHosts = hosts == null ? new List<string>() : hosts.ToList();
        }

        public static LanClient FromConfig(string path)
        {
            var cfg = Proto.LoadConfig(path);
            var hosts = new List<string>();
            object h;
            if (cfg.TryGetValue("hosts", out h) && h is System.Collections.IEnumerable && !(h is string))
                foreach (var x in (System.Collections.IEnumerable)h) if (x != null) hosts.Add(x.ToString());
            return new LanClient(Proto.Str(cfg, "token", null), hosts);
        }

        public List<Computer> Discover(int timeoutMs)
        {
            var result = new Dictionary<string, Computer>(StringComparer.OrdinalIgnoreCase);
            string nonce = Proto.RandomToken(16);
            var payload = Proto.Utf8.GetBytes(Proto.DiscoverMagic + " " + nonce);
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            {
                udp.EnableBroadcast = true;
                // ignore ICMP "port unreachable" (e.g. a PC without the agent) instead of failing the whole receive loop
                try { udp.Client.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch { }
                foreach (var target in BroadcastTargets())
                {
                    try { udp.Send(payload, payload.Length, new IPEndPoint(target, Proto.UdpPort)); } catch { }
                }
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (true)
                {
                    int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) break;
                    udp.Client.ReceiveTimeout = left;
                    try
                    {
                        var ep = new IPEndPoint(IPAddress.Any, 0);
                        var data = udp.Receive(ref ep);
                        var d = Proto.Json().DeserializeObject(Proto.Utf8.GetString(data)) as Dictionary<string, object>;
                        if (d == null) continue;
                        var c = new Computer
                        {
                            Name = Proto.Str(d, "name", "?"),
                            Host = Proto.Str(d, "host", "?"),
                            User = Proto.Str(d, "user", "?"),
                            Version = Proto.Str(d, "version", "?"),
                            Port = Proto.Int(d, "port", Proto.TcpPort),
                            Paused = Proto.Bool(d, "paused", false),
                            Build = Proto.Str(d, "build", ""),
                            Ip = ep.Address.ToString(),
                            Seen = DateTime.Now
                        };
                        var macs = d.ContainsKey("macs") ? d["macs"] as System.Collections.IEnumerable : null;
                        if (macs != null) foreach (var m in macs) if (m != null) c.Macs.Add(m.ToString());
                        c.Trusted = Proto.SafeEquals(Proto.Str(d, "proof", ""), Proto.Hmac(token, "disc|" + nonce + "|" + c.Host));
                        // the same PC may answer on several interfaces - prefer a non-loopback address
                        Computer prev;
                        if (result.TryGetValue(c.Host, out prev) && !IPAddress.IsLoopback(IPAddress.Parse(prev.Ip))) continue;
                        result[c.Host] = c;
                    }
                    catch (SocketException ex)
                    {
                        if (ex.SocketErrorCode == SocketError.TimedOut) break;
                        // connection reset / other transient errors: keep listening until the deadline
                    }
                }
            }
            var list = result.Values.ToList();
            KnownComputers.Remember(list);
            return list;
        }

        // Wake-on-LAN magic packet (6 x FF + 16 x MAC) to every broadcast address, ports 7 and 9
        public int Wake(IEnumerable<string> macs)
        {
            int sent = 0;
            using (var udp = new UdpClient())
            {
                udp.EnableBroadcast = true;
                foreach (var mac in macs)
                {
                    var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
                    if (hex.Length != 12) continue;
                    var m = new byte[6];
                    for (int i = 0; i < 6; i++) m[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
                    var packet = new byte[102];
                    for (int i = 0; i < 6; i++) packet[i] = 0xFF;
                    for (int i = 1; i <= 16; i++) Buffer.BlockCopy(m, 0, packet, i * 6, 6);
                    foreach (var target in BroadcastTargets())
                    {
                        if (IPAddress.IsLoopback(target)) continue;
                        foreach (int port in new[] { 9, 7 })
                            try { udp.Send(packet, packet.Length, new IPEndPoint(target, port)); sent++; } catch { }
                    }
                }
            }
            return sent;
        }

        IEnumerable<IPAddress> BroadcastTargets()
        {
            var set = new HashSet<string> { "255.255.255.255" };
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) { set.Add("127.0.0.1"); continue; }
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    var b = new byte[4];
                    for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                    set.Add(new IPAddress(b).ToString());
                }
            }
            foreach (var h in staticHosts)
            {
                IPAddress addr;
                if (IPAddress.TryParse(h, out addr)) set.Add(addr.ToString());
                else
                {
                    try { foreach (var x in Dns.GetHostAddresses(h)) if (x.AddressFamily == AddressFamily.InterNetwork) set.Add(x.ToString()); }
                    catch { }
                }
            }
            return set.Select(IPAddress.Parse);
        }

        public Dictionary<string, object> Request(string ip, Dictionary<string, object> req, int timeoutSec)
        {
            var json = Proto.Json();
            using (var client = new TcpClient())
            {
                var ar = client.BeginConnect(ip, Proto.TcpPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(4000))
                    throw new Exception("Brak polaczenia z " + ip + ":" + Proto.TcpPort + " - agent wylaczony lub zapora.");
                client.EndConnect(ar);
                client.NoDelay = true;
                using (var stream = client.GetStream())
                {
                    stream.ReadTimeout = timeoutSec * 1000;
                    stream.WriteTimeout = 120000;
                    var reader = new StreamReader(stream, Proto.Utf8);
                    var writer = new StreamWriter(stream, Proto.Utf8);
                    writer.NewLine = "\n";
                    writer.AutoFlush = true;

                    var hello = json.DeserializeObject(reader.ReadLine() ?? "") as Dictionary<string, object>;
                    string nonce = Proto.Str(hello, "nonce", null);
                    if (nonce == null) throw new Exception("Niepoprawna odpowiedz agenta.");
                    bool agentEnc = Proto.Int(hello, "enc", 0) == 1;  // agents older than 1.1 have no encryption
                    string cnonce = Proto.RandomToken(24);
                    var auth = new Dictionary<string, object>();
                    auth["auth"] = Proto.Hmac(token, "auth|" + nonce);
                    auth["cnonce"] = cnonce;
                    auth["enc"] = agentEnc ? 1 : 0;
                    writer.WriteLine(json.Serialize(auth));
                    var authResp = json.DeserializeObject(reader.ReadLine() ?? "") as Dictionary<string, object>;
                    if (!Proto.Bool(authResp, "ok", false))
                        throw new Exception("Agent odrzucil uwierzytelnienie - inny token w config.json.");
                    SecureChannel channel = null;
                    if (agentEnc)
                    {
                        if (!Proto.SafeEquals(Proto.Str(authResp, "proof", ""), Proto.Hmac(token, "agent|" + nonce + "|" + cnonce)))
                            throw new Exception("Agent nie potwierdzil tokenu - mozliwe podszywanie sie.");
                        channel = new SecureChannel(token, nonce, cnonce, false);
                    }
                    LastEncrypted = channel != null;

                    string reqLine = json.Serialize(req);
                    writer.WriteLine(channel != null ? channel.Seal(reqLine) : reqLine);
                    string line = reader.ReadLine();
                    if (line == null) throw new Exception("Agent zamknal polaczenie.");
                    if (channel != null) line = channel.Open(line);
                    var resp = json.DeserializeObject(line) as Dictionary<string, object>;
                    if (resp == null) throw new Exception("Niepoprawna odpowiedz agenta.");
                    if (!Proto.Bool(resp, "ok", false)) throw new Exception(Proto.Str(resp, "error", "nieznany blad"));
                    return resp;
                }
            }
        }
    }
}
