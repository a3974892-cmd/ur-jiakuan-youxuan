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

[assembly: AssemblyTitle("UR家宽优选")]
[assembly: AssemblyProduct("UR家宽优选")]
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
                MessageBox.Show("程序出错：" + e.Message + "\n\n详细信息已写入：" + Paths.ErrorLog, "UR家宽优选", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
                // 已经开着：再打开一个窗口指向同一个实例
                try
                {
                    var url = File.ReadAllText(Paths.InstanceFile).Trim();
                    if (OpenUi(url) == null) Process.Start(url);
                }
                catch { MessageBox.Show("程序已经在运行了。", "UR家宽优选"); }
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
                // 调试用：只起服务，不开窗口；界面停止轮询 45 秒后退出
                WaitHeartbeat(srv);
                engine.Shutdown();
                try { File.Delete(Paths.InstanceFile); } catch { }
                return;
            }
            var proc = OpenUi(uiUrl);
            if (proc != null)
            {
                proc.WaitForExit();
                // 秒退说明被交给了已有的 Edge 进程：改用心跳判断窗口是否还开着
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

        // 用 Edge 的应用窗口模式打开界面（无地址栏，像独立软件）
        static Process OpenUi(string url)
        {
            string edge = FindEdge();
            if (edge == null) return null;
            string args = "--app=\"" + url + "\" --user-data-dir=\"" + Paths.EdgeProfile + "\" --window-size=1200,780 " +
                          "--no-first-run --no-default-browser-check --disable-background-timer-throttling " +
                          "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
                          "--disable-features=Translate,msEdgeSidebarV2,msHubApps --lang=zh-CN";
            try { return Process.Start(new ProcessStartInfo(edge, args) { UseShellExecute = false }); }
            catch { return null; }
        }
    }

    // ---------------------------------------------------------------- 本地服务（只监听 127.0.0.1，带随机密钥）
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
                    // 读请求头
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

                    // 防 DNS rebinding：Host 必须是本机
                    string host;
                    headers.TryGetValue("Host", out host);
                    if (host != "127.0.0.1:" + Port && host != "localhost:" + Port) { Send(ns, 403, "text/plain", Encoding.UTF8.GetBytes("forbidden")); return; }

                    if (path == "/" || path == "/index.html") { Send(ns, 200, "text/html; charset=utf-8", Resource("index.html")); return; }
                    if (path == "/icon.png" || path == "/favicon.ico") { Send(ns, 200, "image/png", Resource("icon.png")); return; }
                    if (path == "/font/n.woff2" || path == "/font/m.woff2") { Send(ns, 200, "font/woff2", Resource("font-" + path.Substring(6, 1) + ".woff2")); return; }
                    // 给 Clash Party 一键导入用的配置地址：路径里带随机 ID，只在本机可访问
                    if (path.StartsWith("/sub/") && path.EndsWith(".yaml"))
                    {
                        string sid = path.Substring(5, path.Length - 10);
                        string cid;
                        lock (subs) subs.TryGetValue(sid, out cid);
                        var item = cid == null ? null : eng.Store.Find(cid);
                        if (item == null) { Send(ns, 404, "text/plain", Encoding.UTF8.GetBytes("not found")); return; }
                        string ua; headers.TryGetValue("User-Agent", out ua);
                        eng.Log("ok", "客户端已下载配置「UR家宽-" + Doc.SafeName(item) + "」" + (string.IsNullOrEmpty(ua) ? "" : "（" + (ua.Length > 60 ? ua.Substring(0, 60) : ua) + "）"));
                        Send(ns, 200, "text/yaml; charset=utf-8", Encoding.UTF8.GetBytes(Doc.Yaml(new[] { item })),
                             "Content-Disposition: attachment; filename*=UTF-8''" + Uri.EscapeDataString("UR家宽-" + Doc.SafeName(item)) + "\r\n");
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

        readonly Dictionary<string, string> subs = new Dictionary<string, string>();   // 导入地址 ID → client_id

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
                        // 用授权码添加一个账号（可以添加多个，并行筛选）
                        string code = J.S(b, "code").Trim();
                        if (code.Length == 0) throw new Exception("先粘贴授权码");
                        var api = new UrApi();
                        string jwt = api.CodeLogin(code);
                        string key = api.CreateKey(jwt);
                        eng.AddAccount(key);
                        return eng.RefreshAccount();
                    }

                case "/api/login/key":
                    {
                        string key = J.S(b, "key").Trim();
                        if (key.Length == 0) throw new Exception("先粘贴 API Key");
                        try { eng.AddAccount(key); }
                        catch (Exception ex) { throw new Exception("这个 API Key 用不了，检查一下有没有复制完整（" + ex.Message + "）"); }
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
                        if (!eng.LoggedIn) throw new Exception("先完成账号授权");
                        eng.St.LastConfig = b;
                        eng.St.Save();
                        var cfg = RunConfig.From(b, eng.St);
                        if (cfg.LocationId.Length == 0) throw new Exception("先选国家/地区");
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
                        if (pid.Length < 10) throw new Exception("提供商ID 不对");
                        var cfg = new RunConfig { Country = "", ConfirmSec = 0, ProbeTimeoutMs = Math.Max(8, eng.St.ProbeTimeoutSec) * 1000 };
                        eng.Repin(pid, cfg);
                        return J.D("ok", true);
                    }

                case "/api/proxy/detail":
                    {
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("本地没有这个代理的记录，先点一次「检测」");
                        return eng.KnownDict(p);
                    }

                case "/api/settings":
                    eng.St.LocalProxy = J.S(b, "localProxy").Trim();
                    eng.St.OutDir = J.S(b, "outDir").Trim();
                    if (J.N(b, "probeTimeoutSec") >= 3) eng.St.ProbeTimeoutSec = (int)J.N(b, "probeTimeoutSec");
                    if (J.G(b, "confirmSec") != null) eng.St.ConfirmSec = Math.Max(0, (int)J.N(b, "confirmSec"));
                    Web.LocalProxy = eng.St.LocalProxy;
                    eng.St.Save();
                    eng.Log("info", "设置已保存" + (eng.St.LocalProxy.Length > 0 ? "，接口和测试都走本地梯子 " + eng.St.LocalProxy : "，直连"));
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
                        // 通用兜底：给一个本地订阅地址，粘贴到任意客户端的「订阅网址」里导入
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("找不到这个结果");
                        var rb = new byte[12];
                        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(rb);
                        string sid = BitConverter.ToString(rb).Replace("-", "").ToLowerInvariant();
                        lock (subs) subs[sid] = p.ClientId;
                        return J.D("url", "http://127.0.0.1:" + Port + "/sub/" + sid + ".yaml");
                    }

                case "/api/import":
                    {
                        // 一键导入到本机客户端：生成一个本地配置地址，用各客户端的 URL Scheme 唤起导入
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("找不到这个结果");
                        string client = J.S(b, "client");
                        var rb = new byte[12];
                        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(rb);
                        string sid = BitConverter.ToString(rb).Replace("-", "").ToLowerInvariant();
                        lock (subs) subs[sid] = p.ClientId;
                        string name = "UR家宽-" + Doc.SafeName(p);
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
                            default: throw new Exception("不支持的客户端：" + client);
                        }
                        // 未注册的协议 Windows 不会报错，而是弹「选择打开方式」，所以先查注册表
                        string proto = scheme.Substring(0, scheme.IndexOf(':'));
                        if (!ProtocolRegistered(proto))
                            throw new Exception("没有检测到 " + title + "（" + proto + ":// 导入协议未注册）。请先安装并打开过一次 " + title + "，或改用「复制后粘贴」的方式");
                        try { Process.Start(scheme); }
                        catch (Exception ex) { throw new Exception("唤起 " + title + " 失败：" + ex.Message); }
                        eng.Log("ok", "已发送到 " + title + "：几秒内日志出现「客户端已下载配置」即导入成功，到它的订阅/配置列表里切换到「" + name + "」");
                        eng.Log("dim", "如果没出现：客户端可能以管理员身份运行（开了虚拟网卡/TUN），收不到普通程序发来的导入请求。改用「一键导入 → 复制订阅链接」，粘贴到客户端的订阅网址里导入");
                        return J.D("ok", true, "client", title, "name", name);
                    }

                case "/api/doc":
                    {
                        var p = eng.Store.Find(J.S(b, "clientId"));
                        if (p == null) throw new Exception("找不到这个结果");
                        return J.D("text", Doc.FullText(p));
                    }
            }
            throw new Exception("未知接口 " + path);
        }
    }
}
