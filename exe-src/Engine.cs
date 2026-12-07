using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace URGacha
{
    class LogLine { public long Seq; public string Time, Level, Text; }

    class RunConfig
    {
        public string Country = "US", LocationId = "", CountryName = "", RegionFilter = "", Mode = "pin";
        public Regex IspRe;                 // null = 不限
        public string IspDesc = "不限";
        public Regex PreferRe;              // 运营商覆盖区，优先试
        public HashSet<string> Sites = new HashSet<string>();
        public Criteria Crit = new Criteria();
        public int MaxDraws = 300, ConfirmSec = 20, ProbeTimeoutMs = 8000, MaxProviders = 1000;
        public bool SkipUsed = true;        // 跳过以前测过的提供商（不合格的 + 抽到过的）

        public static RunConfig From(object o, Settings st)
        {
            var c = new RunConfig();
            c.Country = J.S(o, "country").ToUpperInvariant();
            c.LocationId = J.S(o, "locationId");
            c.CountryName = J.S(o, "countryName");
            c.RegionFilter = J.S(o, "region");
            c.Mode = J.S(o, "mode") == "random" ? "random" : "pin";
            var parts = new List<string>(); var names = new List<string>(); var regions = new List<string>();
            foreach (var i in J.A(o, "isps"))
            {
                if (J.S(i, "match").Length > 0) { parts.Add("(?:" + J.S(i, "match") + ")"); names.Add(J.S(i, "name")); }
                if (J.S(i, "regions").Length > 0) regions.AddRange(J.S(i, "regions").Split('|'));
            }
            foreach (var kw in J.S(o, "customIsp").Split(new[] { '|', ',', '，' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (kw.Trim().Length == 0) continue;
                parts.Add(Regex.Escape(kw.Trim())); names.Add(kw.Trim());
            }
            if (parts.Count > 0) { c.IspRe = new Regex(string.Join("|", parts), RegexOptions.IgnoreCase); c.IspDesc = string.Join(" + ", names); }
            var reg = regions.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
            if (reg.Count > 0) c.PreferRe = new Regex("^(?:" + string.Join("|", reg.Select(Regex.Escape)) + ")$", RegexOptions.IgnoreCase);
            foreach (var s in J.A(o, "sites")) c.Sites.Add(Convert.ToString(s));
            c.Crit.ReqResidential = J.B(o, "reqResidential");
            c.Crit.ReqNative = J.B(o, "reqNative");
            c.Crit.ReqNoBlacklist = J.B(o, "reqNoBlacklist");
            c.Crit.ReqNotProxy = J.B(o, "reqNotProxy");
            c.Crit.MaxRisk = J.G(o, "maxRisk") == null ? 101 : (int)J.N(o, "maxRisk");
            c.Crit.MaxLatency = (int)J.N(o, "maxLatency");
            if (J.N(o, "maxDraws") > 0) c.MaxDraws = (int)J.N(o, "maxDraws");
            c.ConfirmSec = st.ConfirmSec;
            if (J.G(o, "confirmSec") != null) c.ConfirmSec = Math.Max(0, (int)J.N(o, "confirmSec"));
            c.ProbeTimeoutMs = Math.Max(3, st.ProbeTimeoutSec) * 1000;
            c.SkipUsed = J.G(o, "skipUsed") == null || J.B(o, "skipUsed");
            return c;
        }
    }

    class Prompt { public string Type, Title, Message, ClientId; public List<string[]> Buttons = new List<string[]>(); }

    // ---------------------------------------------------------------- 一个 URnetwork 账号
    class Account
    {
        public string Id = "", Label = "", Key = "", Error = "";
        public bool Enabled = true, Pro, Refreshed;
        public int SlotLimit = 1, CreatePerMin = 5;
        public readonly UrApi Api = new UrApi();
        public List<object> Proxies = new List<object>();
        // 本轮运行用
        public int OccupiedAtStart;
        public readonly List<DateTime> CreateTimes = new List<DateTime>();
        public ProxyItem Current;                     // 正在测、还没确认的
        public int FreeAtStart { get { return Math.Max(0, SlotLimit - OccupiedAtStart); } }
    }

    class Engine
    {
        public readonly object Lk = new object();
        readonly UrApi pubApi = new UrApi();                        // 不需要登录的接口
        public readonly ProviderCache Cache = new ProviderCache();
        public readonly ResultStore Store = new ResultStore();
        public Settings St;

        // 账号（可多个并行）
        public readonly List<Account> Accounts = new List<Account>();
        public bool LoggedIn { get { lock (Lk) return Accounts.Count > 0; } }
        public bool Pro { get { lock (Lk) return Accounts.Any(a => a.Enabled && a.Pro); } }

        // 日志
        readonly List<LogLine> logs = new List<LogLine>();
        long seq;

        // 运行状态
        public bool Running, Paused;
        public string Phase = "待机";
        public Prompt CurPrompt;
        public DateTime StartedAt, EndedAt;
        public Dictionary<string, int> Stats = new Dictionary<string, int>();
        public List<string> SessionIds = new List<string>();     // 本轮合格的 client_id
        public string LastConfigDesc = "";
        volatile bool stopReq;
        string decision;
        readonly AutoResetEvent decisionEvt = new AutoResetEvent(false);
        readonly ManualResetEvent stopEvt = new ManualResetEvent(false);

        // 提供商 / 地区缓存
        readonly Dictionary<string, Tuple<DateTime, List<object>>> provCache = new Dictionary<string, Tuple<DateTime, List<object>>>();
        List<object> locations;

        // 本轮共享的候选队列
        readonly object qLk = new object();
        Queue<object> queue;
        readonly Queue<object> retryQ = new Queue<object>();
        Dictionary<string, int> batchBad;
        HashSet<string> batchOk, skippedBatch;
        int drawCounter;

        public void Init(Settings st)
        {
            St = st;
            Web.LocalProxy = st.LocalProxy ?? "";
            Log("step", "UR家宽优选 v" + Program.Version + " 已启动");
            Log("dim", "结果保存目录：" + st.EffectiveOutDir + (Web.LocalProxy.Length > 0 ? "；走本地梯子 " + Web.LocalProxy : ""));
            Cache.Load();
            Store.Load();
            LoadAccounts();
        }

        // ------------------------------------------------------------ 日志
        public void Log(string level, string text)
        {
            lock (Lk)
            {
                logs.Add(new LogLine { Seq = ++seq, Time = DateTime.Now.ToString("HH:mm:ss"), Level = level, Text = text });
                if (logs.Count > 4000) logs.RemoveRange(0, 1000);
            }
        }
        public List<object> LogsSince(long since)
        {
            lock (Lk) { return logs.Where(l => l.Seq > since).Select(l => (object)J.D("seq", l.Seq, "t", l.Time, "lv", l.Level, "x", l.Text)).ToList(); }
        }
        public long LastSeq { get { lock (Lk) return seq; } }
        void Stat(string k) { lock (Lk) { int v; Stats.TryGetValue(k, out v); Stats[k] = v + 1; } }

        // ------------------------------------------------------------ 账号：保存 / 添加 / 移除
        static string Protect(string s)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
        }
        static string Unprotect(string b64)
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(b64), null, DataProtectionScope.CurrentUser));
        }

        void LoadAccounts()
        {
            lock (Lk)
            {
                Accounts.Clear();
                try
                {
                    if (File.Exists(Paths.AccountsFile))
                    {
                        foreach (var o in J.A(J.Parse(File.ReadAllText(Paths.AccountsFile, Encoding.UTF8))))
                        {
                            try
                            {
                                var a = new Account { Id = J.S(o, "id"), Label = J.S(o, "label"), Key = Unprotect(J.S(o, "key")), Enabled = J.G(o, "enabled") == null || J.B(o, "enabled") };
                                a.Api.Key = a.Key;
                                Accounts.Add(a);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                // 兼容脚本版 / 旧版：只有 api_key.txt 时导入为第一个账号
                if (Accounts.Count == 0 && File.Exists(Paths.KeyFile))
                {
                    try
                    {
                        string k = File.ReadAllText(Paths.KeyFile).Trim();
                        if (k.Length > 0) { var a = new Account { Id = "key-" + ShortHash(k), Label = "账号 1", Key = k }; a.Api.Key = k; Accounts.Add(a); SaveAccounts(); }
                    }
                    catch { }
                }
            }
        }

        void SaveAccounts()
        {
            lock (Lk)
            {
                try
                {
                    Paths.WriteUtf8(Paths.AccountsFile, J.Ser(Accounts.Select(a => (object)J.D("id", a.Id, "label", a.Label, "key", Protect(a.Key), "enabled", a.Enabled)).ToList()), false);
                    // 脚本版仍读 api_key.txt：写第一个账号
                    if (Accounts.Count > 0)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Paths.KeyFile));
                        File.WriteAllText(Paths.KeyFile, Accounts[0].Key, new UTF8Encoding(false));
                    }
                    else if (File.Exists(Paths.KeyFile)) File.Delete(Paths.KeyFile);
                }
                catch (Exception e) { Log("warn", "保存账号失败：" + e.Message); }
            }
        }

        static string ShortHash(string s)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").Substring(0, 12).ToLowerInvariant();
        }

        // 用 API Key 添加账号（会先验证）；同一账号重复添加则更新 Key
        public Account AddAccount(string key)
        {
            var a = new Account { Key = key };
            a.Api.Key = key;
            var u = a.Api.NetworkUser();                 // 验证 Key + 拿账号名
            string uid = J.S(u, "user_id");
            string label = J.S(u, "user_auth");
            if (label.Length == 0) label = J.S(u, "network_name");
            a.Id = uid.Length > 0 ? uid : "key-" + ShortHash(key);
            RefreshOne(a);
            if (a.Error.Length > 0) throw new Exception("这个 API Key 用不了：" + a.Error);
            lock (Lk)
            {
                var old = Accounts.FirstOrDefault(x => x.Id == a.Id || x.Key == key);
                if (old != null)
                {
                    old.Key = key; old.Api.Key = key; old.Id = a.Id;
                    if (label.Length > 0) old.Label = label;
                    a = old;
                    Log("info", Alias(a) + "（" + Mask(a.Label) + "）已存在，已更新它的 API Key");
                }
                else
                {
                    a.Label = label.Length > 0 ? label : "账号 " + (Accounts.Count + 1);
                    Accounts.Add(a);
                    Log("ok", "已添加" + Alias(a) + "（" + Mask(a.Label) + "）：" + (a.Pro ? "Pro" : "免费版") + "，" + a.SlotLimit + " 个代理槽");
                }
            }
            SaveAccounts();
            return a;
        }

        public void RemoveAccount(string id)
        {
            if (Running) throw new Exception("正在筛选，请先停止");
            lock (Lk)
            {
                var a = Accounts.FirstOrDefault(x => x.Id == id);
                if (a == null) return;
                string al = Alias(a) + "（" + Mask(a.Label) + "）";
                Accounts.Remove(a);
                Log("warn", "已移除" + al + "（只是从本程序移除，账号里的代理不受影响；其余账号会重新编号）");
            }
            SaveAccounts();
        }

        public void SetEnabled(string id, bool on)
        {
            if (Running) throw new Exception("正在筛选，请先停止");
            lock (Lk) { var a = Accounts.FirstOrDefault(x => x.Id == id); if (a != null) a.Enabled = on; }
            SaveAccounts();
        }

        void RefreshOne(Account a)
        {
            try
            {
                var r = a.Api.Proxies();
                a.Pro = J.B(r, "plan", "pro");
                a.SlotLimit = a.Pro ? 20 : 1;
                a.CreatePerMin = a.Pro ? 20 : 5;
                a.Proxies = J.A(r, "clients").Where(c => J.G(c, "proxy_client") != null).ToList();
                a.Error = ""; a.Refreshed = true;
                // 补全旧账号的名字
                if (a.Label.StartsWith("账号 ") || a.Id.StartsWith("key-"))
                {
                    try
                    {
                        var u = a.Api.NetworkUser();
                        string lb = J.S(u, "user_auth"); if (lb.Length == 0) lb = J.S(u, "network_name");
                        if (lb.Length > 0) a.Label = lb;
                        if (J.S(u, "user_id").Length > 0) a.Id = J.S(u, "user_id");
                    }
                    catch { }
                }
            }
            catch (Exception e) { a.Error = e.Message; }
        }

        public Dictionary<string, object> RefreshAccount()
        {
            List<Account> list;
            lock (Lk) list = Accounts.ToList();
            string before = string.Join("|", list.Select(a => a.Id + a.Label));
            var ths = list.Select(a => new Thread(() => RefreshOne(a)) { IsBackground = true }).ToList();
            ths.ForEach(t => t.Start());
            ths.ForEach(t => t.Join(70000));
            if (string.Join("|", list.Select(a => a.Id + a.Label)) != before) SaveAccounts();
            return AccountInfo();
        }

        public Dictionary<string, object> AccountInfo()
        {
            List<Account> list;
            lock (Lk) list = Accounts.ToList();
            var proxies = new List<object>();
            foreach (var a in list)
            {
                foreach (var c in a.Proxies.ToList())
                {
                    string id = J.S(c, "client_id");
                    var known = Store.Find(id);
                    var pc = J.G(c, "proxy_client");
                    string host = J.S(pc, "proxy_host"); int port = (int)J.N(pc, "http_proxy_port");
                    string url = J.S(pc, "http_proxy_url");
                    if (url.Length > 0) { try { var u = new Uri(url); host = u.Host; port = u.Port; } catch { } }
                    proxies.Add(J.D("clientId", id, "host", host, "port", port, "created", J.S(c, "create_time"),
                        "accountId", a.Id, "accountLabel", Alias(a), "known", known != null ? KnownDict(known) : null));
                }
            }
            var en = list.Where(a => a.Enabled).ToList();
            return J.D("loggedIn", list.Count > 0, "pro", en.Any(a => a.Pro),
                "slotLimit", en.Sum(a => a.SlotLimit), "createPerMin", en.Sum(a => a.CreatePerMin), "used", en.Sum(a => a.Proxies.Count),
                "accounts", list.Select(a => (object)J.D("id", a.Id, "no", Alias(a), "label", Mask(a.Label), "enabled", a.Enabled, "pro", a.Pro,
                    "slotLimit", a.SlotLimit, "createPerMin", a.CreatePerMin, "used", a.Proxies.Count, "error", a.Error, "refreshed", a.Refreshed)).ToList(),
                "proxies", proxies);
        }

        // 日志和界面只显示「账号1」「账号2」；账号名打码成「sa******」
        public string Alias(Account a) { lock (Lk) { int i = Accounts.IndexOf(a); return i >= 0 ? "账号" + (i + 1) : "账号"; } }
        public string AliasById(string id) { lock (Lk) { var a = Accounts.FirstOrDefault(x => x.Id == id); return a == null ? "" : Alias(a); } }
        public Dictionary<string, object> KnownDict(ProxyItem p) { var d = p.ToDict(true); d["accountLabel"] = AliasById(p.AccountId); return d; }
        public static string Mask(string s) { if (string.IsNullOrEmpty(s)) return ""; return (s.Length > 2 ? s.Substring(0, 2) : s) + "******"; }

        Account OwnerOf(string clientId)
        {
            lock (Lk)
            {
                var p = Store.Find(clientId);
                if (p != null && !string.IsNullOrEmpty(p.AccountId))
                {
                    var a = Accounts.FirstOrDefault(x => x.Id == p.AccountId);
                    if (a != null) return a;
                }
                return Accounts.FirstOrDefault(a => a.Proxies.Any(c => J.S(c, "client_id") == clientId));
            }
        }

        UrApi AnyApi()
        {
            lock (Lk)
            {
                var a = Accounts.FirstOrDefault(x => x.Enabled && x.Error.Length == 0) ?? Accounts.FirstOrDefault();
                if (a == null) throw new Exception("先添加账号");
                return a.Api;
            }
        }

        // ------------------------------------------------------------ 地区 / 提供商
        public List<object> GetLocations()
        {
            if (locations == null) locations = pubApi.Locations();
            return locations;
        }

        List<object> GetProviders(string locId, int max, bool log)
        {
            lock (provCache)
            {
                Tuple<DateTime, List<object>> t;
                if (provCache.TryGetValue(locId, out t) && (DateTime.Now - t.Item1).TotalMinutes < 10 && t.Item2.Count >= Math.Min(max, 600)) return t.Item2;
            }
            var api = AnyApi();
            var all = new List<object>();
            var seen = new HashSet<string>();
            for (int round = 0; round < 10 && all.Count < max; round++)
            {
                if (stopReq && Running) break;
                var batch = api.FindProviders(locId, 200, seen).Where(p => seen.Add(J.S(p, "client_id"))).ToList();
                if (batch.Count == 0) break;
                all.AddRange(batch);
                if (log) Log("dim", "已枚举 " + all.Count + " 个提供商");
            }
            lock (provCache) provCache[locId] = Tuple.Create(DateTime.Now, all);
            return all;
        }

        public List<object> Regions(string locId)
        {
            var provs = GetProviders(locId, 1000, false);
            return provs.GroupBy(p => J.S(p, "location", "region"))
                        .Where(g => g.Key.Length > 0)
                        .OrderByDescending(g => g.Count())
                        .Select(g => (object)J.D("region", g.Key, "count", g.Count()))
                        .ToList();
        }

        static string BatchKey(string id) { return id.Length >= 7 ? id.Substring(0, 7) : id; }

        // ------------------------------------------------------------ 状态快照（给界面轮询）
        public Dictionary<string, object> State(long since)
        {
            List<ProxyItem> session;
            lock (Lk) session = SessionIds.Select(id => Store.Find(id)).Where(x => x != null).ToList();
            // 账号里仍在用、本地有记录的代理也显示出来（重启程序后不用再去「我的代理」里找）
            HashSet<string> accIds;
            lock (Lk) accIds = new HashSet<string>(Accounts.SelectMany(a => a.Proxies).Select(c => J.S(c, "client_id")));
            var shown = new HashSet<string>(session.Select(x => x.ClientId));
            session.AddRange(Store.Snapshot().Where(x => x.Status == "active" && accIds.Contains(x.ClientId) && !shown.Contains(x.ClientId)));
            Dictionary<string, int> stats;
            lock (Lk) stats = new Dictionary<string, int>(Stats);
            Prompt pr = CurPrompt;
            return J.D(
                "logs", LogsSince(since), "seq", LastSeq,
                "running", Running, "paused", Paused, "phase", Phase,
                "elapsed", StartedAt == DateTime.MinValue ? 0 : (int)((Running ? DateTime.Now : EndedAt) - StartedAt).TotalSeconds,
                "stats", stats.ToDictionary(k => k.Key, k => (object)k.Value),
                "results", session.OrderByDescending(x => x.Time).Select(x => { var d = x.ToDict(true); d["accountLabel"] = AliasById(x.AccountId); return (object)d; }).ToList(),
                "prompt", pr == null ? null : J.D("type", pr.Type, "title", pr.Title, "message", pr.Message, "clientId", pr.ClientId,
                    "buttons", pr.Buttons.Select(b => (object)J.D("id", b[0], "label", b[1], "style", b[2])).ToList()),
                "pro", Pro, "config", LastConfigDesc);
        }

        // ------------------------------------------------------------ 开始 / 停止 / 决策
        public void Start(RunConfig cfg)
        {
            lock (Lk)
            {
                if (Running) throw new Exception("已经在跑了");
                if (!Accounts.Any(a => a.Enabled)) throw new Exception("没有参与筛选的账号：在「账号」里至少勾选一个");
                Running = true; Paused = false; CurPrompt = null; stopReq = false; stopEvt.Reset();
                Stats = new Dictionary<string, int>();
                SessionIds = new List<string>();
                StartedAt = DateTime.Now;
            }
            var th = new Thread(() => Run(cfg)) { IsBackground = true, Name = "coordinator" };
            th.Start();
        }

        public void Stop()
        {
            if (!Running) return;
            stopReq = true; stopEvt.Set();
            decision = "stop"; decisionEvt.Set();
            Log("warn", "收到停止指令，正在收尾...");
        }

        public void Decide(string d) { decision = d; decisionEvt.Set(); }

        bool Sleep(int ms)   // 可被停止打断；返回 false = 要停
        {
            if (ms <= 0) return !stopReq;
            return !stopEvt.WaitOne(ms) && !stopReq;
        }

        string WaitDecision(Prompt p)
        {
            decision = null;
            decisionEvt.Reset();
            lock (Lk) { CurPrompt = p; Paused = true; Phase = "已暂停，等你决定"; }
            while (decision == null) decisionEvt.WaitOne(1000);
            lock (Lk) { CurPrompt = null; Paused = false; }
            return decision;
        }

        // 每个账号每分钟最多建 N 个：满了提前等
        bool WaitQuota(Account a, bool multi)
        {
            int cnt; DateTime oldest;
            lock (a.CreateTimes)
            {
                a.CreateTimes.RemoveAll(t => (DateTime.Now - t).TotalSeconds >= 61);
                cnt = a.CreateTimes.Count; oldest = cnt > 0 ? a.CreateTimes.Min() : DateTime.Now;
            }
            if (cnt >= a.CreatePerMin)
            {
                int wait = (int)Math.Ceiling(61 - (DateTime.Now - oldest).TotalSeconds);
                if (wait > 0)
                {
                    Log("dim", (multi ? Alias(a) + " " : "") + (a.Pro ? "Pro" : "免费版") + "每分钟最多建 " + a.CreatePerMin + " 个代理，等 " + wait + " 秒");
                    if (!Sleep(wait * 1000)) return false;
                }
                lock (a.CreateTimes) a.CreateTimes.Clear();
            }
            return true;
        }

        int SessionActive(string accountId)
        {
            lock (Lk) return SessionIds.Count(id => { var x = Store.Find(id); return x != null && x.Status == "active" && (accountId == null || x.AccountId == accountId); });
        }

        // 共享候选队列：取一个（跳过成片坏掉的批次）
        object NextProvider()
        {
            lock (qLk)
            {
                if (retryQ.Count > 0) return retryQ.Dequeue();
                while (queue != null && queue.Count > 0)
                {
                    var cand = queue.Dequeue();
                    string bk = BatchKey(J.S(cand, "client_id"));
                    int bad; batchBad.TryGetValue(bk, out bad);
                    if (bad >= 2 && !batchOk.Contains(bk))
                    {
                        if (skippedBatch.Add(bk)) Log("warn", "批次 " + bk + "… 已坏 " + bad + " 个，同批剩下的全部跳过");
                        continue;
                    }
                    return cand;
                }
                return null;
            }
        }
        void ReturnProvider(object prov) { if (prov != null) lock (qLk) retryQ.Enqueue(prov); }

        // ------------------------------------------------------------ 主流程：协调线程 + 每个账号一个工作线程
        void Run(RunConfig cfg)
        {
            List<Account> accs;
            lock (Lk) accs = Accounts.Where(a => a.Enabled).ToList();
            bool multi = accs.Count > 1;
            var workers = new List<Thread>();
            try
            {
                Log("step", "开始筛选：" + (cfg.CountryName.Length > 0 ? cfg.CountryName : cfg.Country) +
                    (cfg.RegionFilter.Length > 0 ? " / " + cfg.RegionFilter : "") + "，运营商：" + cfg.IspDesc +
                    "，模式：" + (cfg.Mode == "pin" ? "固定运营商" : "随机分配") + (multi ? "，" + accs.Count + " 个账号并行" : ""));
                LastConfigDesc = cfg.Country + " · " + cfg.IspDesc;
                Phase = "读取账号";
                RefreshAccount();
                foreach (var a in accs)
                {
                    a.OccupiedAtStart = a.Proxies.Count;
                    lock (a.CreateTimes) a.CreateTimes.Clear();
                    a.Current = null;
                    if (a.Error.Length > 0) Log("err", Alias(a) + " 读取失败，本轮跳过：" + a.Error);
                    else Log("info", Alias(a) + "：" + (a.Pro ? "Pro" : "免费版") + "，最多 " + a.SlotLimit + " 个代理，已占用 " + a.OccupiedAtStart + " 个，本轮可用 " + a.FreeAtStart + " 个");
                }
                accs = accs.Where(a => a.Error.Length == 0).ToList();
                int totalFree = accs.Sum(a => a.FreeAtStart);
                if (totalFree <= 0) { Log("err", "没有空槽位了：先在「我的代理」里删掉不用的，或添加 / 勾选别的账号"); return; }
                if (multi) Log("info", "并行：" + accs.Count(a => a.FreeAtStart > 0) + " 个账号共 " + totalFree + " 个空槽，每分钟最多建 " + accs.Where(a => a.FreeAtStart > 0).Sum(a => a.CreatePerMin) + " 个");

                // 候选队列（所有账号共用）
                lock (qLk) { queue = null; retryQ.Clear(); batchBad = new Dictionary<string, int>(); batchOk = new HashSet<string>(); skippedBatch = new HashSet<string>(); drawCounter = 0; }
                if (cfg.Mode == "pin")
                {
                    Phase = "枚举提供商";
                    var provs = GetProviders(cfg.LocationId, cfg.MaxProviders, true).ToList();
                    int total = provs.Count;
                    var rep = provs.Where(p => J.S(p, "reputation_failed_names").Length > 0).ToList();
                    provs = provs.Where(p => J.S(p, "reputation_failed_names").Length == 0).ToList();
                    if (rep.Count > 0) Log("warn", "预判：" + rep.Count + " 个提供商被网站拒过（信誉差），跳过");
                    int before = provs.Count;
                    if (cfg.SkipUsed)
                    {
                        provs = provs.Where(p => !Cache.ShouldSkip(J.S(p, "client_id"), cfg.IspRe, true)).ToList();
                        if (before != provs.Count) Log("warn", "预判：" + (before - provs.Count) + " 个提供商以前测过（不合格或已抽到过），跳过");
                        var cBad = new Dictionary<string, int>(); var cOk = new HashSet<string>();
                        foreach (var kv in Cache.All())
                        {
                            if ((DateTime.Now - kv.Value.Time).TotalHours > 24) continue;
                            string k = BatchKey(kv.Key);
                            if (kv.Value.Kind == "dead" || kv.Value.Kind == "bad") { int v; cBad.TryGetValue(k, out v); cBad[k] = v + 1; }
                            else if (kv.Value.Kind == "ok") cOk.Add(k);
                        }
                        before = provs.Count;
                        provs = provs.Where(p => { string k = BatchKey(J.S(p, "client_id")); int v; cBad.TryGetValue(k, out v); return !(v >= 2 && !cOk.Contains(k)); }).ToList();
                        if (before != provs.Count) Log("warn", "预判：" + (before - provs.Count) + " 个提供商所在批次以前成片死/机房，整批跳过");
                    }
                    else Log("info", "未勾选「跳过已用」：以前测过的提供商（含删除过的 IP）全部重新测试");
                    if (cfg.RegionFilter.Length > 0)
                    {
                        provs = provs.Where(p => J.S(p, "location", "region") == cfg.RegionFilter).ToList();
                        Log("info", "只试 " + cfg.RegionFilter + "：剩 " + provs.Count + " 个");
                    }
                    var batchSize = provs.GroupBy(p => BatchKey(J.S(p, "client_id"))).ToDictionary(g => g.Key, g => g.Count());
                    int farm = provs.Count(p => batchSize[BatchKey(J.S(p, "client_id"))] >= 6);
                    if (farm > 0) Log("warn", "预判：" + farm + " 个提供商 ID 连号扎堆（疑似批量挂机），排到最后");
                    if (cfg.PreferRe != null)
                        Log("info", "优先试运营商覆盖区内的提供商：" + provs.Count(p => cfg.PreferRe.IsMatch(J.S(p, "location", "region"))) + " 个");
                    provs = provs.OrderBy(p => batchSize[BatchKey(J.S(p, "client_id"))] >= 6 ? 1 : 0)
                                 .ThenBy(p => cfg.PreferRe != null && cfg.PreferRe.IsMatch(J.S(p, "location", "region")) ? 0 : 1)
                                 .ThenBy(p => J.N(p, "tier"))
                                 .ThenByDescending(p => J.N(p, "estimated_bytes_per_second"))
                                 .ToList();
                    lock (qLk) queue = new Queue<object>(provs);
                    Log("info", "共 " + total + " 个提供商，待试 " + provs.Count + " 个");
                    if (provs.Count == 0) { Log("err", "没有可试的提供商了（都被预判跳过）。可以取消勾选「跳过已用」重新测试全部，或换个地区/运营商"); return; }
                }

                // 每个账号一个工作线程
                foreach (var a in accs)
                {
                    var acc = a;
                    var t = new Thread(() => Worker(acc, cfg, multi)) { IsBackground = true, Name = "worker" };
                    workers.Add(t);
                    t.Start();
                }

                // 协调：所有槽满了才问用户
                int totalLimit = totalFree;
                while (!stopReq)
                {
                    if (workers.All(t => !t.IsAlive)) break;
                    int active = SessionActive(null);
                    bool busy = accs.Any(a => a.Current != null);
                    if (active >= totalLimit && !busy)
                    {
                        var last = SessionIds.Select(id => Store.Find(id)).Where(x => x != null && x.Status == "active").OrderByDescending(x => x.Time).FirstOrDefault();
                        var pr = new Prompt { Type = "full", ClientId = last == null ? null : last.ClientId };
                        if (totalLimit <= 1)
                        {
                            pr.Title = "找到符合条件的 IP";
                            pr.Message = (last != null ? last.Ip + "（" + last.Isp + "）" : "") + " · 槽位已用满。用它就停止；不满意就放弃，继续跑。";
                            pr.Buttons.Add(new[] { "use", "使用，停止", "primary" });
                            pr.Buttons.Add(new[] { "discard", "放弃，继续跑", "ghost" });
                        }
                        else
                        {
                            pr.Title = "代理槽位已满（" + active + "/" + totalLimit + "）";
                            pr.Message = "全部保留就停止；也可以放弃最新这个继续跑，或在结果里放弃任意一个腾出槽位。";
                            pr.Buttons.Add(new[] { "use", "全部保留，停止", "primary" });
                            pr.Buttons.Add(new[] { "discard", "放弃最新这个，继续跑", "ghost" });
                        }
                        Log("ok", pr.Title + "，等你决定");
                        string d = WaitDecision(pr);
                        if (d == "use" || d == "stop") { Log("ok", "已保留结果，停止筛选"); break; }
                        if (d == "discard" && last != null && last.Status == "active") DiscardInternal(last, "用户放弃");
                        Log("info", "继续筛选");
                        continue;
                    }
                    Thread.Sleep(400);
                }
            }
            catch (Exception e)
            {
                Log("err", "出错停止：" + e.Message);
                Paths.LogError(e.ToString());
            }
            finally
            {
                stopReq = true; stopEvt.Set();
                foreach (var t in workers) t.Join(30000);
                foreach (var a in accs)
                {
                    var cur = a.Current;
                    if (cur == null) continue;
                    string err;
                    Log("warn", "清理还没确认的 " + cur.Tag + "...");
                    a.Api.Remove(cur.ClientId, out err);
                    Doc.Ledger(St.EffectiveOutDir, cur, "删", "停止时未确认");
                    a.Current = null;
                }
                int matched, tried; lock (Lk) { Stats.TryGetValue("matched", out matched); Stats.TryGetValue("tried", out tried); }
                int keep = SessionActive(null);
                Log("step", "本轮结束：试了 " + tried + " 个，合格 " + matched + " 个，保留 " + keep + " 个。结果在 " + St.EffectiveOutDir);
                lock (Lk) { Running = false; Paused = false; CurPrompt = null; Phase = "已停止"; EndedAt = DateTime.Now; }
                try { RefreshAccount(); } catch { }
            }
        }

        // 一个账号的抽取循环
        void Worker(Account a, RunConfig cfg, bool multi)
        {
            string outDir = St.EffectiveOutDir;
            string who = multi ? Alias(a) + " " : "";
            int rejects = 0;
            try
            {
                while (!stopReq)
                {
                    int active = SessionActive(a.Id);
                    if (a.SlotLimit - a.OccupiedAtStart - active <= 0) { Sleep(700); continue; }   // 本账号满了：等协调线程或放弃腾槽
                    if (Volatile.Read(ref drawCounter) >= cfg.MaxDraws) { Log("warn", "已达到最多尝试次数 " + cfg.MaxDraws); break; }

                    object prov = null;
                    Dictionary<string, object> connect;
                    string source;
                    if (cfg.Mode == "pin")
                    {
                        prov = NextProvider();
                        if (prov == null) { Log("warn", who + "候选提供商都试完了"); break; }
                        connect = J.D("client_id", J.S(prov, "client_id"));
                        double mbps = Math.Round(J.N(prov, "estimated_bytes_per_second") * 8 / 1e6, 1);
                        source = "固定 " + (J.S(prov, "location", "region") + " " + J.S(prov, "location", "city")).Trim() + " tier" + J.S(prov, "tier") + " ~" + mbps + "Mbps";
                    }
                    else
                    {
                        connect = J.D("location_id", cfg.LocationId);
                        source = "随机分配";
                    }

                    if (!WaitQuota(a, multi)) { ReturnProvider(prov); break; }
                    string reject;
                    ProxyItem p;
                    try { p = a.Api.CreateProxy(connect, out reject); }
                    catch (Exception e) { Log("err", who + "建代理出错：" + e.Message); ReturnProvider(prov); if (!Sleep(5000)) break; continue; }
                    if (p == null)
                    {
                        ReturnProvider(prov);
                        var mr = Regex.Match(reject ?? "", @"allows (\d+) new prox\w* a minute");
                        if (mr.Success)
                        {
                            a.CreatePerMin = int.Parse(mr.Groups[1].Value);
                            Log("dim", who + "撞到创建频率限制（每分钟 " + a.CreatePerMin + " 个），等这一分钟过去");
                            lock (a.CreateTimes) { a.CreateTimes.Clear(); for (int i = 0; i < a.CreatePerMin; i++) a.CreateTimes.Add(DateTime.Now); }
                            continue;
                        }
                        var ml = Regex.Match(reject ?? "", @"limit of (\d+) active prox");
                        if (ml.Success)
                        {
                            int cap = int.Parse(ml.Groups[1].Value);
                            if (cap != a.SlotLimit) { a.SlotLimit = cap; Log("warn", who + "套餐实际上限是 " + cap + " 个代理，已按 " + cap + " 个算"); }
                            // 账号里有别的代理占着槽：按实际情况收紧
                            a.OccupiedAtStart = Math.Max(a.OccupiedAtStart, cap - active);
                            if (a.SlotLimit - a.OccupiedAtStart - active <= 0) Log("warn", who + "槽位被账号里别的代理占满，这个账号先停");
                            continue;
                        }
                        rejects++;
                        Log("warn", who + "建代理被拒：" + reject);
                        if (rejects >= 6) { Log("err", who + "连续被拒 6 次，这个账号先停"); break; }
                        if (!Sleep(30000)) break;
                        continue;
                    }
                    lock (a.CreateTimes) a.CreateTimes.Add(DateTime.Now);
                    rejects = 0;
                    int n = Interlocked.Increment(ref drawCounter);
                    Stat("tried");
                    string cc = cfg.Country.Length > 0 ? cfg.Country : "UR";
                    p.Tag = cc + "-" + n;
                    p.Source = source;
                    p.ProviderId = prov != null ? J.S(prov, "client_id") : "";
                    p.AccountId = a.Id; p.AccountLabel = Alias(a);
                    p.Time = DateTime.Now;
                    a.Current = p;
                    Phase = "测试 " + p.Tag;
                    Log("info", "[" + p.Tag + "] 开始测试 · " + (multi ? Alias(a) + " · " : "") + source);

                    string kind, reason;
                    bool pass = Evaluate(p, cfg, out kind, out reason);
                    string bkey = p.ProviderId.Length > 0 ? BatchKey(p.ProviderId) : "";
                    if (bkey.Length > 0)
                    {
                        lock (qLk)
                        {
                            if (pass) batchOk.Add(bkey);
                            else if (kind == "dead" || kind == "bad") { int v; batchBad.TryGetValue(bkey, out v); batchBad[bkey] = v + 1; }
                        }
                    }
                    if (!pass)
                    {
                        string err;
                        a.Api.Remove(p.ClientId, out err);
                        a.Current = null;
                        Doc.Ledger(outDir, p, "删", reason);
                        if (kind != "unknown") Cache.Put(p.ProviderId, kind, p.Ip, p.Isp);
                        Stat(kind);
                        Log("dim", "[" + p.Tag + "] 淘汰：" + reason);
                        if (stopReq) break;
                        Sleep(800);
                        continue;
                    }

                    // 确认：隔几秒原地再测 3 次，IP 不变才算
                    int wait = cfg.Mode == "pin" ? cfg.ConfirmSec : Math.Max(cfg.ConfirmSec, 300);
                    if (wait > 0)
                    {
                        Phase = "确认 " + p.Tag;
                        Log("ok", "[" + p.Tag + "] 条件全部通过，" + wait + " 秒后复核出口");
                        if (!Sleep(wait * 1000)) break;
                    }
                    var ips = new List<string>();
                    long msSum = 0; int okCnt = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        long ms; string ip = Probe.ExitIp(p, cfg.ProbeTimeoutMs, out ms);
                        ips.Add(ip ?? "失败");
                        if (ip != null) { msSum += ms; okCnt++; }
                        if (i < 2) Sleep(1500);
                    }
                    if (ips.Any(x => x != p.Ip))
                    {
                        string why = "确认时出口变了/不通：" + string.Join(",", ips);
                        string err;
                        a.Api.Remove(p.ClientId, out err);
                        a.Current = null;
                        Doc.Ledger(outDir, p, "删", why);
                        Cache.Put(p.ProviderId, "unstable", p.Ip, p.Isp);
                        Stat("unstable");
                        Log("warn", "[" + p.Tag + "] " + why + "，已删除");
                        continue;
                    }
                    if (okCnt > 0) p.LatencyMs = (p.LatencyMs + msSum / okCnt) / 2;

                    // 合格
                    p.Status = "active";
                    Store.Upsert(p);
                    lock (Lk) { SessionIds.Add(p.ClientId); a.Proxies.Add(J.D("client_id", p.ClientId)); }
                    a.Current = null;
                    Cache.Put(p.ProviderId, "ok", p.Ip, p.Isp);
                    Stat("matched");
                    Doc.Ledger(outDir, p, "★合格", "");
                    string file = "";
                    try { file = Doc.SaveFiles(p, ActiveItems(), outDir); } catch (Exception e) { Log("warn", "保存结果文件失败：" + e.Message); }
                    Log("ok", "★ [" + p.Tag + "] 合格：" + p.Ip + " · " + p.Isp + " · " + p.Geo + " · " + p.LatencyMs + " ms" + (multi ? " · " + Alias(a) : ""));
                    if (file.Length > 0) Log("dim", "已保存：" + file);
                }
            }
            catch (Exception e)
            {
                Log("err", who + "出错：" + e.Message);
                Paths.LogError(e.ToString());
            }
        }

        List<ProxyItem> ActiveItems()
        {
            HashSet<string> ids;
            lock (Lk) { ids = new HashSet<string>(Accounts.SelectMany(a => a.Proxies).Select(c => J.S(c, "client_id"))); foreach (var s in SessionIds) ids.Add(s); }
            return Store.Snapshot().Where(x => x.Status == "active" && ids.Contains(x.ClientId)).ToList();
        }

        // ------------------------------------------------------------ 一个候选的完整筛选
        static readonly Regex DcRe = new Regex(@"amazon|\baws\b|google llc|google cloud|microsoft|azure|oracle|digitalocean|vultr|choopa|linode|akamai|\bovh|hetzner|gocodeit|3xk|atlas|hostpapa|leaseweb|contabo|alibaba|tencent|m247|datacamp|cdn77|psychz|quadranet|colocrossing|hostinger|cloudflare|zenlayer|ucloud|hostwinds|interserver|hosting|data ?cent(er|re)|\bcolo\b|colocation|\bvps\b|dedicated|cloud", RegexOptions.IgnoreCase);
        static readonly HashSet<string> KnownDc = new HashSet<string> { "23.246.184.30", "23.246.184.33" };

        internal bool Evaluate(ProxyItem p, RunConfig cfg, out string kind, out string reason)
        {
            kind = "bad"; reason = "";
            // 1) 首测：一次机会
            long ms;
            string ip = Probe.ExitIp(p, cfg.ProbeTimeoutMs, out ms);
            if (ip == null) { kind = "dead"; reason = "死节点（" + cfg.ProbeTimeoutMs / 1000 + "s 无响应）"; return false; }
            p.Ip = ip; p.LatencyMs = ms;
            if (KnownDc.Contains(ip)) { reason = "已知机房 IP " + ip; return false; }

            // 2) ip-api：运营商 / 机房 / 国家（1 秒内出结果）
            var info = Sites.IpApi(ip);
            if (info == null) { kind = "unknown"; reason = "ip-api 查询失败"; return false; }
            p.Country = J.S(info, "countryCode"); p.Region = J.S(info, "regionName"); p.City = J.S(info, "city");
            p.Isp = J.S(info, "isp"); p.Org = J.S(info, "org"); p.As = J.S(info, "as");
            p.Hosting = J.B(info, "hosting"); p.Mobile = J.B(info, "mobile");
            string ispAll = p.Isp + " | " + p.Org + " | " + p.As;
            var basic = new SiteCheck { Site = "ipapi", Title = "ip-api.com" };
            basic.F("运营商", p.Isp); basic.F("ASN", p.As); basic.F("机房(hosting)", p.Hosting ? "是" : "否"); basic.F("移动网络", p.Mobile ? "是" : "否");
            basic.Summary = p.Isp + " · " + (p.Hosting ? "机房" : "非机房") + (p.Mobile ? " · 移动网络" : "");
            p.Checks.Clear();
            p.Checks.Add(basic);
            if (p.Hosting) { basic.Pass = false; reason = "机房 hosting=true（" + p.Isp + "）"; return false; }
            if (DcRe.IsMatch(ispAll)) { basic.Pass = false; reason = "机房运营商（" + p.Isp + "）"; return false; }
            if (cfg.Country.Length > 0 && !string.Equals(p.Country, cfg.Country, StringComparison.OrdinalIgnoreCase)) { reason = "国家不符（" + p.Country + "）"; return false; }
            if (cfg.IspRe != null && !cfg.IspRe.IsMatch(ispAll)) { kind = "isp"; reason = "不是指定运营商（" + p.Isp + "）"; return false; }
            basic.Pass = true;
            Log("info", "    出口 " + ip + " · " + p.Isp + " · " + p.Geo + " · " + ms + " ms");

            // 3) 再测 2 次：不轮换、延迟
            var ips = new List<string> { ip };
            long sum = ms; int ok = 1;
            for (int i = 0; i < 2; i++)
            {
                Sleep(1200);
                long m2; string ip2 = Probe.ExitIp(p, cfg.ProbeTimeoutMs, out m2);
                ips.Add(ip2 ?? "失败");
                if (ip2 != null) { sum += m2; ok++; }
            }
            if (ips.Where(x => x != "失败").Distinct().Count() > 1) { kind = "unstable"; reason = "出口在轮换（" + string.Join(",", ips) + "）"; return false; }
            if (ok < 3) { kind = "unstable"; reason = "出口不稳定（" + string.Join(",", ips) + "）"; return false; }
            p.LatencyMs = sum / ok;
            if (cfg.Crit.MaxLatency > 0 && p.LatencyMs > cfg.Crit.MaxLatency) { kind = "site"; reason = "延迟 " + p.LatencyMs + "ms > " + cfg.Crit.MaxLatency + "ms"; return false; }

            // 4) 用户选的检测网站
            var order = new[] { "ping0", "ippure", "scam", "proxycheck" };
            foreach (var s in order)
            {
                if (!cfg.Sites.Contains(s) || stopReq) continue;
                SiteCheck sc = null;
                try
                {
                    if (s == "ping0") sc = Sites.Ping0(ip, cfg.Crit);
                    else if (s == "ippure") sc = Sites.IPPure(p, cfg.Crit, cfg.ProbeTimeoutMs);
                    else if (s == "scam") sc = Sites.Scam(ip, cfg.Crit);
                    else if (s == "proxycheck") sc = Sites.ProxyCheck(ip, cfg.Crit);
                }
                catch (Exception e) { sc = new SiteCheck { Site = s, Title = s, Error = e.Message, Summary = "查询失败" }; }
                p.Checks.Add(sc);
                if (sc.Error != null) { Log("warn", "    " + sc.Title + "：" + sc.Error + "，已跳过"); continue; }
                Log("info", "    " + sc.Title + "：" + sc.Summary + (sc.Pass == false ? " ✗" : " ✓"));
                if (sc.Pass == false) { kind = "site"; reason = sc.Fail; return false; }
            }
            return true;
        }

        // ------------------------------------------------------------ 结果 / 我的代理
        void DiscardInternal(ProxyItem p, string why)
        {
            var a = OwnerOf(p.ClientId);
            if (a == null) { Log("err", "找不到这个代理属于哪个账号"); return; }
            string err;
            if (a.Api.Remove(p.ClientId, out err) || (err ?? "").Length == 0)
            {
                p.Status = "discarded";
                Store.Upsert(p);
                Doc.Ledger(St.EffectiveOutDir, p, "放弃", why);
                lock (Lk) a.Proxies.RemoveAll(c => J.S(c, "client_id") == p.ClientId);
                Log("warn", "已放弃并删除 " + p.Ip + "（" + p.Tag + "）");
            }
            else Log("err", "删除失败：" + err);
        }

        public void Discard(string clientId)
        {
            var p = Store.Find(clientId);
            if (p == null) { RemoveProxy(clientId); return; }
            DiscardInternal(p, "用户放弃");
            if (Paused && CurPrompt != null && CurPrompt.Type == "full") Decide("freed");
        }

        // 从界面列表里清掉已放弃的结果（clientId 为空 = 清掉全部已放弃）；记录和导出文件不动
        public int HideResults(string clientId)
        {
            lock (Lk)
            {
                return SessionIds.RemoveAll(id =>
                {
                    if (!string.IsNullOrEmpty(clientId) && id != clientId) return false;
                    var x = Store.Find(id);
                    return x == null || x.Status != "active";
                });
            }
        }

        public void RemoveProxy(string clientId)
        {
            var a = OwnerOf(clientId);
            if (a == null) { RefreshAccount(); a = OwnerOf(clientId); }
            if (a == null) throw new Exception("找不到这个代理属于哪个账号");
            string err;
            if (!a.Api.Remove(clientId, out err)) throw new Exception("删除失败：" + err);
            var p = Store.Find(clientId);
            if (p != null) { p.Status = "discarded"; Store.Upsert(p); }
            lock (Lk) a.Proxies.RemoveAll(c => J.S(c, "client_id") == clientId);
            Log("warn", "已删除代理 " + clientId + "（" + Alias(a) + "）");
        }

        // 检测账号里某个代理现在的出口（顺便算一次使用，刷新 30 天闲置计时）
        public Dictionary<string, object> CheckProxy(string clientId)
        {
            Func<object> find = () => { lock (Lk) return Accounts.SelectMany(x => x.Proxies).FirstOrDefault(x => J.S(x, "client_id") == clientId && J.G(x, "proxy_client") != null); };
            object c = find();
            if (c == null) { RefreshAccount(); c = find(); }
            if (c == null) throw new Exception("账号里没有这个代理了");
            var pc = J.G(c, "proxy_client");
            var p = new ProxyItem { ClientId = clientId, Host = J.S(pc, "proxy_host"), Port = (int)J.N(pc, "http_proxy_port"), HttpsPort = (int)J.N(pc, "https_proxy_port"), Token = J.S(pc, "auth_token") };
            string url = J.S(pc, "http_proxy_url");
            if (url.Length > 0) { try { var u = new Uri(url); p.Host = u.Host; p.Port = u.Port; } catch { } }
            long ms;
            string ip = Probe.ExitIp(p, Math.Max(8, St.ProbeTimeoutSec) * 1000, out ms);
            if (ip == null) ip = Probe.ExitIp(p, Math.Max(8, St.ProbeTimeoutSec) * 1000, out ms);
            var known = Store.Find(clientId);
            if (ip == null)
            {
                Log("err", "代理 " + p.Host + ":" + p.Port + " 没响应：提供商可能掉线了，等一会再测；长期不通就删掉重新固定");
                return J.D("ok", false, "message", "没响应：提供商可能掉线了");
            }
            var info = Sites.IpApi(ip);
            string isp = J.S(info, "isp");
            bool same = known == null || known.Ip == ip;
            Log(same ? "ok" : "warn", "代理 " + p.Host + ":" + p.Port + " 出口 " + ip + " · " + isp + " · " + ms + "ms" +
                (known == null ? "" : same ? "（与创建时一致）" : "（创建时为 " + known.Ip + "，已变化）"));
            if (known == null)
            {
                var owner = OwnerOf(clientId);
                p.Ip = ip; p.Isp = isp; p.Country = J.S(info, "countryCode"); p.Region = J.S(info, "regionName"); p.City = J.S(info, "city");
                p.As = J.S(info, "as"); p.Org = J.S(info, "org"); p.LatencyMs = ms; p.Tag = "imported"; p.Source = "账号里已有的代理";
                if (owner != null) { p.AccountId = owner.Id; p.AccountLabel = Alias(owner); }
                Store.Upsert(p);
            }
            return J.D("ok", true, "ip", ip, "isp", isp, "ms", ms, "same", same, "was", known == null ? "" : known.Ip);
        }

        // 按提供商 ID 重新固定（自动挑一个有空槽的账号；后台跑，日志里看结果）
        public void Repin(string providerId, RunConfig cfg)
        {
            if (Running) throw new Exception("正在筛选，请先停止再重新固定");
            lock (Lk) { Running = true; Phase = "重新固定"; stopReq = false; stopEvt.Reset(); StartedAt = DateTime.Now; Stats = new Dictionary<string, int>(); SessionIds = new List<string>(); }
            var th = new Thread(() =>
            {
                Account a = null;
                ProxyItem cur = null;
                try
                {
                    Log("step", "重新固定提供商 " + providerId + "...");
                    RefreshAccount();
                    lock (Lk) a = Accounts.FirstOrDefault(x => x.Enabled && x.Error.Length == 0 && x.Proxies.Count < x.SlotLimit);
                    if (a == null) { Log("err", "所有账号的槽位都满了：先在「我的代理」里删掉坏掉的那个再重新固定"); return; }
                    string reject;
                    var p = a.Api.CreateProxy(J.D("client_id", providerId), out reject);
                    if (p == null) { Log("err", "建代理被拒：" + reject); return; }
                    p.Tag = "repin"; p.ProviderId = providerId; p.Source = "重新固定 provider=" + providerId; p.Time = DateTime.Now;
                    p.AccountId = a.Id; p.AccountLabel = Alias(a);
                    cur = p;
                    string kind, reason;
                    if (!Evaluate(p, cfg, out kind, out reason))
                    {
                        string err; a.Api.Remove(p.ClientId, out err); cur = null;
                        Log("err", "重新固定失败：" + reason + "。该提供商可能已离线或更换 IP，请稍后重试或重新筛选");
                        return;
                    }
                    p.Status = "active";
                    Store.Upsert(p);
                    lock (Lk) { SessionIds.Add(p.ClientId); a.Proxies.Add(J.D("client_id", p.ClientId)); }
                    cur = null;
                    try { Doc.SaveFiles(p, ActiveItems(), St.EffectiveOutDir); } catch { }
                    Log("ok", "★ 重新固定成功：" + p.Ip + " · " + p.Isp + " · " + p.LatencyMs + " ms · " + Alias(a) + "（token 已更新，请更换客户端配置）");
                }
                catch (Exception e) { Log("err", "重新固定出错：" + e.Message); }
                finally
                {
                    if (cur != null && a != null) { string err; a.Api.Remove(cur.ClientId, out err); }
                    lock (Lk) { Running = false; Phase = "已停止"; EndedAt = DateTime.Now; }
                    try { RefreshAccount(); } catch { }
                }
            }) { IsBackground = true };
            th.Start();
        }

        // 退出时收尾
        public void Shutdown()
        {
            if (Running)
            {
                Stop();
                for (int i = 0; i < 150 && Running; i++) Thread.Sleep(100);
            }
            St.Save();
        }
    }
}
