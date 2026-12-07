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
        public Regex IspRe;                 // null = any ISP
        public string IspDesc = "Any";
        public Regex PreferRe;              // ISP footprint regions to try first
        public HashSet<string> Sites = new HashSet<string>();
        public Criteria Crit = new Criteria();
        public int MaxDraws = 300, ConfirmSec = 20, ProbeTimeoutMs = 8000, MaxProviders = 1000;
        public bool SkipUsed = true;        // Skip previously tested providers (both rejected and matched)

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

    // ---------------------------------------------------------------- Single URnetwork account
    class Account
    {
        public string Id = "", Label = "", Key = "", Error = "";
        public bool Enabled = true, Pro, Refreshed;
        public int SlotLimit = 1, CreatePerMin = 5;
        public readonly UrApi Api = new UrApi();
        public List<object> Proxies = new List<object>();
        // Per-run tracking
        public int OccupiedAtStart;
        public readonly List<DateTime> CreateTimes = new List<DateTime>();
        public ProxyItem Current;                     // Currently being tested / unconfirmed
        public int FreeAtStart { get { return Math.Max(0, SlotLimit - OccupiedAtStart); } }
    }

    class Engine
    {
        public readonly object Lk = new object();
        readonly UrApi pubApi = new UrApi();                        // Unauthenticated endpoints
        public readonly ProviderCache Cache = new ProviderCache();
        public readonly ResultStore Store = new ResultStore();
        public Settings St;

        // Accounts (multiple supported in parallel)
        public readonly List<Account> Accounts = new List<Account>();
        public bool LoggedIn { get { lock (Lk) return Accounts.Count > 0; } }
        public bool Pro { get { lock (Lk) return Accounts.Any(a => a.Enabled && a.Pro); } }

        // Logs
        readonly List<LogLine> logs = new List<LogLine>();
        long seq;

        // Runtime state
        public bool Running, Paused;
        public string Phase = "Idle";
        public Prompt CurPrompt;
        public DateTime StartedAt, EndedAt;
        public Dictionary<string, int> Stats = new Dictionary<string, int>();
        public List<string> SessionIds = new List<string>();     // Qualified client_ids in this run
        public string LastConfigDesc = "";
        volatile bool stopReq;
        string decision;
        readonly AutoResetEvent decisionEvt = new AutoResetEvent(false);
        readonly ManualResetEvent stopEvt = new ManualResetEvent(false);

        // Provider / region cache
        readonly Dictionary<string, Tuple<DateTime, List<object>>> provCache = new Dictionary<string, Tuple<DateTime, List<object>>>();
        List<object> locations;

        // Shared candidate queue for this run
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
            Log("step", "UR Residential Selector v" + Program.Version + " started");
            Log("dim", "Results directory: " + st.EffectiveOutDir + (Web.LocalProxy.Length > 0 ? "; local proxy " + Web.LocalProxy : ""));
            Cache.Load();
            Store.Load();
            LoadAccounts();
        }

        // ------------------------------------------------------------ Logging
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

        // ------------------------------------------------------------ Accounts: load / add / remove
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
                // Backward compatibility with script/legacy builds: import api_key.txt as first account
                if (Accounts.Count == 0 && File.Exists(Paths.KeyFile))
                {
                    try
                    {
                        string k = File.ReadAllText(Paths.KeyFile).Trim();
                        if (k.Length > 0) { var a = new Account { Id = "key-" + ShortHash(k), Label = "Account 1", Key = k }; a.Api.Key = k; Accounts.Add(a); SaveAccounts(); }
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
                    // Script version still reads api_key.txt: sync first account
                    if (Accounts.Count > 0)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(Paths.KeyFile));
                        File.WriteAllText(Paths.KeyFile, Accounts[0].Key, new UTF8Encoding(false));
                    }
                    else if (File.Exists(Paths.KeyFile)) File.Delete(Paths.KeyFile);
                }
                catch (Exception e) { Log("warn", "Failed to save accounts: " + e.Message); }
            }
        }

        static string ShortHash(string s)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").Substring(0, 12).ToLowerInvariant();
        }

        // Add account by API Key (validates first; updates key if already present)
        public Account AddAccount(string key)
        {
            var a = new Account { Key = key };
            a.Api.Key = key;
            var u = a.Api.NetworkUser();                 // Validate key and retrieve account name
            string uid = J.S(u, "user_id");
            string label = J.S(u, "user_auth");
            if (label.Length == 0) label = J.S(u, "network_name");
            a.Id = uid.Length > 0 ? uid : "key-" + ShortHash(key);
            RefreshOne(a);
            if (a.Error.Length > 0) throw new Exception("API Key check failed: " + a.Error);
            lock (Lk)
            {
                var old = Accounts.FirstOrDefault(x => x.Id == a.Id || x.Key == key);
                if (old != null)
                {
                    old.Key = key; old.Api.Key = key; old.Id = a.Id;
                    if (label.Length > 0) old.Label = label;
                    a = old;
                    Log("info", Alias(a) + " (" + Mask(a.Label) + ") already exists; updated its API Key");
                }
                else
                {
                    a.Label = label.Length > 0 ? label : "Account " + (Accounts.Count + 1);
                    Accounts.Add(a);
                    Log("ok", "Added " + Alias(a) + " (" + Mask(a.Label) + "): " + (a.Pro ? "Pro" : "Free") + ", " + a.SlotLimit + " proxy slot(s)");
                }
            }
            SaveAccounts();
            return a;
        }

        public void RemoveAccount(string id)
        {
            if (Running) throw new Exception("Screening is running; stop first");
            lock (Lk)
            {
                var a = Accounts.FirstOrDefault(x => x.Id == id);
                if (a == null) return;
                string al = Alias(a) + " (" + Mask(a.Label) + ")";
                Accounts.Remove(a);
                Log("warn", "Removed " + al + " (only removed from this app; proxies in the account are untouched; remaining accounts renumbered)");
            }
            SaveAccounts();
        }

        public void SetEnabled(string id, bool on)
        {
            if (Running) throw new Exception("Screening is running; stop first");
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
                // Backfill name for imported legacy accounts
                if (a.Label.StartsWith("Account ") || a.Label.StartsWith("账号 ") || a.Id.StartsWith("key-"))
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

        // Show accounts only as "Account 1", "Account 2" with masked identifier ("sa******")
        public string Alias(Account a) { lock (Lk) { int i = Accounts.IndexOf(a); return i >= 0 ? "Account " + (i + 1) : "Account"; } }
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
                if (a == null) throw new Exception("Please add an account first");
                return a.Api;
            }
        }

        // ------------------------------------------------------------ Locations / Providers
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
                if (log) Log("dim", "Enumerated " + all.Count + " providers");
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

        // ------------------------------------------------------------ State snapshot (for UI polling)
        public Dictionary<string, object> State(long since)
        {
            List<ProxyItem> session;
            lock (Lk) session = SessionIds.Select(id => Store.Find(id)).Where(x => x != null).ToList();
            // Also surface active proxies from accounts that have local records (persists across restarts)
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

        // ------------------------------------------------------------ Start / Stop / Decisions
        public void Start(RunConfig cfg)
        {
            lock (Lk)
            {
                if (Running) throw new Exception("Screening is already running");
                if (!Accounts.Any(a => a.Enabled)) throw new Exception("No enabled accounts: enable at least one account in Step 1");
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
            Log("warn", "Stop requested, wrapping up...");
        }

        public void Decide(string d) { decision = d; decisionEvt.Set(); }

        bool Sleep(int ms)   // Interruptible by stop; returns false if stopping
        {
            if (ms <= 0) return !stopReq;
            return !stopEvt.WaitOne(ms) && !stopReq;
        }

        string WaitDecision(Prompt p)
        {
            decision = null;
            decisionEvt.Reset();
            lock (Lk) { CurPrompt = p; Paused = true; Phase = "Paused, awaiting your decision"; }
            while (decision == null) decisionEvt.WaitOne(1000);
            lock (Lk) { CurPrompt = null; Paused = false; }
            return decision;
        }

        // Rate limit per account per minute: wait proactively when quota is full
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
                    Log("dim", (multi ? Alias(a) + " " : "") + (a.Pro ? "Pro" : "Free") + " rate limit (" + a.CreatePerMin + " proxies/min), waiting " + wait + "s");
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

        // Shared candidate queue: dequeue next (skipping batches with repeated failures)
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
                        if (skippedBatch.Add(bk)) Log("warn", "Batch " + bk + "... has " + bad + " bad nodes; skipping remaining providers in this batch");
                        continue;
                    }
                    return cand;
                }
                return null;
            }
        }
        void ReturnProvider(object prov) { if (prov != null) lock (qLk) retryQ.Enqueue(prov); }

        // ------------------------------------------------------------ Main loop: coordinator + one worker thread per account
        void Run(RunConfig cfg)
        {
            List<Account> accs;
            lock (Lk) accs = Accounts.Where(a => a.Enabled).ToList();
            bool multi = accs.Count > 1;
            var workers = new List<Thread>();
            try
            {
                Log("step", "Screening started: " + (cfg.CountryName.Length > 0 ? cfg.CountryName : cfg.Country) +
                    (cfg.RegionFilter.Length > 0 ? " / " + cfg.RegionFilter : "") + ", ISP: " + cfg.IspDesc +
                    ", Mode: " + (cfg.Mode == "pin" ? "Pinned ISP" : "Random") + (multi ? ", " + accs.Count + " accounts in parallel" : ""));
                LastConfigDesc = cfg.Country + " · " + cfg.IspDesc;
                Phase = "Loading accounts";
                RefreshAccount();
                foreach (var a in accs)
                {
                    a.OccupiedAtStart = a.Proxies.Count;
                    lock (a.CreateTimes) a.CreateTimes.Clear();
                    a.Current = null;
                    if (a.Error.Length > 0) Log("err", Alias(a) + " failed to load, skipping this run: " + a.Error);
                    else Log("info", Alias(a) + ": " + (a.Pro ? "Pro" : "Free") + ", max " + a.SlotLimit + " slots, " + a.OccupiedAtStart + " used, " + a.FreeAtStart + " free");
                }
                accs = accs.Where(a => a.Error.Length == 0).ToList();
                int totalFree = accs.Sum(a => a.FreeAtStart);
                if (totalFree <= 0) { Log("err", "No free proxy slots available: delete unused proxies in 'My Proxies' or add/enable another account"); return; }
                if (multi) Log("info", "Parallel: " + accs.Count(a => a.FreeAtStart > 0) + " account(s), " + totalFree + " free slot(s), up to " + accs.Where(a => a.FreeAtStart > 0).Sum(a => a.CreatePerMin) + " creations/min");

                // Shared candidate queue across all accounts
                lock (qLk) { queue = null; retryQ.Clear(); batchBad = new Dictionary<string, int>(); batchOk = new HashSet<string>(); skippedBatch = new HashSet<string>(); drawCounter = 0; }
                if (cfg.Mode == "pin")
                {
                    Phase = "Enumerating providers";
                    var provs = GetProviders(cfg.LocationId, cfg.MaxProviders, true).ToList();
                    int total = provs.Count;
                    var rep = provs.Where(p => J.S(p, "reputation_failed_names").Length > 0).ToList();
                    provs = provs.Where(p => J.S(p, "reputation_failed_names").Length == 0).ToList();
                    if (rep.Count > 0) Log("warn", "Pre-filter: skipped " + rep.Count + " provider(s) with failed reputation checks");
                    int before = provs.Count;
                    if (cfg.SkipUsed)
                    {
                        provs = provs.Where(p => !Cache.ShouldSkip(J.S(p, "client_id"), cfg.IspRe, true)).ToList();
                        if (before != provs.Count) Log("warn", "Pre-filter: skipped " + (before - provs.Count) + " previously tested provider(s)");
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
                        if (before != provs.Count) Log("warn", "Pre-filter: skipped " + (before - provs.Count) + " provider(s) from previously bad/dead batches");
                    }
                    else Log("info", "'Skip Used' is off: re-testing all previously tested providers (including deleted IPs)");
                    if (cfg.RegionFilter.Length > 0)
                    {
                        provs = provs.Where(p => J.S(p, "location", "region") == cfg.RegionFilter).ToList();
                        Log("info", "Region filter " + cfg.RegionFilter + ": " + provs.Count + " remaining");
                    }
                    var batchSize = provs.GroupBy(p => BatchKey(J.S(p, "client_id"))).ToDictionary(g => g.Key, g => g.Count());
                    int farm = provs.Count(p => batchSize[BatchKey(J.S(p, "client_id"))] >= 6);
                    if (farm > 0) Log("warn", "Pre-filter: deprioritized " + farm + " provider(s) with clustered sequential IDs (likely bulk farms)");
                    if (cfg.PreferRe != null)
                        Log("info", "Prioritizing providers inside ISP coverage regions: " + provs.Count(p => cfg.PreferRe.IsMatch(J.S(p, "location", "region"))));
                    provs = provs.OrderBy(p => batchSize[BatchKey(J.S(p, "client_id"))] >= 6 ? 1 : 0)
                                 .ThenBy(p => cfg.PreferRe != null && cfg.PreferRe.IsMatch(J.S(p, "location", "region")) ? 0 : 1)
                                 .ThenBy(p => J.N(p, "tier"))
                                 .ThenByDescending(p => J.N(p, "estimated_bytes_per_second"))
                                 .ToList();
                    lock (qLk) queue = new Queue<object>(provs);
                    Log("info", "Total " + total + " providers, " + provs.Count + " queued to test");
                    if (provs.Count == 0) { Log("err", "No candidate providers left (all skipped by pre-filter). Disable 'Skip Used' to re-test all, or choose another region/ISP."); return; }
                }

                // One worker thread per account
                foreach (var a in accs)
                {
                    var acc = a;
                    var t = new Thread(() => Worker(acc, cfg, multi)) { IsBackground = true, Name = "worker" };
                    workers.Add(t);
                    t.Start();
                }

                // Coordinator: prompt user once all free slots are filled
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
                            pr.Title = "Qualified IP Found";
                            pr.Message = (last != null ? last.Ip + " (" + last.Isp + ")" : "") + " · All slots filled. Keep and stop, or discard and keep screening.";
                            pr.Buttons.Add(new[] { "use", "Use & Stop", "primary" });
                            pr.Buttons.Add(new[] { "discard", "Discard & Continue", "ghost" });
                        }
                        else
                        {
                            pr.Title = "Proxy Slots Full (" + active + "/" + totalLimit + ")";
                            pr.Message = "Keep all and stop, discard the latest to continue, or discard any result card to free a slot.";
                            pr.Buttons.Add(new[] { "use", "Keep All & Stop", "primary" });
                            pr.Buttons.Add(new[] { "discard", "Discard Latest & Continue", "ghost" });
                        }
                        Log("ok", pr.Title + ", awaiting your decision");
                        string d = WaitDecision(pr);
                        if (d == "use" || d == "stop") { Log("ok", "Results kept, stopping screening"); break; }
                        if (d == "discard" && last != null && last.Status == "active") DiscardInternal(last, "Discarded by user");
                        Log("info", "Resuming screening");
                        continue;
                    }
                    Thread.Sleep(400);
                }
            }
            catch (Exception e)
            {
                Log("err", "Stopped due to error: " + e.Message);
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
                    Log("warn", "Cleaning up unconfirmed " + cur.Tag + "...");
                    a.Api.Remove(cur.ClientId, out err);
                    Doc.Ledger(St.EffectiveOutDir, cur, "Dropped", "Unconfirmed on stop");
                    a.Current = null;
                }
                int matched, tried; lock (Lk) { Stats.TryGetValue("matched", out matched); Stats.TryGetValue("tried", out tried); }
                int keep = SessionActive(null);
                Log("step", "Run finished: tried " + tried + ", qualified " + matched + ", kept " + keep + ". Results saved in " + St.EffectiveOutDir);
                lock (Lk) { Running = false; Paused = false; CurPrompt = null; Phase = "Stopped"; EndedAt = DateTime.Now; }
                try { RefreshAccount(); } catch { }
            }
        }

        // Screening loop for a single account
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
                    if (a.SlotLimit - a.OccupiedAtStart - active <= 0) { Sleep(700); continue; }   // Account full: wait for coordinator or freed slot
                    if (Volatile.Read(ref drawCounter) >= cfg.MaxDraws) { Log("warn", "Reached max attempts (" + cfg.MaxDraws + ")"); break; }

                    object prov = null;
                    Dictionary<string, object> connect;
                    string source;
                    if (cfg.Mode == "pin")
                    {
                        prov = NextProvider();
                        if (prov == null) { Log("warn", who + "Exhausted all candidate providers"); break; }
                        connect = J.D("client_id", J.S(prov, "client_id"));
                        double mbps = Math.Round(J.N(prov, "estimated_bytes_per_second") * 8 / 1e6, 1);
                        source = "Pinned " + (J.S(prov, "location", "region") + " " + J.S(prov, "location", "city")).Trim() + " tier" + J.S(prov, "tier") + " ~" + mbps + "Mbps";
                    }
                    else
                    {
                        connect = J.D("location_id", cfg.LocationId);
                        source = "Random";
                    }

                    if (!WaitQuota(a, multi)) { ReturnProvider(prov); break; }
                    string reject;
                    ProxyItem p;
                    try { p = a.Api.CreateProxy(connect, out reject); }
                    catch (Exception e) { Log("err", who + "CreateProxy error: " + e.Message); ReturnProvider(prov); if (!Sleep(5000)) break; continue; }
                    if (p == null)
                    {
                        ReturnProvider(prov);
                        var mr = Regex.Match(reject ?? "", @"allows (\d+) new prox\w* a minute");
                        if (mr.Success)
                        {
                            a.CreatePerMin = int.Parse(mr.Groups[1].Value);
                            Log("dim", who + "Hit creation rate limit (" + a.CreatePerMin + "/min), waiting for window reset");
                            lock (a.CreateTimes) { a.CreateTimes.Clear(); for (int i = 0; i < a.CreatePerMin; i++) a.CreateTimes.Add(DateTime.Now); }
                            continue;
                        }
                        var ml = Regex.Match(reject ?? "", @"limit of (\d+) active prox");
                        if (ml.Success)
                        {
                            int cap = int.Parse(ml.Groups[1].Value);
                            if (cap != a.SlotLimit) { a.SlotLimit = cap; Log("warn", who + "Actual plan limit is " + cap + " proxies; adjusted cap to " + cap); }
                            // Other proxies in account occupy slots: tighten limit accordingly
                            a.OccupiedAtStart = Math.Max(a.OccupiedAtStart, cap - active);
                            if (a.SlotLimit - a.OccupiedAtStart - active <= 0) Log("warn", who + "All slots occupied by other proxies in this account; pausing worker");
                            continue;
                        }
                        rejects++;
                        Log("warn", who + "CreateProxy rejected: " + reject);
                        if (rejects >= 6) { Log("err", who + "Rejected 6 times in a row; stopping worker"); break; }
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
                    Phase = "Testing " + p.Tag;
                    Log("info", "[" + p.Tag + "] Testing · " + (multi ? Alias(a) + " · " : "") + source);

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
                        Doc.Ledger(outDir, p, "Dropped", reason);
                        if (kind != "unknown") Cache.Put(p.ProviderId, kind, p.Ip, p.Isp);
                        Stat(kind);
                        Log("dim", "[" + p.Tag + "] Rejected: " + reason);
                        if (stopReq) break;
                        Sleep(800);
                        continue;
                    }

                    // Confirmation: wait N seconds, re-probe 3 times, require identical exit IP
                    int wait = cfg.Mode == "pin" ? cfg.ConfirmSec : Math.Max(cfg.ConfirmSec, 300);
                    if (wait > 0)
                    {
                        Phase = "Confirming " + p.Tag;
                        Log("ok", "[" + p.Tag + "] Passed all checks, re-verifying exit IP in " + wait + "s");
                        if (!Sleep(wait * 1000)) break;
                    }
                    var ips = new List<string>();
                    long msSum = 0; int okCnt = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        long ms; string ip = Probe.ExitIp(p, cfg.ProbeTimeoutMs, out ms);
                        ips.Add(ip ?? "FAIL");
                        if (ip != null) { msSum += ms; okCnt++; }
                        if (i < 2) Sleep(1500);
                    }
                    if (ips.Any(x => x != p.Ip))
                    {
                        string why = "Exit IP changed/failed during confirmation: " + string.Join(",", ips);
                        string err;
                        a.Api.Remove(p.ClientId, out err);
                        a.Current = null;
                        Doc.Ledger(outDir, p, "Dropped", why);
                        Cache.Put(p.ProviderId, "unstable", p.Ip, p.Isp);
                        Stat("unstable");
                        Log("warn", "[" + p.Tag + "] " + why + ", removed");
                        continue;
                    }
                    if (okCnt > 0) p.LatencyMs = (p.LatencyMs + msSum / okCnt) / 2;

                    // Qualified
                    p.Status = "active";
                    Store.Upsert(p);
                    lock (Lk) { SessionIds.Add(p.ClientId); a.Proxies.Add(J.D("client_id", p.ClientId)); }
                    a.Current = null;
                    Cache.Put(p.ProviderId, "ok", p.Ip, p.Isp);
                    Stat("matched");
                    Doc.Ledger(outDir, p, "★Qualified", "");
                    string file = "";
                    try { file = Doc.SaveFiles(p, ActiveItems(), outDir); } catch (Exception e) { Log("warn", "Failed to save result files: " + e.Message); }
                    Log("ok", "★ [" + p.Tag + "] Qualified: " + p.Ip + " · " + p.Isp + " · " + p.Geo + " · " + p.LatencyMs + " ms" + (multi ? " · " + Alias(a) : ""));
                    if (file.Length > 0) Log("dim", "Saved: " + file);
                }
            }
            catch (Exception e)
            {
                Log("err", who + "Error: " + e.Message);
                Paths.LogError(e.ToString());
            }
        }

        List<ProxyItem> ActiveItems()
        {
            HashSet<string> ids;
            lock (Lk) { ids = new HashSet<string>(Accounts.SelectMany(a => a.Proxies).Select(c => J.S(c, "client_id"))); foreach (var s in SessionIds) ids.Add(s); }
            return Store.Snapshot().Where(x => x.Status == "active" && ids.Contains(x.ClientId)).ToList();
        }

        // ------------------------------------------------------------ Full evaluation of a single candidate
        static readonly Regex DcRe = new Regex(@"amazon|\baws\b|google llc|google cloud|microsoft|azure|oracle|digitalocean|vultr|choopa|linode|akamai|\bovh|hetzner|gocodeit|3xk|atlas|hostpapa|leaseweb|contabo|alibaba|tencent|m247|datacamp|cdn77|psychz|quadranet|colocrossing|hostinger|cloudflare|zenlayer|ucloud|hostwinds|interserver|hosting|data ?cent(er|re)|\bcolo\b|colocation|\bvps\b|dedicated|cloud", RegexOptions.IgnoreCase);
        static readonly HashSet<string> KnownDc = new HashSet<string> { "23.246.184.30", "23.246.184.33" };

        internal bool Evaluate(ProxyItem p, RunConfig cfg, out string kind, out string reason)
        {
            kind = "bad"; reason = "";
            // 1) Initial probe: single attempt
            long ms;
            string ip = Probe.ExitIp(p, cfg.ProbeTimeoutMs, out ms);
            if (ip == null) { kind = "dead"; reason = "Dead node (no response in " + cfg.ProbeTimeoutMs / 1000 + "s)"; return false; }
            p.Ip = ip; p.LatencyMs = ms;
            if (KnownDc.Contains(ip)) { reason = "Known datacenter IP " + ip; return false; }

            // 2) ip-api: ISP / hosting / country (fast lookup)
            var info = Sites.IpApi(ip);
            if (info == null) { kind = "unknown"; reason = "ip-api lookup failed"; return false; }
            p.Country = J.S(info, "countryCode"); p.Region = J.S(info, "regionName"); p.City = J.S(info, "city");
            p.Isp = J.S(info, "isp"); p.Org = J.S(info, "org"); p.As = J.S(info, "as");
            p.Hosting = J.B(info, "hosting"); p.Mobile = J.B(info, "mobile");
            string ispAll = p.Isp + " | " + p.Org + " | " + p.As;
            var basic = new SiteCheck { Site = "ipapi", Title = "ip-api.com" };
            basic.F("ISP", p.Isp); basic.F("ASN", p.As); basic.F("Hosting", p.Hosting ? "Yes" : "No"); basic.F("Mobile", p.Mobile ? "Yes" : "No");
            basic.Summary = p.Isp + " · " + (p.Hosting ? "Datacenter" : "Non-DC") + (p.Mobile ? " · Mobile" : "");
            p.Checks.Clear();
            p.Checks.Add(basic);
            if (p.Hosting) { basic.Pass = false; reason = "Datacenter hosting=true (" + p.Isp + ")"; return false; }
            if (DcRe.IsMatch(ispAll)) { basic.Pass = false; reason = "Datacenter ISP (" + p.Isp + ")"; return false; }
            if (cfg.Country.Length > 0 && !string.Equals(p.Country, cfg.Country, StringComparison.OrdinalIgnoreCase)) { reason = "Country mismatch (" + p.Country + ")"; return false; }
            if (cfg.IspRe != null && !cfg.IspRe.IsMatch(ispAll)) { kind = "isp"; reason = "ISP mismatch (" + p.Isp + ")"; return false; }
            basic.Pass = true;
            Log("info", "    Exit " + ip + " · " + p.Isp + " · " + p.Geo + " · " + ms + " ms");

            // 3) Stability & latency: 2 extra probes
            var ips = new List<string> { ip };
            long sum = ms; int ok = 1;
            for (int i = 0; i < 2; i++)
            {
                Sleep(1200);
                long m2; string ip2 = Probe.ExitIp(p, cfg.ProbeTimeoutMs, out m2);
                ips.Add(ip2 ?? "FAIL");
                if (ip2 != null) { sum += m2; ok++; }
            }
            if (ips.Where(x => x != "FAIL").Distinct().Count() > 1) { kind = "unstable"; reason = "Rotating exit IP (" + string.Join(",", ips) + ")"; return false; }
            if (ok < 3) { kind = "unstable"; reason = "Unstable exit IP (" + string.Join(",", ips) + ")"; return false; }
            p.LatencyMs = sum / ok;
            if (cfg.Crit.MaxLatency > 0 && p.LatencyMs > cfg.Crit.MaxLatency) { kind = "site"; reason = "Latency " + p.LatencyMs + "ms > " + cfg.Crit.MaxLatency + "ms"; return false; }

            // 4) Selected IP reputation sites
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
                catch (Exception e) { sc = new SiteCheck { Site = s, Title = s, Error = e.Message, Summary = "Lookup failed" }; }
                p.Checks.Add(sc);
                if (sc.Error != null) { Log("warn", "    " + sc.Title + ": " + sc.Error + ", skipped"); continue; }
                Log("info", "    " + sc.Title + ": " + sc.Summary + (sc.Pass == false ? " ✗" : " ✓"));
                if (sc.Pass == false) { kind = "site"; reason = sc.Fail; return false; }
            }
            return true;
        }

        // ------------------------------------------------------------ Results / My Proxies
        void DiscardInternal(ProxyItem p, string why)
        {
            var a = OwnerOf(p.ClientId);
            if (a == null) { Log("err", "Could not find which account owns this proxy"); return; }
            string err;
            if (a.Api.Remove(p.ClientId, out err) || (err ?? "").Length == 0)
            {
                p.Status = "discarded";
                Store.Upsert(p);
                Doc.Ledger(St.EffectiveOutDir, p, "Discarded", why);
                lock (Lk) a.Proxies.RemoveAll(c => J.S(c, "client_id") == p.ClientId);
                Log("warn", "Discarded and deleted " + p.Ip + " (" + p.Tag + ")");
            }
            else Log("err", "Delete failed: " + err);
        }

        public void Discard(string clientId)
        {
            var p = Store.Find(clientId);
            if (p == null) { RemoveProxy(clientId); return; }
            DiscardInternal(p, "Discarded by user");
            if (Paused && CurPrompt != null && CurPrompt.Type == "full") Decide("freed");
        }

        // Hide discarded results from UI list (empty clientId = clear all discarded); files and store stay intact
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
            if (a == null) throw new Exception("Could not find which account owns this proxy");
            string err;
            if (!a.Api.Remove(clientId, out err)) throw new Exception("Delete failed: " + err);
            var p = Store.Find(clientId);
            if (p != null) { p.Status = "discarded"; Store.Upsert(p); }
            lock (Lk) a.Proxies.RemoveAll(c => J.S(c, "client_id") == clientId);
            Log("warn", "Deleted proxy " + clientId + " (" + Alias(a) + ")");
        }

        // Check current exit IP of an existing proxy (also refreshes the 30-day inactivity timer)
        public Dictionary<string, object> CheckProxy(string clientId)
        {
            Func<object> find = () => { lock (Lk) return Accounts.SelectMany(x => x.Proxies).FirstOrDefault(x => J.S(x, "client_id") == clientId && J.G(x, "proxy_client") != null); };
            object c = find();
            if (c == null) { RefreshAccount(); c = find(); }
            if (c == null) throw new Exception("This proxy no longer exists in your accounts");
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
                Log("err", "Proxy " + p.Host + ":" + p.Port + " did not respond: provider may be offline; retry later or delete and re-pin");
                return J.D("ok", false, "message", "No response: provider may be offline");
            }
            var info = Sites.IpApi(ip);
            string isp = J.S(info, "isp");
            bool same = known == null || known.Ip == ip;
            Log(same ? "ok" : "warn", "Proxy " + p.Host + ":" + p.Port + " exit " + ip + " · " + isp + " · " + ms + "ms" +
                (known == null ? "" : same ? " (unchanged)" : " (was " + known.Ip + ", changed)"));
            if (known == null)
            {
                var owner = OwnerOf(clientId);
                p.Ip = ip; p.Isp = isp; p.Country = J.S(info, "countryCode"); p.Region = J.S(info, "regionName"); p.City = J.S(info, "city");
                p.As = J.S(info, "as"); p.Org = J.S(info, "org"); p.LatencyMs = ms; p.Tag = "imported"; p.Source = "Existing account proxy";
                if (owner != null) { p.AccountId = owner.Id; p.AccountLabel = Alias(owner); }
                Store.Upsert(p);
            }
            return J.D("ok", true, "ip", ip, "isp", isp, "ms", ms, "same", same, "was", known == null ? "" : known.Ip);
        }

        // Re-pin by Provider ID (automatically selects an enabled account with a free slot)
        public void Repin(string providerId, RunConfig cfg)
        {
            if (Running) throw new Exception("Screening is running; stop first before re-pinning");
            lock (Lk) { Running = true; Phase = "Re-pinning"; stopReq = false; stopEvt.Reset(); StartedAt = DateTime.Now; Stats = new Dictionary<string, int>(); SessionIds = new List<string>(); }
            var th = new Thread(() =>
            {
                Account a = null;
                ProxyItem cur = null;
                try
                {
                    Log("step", "Re-pinning provider " + providerId + "...");
                    RefreshAccount();
                    lock (Lk) a = Accounts.FirstOrDefault(x => x.Enabled && x.Error.Length == 0 && x.Proxies.Count < x.SlotLimit);
                    if (a == null) { Log("err", "All account slots are full: delete a broken proxy in 'My Proxies' first"); return; }
                    string reject;
                    var p = a.Api.CreateProxy(J.D("client_id", providerId), out reject);
                    if (p == null) { Log("err", "CreateProxy rejected: " + reject); return; }
                    p.Tag = "repin"; p.ProviderId = providerId; p.Source = "Re-pinned provider=" + providerId; p.Time = DateTime.Now;
                    p.AccountId = a.Id; p.AccountLabel = Alias(a);
                    cur = p;
                    string kind, reason;
                    if (!Evaluate(p, cfg, out kind, out reason))
                    {
                        string err; a.Api.Remove(p.ClientId, out err); cur = null;
                        Log("err", "Re-pin failed: " + reason + ". The provider may be offline or changed IP; retry later or run a new search.");
                        return;
                    }
                    p.Status = "active";
                    Store.Upsert(p);
                    lock (Lk) { SessionIds.Add(p.ClientId); a.Proxies.Add(J.D("client_id", p.ClientId)); }
                    cur = null;
                    try { Doc.SaveFiles(p, ActiveItems(), St.EffectiveOutDir); } catch { }
                    Log("ok", "★ Re-pin succeeded: " + p.Ip + " · " + p.Isp + " · " + p.LatencyMs + " ms · " + Alias(a) + " (token changed; update your client config)");
                }
                catch (Exception e) { Log("err", "Re-pin error: " + e.Message); }
                finally
                {
                    if (cur != null && a != null) { string err; a.Api.Remove(cur.ClientId, out err); }
                    lock (Lk) { Running = false; Phase = "Stopped"; EndedAt = DateTime.Now; }
                    try { RefreshAccount(); } catch { }
                }
            }) { IsBackground = true };
            th.Start();
        }

        // Cleanup on exit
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
