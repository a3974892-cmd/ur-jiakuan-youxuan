using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace URGacha
{
    // ---------------------------------------------------------------- Plain HTTP (APIs and IP check sites)
    static class Web
    {
        public static string LocalProxy = "";   // e.g. 127.0.0.1:7890; empty = system proxy / direct
        public const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

        public static void Init()
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.DefaultConnectionLimit = 64;
        }

        public static string Send(string method, string url, string body, string bearer, int timeoutMs, out int status, out string err)
        {
            status = 0; err = null;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.UserAgent = UA;
                req.Accept = "*/*";
                req.KeepAlive = false;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                if (!string.IsNullOrEmpty(LocalProxy)) req.Proxy = new WebProxy("http://" + LocalProxy);
                if (bearer != null) req.Headers["Authorization"] = "Bearer " + bearer;
                if (body != null)
                {
                    var b = Encoding.UTF8.GetBytes(body);
                    req.ContentType = "application/json";
                    req.ContentLength = b.Length;
                    using (var rs = req.GetRequestStream()) rs.Write(b, 0, b.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    status = (int)resp.StatusCode;
                    return ReadBody(resp);
                }
            }
            catch (WebException we)
            {
                var resp = we.Response as HttpWebResponse;
                if (resp != null)
                {
                    status = (int)resp.StatusCode;
                    string t = null;
                    try { t = ReadBody(resp); } catch { }
                    resp.Close();
                    err = "HTTP " + status;
                    return t;
                }
                err = we.Message;
                return null;
            }
            catch (Exception e) { err = e.Message; return null; }
        }

        static string ReadBody(HttpWebResponse resp)
        {
            using (var s = resp.GetResponseStream())
            using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd();
        }

        public static string Get(string url, int timeoutMs)
        {
            int st; string err;
            return Send("GET", url, null, null, timeoutMs, out st, out err);
        }
    }

    // ---------------------------------------------------------------- HTTPS over UR proxy (custom CONNECT with preemptive auth for accurate timing)
    class ProbeResult { public bool Ok; public int Status; public string Body; public long Ms; public string Error; }

    static class Probe
    {
        public static ProbeResult Https(string phost, int pport, string token, string host, string path, int timeoutMs)
        {
            var r = new ProbeResult();
            var sw = Stopwatch.StartNew();
            TcpClient tc = null;
            Stream top = null;
            try
            {
                string chost = phost; int cport = pport;
                bool viaLocal = !string.IsNullOrEmpty(Web.LocalProxy);
                if (viaLocal)
                {
                    var lp = Web.LocalProxy.Split(':');
                    chost = lp[0]; cport = int.Parse(lp[1]);
                }
                tc = new TcpClient();
                var ar = tc.BeginConnect(chost, cport, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) throw new TimeoutException("Connection timed out");
                tc.EndConnect(ar);
                tc.NoDelay = true;
                var ns = tc.GetStream();
                ns.ReadTimeout = timeoutMs; ns.WriteTimeout = timeoutMs;
                DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);

                if (viaLocal)
                {
                    Write(ns, "CONNECT " + phost + ":" + pport + " HTTP/1.1\r\nHost: " + phost + ":" + pport + "\r\n\r\n");
                    int c0 = StatusOf(ReadHeader(ns, deadline));
                    if (c0 != 200) throw new Exception("Local proxy CONNECT returned " + c0);
                }
                string auth = Convert.ToBase64String(Encoding.ASCII.GetBytes(token + ":x"));
                Write(ns, "CONNECT " + host + ":443 HTTP/1.1\r\nHost: " + host + ":443\r\nProxy-Authorization: Basic " + auth +
                          "\r\nUser-Agent: " + Web.UA + "\r\n\r\n");
                int c1 = StatusOf(ReadHeader(ns, deadline));
                if (c1 != 200) { r.Status = c1; throw new Exception("Proxy CONNECT returned " + c1); }

                var ssl = new SslStream(ns, false);
                ssl.ReadTimeout = timeoutMs; ssl.WriteTimeout = timeoutMs;
                ssl.AuthenticateAsClient(host, null, (SslProtocols)3072, false);
                top = ssl;
                Write(ssl, "GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nUser-Agent: " + Web.UA +
                           "\r\nAccept: */*\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n");
                byte[] all = ReadAll(ssl, deadline.AddMilliseconds(timeoutMs), 2 << 20);
                string raw = Encoding.UTF8.GetString(all);
                int sep = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (sep < 0) throw new Exception("Incomplete HTTP response");
                string head = raw.Substring(0, sep);
                string body = raw.Substring(sep + 4);
                r.Status = StatusOf(head);
                if (Regex.IsMatch(head, @"(?im)^transfer-encoding:\s*chunked")) body = Dechunk(body);
                r.Body = body;
                r.Ok = r.Status >= 200 && r.Status < 300;
                if (!r.Ok && r.Error == null) r.Error = "HTTP " + r.Status;
            }
            catch (Exception e) { r.Error = e.Message; }
            finally
            {
                r.Ms = sw.ElapsedMilliseconds;
                try { if (top != null) top.Dispose(); } catch { }
                try { if (tc != null) tc.Close(); } catch { }
            }
            return r;
        }

        // Probe exit IP; returns null on failure
        public static string ExitIp(ProxyItem p, int timeoutMs, out long ms)
        {
            var r = Https(p.Host, p.Port, p.Token, "api.ipify.org", "/", timeoutMs);
            ms = r.Ms;
            if (!r.Ok || r.Body == null) return null;
            string ip = r.Body.Trim();
            return Regex.IsMatch(ip, @"^\d{1,3}(\.\d{1,3}){3}$") ? ip : null;
        }

        static void Write(Stream s, string text)
        {
            var b = Encoding.ASCII.GetBytes(text);
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        static string ReadHeader(Stream s, DateTime deadline)
        {
            var ms = new MemoryStream();
            int state = 0;
            while (ms.Length < 32768)
            {
                if (DateTime.Now > deadline) throw new TimeoutException("Timed out waiting for proxy response");
                int b = s.ReadByte();
                if (b < 0) throw new IOException("Proxy closed connection");
                ms.WriteByte((byte)b);
                if ((state == 0 || state == 2) && b == '\r') state++;
                else if ((state == 1 || state == 3) && b == '\n') { state++; if (state == 4) break; }
                else state = b == '\r' ? 1 : 0;
            }
            return Encoding.ASCII.GetString(ms.ToArray());
        }

        static int StatusOf(string head)
        {
            var m = Regex.Match(head ?? "", @"^HTTP/\d(?:\.\d)?\s+(\d{3})");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        static byte[] ReadAll(Stream s, DateTime deadline, int max)
        {
            var ms = new MemoryStream();
            var buf = new byte[16384];
            int expect = -1, headerEnd = -1;
            while (ms.Length < max)
            {
                if (DateTime.Now > deadline) break;
                int n;
                try { n = s.Read(buf, 0, buf.Length); } catch (IOException) { break; }
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                if (headerEnd < 0)
                {
                    string sofar = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    int i = sofar.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        headerEnd = i + 4;
                        var m = Regex.Match(sofar.Substring(0, i), @"(?im)^content-length:\s*(\d+)");
                        if (m.Success) expect = int.Parse(m.Groups[1].Value);
                    }
                }
                if (headerEnd >= 0 && expect >= 0 && ms.Length >= headerEnd + expect) break;
            }
            return ms.ToArray();
        }

        static string Dechunk(string body)
        {
            var sb = new StringBuilder();
            int pos = 0;
            while (pos < body.Length)
            {
                int eol = body.IndexOf("\r\n", pos, StringComparison.Ordinal);
                if (eol < 0) break;
                int size;
                string hex = body.Substring(pos, eol - pos).Split(';')[0].Trim();
                if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out size) || size == 0) break;
                pos = eol + 2;
                if (pos + size > body.Length) { sb.Append(body.Substring(pos)); break; }
                sb.Append(body, pos, size);
                pos += size + 2;
            }
            return sb.ToString();
        }
    }

    // ---------------------------------------------------------------- URnetwork API
    class UrException : Exception { public UrException(string m) : base(m) { } }

    class UrApi
    {
        const string Base = "https://api.bringyour.com";
        public string Key = "";

        object Call(string method, string path, object body, string bearer)
        {
            string json = body == null ? null : J.Ser(body);
            for (int attempt = 1; ; attempt++)
            {
                int st; string err;
                string resp = Web.Send(method, Base + path, json, bearer, 60000, out st, out err);
                if (st == 0 && attempt < 3) { Thread.Sleep(1500); continue; }   // Retry transient connection drops
                if (st == 0) throw new UrException("Cannot reach URnetwork API (" + err + "). If direct access is blocked, set a local proxy in Settings.");
                if (st >= 400) throw new UrException("API " + path + " returned " + st + ": " + (resp ?? err));
                return J.Parse(resp);
            }
        }

        public List<object> Locations()
        {
            var r = Call("GET", "/network/provider-locations", null, null);
            return J.A(r, "locations").Where(x => J.S(x, "location_type") == "country").ToList();
        }

        public List<object> FindProviders(string locId, int count, IEnumerable<string> exclude)
        {
            var body = J.D("specs", new object[] { J.D("location_id", locId) }, "count", count, "exclude_client_ids", exclude.ToArray());
            var r = Call("POST", "/network/find-providers2", body, Key);
            if (J.G(r, "error") != null) throw new UrException("Provider enumeration rejected: " + J.S(r, "error", "message"));
            return J.A(r, "providers");
        }

        // Returns null if rejected; rejectMsg carries the reason
        public ProxyItem CreateProxy(Dictionary<string, object> connectId, out string rejectMsg)
        {
            rejectMsg = null;
            var body = J.D("proxy_config", J.D("initial_device_state", J.D("location", J.D("connect_location_id", connectId))));
            var r = Call("POST", "/network/auth-client", body, Key);
            if (J.G(r, "error") != null) { rejectMsg = J.S(r, "error", "message"); return null; }
            var pc = J.G(r, "proxy_config_result");
            if (pc == null) throw new UrException("CreateProxy response missing proxy_config_result");
            var p = new ProxyItem { Host = J.S(pc, "proxy_host"), Port = (int)J.N(pc, "http_proxy_port"), HttpsPort = (int)J.N(pc, "https_proxy_port"), Token = J.S(pc, "auth_token") };
            string url = J.S(pc, "http_proxy_url");
            if (url.Length > 0)
            {
                try { var u = new Uri(url); p.Host = u.Host; p.Port = u.Port; } catch { }
            }
            p.ClientId = J.S(r, "client_id");
            if (p.ClientId.Length == 0) p.ClientId = J.S(pc, "client_id");
            if (p.Host.Length == 0 || p.Port == 0 || p.Token.Length == 0 || p.ClientId.Length == 0)
                throw new UrException("CreateProxy response returned incomplete fields");
            return p;
        }

        public bool Remove(string clientId, out string err)
        {
            err = null;
            try
            {
                var r = Call("POST", "/network/remove-client", J.D("client_id", clientId), Key);
                if (J.G(r, "error") != null) { err = J.S(r, "error", "message"); return false; }
                return true;
            }
            catch (Exception e) { err = e.Message; return false; }
        }

        public object Proxies() { return Call("GET", "/network/proxies", null, Key); }
        public object NetworkUser()
        {
            var r = Call("GET", "/network/user", null, Key);
            var u = J.G(r, "network_user");
            if (u == null) throw new UrException("Failed to fetch account info: " + J.S(r, "error", "message"));
            return u;
        }

        public string CodeLogin(string code)
        {
            var r = Call("POST", "/auth/code-login", J.D("auth_code", code), null);
            string jwt = J.S(r, "by_jwt");
            if (jwt.Length == 0)
            {
                string m = J.S(r, "error", "message");
                throw new UrException("Auth code is invalid or expired (valid for 5 minutes); generate a new one and retry" + (m.Length > 0 ? ": " + m : ""));
            }
            return jwt;
        }

        public string CreateKey(string jwt)
        {
            var r = Call("POST", "/account/api-key", J.D("name", "ur-gacha-app-" + DateTime.Now.ToString("MMdd")), jwt);
            string k = J.S(r, "api_key");
            if (k.Length == 0) throw new UrException("Failed to create API Key: " + J.S(r, "error", "message"));
            return k;
        }
    }

    // ---------------------------------------------------------------- IP check sites
    class Criteria
    {
        public bool ReqResidential, ReqNative, ReqNoBlacklist, ReqNotProxy;
        public int MaxRisk = 101;      // 101 = unlimited
        public int MaxLatency;         // 0 = unlimited
    }

    static class Sites
    {
        public static readonly string[] Blacklists = { "Firehol", "IP2ProxyLite", "IPsum", "Spamhaus", "X4Bnet" };

        public static object IpApi(string ip)
        {
            for (int i = 0; i < 2; i++)
            {
                var t = Web.Get("http://ip-api.com/json/" + ip + "?fields=status,message,country,countryCode,regionName,city,isp,org,as,hosting,proxy,mobile", 15000);
                var o = J.Parse(t);
                if (J.S(o, "status") == "success") return o;
                Thread.Sleep(1500);
            }
            return null;
        }

        static string StripTags(string html)
        {
            string s = Regex.Replace(html ?? "", "<script.*?</script>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            s = Regex.Replace(s, "<[^>]+>", " ");
            s = WebUtility.HtmlDecode(s);
            return Regex.Replace(s, @"\s+", " ").Trim();
        }

        static string TranslatePing0RiskLabel(string lab)
        {
            if (string.IsNullOrEmpty(lab)) return "";
            if (lab.Contains("极度纯净")) return "Ultra Clean";
            if (lab.Contains("纯净")) return "Clean";
            if (lab.Contains("中性")) return "Neutral";
            if (lab.Contains("轻微")) return "Low Risk";
            if (lab.Contains("稍高")) return "Elevated";
            if (lab.Contains("极高")) return "Extreme Risk";
            if (lab.Contains("高")) return "High Risk";
            return lab;
        }

        // ping0.cc: IP type, risk score, native status, shared user count (source HTML is in Chinese)
        public static SiteCheck Ping0(string ip, Criteria c)
        {
            var r = new SiteCheck { Site = "ping0", Title = "ping0.cc" };
            string html = Web.Get("https://ping0.cc/ip/" + ip, 20000);
            if (string.IsNullOrEmpty(html) || html.IndexOf("line-iptype", StringComparison.Ordinal) < 0)
            {
                bool captcha = html != null && Regex.IsMatch(html, "Captcha|turnstile", RegexOptions.IgnoreCase);
                r.Error = captcha ? "Blocked by CAPTCHA (use manual check link on the result card)" : "No data returned";
                r.Summary = "Lookup failed"; return r;
            }
            Func<string, string> line = name =>
            {
                var m = Regex.Match(html, "<div class=\"line line-" + name + "\">.*?<div class=\"content\">(.*?)</div>\\s*</div>", RegexOptions.Singleline);
                return m.Success ? StripTags(m.Groups[1].Value) : "";
            };
            string type = line("iptype");
            string native = line("nativeip");
            string use = line("usecount");
            var rm = Regex.Match(html, "riskcurrent\"[^>]*><span class=\"value\">(\\d+)%</span><span class=\"lab\">\\s*([^<]+)");
            int risk = rm.Success ? int.Parse(rm.Groups[1].Value) : -1;
            string riskLab = rm.Success ? TranslatePing0RiskLabel(rm.Groups[2].Value.Trim()) : "";

            string typeShort = (type.Contains("家庭宽带") || type.IndexOf("Residential", StringComparison.OrdinalIgnoreCase) >= 0) ? "Residential" :
                               (type.Contains("IDC") || type.IndexOf("Datacenter", StringComparison.OrdinalIgnoreCase) >= 0) ? "IDC Datacenter" :
                               (type.Contains("商业") || type.IndexOf("Commercial", StringComparison.OrdinalIgnoreCase) >= 0) ? "Commercial" :
                               (type.Contains("移动") || type.Contains("手机") || type.IndexOf("Mobile", StringComparison.OrdinalIgnoreCase) >= 0) ? "Mobile" :
                               (type.Length > 16 ? type.Substring(0, 16) : type);
            string nativeShort = (native.Contains("原生") || native.IndexOf("Native", StringComparison.OrdinalIgnoreCase) >= 0) ? "Native IP" :
                                 (native.Contains("广播") || native.IndexOf("Broadcast", StringComparison.OrdinalIgnoreCase) >= 0) ? "Broadcast IP" : native;
            r.F("IP Type", typeShort);
            r.F("Risk Score", risk >= 0 ? (risk + "%" + (riskLab.Length > 0 ? " " + riskLab : "")) : "Unknown");
            r.F("Native", nativeShort);
            if (use.Length > 0) r.F("Shared Users", use);
            r.Summary = typeShort + " · Risk " + (risk >= 0 ? (risk + "%" + (riskLab.Length > 0 ? " " + riskLab : "")) : "?") + " · " + nativeShort;

            var fails = new List<string>();
            if (c.ReqResidential && typeShort != "Residential" && typeShort != "Mobile") fails.Add("Not residential (" + typeShort + ")");
            if (c.ReqNative && nativeShort != "Native IP") fails.Add("Not native (" + nativeShort + ")");
            if (c.MaxRisk <= 100 && risk > c.MaxRisk) fails.Add("Risk " + risk + "% > " + c.MaxRisk + "%");
            r.Pass = fails.Count == 0;
            if (fails.Count > 0) r.Fail = "ping0: " + string.Join(", ", fails);
            return r;
        }

        // IPPure: queried through the proxy to inspect the actual exit IP
        public static SiteCheck IPPure(ProxyItem p, Criteria c, int timeoutMs)
        {
            var r = new SiteCheck { Site = "ippure", Title = "IPPure" };
            var pr = Probe.Https(p.Host, p.Port, p.Token, "my.ippure.com", "/v1/info", Math.Max(timeoutMs, 12000));
            var o = pr.Ok ? J.Parse(pr.Body) : null;
            if (o == null) { r.Error = "Lookup failed (" + (pr.Error ?? "no data") + ")"; r.Summary = "Lookup failed"; return r; }
            string seen = J.S(o, "ip");
            if (seen.Length > 0 && seen != p.Ip) { r.Error = "Observed IP " + seen + " does not match exit IP"; r.Summary = "Exit IP mismatch"; return r; }
            int fraud = J.G(o, "fraudScore") == null ? -1 : (int)J.N(o, "fraudScore");
            bool resi = J.B(o, "isResidential");
            bool bcast = J.B(o, "isBroadcast");
            r.F("Fraud Score", fraud >= 0 ? fraud.ToString() : "Unknown");
            r.F("Residential", resi ? "Yes" : "No");
            r.F("Native", bcast ? "No (Broadcast IP)" : "Yes");
            r.Summary = "Fraud " + (fraud >= 0 ? fraud.ToString() : "?") + " · " + (resi ? "Residential" : "Non-residential") + " · " + (bcast ? "Broadcast" : "Native");
            var fails = new List<string>();
            if (c.ReqResidential && !resi) fails.Add("Not residential");
            if (c.ReqNative && bcast) fails.Add("Broadcast IP (non-native)");
            if (c.MaxRisk <= 100 && fraud > c.MaxRisk) fails.Add("Fraud score " + fraud + " > " + c.MaxRisk);
            r.Pass = fails.Count == 0;
            if (fails.Count > 0) r.Fail = "IPPure: " + string.Join(", ", fails);
            return r;
        }

        // Scamalytics: fraud score, blacklists, proxy/datacenter flags
        public static SiteCheck Scam(string ip, Criteria c)
        {
            var r = new SiteCheck { Site = "scam", Title = "Scamalytics" };
            string html = Web.Get("https://scamalytics.com/ip/" + ip, 25000);
            if (string.IsNullOrEmpty(html)) { r.Error = "Lookup failed"; r.Summary = "Lookup failed"; return r; }
            int score = -1;
            var m = Regex.Match(html, @"Fraud Score:\s*(\d+)");
            if (!m.Success) m = Regex.Match(html, "\"score\"\\s*:\\s*\"?(\\d+)");
            if (m.Success) score = int.Parse(m.Groups[1].Value);
            var yes = Regex.Matches(html, "<th>([^<]+)</th>\\s*<td><div class=\"risk yes\">").Cast<Match>().Select(x => x.Groups[1].Value.Trim()).ToList();
            var bl = yes.Where(y => Blacklists.Any(b => y.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            var proxyFlags = yes.Where(y => Regex.IsMatch(y, "VPN|Tor|Proxy", RegexOptions.IgnoreCase)).ToList();
            bool server = yes.Any(y => y.Equals("Server", StringComparison.OrdinalIgnoreCase) || y.IndexOf("Datacenter", StringComparison.OrdinalIgnoreCase) >= 0);
            r.F("Fraud Score", score >= 0 ? score.ToString() : "Unknown");
            r.F("Blacklists", bl.Count == 0 ? "All No" : string.Join(", ", bl));
            r.F("Proxy Flags", proxyFlags.Count == 0 ? "None" : string.Join(", ", proxyFlags));
            if (server) r.F("Datacenter Flag", "Server = Yes");
            r.Summary = "Fraud " + (score >= 0 ? score.ToString() : "?") + " · Blacklists " + (bl.Count == 0 ? "Clean" : bl.Count + " hit(s)") +
                        (proxyFlags.Count > 0 ? " · Flags " + string.Join("/", proxyFlags) : "");
            var fails = new List<string>();
            if (c.MaxRisk <= 100 && score > c.MaxRisk) fails.Add("Fraud score " + score + " > " + c.MaxRisk);
            if (c.ReqNoBlacklist && bl.Count > 0) fails.Add("Blacklisted on " + string.Join(", ", bl));
            if (c.ReqNotProxy && proxyFlags.Count > 0) fails.Add("Flagged as " + string.Join(", ", proxyFlags));
            if (c.ReqResidential && server) fails.Add("Flagged as datacenter");
            if (score < 0 && bl.Count == 0 && yes.Count == 0) { r.Error = "Could not parse page data"; r.Summary = "Lookup failed"; return r; }
            r.Pass = fails.Count == 0;
            if (fails.Count > 0) r.Fail = "Scamalytics: " + string.Join(", ", fails);
            return r;
        }

        // proxycheck.io: proxy detection, IP type, risk score
        public static SiteCheck ProxyCheck(string ip, Criteria c)
        {
            var r = new SiteCheck { Site = "proxycheck", Title = "proxycheck.io" };
            var o = J.Parse(Web.Get("https://proxycheck.io/v2/" + ip + "?vpn=1&asn=1&risk=1", 20000));
            string st = J.S(o, "status");
            var d = J.G(o, ip);
            if (d == null || (st != "ok" && st != "warning"))
            {
                r.Error = "Lookup failed" + (J.S(o, "message").Length > 0 ? ": " + J.S(o, "message") : " (free tier is ~100 queries/day)");
                r.Summary = "Lookup failed"; return r;
            }
            string proxy = J.S(d, "proxy"), type = J.S(d, "type");
            int risk = J.G(d, "risk") == null ? -1 : (int)J.N(d, "risk");
            r.F("Proxy", proxy == "yes" ? "Yes" : "No");
            r.F("Type", type);
            r.F("Risk Score", risk >= 0 ? risk.ToString() : "Unknown");
            r.Summary = type + " · Risk " + (risk >= 0 ? risk.ToString() : "?") + " · " + (proxy == "yes" ? "Detected as proxy" : "Not proxy");
            var fails = new List<string>();
            bool resiType = Regex.IsMatch(type, "Residential|Wireless", RegexOptions.IgnoreCase);
            if (c.ReqResidential && type.Length > 0 && !resiType) fails.Add("Type " + type);
            if (c.ReqNotProxy && proxy == "yes") fails.Add("Detected as proxy");
            if (c.MaxRisk <= 100 && risk > c.MaxRisk) fails.Add("Risk score " + risk + " > " + c.MaxRisk);
            r.Pass = fails.Count == 0;
            if (fails.Count > 0) r.Fail = "proxycheck: " + string.Join(", ", fails);
            return r;
        }
    }
}
