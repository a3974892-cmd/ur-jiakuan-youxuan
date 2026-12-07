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
    // ---------------------------------------------------------------- JSON 小工具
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

    // ---------------------------------------------------------------- 路径
    static class Paths
    {
        public static readonly string AppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "URGacha");
        // 和脚本版共用同一个 API Key 文件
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

    // ---------------------------------------------------------------- 设置
    class Settings
    {
        public string LocalProxy = "";
        public string OutDir = "";
        public int ProbeTimeoutSec = 8;
        public int ConfirmSec = 20;
        public object LastConfig;   // 界面上次的选择，原样存回给界面

        public string EffectiveOutDir
        {
            get { return string.IsNullOrEmpty(OutDir) ? Path.Combine(Paths.ExeDir, "UR家宽优选结果") : OutDir; }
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

    // ---------------------------------------------------------------- 提供商缓存（测过的结论下次直接用）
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
        // 这次要不要跳过这个提供商
        public bool ShouldSkip(string providerId, Regex ispRe, bool skipOk)
        {
            var r = Get(providerId);
            if (r == null) return false;
            double h = (DateTime.Now - r.Time).TotalHours;
            switch (r.Kind)
            {
                case "bad": return h < 24 * 7;                        // 机房/高风险/黑名单/国家不符
                case "isp": return h < 24 * 7 && ispRe != null && !ispRe.IsMatch(r.Isp ?? "");
                case "dead": return h < 6;
                case "unstable": return h < 24;
                case "site": return h < 24;                           // 检测网站没过
                case "ok": return skipOk;                             // 以前抽到过（已用）
            }
            return false;
        }
    }

    // ---------------------------------------------------------------- 一次抽到的代理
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

    // ---------------------------------------------------------------- 结果库（本地记住抽到过的代理）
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

    // ---------------------------------------------------------------- 各种格式的地址 + 说明文档
    static class Doc
    {
        // 返回 [格式名, 内容, 说明]
        public static List<string[]> Formats(ProxyItem p)
        {
            string h = p.Host, tk = p.Token, nm = SafeName(p);
            string pt = p.Port.ToString();
            var l = new List<string[]>();
            l.Add(new[] { "地址:端口:用户名:密码", h + ":" + pt + ":" + tk + ":x", "面板、指纹浏览器最常用" });
            l.Add(new[] { "用户名:密码@地址:端口", tk + ":x@" + h + ":" + pt, "部分指纹浏览器 / 工具" });
            l.Add(new[] { "地址:端口", h + ":" + pt, "用户名、密码分开填的软件" });
            l.Add(new[] { "用户名", tk, "密码填 x（代理不校验密码，留空也行）" });
            l.Add(new[] { "http://用户名:密码@地址:端口", "http://" + tk + ":x@" + h + ":" + pt, "通用 HTTP 代理链接" });
            l.Add(new[] { "v2rayN / v2rayNG 链接", "http://" + tk + "@" + h + ":" + pt + "#" + nm, "从剪贴板导入" });
            if (p.HttpsPort > 0)
                l.Add(new[] { "https://用户名:密码@地址:端口", "https://" + tk + ":x@" + h + ":" + p.HttpsPort, "TLS 加密连到代理（端口 " + p.HttpsPort + "）" });
            l.Add(new[] { "Clash / Mihomo", "- {name: \"" + nm + "\", type: http, server: " + h + ", port: " + pt + ", username: \"" + tk + "\", password: \"x\", tls: false}", "加到 proxies: 下面" });
            l.Add(new[] { "Clash Party 覆写（整段）", ClashPartyOverride(p), "覆写 → 新建 YAML → 粘贴 → 在订阅里启用" });
            l.Add(new[] { "sing-box", "{\"type\": \"http\", \"tag\": \"" + nm + "\", \"server\": \"" + h + "\", \"server_port\": " + pt + ", \"username\": \"" + tk + "\", \"password\": \"x\"}", "加到 outbounds" });
            l.Add(new[] { "Surge", nm + " = http, " + h + ", " + pt + ", " + tk + ", x", "加到 [Proxy]" });
            l.Add(new[] { "Loon", nm + " = http," + h + "," + pt + "," + tk + ",\"x\"", "加到 [Proxy]" });
            l.Add(new[] { "Quantumult X", "http=" + h + ":" + pt + ", username=" + tk + ", password=x, tag=" + nm, "加到 [server_local]" });
            l.Add(new[] { "Xray（VPS 中继）", "{\"tag\": \"" + nm + "\", \"protocol\": \"http\", \"settings\": {\"servers\": [{\"address\": \"" + h + "\", \"port\": " + pt + ", \"users\": [{\"user\": \"" + tk + "\", \"pass\": \"x\"}]}]}}", "加到 outbounds，再加路由指向它" });
            l.Add(new[] { "命令行测试", "curl.exe -s --proxy http://" + h + ":" + pt + " --proxy-user \"" + tk + ":x\" https://api.ipify.org", "返回 " + p.Ip + " 就是通的" });
            return l;
        }

        // Clash Party（Mihomo Party）YAML 覆写：节点 + 代理组 + 规则，追加到原订阅前面，机场照常用
        public static string ClashPartyOverride(ProxyItem p)
        {
            string nm = SafeName(p);
            return "# UR家宽优选：" + p.Ip + "（" + p.Isp + "）\n" +
                   "# 国内直连不通时，在 tls: false 后面加 , dialer-proxy: \"机场节点名\"\n" +
                   "+proxies:\n" +
                   "  - {name: \"" + nm + "\", type: http, server: " + p.Host + ", port: " + p.Port + ", username: \"" + p.Token + "\", password: \"x\", tls: false}\n" +
                   "\n" +
                   "+proxy-groups:\n" +
                   "  - name: \"家宽出口\"\n" +
                   "    type: select\n" +
                   "    proxies: [\"" + nm + "\", \"DIRECT\"]\n" +
                   "\n" +
                   "+rules:\n" +
                   "  # 测试用：打开 https://api.ipify.org 显示 " + p.Ip + " 即成功\n" +
                   "  - DOMAIN,api.ipify.org,家宽出口\n" +
                   "  # 按需添加要走家宽的网站，例如：\n" +
                   "  # - DOMAIN-SUFFIX,chatgpt.com,家宽出口\n";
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
            sb.Append("proxy-groups:\n  - name: \"UR-家宽\"\n    type: select\n    proxies:\n");
            foreach (var p in items) sb.Append("      - \"" + SafeName(p) + "\"\n");
            sb.Append("rules:\n  - MATCH,UR-家宽\n");
            return sb.ToString();
        }

        public static string FullText(ProxyItem p)
        {
            var sb = new StringBuilder();
            string line = new string('=', 64);
            sb.AppendLine(line);
            sb.AppendLine("  " + SafeName(p) + "    " + p.Ip + "    生成于 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine(line);
            sb.AppendLine();
            sb.AppendLine("【一、成色】");
            sb.AppendLine("出口 IP     : " + p.Ip + "    " + p.Geo);
            sb.AppendLine("运营商      : " + p.Isp + " | " + p.Org + " | " + p.As);
            sb.AppendLine("延迟        : " + p.LatencyMs + " ms（经代理访问一次 HTTPS 的耗时）");
            foreach (var c in p.Checks)
            {
                string verdict = c.Pass.HasValue ? (c.Pass.Value ? "通过" : "未通过") : "未知";
                sb.AppendLine(Pad(c.Title, 12) + ": " + c.Summary + "  [" + verdict + "]");
            }
            sb.AppendLine("人工复核    : https://ping0.cc/ip/" + p.Ip);
            sb.AppendLine("              https://scamalytics.com/ip/" + p.Ip);
            sb.AppendLine();
            sb.AppendLine("【二、基本参数】所有客户端都是这几样");
            sb.AppendLine("类型        : HTTP（明文端口，不要开 TLS）");
            sb.AppendLine("服务器      : " + p.Host);
            sb.AppendLine("端口        : " + p.Port);
            sb.AppendLine("用户名      : " + p.Token);
            sb.AppendLine("密码        : x（代理不校验密码，留空也行；有的软件不许空就填 x）");
            sb.AppendLine();
            sb.AppendLine("【三、各种格式的地址】软件要求什么格式，就复制那个格式下面的一整行");
            sb.AppendLine();
            foreach (var f in Formats(p))
            {
                sb.AppendLine(f[0] + "（" + f[2] + "）");
                sb.AppendLine(f[1]);
                sb.AppendLine();
            }
            sb.AppendLine("【四、各客户端怎么导入】");
            sb.AppendLine("▸ FlClash / Clash Verge Rev / Mihomo Party：导入同目录的 .yaml 文件，代理组 UR-家宽 里选它，打开系统代理或 TUN（tls 必须是 false）");
            sb.AppendLine("▸ v2rayN / v2rayNG：复制「v2rayN 链接」→ 从剪贴板导入；不认就手动添加 HTTP 服务器，照【二】填");
            sb.AppendLine("▸ Shadowrocket：右上角 + → 类型 HTTP → 照【二】填地址、端口、用户、密码");
            sb.AppendLine("▸ Surge / Loon / Quantumult X：把【三】里对应那一行加到配置里");
            sb.AppendLine("▸ sing-box / NekoBox / Hiddify：手动加 HTTP 节点照【二】填，或把 sing-box 那段加进 outbounds");
            sb.AppendLine("▸ 面板 / 指纹浏览器：代理类型选 HTTP，粘贴「地址:端口:用户名:密码」那一行");
            sb.AppendLine("▸ Firefox 单独走：设置 → 网络设置 → 手动代理 → HTTP 代理填服务器和端口，勾「也将此代理用于 HTTPS」，弹窗填用户名和 x");
            sb.AppendLine("▸ VPS 中继（Xray）：把 Xray 那段加进 outbounds，再加一条 routing 规则指向它");
            sb.AppendLine();
            sb.AppendLine("【五、连上之后检查】");
            sb.AppendLine("  https://api.ipify.org 显示 " + p.Ip + " 就对了；https://browserleaks.com/ip 看 WebRTC 有没有漏真实 IP");
            sb.AppendLine();
            sb.AppendLine("【六、维护】");
            sb.AppendLine("来源        : " + p.Source);
            sb.AppendLine("提供商ID    : " + p.ProviderId);
            sb.AppendLine("client_id   : " + p.ClientId);
            sb.AppendLine("  - 别删这个代理（ur.io 代理页里显示为 resident proxy，右边的 × 就是删除）");
            sb.AppendLine("  - 30 天不用会被服务端永久作废：每月至少在「我的代理」里点一次检测");
            sb.AppendLine("  - 出口变了 / 代理没了：「我的代理」里用上面的提供商ID 重新固定；重新固定后 token 会变");
            sb.AppendLine("  - IP 不是独占的：同一户家宽别的 UR 用户也可能在用，重要操作前先看一眼风险分");
            sb.AppendLine("  - token 就是钥匙：别发群、别截图外传");
            return sb.ToString();
        }

        static string Pad(string s, int w)
        {
            int len = 0;
            foreach (var ch in s) len += ch > 0x2E80 ? 2 : 1;
            return s + new string(' ', Math.Max(1, w - len));
        }

        // 合格后写文件：明细 txt + 单个 yaml + 汇总 yaml + v2rayN
        public static string SaveFiles(ProxyItem p, IEnumerable<ProxyItem> allActive, string outDir)
        {
            Directory.CreateDirectory(outDir);
            string stamp = p.Time.ToString("yyyyMMdd_HHmmss");
            string baseName = "UR_" + SafeName(p) + "_" + stamp;
            string txt = Path.Combine(outDir, baseName + ".txt");
            Paths.WriteUtf8(txt, FullText(p).Replace("\r\n", "\n").Replace("\n", "\r\n"), true);
            Paths.WriteUtf8(Path.Combine(outDir, baseName + ".yaml"), Yaml(new[] { p }), false);
            var act = allActive.ToList();
            Paths.WriteUtf8(Path.Combine(outDir, "UR_FlClash_全部可用.yaml"), Yaml(act), false);
            Paths.WriteUtf8(Path.Combine(outDir, "UR_v2rayN_全部可用.txt"),
                string.Join("\r\n", act.Select(x => "http://" + x.Token + "@" + x.Host + ":" + x.Port + "#" + SafeName(x))) + "\r\n", false);
            return txt;
        }

        public static void Ledger(string outDir, ProxyItem p, string verdict, string reason)
        {
            try
            {
                Directory.CreateDirectory(outDir);
                string f = Path.Combine(outDir, "筛选记录.csv");
                bool exists = File.Exists(f);
                var sb = new StringBuilder();
                if (!exists) sb.Append("时间,编号,来源,client_id,端点,出口IP,延迟ms,运营商,位置,结论,原因\r\n");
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
