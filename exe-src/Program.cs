using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("UR Residential Selector")]
[assembly: AssemblyProduct("UR Residential Selector")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace URGacha
{
    static class Program
    {
        public const string Version = "1.0.0";

        [STAThread]
        static void Main()
        {
            try { Run(); }
            catch (Exception e)
            {
                Paths.LogError(e.ToString());
                MessageBox.Show("Application error: " + e.Message + "\n\nDetails written to: " + Paths.ErrorLog, "UR Residential Selector", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        static void Run()
        {
            Paths.Ensure();
            Web.Init();

            bool created;
            var mtx = new Mutex(true, "Local\\URGacha_SingleInstance", out created);
            if (!created)
            {
                // Already running: open another window pointing to the same instance
                try
                {
                    var url = File.ReadAllText(Paths.InstanceFile).Trim();
                    if (OpenUi(url) == null) Process.Start(url);
                }
                catch { MessageBox.Show("Application is already running.", "UR Residential Selector"); }
                return;
            }

            var st = Settings.Load();
            var engine = new Engine();
            engine.Init(st);
            var srv = new Server(engine);
            srv.Start();
            string uiUrl = "http://127.0.0.1:" + srv.Port + "/?k=" + srv.Secret;
            File.WriteAllText(Paths.InstanceFile, uiUrl);

            var started = DateTime.Now;
            if (Environment.GetCommandLineArgs().Contains("--no-ui"))
            {
                // Debug mode: start server only without UI; exit 45s after polling stops
                WaitHeartbeat(srv);
                engine.Shutdown();
                try { File.Delete(Paths.InstanceFile); } catch { }
                return;
            }
            var proc = OpenUi(uiUrl);
            if (proc != null)
            {
                proc.WaitForExit();
                // Immediate exit means handoff to an existing Edge process: track window liveness via heartbeat
                if ((DateTime.Now - started).TotalSeconds < 8) WaitHeartbeat(srv);
            }
            else
            {
                Process.Start(uiUrl);
                WaitHeartbeat(srv);
            }
            engine.Shutdown();
            try { File.Delete(Paths.InstanceFile); } catch { }
            GC.KeepAlive(mtx);
        }

        static void WaitHeartbeat(Server srv)
        {
            var begin = DateTime.Now;
            while (true)
            {
                Thread.Sleep(2000);
                bool everPolled = srv.LastPoll > begin;
                if (!everPolled && (DateTime.Now - begin).TotalMinutes > 3) return;
                if (everPolled && (DateTime.Now - srv.LastPoll).TotalSeconds > 45) return;
            }
        }

        static string FindEdge()
        {
            var cands = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) + @"\Microsoft\Edge\Application\msedge.exe",
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\Microsoft\Edge\Application\msedge.exe",
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Microsoft\Edge\Application\msedge.exe",
            };
            return cands.FirstOrDefault(File.Exists);
        }

        // Open UI in Microsoft Edge app mode (no address bar, standalone window feel)
        static Process OpenUi(string url)
        {
            string edge = FindEdge();
            if (edge == null) return null;
            string args = "--app=\"" + url + "\" --user-data-dir=\"" + Paths.EdgeProfile + "\" --window-size=1220,780 " +
                          "--no-first-run --no-default-browser-check --disable-background-timer-throttling " +
                          "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
                          "--disable-features=Translate,msEdgeSidebarV2,msHubApps --lang=en-US";
            try { return Process.Start(new ProcessStartInfo(edge, args) { UseShellExecute = false }); }
            catch { return null; }
        }
    }

    // ---------------------------------------------------------------- Local HTTP server (127.0.0.1 only, random API secret)
    class Server
    {
        readonly Engine eng;
        TcpListener listener;
        public int Port;
        public string Secret;
        public DateTime LastPoll = DateTime.MinValue;

        public Server(Engine e) { eng = e; }

        public void Start()
        {
            var b = new byte[18];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            Secret = Convert.ToBase64String(b).Replace('+', 'A').Replace('/', 'B').TrimEnd('=');
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            new Thread(() =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); } catch { return; }
                    ThreadPool.QueueUserWorkItem(_ => Handle(c));
                }
            }) { IsBackground = true }.Start();
        }

        void Handle(TcpClient c)
        {
            try
            {
                using (c)
                {
                    var ns = c.GetStream();
                    ns.ReadTimeout = 20000;
                    // Read request headers
                    var hdr = new MemoryStream();
                    int state = 0;
                    while (hdr.Length < 65536)
                    {
                        int x = ns.ReadByte();
                        if (x < 0) return;
                        hdr.WriteByte((byte)x);
                        if ((state == 0 || state == 2) && x == '\r') state++;
                        else if ((state == 1 || state == 3) && x == '\n') { state++; if (state == 4) break; }
                        else state = x == '\r' ? 1 : 0;
                    }
                    var lines = Encoding.UTF8.GetString(hdr.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var first = lines[0].Split(' ');
                    if (first.Length < 2) return;
                    string method = first[0], target = first[1];
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in lines.Skip(1))
                    {
                        int i = l.IndexOf(':');
                        if (i > 0) headers[l.Substring(0, i).Trim()] = l.Substring(i + 1).Trim();
                    }
                    string body = "";
                    string cl;
                    if (headers.TryGetValue("Content-Length", out cl))
                    {
                        int n = int.Parse(cl);
                        var buf = new byte[n];
                        int got = 0;
                        while (got < n) { int r = ns.Read(buf, got, n - got); if (r <= 0) break; got += r; }
                        body = Encoding.UTF8.GetString(buf, 0, got);
                    }
                    string path = target, query = "";
                    int q = target.IndexOf('?');
                    if (q >= 0) { path = target.Substring(0, q); query = target.Substring(q + 1); }

                    // Prevent DNS rebinding: Host must be loopback
                    string host;
                    headers.TryGetValue("Host", out host);
                    if (host != "127.0.0.1:" + Port && host != "localhost:" + Port) { Send(ns, 403, "text/plain", Encoding.UTF8.GetBytes("forbidden")); return; }

                    if (path == "/" || path == "/index.html") { Send(ns, 200, "text/html; charset=utf-8", Resource("index.html")); return; }
                    if (path == "/icon.png" || path == "/favicon.ico") { Send(ns, 200, "image/png", Resource("icon.png")); return; }
                    if (path == "/font/n.woff2" || path == "/font/m.woff2") { Send(ns, 200, "font/woff2", Resource("font-" + path.Substring(6, 1) + ".woff2")); return; }
                    // Local subscription URL for one-click client import: random ID, loopback only
                    if (path.StartsWith("/sub/") && path.EndsWith(".yaml"))
                    {
                        string sid = path.Substring(5, path.Length - 10);
                        string cid;
                        lock (subs) subs.TryGetValue(sid, out cid);
                        var item = cid == null ? null : eng.Store.Find(cid);
                        if (item == null) { Send(ns, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
                        string ua; headers.TryGetValue("User-Agent", out ua);
                        eng.Log("ok", "Client downloaded config \"UR-Residential-" + Doc.SafeName(item) + "\"" + (string.IsNullOrEmpty(ua) ? "" : " (" + (ua.Length > 60 ? ua.Substring(0, 60) : ua) + ")"));
                        Send(ns, 200, "text/yaml; charset=utf-8", Encoding.UTF8.GetBytes(Doc.Yaml(new[] { item })),
                             "Content-Disposition: attachment; filename*=UTF-8''" + Uri.EscapeDataString("UR-Residential-" + Doc.SafeName(item)) + "\r\n");
                        return;
                    }
                    if (path.StartsWith("/api/"))
                    {
                        string key;
                        headers.TryGetValue("X-Key", out key);
                        if (key != Secret) { Send(ns, 403, "application/json", Encoding.UTF8.GetBytes("{\"error\":\"forbidden\"}")); return; }
                        object result;
                        int code = 200;
                        try { result = Api(path, query, J.Parse(body)); }
                        catch (Exception e) { code = 200; result = J.D("error", e.Message); }
                        Send(ns, code, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(J.Ser(result)));
                        return;
                    }
                    Send(ns, 404, "text/plain", Encoding.UTF8.GetBytes("not found"));
                }
            }
            catch (Exception e) { Paths.LogError("server: " + e.Message); }
        }

        static byte[] Resource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) return new byte[0];
                var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        readonly Dictionary<string, string> subs = new Dictionary<string, string>();   // Import URL ID -> client_id

        static bool ProtocolRegistered(string proto)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(proto))
                {
                    if (k == null || k.GetValue("URL Protocol") == null) return false;
                    using (var c = k.OpenSubKey(@"shell\open\command")) return c != null && Convert.ToString(c.GetValue("")).Length > 0;
                }
            }
            catch { return false; }
        }

        static void Send(Stream ns, int code, string type, byte[] data, string extraHeaders = "")
        {
            string head = "HTTP/1.1 " + code + " " + (code == 200 ? "OK" : "Error") + "\r\nContent-Type: " + type +
                          "\r\nContent-Length: " + data.Length + "\r\nCache-Control: no-store\r\n" + extraHeaders + "Connection: close\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            ns.Write(hb, 0, hb.Length);
            ns.Write(data, 0, data.Length);
            ns.Flush();
        }

        static string Q(string query, string name)
        {
            foreach (var kv in query.Split('&'))
            {
                var p = kv.Split(new[] { '=' }, 2);
                if (p[0] == name) return p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "";
            }
            return "";
        }

        object Api(string path, string query, object b)
        {
            switch (path)
            {
                case "/api/init":
                    return J.D("version", Program.Version, "loggedIn", eng.LoggedIn, "settings", eng.St.ToDict(),
                               "keyFile", Paths.KeyFile, "running", eng.Running);

                case "/api/state":
                    LastPoll = DateTime.Now;
                    long since; long.TryParse(Q(query, "since"), out since);
                    return eng.State(since);

                case "/api/login/open":
                    Process.Start("https://ur.io/app/account/settings");
                    return J.D("ok", true);

                case "/api/login/code":
                    {
                        // Add an account via auth code (multiple accounts supported for parallel screening)
                        string code = J.S(b, "code").Trim();
                        if (code.Length == 0) throw new Exception("Please paste an auth code first");
                        var api = new UrApi();
                        string jwt = api.CodeLogin(code);
                        string key = api.CreateKey(jwt);
                        eng.AddAccount(key);
                        return eng.RefreshAccount();
                    }

                case "/api/login/key":
                    {
                        string key = J.S(b, "key").Trim();
                        if (key.Length == 0) throw new Exception("Please paste an API Key first");
                        try { eng.AddAccount(key); }
                        catch (Exception ex) { throw new Exception("This API Key is invalid; check that it was copied completely (" + ex.Message + ")"); }
                        return eng.RefreshAccount();
                    }

                case "/api/account/remove":
                    eng.RemoveAccount(J.S(b, "id"));
                    return eng.AccountInfo();

                case "/api/account/enable":
                    eng.SetEnabled(J.S(b, "id"), J.B(b, "enabled"));
                    return eng.AccountInfo();

                case "/api/account":
                    if (!eng.LoggedIn) return J.D("loggedIn", false);
                    return eng.RefreshAccount();

                case "/api/locations":
                    return J.D("locations", eng.GetLocations().Select(l => (object)J.D(
                        "id", J.S(l, "location_id"), "code", J.S(l, "country_code").ToUpperInvariant(),
                        "name", J.S(l, "name"), "count", (int)J.N(l, "provider_count"))).OrderByDescending(x => (int)((Dictionary<string, object>)x)["count"]).ToList());

                case "/api/regions":
                    if (!eng.LoggedIn) return J.D("regions", new object[0]);
                    return J.D("regions", eng.Regions(J.S(b, "locationId")));

                case "/api/start":
                    {
                        if (!eng.LoggedIn) throw new Exception("Please authorize an account first");
                        eng.St.LastConfig = b;
                        eng.St.Save();
                        var cfg = RunConfig.From(b, eng.St);
                        if (cfg.LocationId.Length == 0) throw new Exception("Please select a country / region first");
                        eng.Start(cfg);
                        return J.D("ok", true);
                    }

                case "/api/stop":
                    eng.Stop();
                    return J.D("ok", true);

                case "/api/decide":
                    eng.Decide(J.S(b, "action"));
                    return J.D("ok", true);

                case "/api/result/hide":
                    return J.D("hidden", eng.HideResults(J.S(b, "clientId")));

                case "/api/result/discard":
                    eng.Discard(J.S(b, "clientId"));
                    return J.D("ok", true);

                case "/api/proxy/check":
                    return eng.CheckProxy(J.S(b, "clientId"));

                case "/api/proxy/remove":
                    eng.RemoveProxy(J.S(b, "clientId"));
                    return eng.AccountInfo();

                case "/api/proxy/repin":
                    {
                        string pid = J.S(b, "providerId").Trim();
                        if (pid.Length < 10) throw new Exception("Invalid Provider ID");
                        var cfg = new RunConfig { Country = "", ConfirmSec = 0, ProbeTimeoutMs = Math.Max(8, eng.St.ProbeTimeoutSec) * 1000 };
                        eng.Repin(pid, cfg);
                        return J.D("ok", true);
                    }

                case "/api/proxy/detail":
                    {
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("No local record for this proxy yet; click 'Check Exit' first");
                        return eng.KnownDict(p);
                    }

                case "/api/settings":
                    eng.St.LocalProxy = J.S(b, "localProxy").Trim();
                    eng.St.OutDir = J.S(b, "outDir").Trim();
                    if (J.N(b, "probeTimeoutSec") >= 3) eng.St.ProbeTimeoutSec = (int)J.N(b, "probeTimeoutSec");
                    if (J.G(b, "confirmSec") != null) eng.St.ConfirmSec = Math.Max(0, (int)J.N(b, "confirmSec"));
                    Web.LocalProxy = eng.St.LocalProxy;
                    eng.St.Save();
                    eng.Log("info", "Settings saved" + (eng.St.LocalProxy.Length > 0 ? "; routing API & probes via local proxy " + eng.St.LocalProxy : "; using direct connection"));
                    return eng.St.ToDict();

                case "/api/openfolder":
                    {
                        string dir = eng.St.EffectiveOutDir;
                        Directory.CreateDirectory(dir);
                        Process.Start("explorer.exe", "\"" + dir + "\"");
                        return J.D("ok", true);
                    }

                case "/api/openurl":
                    {
                        string u = J.S(b, "url");
                        if (u.StartsWith("https://")) Process.Start(u);
                        return J.D("ok", true);
                    }

                case "/api/sublink":
                    {
                        // Universal fallback: local subscription URL to paste into any client's subscription box
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("Result not found");
                        var rb = new byte[12];
                        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(rb);
                        string sid = BitConverter.ToString(rb).Replace("-", "").ToLowerInvariant();
                        lock (subs) subs[sid] = p.ClientId;
                        return J.D("url", "http://127.0.0.1:" + Port + "/sub/" + sid + ".yaml");
                    }

                case "/api/import":
                    {
                        // One-click import to local client via URL scheme
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("Result not found");
                        string client = J.S(b, "client");
                        var rb = new byte[12];
                        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(rb);
                        string sid = BitConverter.ToString(rb).Replace("-", "").ToLowerInvariant();
                        lock (subs) subs[sid] = p.ClientId;
                        string name = "UR-Residential-" + Doc.SafeName(p);
                        string u = Uri.EscapeDataString("http://127.0.0.1:" + Port + "/sub/" + sid + ".yaml");
                        string n = Uri.EscapeDataString(name);
                        string scheme, title;
                        switch (client)
                        {
                            case "clashparty": scheme = "mihomo://install-config?url=" + u + "&name=" + n; title = "Clash Party"; break;
                            case "verge": scheme = "clash://install-config?url=" + u + "&name=" + n; title = "Clash Verge Rev"; break;
                            case "flclash": scheme = "flclash://install-config?url=" + u + "&name=" + n; title = "FlClash"; break;
                            case "cfw": scheme = "clash://install-config?url=" + u + "&name=" + n; title = "Clash for Windows"; break;
                            case "hiddify": scheme = "hiddify://import/" + Uri.UnescapeDataString(u) + "#" + n; title = "Hiddify"; break;
                            case "karing": scheme = "karing://install-config?url=" + u + "&name=" + n; title = "Karing"; break;
                            default: throw new Exception("Unsupported client: " + client);
                        }
                        // Check registry first because Windows pops up "Choose an app" for unregistered protocols
                        string proto = scheme.Substring(0, scheme.IndexOf(':'));
                        if (!ProtocolRegistered(proto))
                            throw new Exception(title + " was not detected (" + proto + ":// protocol is not registered). Install and open " + title + " once, or use 'Copy Subscription URL' instead.");
                        try { Process.Start(scheme); }
                        catch (Exception ex) { throw new Exception("Failed to launch " + title + ": " + ex.Message); }
                        eng.Log("ok", "Sent to " + title + ": wait for 'Client downloaded config' in the log, then select \"" + name + "\" in your client's profiles");
                        eng.Log("dim", "If nothing happens: your client may be running as Administrator (TUN mode) and blocking standard-user URL launches. Use 'Import -> Copy Subscription URL' and paste it into your client instead.");
                        return J.D("ok", true, "client", title, "name", name);
                    }

                case "/api/doc":
                    {
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("Result not found");
                        return J.D("text", Doc.FullText(p));
                    }
            }
            throw new Exception("Unknown API endpoint " + path);
        }
    }
}
