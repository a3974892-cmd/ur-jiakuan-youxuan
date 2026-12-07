using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace URGacha
{
    // ---------------------------------------------------------------- JSON helpers
    static class J
    {
        static readonly JavaScriptSerializer Js = Make();
        static JavaScriptSerializer Make()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 256;
            return s;
        }
        public static object Parse(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return Js.DeserializeObject(s); } catch { return null; }
        }
        public static string Ser(object o) { return Js.Serialize(o); }

        public static object G(object o, params string[] path)
        {
            foreach (var k in path)
            {
                var d = o as IDictionary<string, object>;
                if (d == null) return null;
                object v;
                if (!d.TryGetValue(k, out v)) return null;
                o = v;
            }
            return o;
        }
        public static string S(object o, params string[] path)
        {
            var v = G(o, path);
            return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture);
        }
        public static double N(object o, params string[] path)
        {
            var v = G(o, path);
            if (v == null) return 0;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return 0; }
        }
        public static bool B(object o, params string[] path)
        {
            var v = G(o, path);
            if (v is bool) return (bool)v;
            var s = Convert.ToString(v, CultureInfo.InvariantCulture);
            return s == "true" || s == "True" || s == "yes" || s == "1";
        }
        public static List<object> A(object o, params string[] path)
        {
            var v = path.Length > 0 ? G(o, path) : o;
            var l = new List<object>();
            if (v == null || v is string || v is IDictionary) return l;
            var e = v as IEnumerable;
            if (e == null) return l;
            foreach (var x in e) l.Add(x);
            return l;
        }
        public static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }
    }

    // ---------------------------------------------------------------- Paths
    static class Paths
    {
        public static readonly string AppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "URGacha");
        // Shared API Key file with the PowerShell script version
        public static readonly string KeyFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ur-gacha", "api_key.txt");
        public static readonly string ExeDir = AppDomain.CurrentDomain.BaseDirectory;
        public static string SettingsFile { get { return Path.Combine(AppData, "settings.json"); } }
        public static string AccountsFile { get { return Path.Combine(AppData, "accounts.json"); } }
        public static string CacheFile { get { return Path.Combine(AppData, "provider_cache.json"); } }
        public static string ResultsFile { get { return Path.Combine(AppData, "results.json"); } }
        public static string ErrorLog { get { return Path.Combine(AppData, "error.log"); } }
        public static string InstanceFile { get { return Path.Combine(AppData, "instance.txt"); } }
        public static string EdgeProfile { get { return Path.Combine(AppData, "ui"); } }
        public static void Ensure() { Directory.CreateDirectory(AppData); }

        public static void WriteUtf8(string path, string text, bool bom)
        {
            File.WriteAllText(path, text, new UTF8Encoding(bom));
        }
        public static void LogError(string text)
        {
            try { File.AppendAllText(ErrorLog, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + "\r\n", new UTF8Encoding(false)); } catch { }
        }
    }

    // ---------------------------------------------------------------- Settings
    class Settings
    {
        public string LocalProxy = "";
        public string OutDir = "";
        public int ProbeTimeoutSec = 8;
        public int ConfirmSec = 20;
        public object LastConfig;   // Last UI selection, stored and restored as-is

        public string EffectiveOutDir
        {
            get { return string.IsNullOrEmpty(OutDir) ? Path.Combine(Paths.ExeDir, "UR-Residential-Results") : OutDir; }
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(Paths.SettingsFile)) return s;
                var o = J.Parse(File.ReadAllText(Paths.SettingsFile, Encoding.UTF8));
                s.LocalProxy = J.S(o, "localProxy");
                s.OutDir = J.S(o, "outDir");
                if (J.N(o, "probeTimeoutSec") > 0) s.ProbeTimeoutSec = (int)J.N(o, "probeTimeoutSec");
                if (J.G(o, "confirmSec") != null) s.ConfirmSec = (int)J.N(o, "confirmSec");
                s.LastConfig = J.G(o, "lastConfig");
            }
            catch { }
            return s;
        }
        public void Save()
        {
            try { Paths.WriteUtf8(Paths.SettingsFile, J.Ser(ToDict()), false); } catch { }
        }
        public Dictionary<string, object> ToDict()
        {
            return J.D("localProxy", LocalProxy, "outDir", OutDir, "probeTimeoutSec", ProbeTimeoutSec,
                       "confirmSec", ConfirmSec, "lastConfig", LastConfig, "effectiveOutDir", EffectiveOutDir);
        }
    }

    // ---------------------------------------------------------------- Provider cache (reuse prior verdicts)
    class CacheRow { public string Kind, Ip, Isp; public DateTime Time; }

    class ProviderCache
    {
        readonly object lk = new object();
        Dictionary<string, CacheRow> map = new Dictionary<string, CacheRow>();

        public void Load()
        {
            try
            {
                if (!File.Exists(Paths.CacheFile)) return;
                var o = J.Parse(File.ReadAllText(Paths.CacheFile, Encoding.UTF8)) as IDictionary<string, object>;
                if (o == null) return;
                foreach (var kv in o)
                {
                    DateTime t;
                    if (!DateTime.TryParse(J.S(kv.Value, "time"), CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) continue;
                    if ((DateTime.Now - t).TotalDays > 8) continue;
                    map[kv.Key] = new CacheRow { Kind = J.S(kv.Value, "kind"), Ip = J.S(kv.Value, "ip"), Isp = J.S(kv.Value, "isp"), Time = t };
                }
            }
            catch { }
        }
        void Save()
        {
            try
            {
                var d = new Dictionary<string, object>();
                foreach (var kv in map)
                    d[kv.Key] = J.D("kind", kv.Value.Kind, "ip", kv.Value.Ip, "isp", kv.Value.Isp, "time", kv.Value.Time.ToString("s", CultureInfo.InvariantCulture));
                Paths.WriteUtf8(Paths.CacheFile, J.Ser(d), false);
            }
            catch { }
        }
        public void Put(string providerId, string kind, string ip, string isp)
        {
            if (string.IsNullOrEmpty(providerId)) return;
            lock (lk) { map[providerId] = new CacheRow { Kind = kind, Ip = ip, Isp = isp, Time = DateTime.Now }; Save(); }
        }
        public CacheRow Get(string providerId)
        {
            lock (lk) { CacheRow r; return map.TryGetValue(providerId, out r) ? r : null; }
        }
        public List<KeyValuePair<string, CacheRow>> All()
        {
            lock (lk) { return map.ToList(); }
        }
        // Decide whether to skip this provider on the current run
        public bool ShouldSkip(string providerId, Regex ispRe, bool skipOk)
        {
            var r = Get(providerId);
            if (r == null) return false;
            double h = (DateTime.Now - r.Time).TotalHours;
            switch (r.Kind)
            {
                case "bad": return h < 24 * 7;                        // Datacenter / high risk / blacklisted / wrong country
                case "isp": return h < 24 * 7 && ispRe != null && !ispRe.IsMatch(r.Isp ?? "");
                case "dead": return h < 6;
                case "unstable": return h < 24;
                case "site": return h < 24;                           // Failed IP check site
                case "ok": return skipOk;                             // Previously matched (already used)
            }
            return false;
        }
    }

    // ---------------------------------------------------------------- Single screened proxy
    class SiteCheck
    {
        public string Site, Title, Summary, Fail, Error;
        public bool? Pass;
        public List<string[]> Fields = new List<string[]>();
        public void F(string k, string v) { Fields.Add(new[] { k, v ?? "" }); }
        public Dictionary<string, object> ToDict()
        {
            return J.D("site", Site, "title", Title, "summary", Summary, "fail", Fail, "error", Error,
                       "pass", Pass.HasValue ? (object)Pass.Value : null,
                       "fields", Fields.Select(f => (object)J.D("k", f[0], "v", f[1])).ToList());
        }
        public static SiteCheck FromDict(object o)
        {
            var c = new SiteCheck { Site = J.S(o, "site"), Title = J.S(o, "title"), Summary = J.S(o, "summary"), Fail = J.S(o, "fail"), Error = J.S(o, "error") };
            if (J.G(o, "pass") != null) c.Pass = J.B(o, "pass");
            foreach (var f in J.A(o, "fields")) c.F(J.S(f, "k"), J.S(f, "v"));
            return c;
        }
    }

    class ProxyItem
    {
        public string ClientId, ProviderId, Host, Token, Tag, Source, Ip, Country, Region, City, Isp, Org, As, Status = "active", Note, AccountId = "", AccountLabel = "";
        public int Port, HttpsPort;
        public long LatencyMs;
        public bool Hosting, Mobile;
        public DateTime Time = DateTime.Now;
        public List<SiteCheck> Checks = new List<SiteCheck>();

        public string Geo { get { return (Country + " " + Region + " " + City).Trim(); } }

        public Dictionary<string, object> ToDict(bool withFormats)
        {
            var d = J.D("clientId", ClientId, "providerId", ProviderId, "host", Host, "port", Port, "httpsPort", HttpsPort,
                "token", Token, "tag", Tag, "source", Source, "ip", Ip, "country", Country, "region", Region, "city", City,
                "isp", Isp, "org", Org, "as", As, "status", Status, "note", Note, "latencyMs", LatencyMs,
                "hosting", Hosting, "mobile", Mobile, "time", Time.ToString("yyyy-MM-dd HH:mm:ss"), "accountId", AccountId, "accountLabel", AccountLabel,
                "checks", Checks.Select(c => (object)c.ToDict()).ToList());
            if (withFormats)
                d["formats"] = Doc.Formats(this).Select(f => (object)J.D("label", f[0], "value", f[1], "hint", f[2])).ToList();
            return d;
        }
        public static ProxyItem FromDict(object o)
        {
            var p = new ProxyItem
            {
                ClientId = J.S(o, "clientId"), ProviderId = J.S(o, "providerId"), Host = J.S(o, "host"), Port = (int)J.N(o, "port"),
                HttpsPort = (int)J.N(o, "httpsPort"), Token = J.S(o, "token"), Tag = J.S(o, "tag"), Source = J.S(o, "source"),
                Ip = J.S(o, "ip"), Country = J.S(o, "country"), Region = J.S(o, "region"), City = J.S(o, "city"), Isp = J.S(o, "isp"),
                Org = J.S(o, "org"), As = J.S(o, "as"), Status = J.S(o, "status"), Note = J.S(o, "note"),
                LatencyMs = (long)J.N(o, "latencyMs"), Hosting = J.B(o, "hosting"), Mobile = J.B(o, "mobile"),
                AccountId = J.S(o, "accountId"), AccountLabel = J.S(o, "accountLabel")
            };
            DateTime t;
            if (DateTime.TryParse(J.S(o, "time"), out t)) p.Time = t;
            foreach (var c in J.A(o, "checks")) p.Checks.Add(SiteCheck.FromDict(c));
            return p;
        }
    }

    // ---------------------------------------------------------------- Result store (local history of matched proxies)
    class ResultStore
    {
        readonly object lk = new object();
        public List<ProxyItem> Items = new List<ProxyItem>();
        public void Load()
        {
            try
            {
                if (!File.Exists(Paths.ResultsFile)) return;
                foreach (var o in J.A(J.Parse(File.ReadAllText(Paths.ResultsFile, Encoding.UTF8))))
                    Items.Add(ProxyItem.FromDict(o));
            }
            catch { }
        }
        public void Save()
        {
            lock (lk)
            {
                try { Paths.WriteUtf8(Paths.ResultsFile, J.Ser(Items.Select(i => (object)i.ToDict(false)).ToList()), false); } catch { }
            }
        }
        public void Upsert(ProxyItem p)
        {
            lock (lk)
            {
                Items.RemoveAll(x => x.ClientId == p.ClientId);
                Items.Add(p);
            }
            Save();
        }
        public ProxyItem Find(string clientId)
        {
            lock (lk) { return Items.FirstOrDefault(x => x.ClientId == clientId); }
        }
        public List<ProxyItem> Snapshot() { lock (lk) { return Items.ToList(); } }
    }

    // ---------------------------------------------------------------- Export formats and documentation
    static class Doc
    {
        // Returns [format label, value, hint]
        public static List<string[]> Formats(ProxyItem p)
        {
            string h = p.Host, tk = p.Token, nm = SafeName(p);
            string pt = p.Port.ToString();
            var l = new List<string[]>();
            l.Add(new[] { "host:port:user:pass", h + ":" + pt + ":" + tk + ":x", "Most common for panels & antidetect browsers" });
            l.Add(new[] { "user:pass@host:port", tk + ":x@" + h + ":" + pt, "Some antidetect browsers / tools" });
            l.Add(new[] { "host:port", h + ":" + pt, "Apps with separate username/password fields" });
            l.Add(new[] { "Username", tk, "Use x as password (not verified; blank also works)" });
            l.Add(new[] { "http://user:pass@host:port", "http://" + tk + ":x@" + h + ":" + pt, "Standard HTTP proxy URL" });
            l.Add(new[] { "v2rayN / v2rayNG Link", "http://" + tk + "@" + h + ":" + pt + "#" + nm, "Import from clipboard" });
            if (p.HttpsPort > 0)
                l.Add(new[] { "https://user:pass@host:port", "https://" + tk + ":x@" + h + ":" + p.HttpsPort, "TLS-encrypted proxy connection (port " + p.HttpsPort + ")" });
            l.Add(new[] { "Clash / Mihomo", "- {name: \"" + nm + "\", type: http, server: " + h + ", port: " + pt + ", username: \"" + tk + "\", password: \"x\", tls: false}", "Add under proxies:" });
            l.Add(new[] { "Clash Party Override (full)", ClashPartyOverride(p), "Override -> New YAML -> Paste -> Enable in subscription" });
            l.Add(new[] { "sing-box", "{\"type\": \"http\", \"tag\": \"" + nm + "\", \"server\": \"" + h + "\", \"server_port\": " + pt + ", \"username\": \"" + tk + "\", \"password\": \"x\"}", "Add to outbounds" });
            l.Add(new[] { "Surge", nm + " = http, " + h + ", " + pt + ", " + tk + ", x", "Add under [Proxy]" });
            l.Add(new[] { "Loon", nm + " = http," + h + "," + pt + "," + tk + ",\"x\"", "Add under [Proxy]" });
            l.Add(new[] { "Quantumult X", "http=" + h + ":" + pt + ", username=" + tk + ", password=x, tag=" + nm, "Add under [server_local]" });
            l.Add(new[] { "Xray (VPS Relay)", "{\"tag\": \"" + nm + "\", \"protocol\": \"http\", \"settings\": {\"servers\": [{\"address\": \"" + h + "\", \"port\": " + pt + ", \"users\": [{\"user\": \"" + tk + "\", \"pass\": \"x\"}]}]}}", "Add to outbounds and route traffic to it" });
            l.Add(new[] { "CLI Test (curl)", "curl.exe -s --proxy http://" + h + ":" + pt + " --proxy-user \"" + tk + ":x\" https://api.ipify.org", "Should return " + p.Ip });
            return l;
        }

        // Clash Party (Mihomo Party) YAML override: prepend proxy, group, and rules while keeping existing subscription
        public static string ClashPartyOverride(ProxyItem p)
        {
            string nm = SafeName(p);
            return "# UR Residential Selector: " + p.Ip + " (" + p.Isp + ")\n" +
                   "# If direct connection fails, append , dialer-proxy: \"Your-Upstream-Node\" after tls: false\n" +
                   "+proxies:\n" +
                   "  - {name: \"" + nm + "\", type: http, server: " + p.Host + ", port: " + p.Port + ", username: \"" + p.Token + "\", password: \"x\", tls: false}\n" +
                   "\n" +
                   "+proxy-groups:\n" +
                   "  - name: \"Residential-Exit\"\n" +
                   "    type: select\n" +
                   "    proxies: [\"" + nm + "\", \"DIRECT\"]\n" +
                   "\n" +
                   "+rules:\n" +
                   "  # Test rule: opening https://api.ipify.org should show " + p.Ip + "\n" +
                   "  - DOMAIN,api.ipify.org,Residential-Exit\n" +
                   "  # Add domains you want routed via this residential IP, for example:\n" +
                   "  # - DOMAIN-SUFFIX,chatgpt.com,Residential-Exit\n";
        }

        public static string SafeName(ProxyItem p)
        {
            string isp = Regex.Replace((p.Isp ?? "").Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "UR", "[^A-Za-z0-9]", "");
            if (isp.Length == 0) isp = "UR";
            string tail = "";
            var parts = (p.Ip ?? "").Split('.');
            if (parts.Length == 4) tail = parts[2] + "-" + parts[3];
            return ((p.Country ?? "UR") + "-" + isp + (tail.Length > 0 ? "-" + tail : "")).Trim('-');
        }

        public static string Yaml(IEnumerable<ProxyItem> list)
        {
            var sb = new StringBuilder();
            var items = list.ToList();
            sb.Append("mixed-port: 7890\nmode: rule\nproxies:\n");
            foreach (var p in items)
            {
                sb.Append("  - name: \"" + SafeName(p) + "\"\n    type: http\n    server: " + p.Host + "\n    port: " + p.Port +
                          "\n    username: \"" + p.Token + "\"\n    password: \"x\"\n    tls: false\n");
            }
            sb.Append("proxy-groups:\n  - name: \"UR-Residential\"\n    type: select\n    proxies:\n");
            foreach (var p in items) sb.Append("      - \"" + SafeName(p) + "\"\n");
            sb.Append("rules:\n  - MATCH,UR-Residential\n");
            return sb.ToString();
        }

        public static string FullText(ProxyItem p)
        {
            var sb = new StringBuilder();
            string line = new string('=', 64);
            sb.AppendLine(line);
            sb.AppendLine("  " + SafeName(p) + "    " + p.Ip + "    Generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine(line);
            sb.AppendLine();
            sb.AppendLine("[1. IP Quality]");
            sb.AppendLine("Exit IP     : " + p.Ip + "    " + p.Geo);
            sb.AppendLine("ISP         : " + p.Isp + " | " + p.Org + " | " + p.As);
            sb.AppendLine("Latency     : " + p.LatencyMs + " ms (single HTTPS request through proxy)");
            foreach (var c in p.Checks)
            {
                string verdict = c.Pass.HasValue ? (c.Pass.Value ? "PASS" : "FAIL") : "UNKNOWN";
                sb.AppendLine(Pad(c.Title, 12) + ": " + c.Summary + "  [" + verdict + "]");
            }
            sb.AppendLine("Manual Check: https://ping0.cc/ip/" + p.Ip);
            sb.AppendLine("              https://scamalytics.com/ip/" + p.Ip);
            sb.AppendLine();
            sb.AppendLine("[2. Basic Parameters] Used by all proxy clients");
            sb.AppendLine("Protocol    : HTTP (plaintext port, keep TLS disabled)");
            sb.AppendLine("Server      : " + p.Host);
            sb.AppendLine("Port        : " + p.Port);
            sb.AppendLine("Username    : " + p.Token);
            sb.AppendLine("Password    : x (not verified; blank works, use x if required)");
            sb.AppendLine();
            sb.AppendLine("[3. Connection Formats] Copy the line matching your client");
            sb.AppendLine();
            foreach (var f in Formats(p))
            {
                sb.AppendLine(f[0] + " (" + f[2] + ")");
                sb.AppendLine(f[1]);
                sb.AppendLine();
            }
            sb.AppendLine("[4. Client Import Guide]");
            sb.AppendLine("* FlClash / Clash Verge Rev / Mihomo Party: Import the .yaml file in the same folder, select it in proxy group UR-Residential, and enable System Proxy or TUN (tls must be false)");
            sb.AppendLine("* v2rayN / v2rayNG: Copy the 'v2rayN / v2rayNG Link' -> Import from clipboard; or manually add an HTTP server using [2]");
            sb.AppendLine("* Shadowrocket: Tap + -> Type HTTP -> Fill server, port, username, and password from [2]");
            sb.AppendLine("* Surge / Loon / Quantumult X: Add the matching line from [3] to your config");
            sb.AppendLine("* sing-box / NekoBox / Hiddify: Add an HTTP outbound manually using [2], or add the sing-box JSON block to outbounds");
            sb.AppendLine("* Panels / Antidetect Browsers: Choose HTTP proxy type and paste the 'host:port:user:pass' line");
            sb.AppendLine("* Firefox only: Settings -> Network Settings -> Manual proxy -> Fill HTTP Proxy server & port, check 'Also use this proxy for HTTPS', enter username and x when prompted");
            sb.AppendLine("* VPS Relay (Xray): Add the Xray JSON block to outbounds and add a routing rule pointing to it");
            sb.AppendLine();
            sb.AppendLine("[5. Post-Connection Verification]");
            sb.AppendLine("  https://api.ipify.org should display " + p.Ip + "; check https://browserleaks.com/ip for WebRTC IP leaks");
            sb.AppendLine();
            sb.AppendLine("[6. Maintenance]");
            sb.AppendLine("Source      : " + p.Source);
            sb.AppendLine("Provider ID : " + p.ProviderId);
            sb.AppendLine("client_id   : " + p.ClientId);
            sb.AppendLine("  - Do not delete this proxy (shown as 'resident proxy' on ur.io; the x button deletes it)");
            sb.AppendLine("  - Proxies idle for 30 days are permanently deactivated: run 'Check Exit' in 'My Proxies' at least once a month");
            sb.AppendLine("  - If the exit IP changes or the proxy is gone: re-pin using the Provider ID above in 'My Proxies' (the token will change)");
            sb.AppendLine("  - Exit IPs are not exclusive: other URnetwork users may share the same residential provider; check risk score before sensitive actions");
            sb.AppendLine("  - Keep your token private: do not share it publicly or in screenshots");
            return sb.ToString();
        }

        static string Pad(string s, int w)
        {
            int len = 0;
            foreach (var ch in s) len += ch > 0x2E80 ? 2 : 1;
            return s + new string(' ', Math.Max(1, w - len));
        }

        // Write files on match: detailed txt + single yaml + combined active yaml + v2rayN list
        public static string SaveFiles(ProxyItem p, IEnumerable<ProxyItem> allActive, string outDir)
        {
            Directory.CreateDirectory(outDir);
            string stamp = p.Time.ToString("yyyyMMdd_HHmmss");
            string baseName = "UR_" + SafeName(p) + "_" + stamp;
            string txt = Path.Combine(outDir, baseName + ".txt");
            Paths.WriteUtf8(txt, FullText(p).Replace("\r\n", "\n").Replace("\n", "\r\n"), true);
            Paths.WriteUtf8(Path.Combine(outDir, baseName + ".yaml"), Yaml(new[] { p }), false);
            var act = allActive.ToList();
            Paths.WriteUtf8(Path.Combine(outDir, "UR_FlClash_AllActive.yaml"), Yaml(act), false);
            Paths.WriteUtf8(Path.Combine(outDir, "UR_v2rayN_AllActive.txt"),
                string.Join("\r\n", act.Select(x => "http://" + x.Token + "@" + x.Host + ":" + x.Port + "#" + SafeName(x))) + "\r\n", false);
            return txt;
        }

        public static void Ledger(string outDir, ProxyItem p, string verdict, string reason)
        {
            try
            {
                Directory.CreateDirectory(outDir);
                string f = Path.Combine(outDir, "screening_log.csv");
                bool exists = File.Exists(f);
                var sb = new StringBuilder();
                if (!exists) sb.Append("Time,Tag,Source,client_id,Endpoint,ExitIP,LatencyMs,ISP,Location,Verdict,Reason\r\n");
                sb.Append(string.Join(",", new[] {
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), p.Tag, p.Source, p.ClientId, p.Host + ":" + p.Port, p.Ip,
                    p.LatencyMs > 0 ? p.LatencyMs.ToString() : "", p.Isp, p.Geo, verdict, reason }.Select(Csv)) + "\r\n");
                File.AppendAllText(f, sb.ToString(), new UTF8Encoding(!exists));
            }
            catch { }
        }
        static string Csv(string s)
        {
            s = s ?? "";
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }
}
