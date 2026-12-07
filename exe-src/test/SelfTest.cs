using System;
using System.IO;
using System.Linq;

namespace URGacha
{
    // Self-test: runs exit probe + IP check sites against an existing proxy in the account (read-only)
    static class SelfTest
    {
        static void Main(string[] args)
        {
            Web.Init();
            var eng = new Engine();
            eng.Init(Settings.Load());
            Console.WriteLine("loggedIn=" + eng.LoggedIn);
            var acc = eng.RefreshAccount();
            Console.WriteLine("pro=" + eng.Pro + " slotLimit=" + eng.SlotLimit + " createPerMin=" + eng.CreatePerMin + " used=" + acc["used"]);
            var c = eng.AccountProxies.FirstOrDefault();
            if (c == null) { Console.WriteLine("no proxy in account"); return; }
            var pc = J.G(c, "proxy_client");
            var p = new ProxyItem { ClientId = J.S(c, "client_id"), Host = J.S(pc, "proxy_host"), Port = (int)J.N(pc, "http_proxy_port"), HttpsPort = (int)J.N(pc, "https_proxy_port"), Token = J.S(pc, "auth_token") };
            for (int i = 0; i < 3; i++)
            {
                long ms; var ip = Probe.ExitIp(p, 10000, out ms);
                Console.WriteLine("probe " + i + ": " + (ip ?? "FAIL") + " " + ms + "ms");
                p.Ip = ip ?? p.Ip;
            }
            var crit = new Criteria { ReqResidential = true, ReqNative = true, ReqNoBlacklist = true, ReqNotProxy = false, MaxRisk = 25 };
            var info = Sites.IpApi(p.Ip);
            Console.WriteLine("ip-api: " + J.S(info, "isp") + " | hosting=" + J.S(info, "hosting") + " | " + J.S(info, "countryCode") + " " + J.S(info, "regionName"));
            foreach (var sc in new[] { Sites.Ping0(p.Ip, crit), Sites.IPPure(p, crit, 10000), Sites.Scam(p.Ip, crit), Sites.ProxyCheck(p.Ip, crit) })
            {
                Console.WriteLine(sc.Title + ": pass=" + (sc.Pass.HasValue ? sc.Pass.Value.ToString() : "?") + " | " + sc.Summary + (sc.Error != null ? " | ERR " + sc.Error : "") + (sc.Fail != null ? " | " + sc.Fail : ""));
                foreach (var f in sc.Fields) Console.WriteLine("    " + f[0] + " = " + f[1]);
            }
            p.Isp = J.S(info, "isp"); p.Country = J.S(info, "countryCode"); p.Region = J.S(info, "regionName"); p.City = J.S(info, "city");
            Console.WriteLine("formats: " + Doc.Formats(p).Count + ", name=" + Doc.SafeName(p));
            Console.WriteLine("regions(US) top5: " + string.Join(", ", eng.Regions("018bab1d-60e8-27a7-3757-6b11fd7e747c").Take(5).Select(r => J.S(r, "region") + "=" + J.S(r, "count"))));
        }
    }
}
