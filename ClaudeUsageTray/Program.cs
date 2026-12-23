using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ClaudeUsageTray;

// ===========================================================================
// 設定・テーマ
// ===========================================================================
static class Theme
{
    public static readonly Color BG    = Color.FromArgb(0x13, 0x14, 0x17);
    public static readonly Color CARD  = Color.FromArgb(0x1d, 0x1f, 0x24);
    public static readonly Color FG    = Color.FromArgb(0xec, 0xee, 0xf2);
    public static readonly Color SUB   = Color.FromArgb(0x78, 0x7c, 0x87);
    public static readonly Color FAINT = Color.FromArgb(0x56, 0x5a, 0x64);
    public static readonly Color ACCENT= Color.FromArgb(0xe0, 0x8b, 0x6a);
    public static readonly Color TRACK = Color.FromArgb(0x2a, 0x2d, 0x34);
    public static readonly Color BORDER= Color.FromArgb(0x3a, 0x3d, 0x45);

    public static Color Gauge(double pct)
    {
        if (pct >= 1.0) return Color.FromArgb(239, 68, 68);
        if (pct >= 0.8) return Color.FromArgb(249, 115, 22);
        if (pct >= 0.5) return Color.FromArgb(250, 204, 21);
        return Color.FromArgb(74, 222, 128);
    }
}

static class Util
{
    public static string Abbr(double n)
    {
        if (n >= 1_000_000_000) return (n / 1_000_000_000).ToString("0.0") + "B";
        if (n >= 1_000_000)     return (n / 1_000_000).ToString("0.0") + "M";
        if (n >= 10_000)        return (n / 1000).ToString("0") + "k";
        if (n >= 1_000)         return (n / 1000).ToString("0.0") + "k";
        return ((long)n).ToString();
    }

    public static string Hms(double seconds)
    {
        if (seconds < 0) seconds = 0;
        long s = (long)seconds;
        return $"{s / 3600}:{(s % 3600) / 60:00}:{s % 60:00}";
    }

    public static double NowEpoch() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

// ===========================================================================
// Claude データの場所解決（Windows → WSL 自動検出 → 手動指定）
// ===========================================================================
static class Paths
{
    static string CfgFile;
    static string _override;
    public static string Home { get; private set; }

    public static void Init(string dataDir)
    {
        CfgFile = Path.Combine(dataDir, "config.json");
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(CfgFile));
            if (d.RootElement.TryGetProperty("claudeHome", out var v)) _override = v.GetString();
        }
        catch { }
        Home = Resolve();
    }

    public static bool HasCreds(string home)
        => !string.IsNullOrEmpty(home) && File.Exists(Path.Combine(home, ".claude", ".credentials.json"));

    public static string Diag = "";

    static string Resolve()
    {
        if (HasCreds(_override)) { Diag = "override"; return _override; }
        string win = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (HasCreds(win)) { Diag = "windows"; return win; }

        // (1) wsl.exe で既定ディストロのホームを直接解決（同時にWSLを起動＝UNCも有効化）
        try
        {
            string name = RunWsl("-e", "sh", "-lc", "printf %s \"$WSL_DISTRO_NAME\"");
            string home = RunWsl("-e", "sh", "-lc", "printf %s \"$HOME\"");
            Diag = $"wsl name='{name}' home='{home}'";
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(home) && home.StartsWith("/"))
            {
                string unc = @"\\wsl.localhost\" + name + home.Replace('/', '\\');
                if (HasCreds(unc)) { Diag += " -> FOUND(unc)"; return unc; }
                string unc2 = @"\\wsl$\" + name + home.Replace('/', '\\');
                if (HasCreds(unc2)) { Diag += " -> FOUND(wsl$)"; return unc2; }
                Diag += " -> creds無し(" + unc + ")";
            }
        }
        catch (Exception ex) { Diag = "wsl.exe失敗: " + ex.Message; }

        // (2) \\wsl.localhost\ の列挙（フォールバック）
        foreach (var root in new[] { @"\\wsl.localhost\", @"\\wsl$\" })
        {
            try
            {
                foreach (var distro in Directory.GetDirectories(root))
                {
                    string r = Path.Combine(distro, "root");
                    if (HasCreds(r)) { Diag += " enum->root"; return r; }
                    string homes = Path.Combine(distro, "home");
                    if (!Directory.Exists(homes)) continue;
                    foreach (var uh in Directory.GetDirectories(homes))
                        if (HasCreds(uh)) { Diag += " enum->" + uh; return uh; }
                }
            }
            catch { }
        }
        return _override ?? win;
    }

    static string RunWsl(params string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "wsl.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi);
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(6000);
            return o.Trim();
        }
        catch { return null; }
    }

    public static void Rescan() => Home = Resolve();

    public static void SetHome(string home)
    {
        _override = home; Home = home;
        try { File.WriteAllText(CfgFile, JsonSerializer.Serialize(new { claudeHome = home })); } catch { }
    }

    public static bool Found => HasCreds(Home);
    public static string Creds => Path.Combine(Home ?? "", ".claude", ".credentials.json");
    public static string Config => Path.Combine(Home ?? "", ".claude.json");
    public static string Projects => Path.Combine(Home ?? "", ".claude", "projects");
}

// ===========================================================================
// スナップショット
// ===========================================================================
class Snap
{
    public bool Official;
    public bool PctAvailable;
    public double Pct;            // 0..1（公式）
    public double ResetEpoch;     // セッション枠リセット時刻
    public double? WeekPct, SonnetPct, OpusPct;
    public double WeekReset;
    public string TierLabel = "不明";
    public bool Found;            // Claude データの場所が見つかっているか
    // ローカル内訳（現在の枠）
    public long In, Out, Cw, Cr;
    public int Count;
    public List<(string model, double tok)> ByModel = new();
    // 履歴（公式%・古い→新しい）
    public List<(double start, double pct)> History = new();
}

// ===========================================================================
// 公式API + 履歴記録 + プラン階層
// ===========================================================================
class UsageService
{
    const string USAGE_URL = "https://api.anthropic.com/api/oauth/usage";
    const double MIN_INTERVAL = 120;   // 2分（定常ポーリング。429時はBACKOFFで自動抑制）
    const double BACKOFF = 900;        // 429時15分
    const double CACHE_TTL = 1800;     // 取得値30分有効

    static readonly HttpClient Http = new(new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(12) };

    string CredPath => Paths.Creds;
    string ConfigPath => Paths.Config;
    string DataDir;
    string HistoryFile;

    double _lastFetch = 0, _backoffUntil = 0;
    object _lastData = null; double _lastDataAt = 0;
    string _tierLabel = null;
    public string LastNote = "init";

    string CacheFile => Path.Combine(DataDir, "official_cache.json");

    public UsageService(string dataDir)
    {
        DataDir = dataDir;
        HistoryFile = Path.Combine(dataDir, "blocks_history.json");
        // 起動時、直近の公式値（30分以内）を復元 → 再起動直後も即表示
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(CacheFile));
            var r = doc.RootElement;
            double at = r.GetProperty("at").GetDouble();
            if (Util.NowEpoch() - at < CACHE_TTL)
            {
                double? G(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : (double?)null;
                _lastData = new Off
                {
                    FivePct = G("five") ?? 0,
                    FiveReset = G("reset") ?? 0,
                    Week = G("week"), WeekReset = G("weekReset"),
                    Sonnet = G("sonnet"), Opus = G("opus")
                };
                _lastDataAt = at;
            }
        }
        catch { }
    }

    void SaveCache(Off o)
    {
        try
        {
            var obj = new { at = Util.NowEpoch(), five = o.FivePct, reset = o.FiveReset,
                            week = o.Week, weekReset = o.WeekReset, sonnet = o.Sonnet, opus = o.Opus };
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(obj));
        }
        catch { }
    }

    // --- プラン階層 ---
    public string TierLabel()
    {
        if (_tierLabel != null) return _tierLabel;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
            string tier = null;
            if (doc.RootElement.TryGetProperty("oauthAccount", out var acct) &&
                acct.TryGetProperty("userRateLimitTier", out var t))
                tier = t.GetString();
            _tierLabel = tier switch
            {
                "default_claude_pro" => "Pro",
                "default_claude_max_5x" => "Premium",
                "default_claude_max_20x" => "Max 20x",
                null => "不明",
                _ => tier
            };
        }
        catch { _tierLabel = "不明"; }
        return _tierLabel;
    }

    string ReadToken()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(CredPath));
            if (doc.RootElement.TryGetProperty("claudeAiOauth", out var o) &&
                o.TryGetProperty("accessToken", out var t))
                return t.GetString();
        }
        catch { }
        return null;
    }

    static double NormPct(JsonElement e, string name)
    {
        // 公式APIの utilization は常に 0〜100（％）。常に /100 する。
        // （以前は「1.5以下は既に割合」と誤判定し、1.0%→100% になるバグがあった）
        if (e.ValueKind != JsonValueKind.Object) return double.NaN;
        if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
            return v.GetDouble() / 100.0;
        return double.NaN;
    }

    static double NormReset(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return 0;
        foreach (var name in new[] { "resets_at", "reset_at" })
        {
            if (e.TryGetProperty(name, out var v))
            {
                if (v.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var dto))
                    return dto.ToUnixTimeMilliseconds() / 1000.0;
                if (v.ValueKind == JsonValueKind.Number)
                {
                    double d = v.GetDouble();
                    return d > 1e12 ? d / 1000.0 : d;
                }
            }
        }
        return 0;
    }

    public class Off
    {
        public double FivePct, FiveReset;
        public double? Week, WeekReset, Sonnet, Opus;
    }

    Off Parse(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("five_hour", out var five)) return null;
            double fp = NormPct(five, "utilization");
            if (double.IsNaN(fp)) fp = NormPct(five, "used_percentage");
            if (double.IsNaN(fp)) return null;
            var o = new Off { FivePct = fp, FiveReset = NormReset(five) };
            if (root.TryGetProperty("seven_day", out var sd))
            {
                double p = NormPct(sd, "utilization");
                if (!double.IsNaN(p)) { o.Week = p; o.WeekReset = NormReset(sd); }
            }
            if (root.TryGetProperty("seven_day_sonnet", out var so))
            {
                double p = NormPct(so, "utilization");
                if (!double.IsNaN(p)) o.Sonnet = p;
            }
            if (root.TryGetProperty("seven_day_opus", out var op))
            {
                double p = NormPct(op, "utilization");
                if (!double.IsNaN(p)) o.Opus = p;
            }
            return o;
        }
        catch { return null; }
    }

    // 公式取得（スロットル付き）。取得できなければ直近キャッシュ(30分)を返す。
    public Off GetOfficial(bool force = false)
    {
        double now = Util.NowEpoch();
        Off fresh = null;
        if (now < _backoffUntil) LastNote = "backoff";
        else if (!force && now - _lastFetch < MIN_INTERVAL) LastNote = "throttle";
        else
        {
            _lastFetch = now;
            string token = ReadToken();
            if (token == null) LastNote = "no-token";
            else
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, USAGE_URL);
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                    req.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
                    req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                    req.Headers.TryAddWithoutValidation("User-Agent", "claude-usage-tray/2.0");
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                    using var resp = Http.Send(req);
                    if ((int)resp.StatusCode == 429) { _backoffUntil = now + BACKOFF; LastNote = "429"; }
                    else if (resp.IsSuccessStatusCode)
                    {
                        string raw = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        fresh = Parse(raw);
                        LastNote = fresh != null ? "ok" : "parse-fail";
                    }
                    else LastNote = "http-" + (int)resp.StatusCode;
                }
                catch (Exception ex) { LastNote = "ex:" + ex.GetType().Name; }
            }
        }
        if (fresh != null) { _lastData = fresh; _lastDataAt = now; SaveCache(fresh); }
        return (_lastData is Off cached && now - _lastDataAt < CACHE_TTL) ? cached : null;
    }

    // --- 履歴（公式%・枠ごとピーク） ---
    public Dictionary<string, double[]> LoadHistory()
    {
        // value = [reset, peak]
        var res = new Dictionary<string, double[]>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(HistoryFile));
            foreach (var p in doc.RootElement.EnumerateObject())
                res[p.Name] = new[] { p.Value.GetProperty("reset").GetDouble(),
                                      p.Value.GetProperty("peak").GetDouble() };
        }
        catch { }
        return res;
    }

    public Dictionary<string, double[]> RecordBlock(double reset, double pct)
    {
        var h = LoadHistory();
        if (reset > 0)
        {
            // 近い枠(±30分)は同一枠として統合（resets_atのドリフトで分裂しないように）。
            // 実際の別枠は5時間離れているので誤統合しない。
            string key = h.FirstOrDefault(kv => Math.Abs(kv.Value[0] - reset) < 1800).Key
                         ?? ((long)reset).ToString();
            // 各枠は「最新の使用率」で上書き（枠内で増える一方なので、最新≒その枠の到達値。
            // 瞬間スパイクや過去の誤値が張り付かないようにする）。
            h[key] = new[] { reset, pct };
            double cutoff = Util.NowEpoch() - 31 * 24 * 3600;
            h = h.Where(kv => kv.Value[0] > cutoff).ToDictionary(kv => kv.Key, kv => kv.Value);
            try
            {
                var obj = h.ToDictionary(kv => kv.Key, kv => new { reset = kv.Value[0], peak = kv.Value[1] });
                File.WriteAllText(HistoryFile, JsonSerializer.Serialize(obj));
            }
            catch { }
        }
        return h;
    }
}

// ===========================================================================
// ローカルのトークン内訳（直近5時間ぶんだけ・増分読み）
// ===========================================================================
class LocalReader
{
    static string ProjectsDir => Paths.Projects;

    class FileState { public long Offset; public List<double[]> Evs = new(); } // ev=[t,in,out,cw,cr], model別はまとめてキーで持つ
    // ev: [t, in, out, cw, cr, modelCode]  modelCode: 0 opus,1 sonnet,2 haiku,3 other
    readonly Dictionary<string, FileState> _cache = new();

    static int ModelCode(string m)
    {
        m = (m ?? "").ToLowerInvariant();
        if (m.Contains("opus")) return 0;
        if (m.Contains("sonnet")) return 1;
        if (m.Contains("haiku")) return 2;
        return 3;
    }
    static readonly string[] ModelName = { "opus", "sonnet", "haiku", "other" };

    public void Refresh()
    {
        double now = Util.NowEpoch();
        double recentCut = DateTimeOffset.UtcNow.AddHours(-5.5).ToUnixTimeSeconds();
        double pruneCut = now - 6 * 3600;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(ProjectsDir, "*.jsonl", SearchOption.AllDirectories); }
        catch { return; }

        foreach (var path in files)
        {
            DateTime mt;
            long len;
            try { var fi = new FileInfo(path); mt = fi.LastWriteTimeUtc; len = fi.Length; }
            catch { continue; }
            bool known = _cache.ContainsKey(path);
            // 直近5.5h以内に更新されたファイル、または既に追跡中のものだけ読む
            if (!known && ((DateTimeOffset)mt).ToUnixTimeSeconds() < recentCut) continue;

            var st = known ? _cache[path] : new FileState();
            if (len < st.Offset) { st.Offset = 0; st.Evs.Clear(); } // ローテーション/切詰め
            if (len > st.Offset)
            {
                try { ReadNew(path, st, len, pruneCut); }
                catch { }
            }
            // 6hより古いイベントは捨てる
            st.Evs.RemoveAll(e => e[0] < pruneCut);
            _cache[path] = st;
        }
        // 長い行で膨らんだ行バッファは持ち越さない
        if (_line.Capacity > (1 << 20)) _line = new MemoryStream();
    }

    // 追記分を小さなバッファで流し読みする（会話ログは 1 本で数百MBになる。
    // 丸ごと読むと起動時に GB 単位のメモリを取り、その後も返らない）。
    const int MAX_LINE = 8 << 20;              // これより長い行は読み飛ばす
    readonly byte[] _buf = new byte[64 * 1024];
    MemoryStream _line = new();

    void ReadNew(string path, FileState st, long len, double pruneCut)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, _buf.Length, FileOptions.SequentialScan);
        fs.Seek(st.Offset, SeekOrigin.Begin);
        long pos = st.Offset, remaining = len - st.Offset;
        bool skip = false;                     // 長すぎる行の読み飛ばし中
        _line.SetLength(0);
        while (remaining > 0)
        {
            int n = fs.Read(_buf, 0, (int)Math.Min(_buf.Length, remaining));
            if (n <= 0) break;
            remaining -= n;
            int start = 0;
            while (true)
            {
                int nl = Array.IndexOf(_buf, (byte)'\n', start, n - start);
                int end = nl < 0 ? n : nl;
                if (!skip)
                {
                    if (_line.Length + (end - start) > MAX_LINE) { skip = true; _line.SetLength(0); }
                    else _line.Write(_buf, start, end - start);
                }
                if (nl < 0) break;             // 行の途中。続きは次のチャンク
                if (!skip) ParseLine(_line.GetBuffer(), (int)_line.Length, st, pruneCut);
                _line.SetLength(0); skip = false;
                start = nl + 1;
                st.Offset = pos + start;       // 完全な行（改行まで）だけ読了扱い
            }
            pos += n;
        }
        _line.SetLength(0);
    }

    static readonly byte[] KeyUsage = Encoding.ASCII.GetBytes("\"usage\"");
    static readonly byte[] KeyAssistant = Encoding.ASCII.GetBytes("\"assistant\"");

    static void ParseLine(byte[] buf, int len, FileState st, double pruneCut)
    {
        var span = new ReadOnlySpan<byte>(buf, 0, len);
        if (span.IndexOf(KeyUsage) < 0 || span.IndexOf(KeyAssistant) < 0) return;
        try
        {
            using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buf, 0, len));
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var ty) || ty.GetString() != "assistant") return;
            if (!root.TryGetProperty("timestamp", out var tse)) return;
            if (!DateTimeOffset.TryParse(tse.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var dto)) return;
            double t = dto.ToUnixTimeMilliseconds() / 1000.0;
            if (t < pruneCut) return;
            if (!root.TryGetProperty("message", out var msg)) return;
            if (!msg.TryGetProperty("usage", out var u)) return;
            long g(string k) => u.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
            int mc = ModelCode(msg.TryGetProperty("model", out var mm) ? mm.GetString() : null);
            st.Evs.Add(new double[] {
                t,
                g("input_tokens"), g("output_tokens"),
                g("cache_creation_input_tokens"), g("cache_read_input_tokens"), mc });
        }
        catch { }
    }

    // windowStart 以降のイベントを集計
    public (long inn, long outt, long cw, long cr, int count, List<(string, double)> byModel) Breakdown(double windowStart)
    {
        long inn = 0, outt = 0, cw = 0, cr = 0; int count = 0;
        var modelTot = new double[4];
        foreach (var st in _cache.Values)
            foreach (var e in st.Evs)
            {
                if (e[0] < windowStart) continue;
                inn += (long)e[1]; outt += (long)e[2]; cw += (long)e[3]; cr += (long)e[4];
                count++;
                modelTot[(int)e[5]] += e[1] + e[2] + e[3] + e[4];
            }
        var list = new List<(string, double)>();
        for (int i = 0; i < 4; i++) if (modelTot[i] > 0) list.Add((ModelName[i], modelTot[i]));
        list.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        return (inn, outt, cw, cr, count, list);
    }
}

// ===========================================================================
// アプリ本体（トレイ）
// ===========================================================================
class TrayContext : ApplicationContext
{
    readonly NotifyIcon _ni;
    readonly UsageService _svc;
    readonly LocalReader _local;
    readonly RemoteControl _remote;
    readonly System.Threading.Timer _timer;
    readonly SynchronizationContext _ui;
    PopupForm _popup;
    Snap _snap = new();
    IntPtr _prevIcon = IntPtr.Zero;
    readonly string _dataDir;

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    public TrayContext()
    {
        _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeUsageTray");
        Directory.CreateDirectory(_dataDir);
        var dataDir = _dataDir;
        Paths.Init(_dataDir);          // Windows→WSL 自動検出（or 保存済みの手動指定）
        _svc = new UsageService(dataDir);
        _local = new LocalReader();

        var menu = new ContextMenuStrip();
        menu.Items.Add("詳細を表示", null, (s, e) => TogglePopup());
        menu.Items.Add("今すぐ更新", null, (s, e) => Task.Run(() => DoRefresh(true)));
        menu.Items.Add(new ToolStripSeparator());
        var auto = new ToolStripMenuItem("Windows起動時に自動で開始") { Checked = IsAutoStart() };
        auto.Click += (s, e) => { auto.Checked = !auto.Checked; SetAutoStart(auto.Checked); };
        menu.Items.Add(auto);
        menu.Items.Add("Claudeデータの場所を指定…", null, (s, e) => PickFolder());
        menu.Items.Add(new ToolStripSeparator());
        _remote = new RemoteControl(_dataDir);
        menu.Items.Add(RemoteMenu());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("終了", null, (s, e) => Quit());

        _ni = new NotifyIcon
        {
            Visible = true,
            Text = "Claude 5時間枠",
            Icon = RingIcon(0, false),
            ContextMenuStrip = menu
        };
        _ni.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) TogglePopup(); };

        // Control生成後ならWinFormsの同期コンテキストが入っている
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _timer = new System.Threading.Timer(_ => DoRefresh(false), null, 500, 120_000);
        _remote.Changed += () => _ui.Post(_ => UpdateRemoteMenu(), null);
        UpdateRemoteMenu();
        _remote.Start();
    }

    void DoRefresh(bool force)
    {
        Snap snap = new();
        try
        {
            if (!Paths.Found) Paths.Rescan();   // 未検出ならWSL等を再走査（後から起動した場合に拾う）
            snap.Found = Paths.Found;
            snap.TierLabel = _svc.TierLabel();
            var off = _svc.GetOfficial(force);
            _local.Refresh();
            double now = Util.NowEpoch();

            snap.Official = off != null;
            bool avail = off != null && off.FiveReset > now;
            snap.PctAvailable = avail;
            Dictionary<string, double[]> hist;
            if (avail)
            {
                snap.Pct = off.FivePct;
                snap.ResetEpoch = off.FiveReset;
                hist = _svc.RecordBlock(off.FiveReset, off.FivePct);
            }
            else hist = _svc.LoadHistory();

            if (off != null)
            {
                snap.WeekPct = off.Week; snap.WeekReset = off.WeekReset ?? 0;
                snap.SonnetPct = off.Sonnet; snap.OpusPct = off.Opus;
            }

            double winStart = avail ? off.FiveReset - 5 * 3600 : now - 5 * 3600;
            var (inn, outt, cw, cr, cnt, bm) = _local.Breakdown(winStart);
            snap.In = inn; snap.Out = outt; snap.Cw = cw; snap.Cr = cr; snap.Count = cnt; snap.ByModel = bm;

            snap.History = hist.Values.OrderBy(v => v[0]).TakeLast(10)
                              .Select(v => (v[0] - 5 * 3600, v[1])).ToList();
        }
        catch { }

        try
        {
            var status = new
            {
                note = _svc.LastNote,
                found = snap.Found,
                claude_home = Paths.Home,
                detect = Paths.Diag,
                official = snap.Official,
                pct_available = snap.PctAvailable,
                pct = snap.PctAvailable ? (snap.Pct * 100).ToString("0.0") + "%" : "—",
                reset_remaining = snap.PctAvailable ? Util.Hms(snap.ResetEpoch - Util.NowEpoch()) : null,
                week_pct = snap.WeekPct,
                tier = snap.TierLabel,
                breakdown = new { snap.In, snap.Out, snap.Cw, snap.Cr, snap.Count },
                history_count = snap.History.Count
            };
            File.WriteAllText(Path.Combine(_dataDir, "status.json"),
                JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }

        _ui.Post(_ => ApplyUi(snap), null);
    }

    void ApplyUi(Snap snap)
    {
        _snap = snap;
        // トレイアイコン更新
        var ico = RingIcon(snap.Pct, snap.PctAvailable);
        _ni.Icon = ico;
        if (_prevIcon != IntPtr.Zero) DestroyIcon(_prevIcon);
        _prevIcon = ico.Handle;
        UpdateTip();
        // ポップアップ
        if (_popup != null && _popup.Visible) _popup.UpdateSnap(snap);
    }

    void UpdateTip()
    {
        var snap = _snap;
        if (snap.PctAvailable)
            _ni.Text = $"Claude 5h: {snap.Pct * 100:0}%  残り{Util.Hms(snap.ResetEpoch - Util.NowEpoch())}\nクリックで詳細";
        else if (!snap.Found)
            _ni.Text = "Claude データ未検出\n右クリック→場所を指定";
        else
            _ni.Text = "Claude 5h: 公式値を取得待ち\nクリックで詳細";
        if (_remote.Enabled) _ni.Text += "\nスマホ: " + (_remote.Capacity ?? _remote.StatusText);
    }

    void TogglePopup()
    {
        if (_popup != null && _popup.Visible) { _popup.Hide(); return; }
        if (_popup == null) { _popup = new PopupForm(); _popup.TrayHook = () => Task.Run(() => DoRefresh(true)); }
        PushRemote();
        _popup.ShowSnap(_snap);
        // 開いた直後にバックグラウンドで最新取得
        Task.Run(() => DoRefresh(true));
    }

    // --- Claude データの場所を手動指定 ---
    void PickFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Claude のホームフォルダ（.claude がある場所）を選択してください。\nWSL の場合は \\\\wsl.localhost\\<ディストロ>\\home\\<ユーザー> を指定。",
            UseDescriptionForTitle = true
        };
        if (Paths.Found) { try { dlg.SelectedPath = Paths.Home; } catch { } }
        if (dlg.ShowDialog() != DialogResult.OK) return;
        string sel = dlg.SelectedPath;
        // 「.claude」フォルダ自体を選んだ場合は親をホームとする
        string home = File.Exists(Path.Combine(sel, ".credentials.json"))
            ? (Directory.GetParent(sel)?.FullName ?? sel) : sel;
        if (!Paths.HasCreds(home))
        {
            MessageBox.Show("そのフォルダに .claude\\.credentials.json が見つかりません。\n" +
                "Claude にログイン済みのホームフォルダ（.claude がある場所）を選んでください。",
                "Claude Usage Tray", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Paths.SetHome(home);
        Task.Run(() => DoRefresh(true));
    }

    // --- スマホからの接続（claude remote-control） ---
    ToolStripMenuItem _rcTop, _rcOn, _rcFolder;

    ToolStripMenuItem RemoteMenu()
    {
        _rcTop = new ToolStripMenuItem();
        _rcOn = new ToolStripMenuItem("接続を受ける");
        _rcOn.Click += (s, e) =>
        {
            if (!_remote.Enabled && string.IsNullOrEmpty(_remote.Folder) && !PickRemoteFolder()) return;
            bool on = !_remote.Enabled;
            Task.Run(() => _remote.SetEnabled(on));      // 停止には数秒かかることがある
        };
        _rcFolder = new ToolStripMenuItem();
        _rcFolder.Click += (s, e) => PickRemoteFolder();
        _rcTop.DropDownItems.Add(_rcOn);
        _rcTop.DropDownItems.Add(_rcFolder);
        _rcTop.DropDownItems.Add("ログを開く", null, (s, e) =>
        {
            if (!File.Exists(_remote.LogFile)) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", "\"" + _remote.LogFile + "\"")); } catch { }
        });
        return _rcTop;
    }

    string _rcHelpShown;
    void UpdateRemoteMenu()
    {
        _rcTop.Text = "スマホからの接続：" + _remote.StatusText + (_remote.Capacity == null ? "" : "（" + _remote.Capacity + "）");
        UpdateTip();
        if (_popup != null) PushRemote();
        _rcOn.Checked = _remote.Enabled;
        _rcFolder.Text = "フォルダ：" + (string.IsNullOrEmpty(_remote.Folder) ? "未指定" : Path.GetFileName(_remote.Folder.TrimEnd('\\'))) + "（変更…）";
        // 利用者の操作が要る状態になったら 1 回だけ案内する
        string help = _remote.Help;
        if (help == null) { if (_remote.State is RemoteControl.St.Off or RemoteControl.St.Ready) _rcHelpShown = null; return; }
        if (help == _rcHelpShown) return;
        _rcHelpShown = help;
        MessageBox.Show(help, "スマホからの接続", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    void PushRemote() => _popup.SetRemote(_remote.Enabled ? _remote.StatusText : null, _remote.Capacity);

    bool PickRemoteFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "スマホから作業するフォルダを選択してください。",
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(_remote.Folder)) dlg.SelectedPath = _remote.Folder;
        if (dlg.ShowDialog() != DialogResult.OK) return false;
        _remote.SetFolder(dlg.SelectedPath);
        UpdateRemoteMenu();
        return true;
    }

    // --- 自動起動（HKCU Run、管理者不要） ---
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "ClaudeUsageTray";
    static bool IsAutoStart()
    {
        try { using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunName) != null; }
        catch { return false; }
    }
    static void SetAutoStart(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue(RunName, "\"" + Environment.ProcessPath + "\"");
            else k.DeleteValue(RunName, false);
        }
        catch { }
    }

    void Quit()
    {
        _timer.Dispose();
        _remote.Quit();
        _ni.Visible = false;
        _ni.Dispose();
        if (_prevIcon != IntPtr.Zero) DestroyIcon(_prevIcon);
        ExitThread();
    }

    // --- トレイのリングアイコン（中央は Claude の輝き、数字なし） ---
    static readonly Color Coral = Color.FromArgb(0xD9, 0x77, 0x57);

    Icon RingIcon(double pct, bool available)
    {
        int sz = 32;
        using var bmp = new Bitmap(sz, sz);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            int m = 3, wdt = 5;
            var rect = new Rectangle(m, m, sz - 2 * m - 1, sz - 2 * m - 1);
            using (var pen = new Pen(Color.FromArgb(60, 60, 64), wdt)) g.DrawArc(pen, rect, 0, 360);
            if (available)
            {
                float sweep = (float)(360 * Math.Min(pct, 1.0));
                if (sweep > 0)
                    using (var pen = new Pen(Theme.Gauge(pct), wdt) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(pen, rect, -90, sweep);
            }
            // 中央に Claude の輝き
            DrawSpark(g, sz / 2f, sz / 2f, sz * 0.30f, available ? Coral : Color.FromArgb(120, 120, 124));
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    // Claude 風サンバースト（中心から放射する細い花弁）
    internal static void DrawSpark(Graphics g, float cx, float cy, float r, Color col)
    {
        const int rays = 12;
        float w = r * 0.11f, shoulder = r * 0.42f;
        using var b = new SolidBrush(col);
        var st = g.Save();
        g.TranslateTransform(cx, cy);
        for (int i = 0; i < rays; i++)
        {
            g.RotateTransform(360f / rays);
            using var path = new GraphicsPath();
            // 中心から放射する細い針（先細り）
            path.AddPolygon(new[]
            {
                new PointF(0, 0),
                new PointF(w, -shoulder),
                new PointF(0, -r),
                new PointF(-w, -shoulder),
            });
            g.FillPath(b, path);
        }
        g.Restore(st);
    }
}

// ===========================================================================
// ポップアップ（フライアウト・オーナードロー）
// ===========================================================================
class PopupForm : Form
{
    const float W = 360, PADX = 16;
    Snap _snap = new();
    readonly System.Windows.Forms.Timer _tick;
    float _fs = 1f;
    Font fTitle, fHuge, fLbl, fLblB, fTiny, fStat, fMono, fCount, fSec, fHist;
    RectangleF _btnRefresh, _btnClose;
    public Action TrayHook;
    int _hover;            // 0=なし 1=更新 2=閉じる
    bool _refreshing;      // 更新処理中
    bool _refreshElapsed, _refreshGotResult;
    System.Windows.Forms.Timer _minTimer;

    static readonly Color GOOD = Color.FromArgb(74, 222, 128);
    static readonly Color YEL = Color.FromArgb(250, 204, 21);

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

    public PopupForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.BG;
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        _tick = new System.Windows.Forms.Timer { Interval = 1000 };
        _tick.Tick += (s, e) => { if (_snap.PctAvailable) Invalidate(); };
        _minTimer = new System.Windows.Forms.Timer { Interval = 650 };
        _minTimer.Tick += (s, e) => { _minTimer.Stop(); _refreshElapsed = true; TryClearRefreshing(); };
        MouseClick += OnClick;
        MouseMove += OnMove;
        MouseLeave += (s, e) => { if (_hover != 0) { _hover = 0; Cursor = Cursors.Default; Invalidate(); } };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; // DWMWCP_ROUND
        try { DwmSetWindowAttribute(Handle, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, ref round, 4); } catch { }
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; return cp; } // WS_EX_TOOLWINDOW
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        int h = _btnRefresh.Contains(e.X, e.Y) ? 1 : _btnClose.Contains(e.X, e.Y) ? 2 : 0;
        if (h != _hover) { _hover = h; Cursor = h != 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
    }

    Font Mk(string fam, float px, FontStyle st)
    {
        try { return new Font(fam, px, st, GraphicsUnit.Pixel); }
        catch { return new Font("Segoe UI", px, st, GraphicsUnit.Pixel); }
    }

    void EnsureFonts()
    {
        float s = DeviceDpi / 96f;
        if (Math.Abs(s - _fs) < 0.01 && fTitle != null) return;
        _fs = s;
        fTitle?.Dispose(); fHuge?.Dispose(); fLbl?.Dispose(); fLblB?.Dispose();
        fTiny?.Dispose(); fStat?.Dispose(); fMono?.Dispose(); fCount?.Dispose(); fSec?.Dispose(); fHist?.Dispose();
        fTitle = Mk("Yu Gothic UI", 16 * s, FontStyle.Bold);
        fHist  = Mk("Segoe UI", 8 * s, FontStyle.Regular);
        fHuge  = Mk("Segoe UI Semibold", 38 * s, FontStyle.Regular);
        fLbl   = Mk("Yu Gothic UI", 12 * s, FontStyle.Regular);
        fLblB  = Mk("Yu Gothic UI", 13 * s, FontStyle.Bold);
        fTiny  = Mk("Yu Gothic UI", 10 * s, FontStyle.Regular);
        fStat  = Mk("Segoe UI Semibold", 16 * s, FontStyle.Regular);
        fMono  = Mk("Segoe UI", 12 * s, FontStyle.Regular);
        fCount = Mk("Segoe UI Semibold", 25 * s, FontStyle.Regular);
        fSec   = Mk("Yu Gothic UI", 10 * s, FontStyle.Bold);
    }

    public void ShowSnap(Snap s)
    {
        _snap = s;
        _ = Handle;          // DeviceDpi 確定のため
        EnsureFonts();
        LayoutSize();
        Reposition();
        Show(); TopMost = true; _tick.Start(); Invalidate();
    }

    // スマホからの接続の状態（status が null なら欄を出さない）
    string _rcStatus, _rcCapacity;
    public void SetRemote(string status, string capacity)
    {
        if (_rcStatus == status && _rcCapacity == capacity) return;
        _rcStatus = status; _rcCapacity = capacity;
        if (!Visible) return;
        int old = Height;
        LayoutSize();
        if (Height != old) Reposition();
        Invalidate();
    }

    public Bitmap RenderToBitmap(Snap s)
    {
        _snap = s;
        _ = Handle;
        EnsureFonts();
        LayoutSize();
        var b = new Bitmap(Width, Height);
        DrawToBitmap(b, new Rectangle(0, 0, Width, Height));
        return b;
    }

    public void UpdateSnap(Snap s)
    {
        _snap = s;
        if (_refreshing) { _refreshGotResult = true; TryClearRefreshing(); }
        EnsureFonts();
        int old = Height;
        LayoutSize();
        if (Height != old) Reposition();
        Invalidate();
    }

    void Reposition()
    {
        var wa = Screen.GetWorkingArea(this);
        int margin = (int)(12 * _fs);
        Location = new Point(wa.Right - Width - margin, wa.Bottom - Height - margin);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        EnsureFonts(); LayoutSize(); Reposition(); Invalidate();
    }

    protected override void OnDeactivate(EventArgs e) { /* フォーカス外でも閉じない */ }

    void OnClick(object sender, MouseEventArgs e)
    {
        if (_btnClose.Contains(e.X, e.Y)) Hide();
        else if (_btnRefresh.Contains(e.X, e.Y) && !_refreshing)
        {
            _refreshing = true; _refreshElapsed = false; _refreshGotResult = false;
            Invalidate();
            _minTimer.Stop(); _minTimer.Start();   // 最低 650ms は「更新中…」を見せる
            TrayHook?.Invoke();
        }
    }

    void TryClearRefreshing()
    {
        if (_refreshing && _refreshElapsed && _refreshGotResult)
        {
            _refreshing = false;
            Invalidate();
        }
    }

    void LayoutSize()
    {
        using var g = CreateGraphics();
        int h = Render(g, false);
        Width = (int)Math.Round(W * _fs);
        Height = h;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        EnsureFonts();
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Theme.BG);
        // 角丸の枠線（DWMの角丸に合わせる）
        float r = 8 * _fs;
        using (var path = new GraphicsPath())
        {
            float d = r * 2, w = Width - 1, h = Height - 1;
            path.AddArc(0, 0, d, d, 180, 90);
            path.AddArc(w - d, 0, d, d, 270, 90);
            path.AddArc(w - d, h - d, d, d, 0, 90);
            path.AddArc(0, h - d, d, d, 90, 90);
            path.CloseFigure();
            using var pen = new Pen(Theme.BORDER, Math.Max(1f, _fs));
            g.DrawPath(pen, path);
        }
        Render(g, true);
    }

    // 物理ピクセルで描画＆高さ計算（draw=false で測るだけ）
    int Render(Graphics g, bool draw)
    {
        var s = _snap; float S = _fs;
        float P(double v) => (float)(v * S);
        float Wp = P(W), padx = P(PADX), cardW = Wp - 2 * padx, ix = padx + P(16);
        float y = P(16);

        // ヘッダ
        if (draw)
            Str(g, "5時間レート制限枠", fTitle, Theme.FG, padx, y);
        y += P(34);

        // メインカード
        float mh = s.PctAvailable ? P(170) : P(74);
        float ct = y;
        if (draw)
        {
            FillF(g, padx, ct, cardW, mh, P(12), Theme.CARD);
            if (s.PctAvailable)
            {
                Str(g, "セッション使用量", fLbl, Theme.SUB, ix, ct + P(15));
                RightF(g, "リセット " + Epoch(s.ResetEpoch).ToString("HH:mm"), fLbl, Theme.SUB, Wp - padx - P(16), ct + P(15));
                var col = Theme.Gauge(s.Pct);
                Str(g, $"{s.Pct * 100:0.0}%", fHuge, col, ix - P(2), ct + P(36));
                Bar(g, ix, ct + P(96), cardW - P(32), P(14), s.Pct, col);
                using (var pen = new Pen(Theme.TRACK, Math.Max(1f, P(1)))) g.DrawLine(pen, ix, ct + P(124), Wp - padx - P(16), ct + P(124));
                Str(g, "リセットまで", fLbl, Theme.SUB, ix, ct + P(138));
                RightF(g, Util.Hms(s.ResetEpoch - Util.NowEpoch()), fCount, Theme.FG, Wp - padx - P(16), ct + P(132));
            }
            else
            {
                Str(g, "セッション使用量", fLbl, Theme.SUB, ix, ct + P(14));
                string msg = !s.Found ? "Claudeデータが見つかりません"
                    : s.Official ? "枠リセット済み — 次のメッセージで開始"
                    : "公式値を取得できません（自動再取得）";
                Str(g, msg, fLbl, Theme.SUB, ix, ct + P(38));
                if (!s.Found)
                    Str(g, "右クリック →「Claudeデータの場所を指定」", fTiny, Theme.FAINT, ix, ct + P(40 + 18));
            }
        }
        y += mh + P(11);

        // トークン内訳
        bool hasBreak = s.In + s.Out + s.Cw + s.Cr > 0 || s.Count > 0;
        if (hasBreak)
        {
            if (draw) Str(g, "トークン内訳 ・ ローカル値", fSec, Theme.SUB, padx + P(2), y);
            y += P(20);
            float bh = s.ByModel.Count > 0 ? P(116) : P(82);
            if (draw)
            {
                FillF(g, padx, y, cardW, bh, P(12), Theme.CARD);
                string[] labs = { "入力", "出力", "作成", "読込" };
                long[] vals = { s.In, s.Out, s.Cw, s.Cr };
                float colw = (cardW - P(32)) / 4;
                for (int i = 0; i < 4; i++)
                {
                    Str(g, labs[i], fTiny, Theme.SUB, ix + i * colw, y + P(14));
                    Str(g, Util.Abbr(vals[i]), fStat, Theme.FG, ix + i * colw, y + P(30));
                }
                Str(g, $"応答 {s.Count:#,0}回", fMono, Theme.SUB, ix, y + P(66));
                if (s.ByModel.Count > 0)
                    Str(g, string.Join("    ", s.ByModel.Select(m => $"{m.model} {Util.Abbr(m.tok)}")), fMono, Theme.SUB, ix, y + P(90));
            }
            y += bh + P(11);
        }

        // 週間制限
        var wk = new List<(string, double)>();
        if (s.WeekPct.HasValue) wk.Add(("全モデル", s.WeekPct.Value));
        if (s.SonnetPct.HasValue) wk.Add(("Sonnet", s.SonnetPct.Value));
        if (s.OpusPct.HasValue) wk.Add(("Opus", s.OpusPct.Value));
        if (wk.Count > 0)
        {
            if (draw) Str(g, "週間制限", fSec, Theme.SUB, padx + P(2), y);
            y += P(20);
            bool hasReset = s.WeekReset > 0;
            float wh = P(14) + wk.Count * P(27) + (hasReset ? P(18) : 0);
            if (draw)
            {
                FillF(g, padx, y, cardW, wh, P(12), Theme.CARD);
                float ry = y + P(12);
                foreach (var (lab, pct) in wk)
                {
                    Str(g, lab, fLbl, Theme.FG, ix, ry);
                    RightF(g, $"{pct * 100:0}%", fMono, Theme.SUB, Wp - padx - P(16), ry + P(1));
                    Bar(g, ix + P(66), ry + P(7), cardW - P(32) - P(66) - P(46), P(8), pct, Theme.Gauge(pct));
                    ry += P(27);
                }
                if (hasReset)
                    Str(g, "リセット " + Epoch(s.WeekReset).ToString("MM/dd HH:mm"), fTiny, Theme.FAINT, ix, ry);
            }
            y += wh + P(11);
        }

        // スマホからの接続
        if (_rcStatus != null)
        {
            if (draw) Str(g, "スマホからの接続", fSec, Theme.SUB, padx + P(2), y);
            y += P(20);
            float rh = P(40);
            if (draw)
            {
                FillF(g, padx, y, cardW, rh, P(12), Theme.CARD);
                Str(g, _rcStatus, fLbl, Theme.FG, ix, y + P(12));
                if (_rcCapacity != null) RightF(g, _rcCapacity, fStat, Theme.FG, Wp - padx - P(16), y + P(9));
            }
            y += rh + P(11);
        }

        // 直近の5時間枠
        if (draw) Str(g, "直近の5時間枠", fSec, Theme.SUB, padx + P(2), y);
        y += P(20);
        float hh = P(86);
        if (draw)
        {
            FillF(g, padx, y, cardW, hh, P(12), Theme.CARD);
            History(g, padx + P(14), y + P(8), cardW - P(28), hh - P(16), s.History);
        }
        y += hh + P(14);

        // ボタン
        float bw = P(92), bbh = P(32);
        _btnRefresh = new RectangleF(padx, y, bw, bbh);
        _btnClose = new RectangleF(Wp - padx - bw, y, bw, bbh);
        if (draw)
        {
            var rBg = _refreshing ? Color.FromArgb(0x3f, 0x42, 0x4b)
                                  : _hover == 1 ? Color.FromArgb(0x34, 0x37, 0x3f) : Theme.TRACK;
            FillF(g, _btnRefresh.X, _btnRefresh.Y, bw, bbh, P(7), rBg);
            CenF(g, _refreshing ? "更新中…" : "更新", fLblB, _refreshing ? Theme.SUB : Theme.FG, _btnRefresh);
            var cBg = _hover == 2 ? Color.FromArgb(0xec, 0x9d, 0x80) : Theme.ACCENT;
            FillF(g, _btnClose.X, _btnClose.Y, bw, bbh, P(7), cBg);
            CenF(g, "閉じる", fLblB, Color.FromArgb(26, 26, 26), _btnClose);
        }
        y += bbh + P(16);

        return (int)Math.Ceiling(y);
    }

    void History(Graphics g, float x, float y, float w, float h, List<(double start, double pct)> blocks)
    {
        float S = _fs;
        float ly = y + 4 * S, baseline = y + h - 13 * S, zone = baseline - ly;
        if (blocks == null || blocks.Count == 0)
        {
            CenF(g, "公式％を記録中… 枠ごとに溜まります", fTiny, Theme.FAINT, new RectangleF(x, y, w, h));
            return;
        }
        using (var pen = new Pen(Theme.ACCENT, Math.Max(1f, S)) { DashStyle = DashStyle.Dash })
            g.DrawLine(pen, x, ly, x + w, ly);
        RightF(g, "100%", fHist, Theme.ACCENT, x + w, ly - 12 * S);
        int n = blocks.Count; float gap = 5 * S;
        float bw = Math.Max(6 * S, (w - gap * (n - 1)) / n);
        for (int i = 0; i < n; i++)
        {
            float x0 = x + i * (bw + gap);
            double pct = Math.Max(0, Math.Min(blocks[i].pct, 1.0));
            float bh = (float)(pct * zone);
            float topY = baseline - bh;
            FillF(g, x0, topY, bw, bh, 3 * S, Theme.Gauge(blocks[i].pct));
            // 使用率の数字（小さく）。背が高ければバー内側に濃色、低ければバー上にバー色で。
            string pl = $"{(int)Math.Round(blocks[i].pct * 100)}";
            if (bh > 15 * S)
                CenF(g, pl, fHist, Color.FromArgb(26, 26, 26), new RectangleF(x0, topY + 1 * S, bw, 11 * S));
            else
                CenF(g, pl, fHist, Theme.Gauge(blocks[i].pct), new RectangleF(x0, topY - 11 * S, bw, 11 * S));
            var dt = Epoch(blocks[i].start);
            CenF(g, $"{dt.Month}/{dt.Day}", fHist, Theme.FAINT, new RectangleF(x0 - 4 * S, baseline + 1 * S, bw + 8 * S, 11 * S));
        }
    }

    void Bar(Graphics g, float x, float y, float w, float h, double pct, Color col)
    {
        FillF(g, x, y, w, h, h / 2f, Theme.TRACK);
        float fw = (float)(w * Math.Max(0, Math.Min(pct, 1.0)));
        if (fw > 1) FillF(g, x, y, Math.Max(fw, h), h, h / 2f, col);
    }

    static void FillF(Graphics g, float x, float y, float w, float h, float radius, Color c)
    {
        float d = radius * 2;
        if (d > w) d = w; if (d > h) d = h;
        using var path = new GraphicsPath();
        if (d <= 0.5f) path.AddRectangle(new RectangleF(x, y, w, h));
        else
        {
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
        }
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }

    static void Str(Graphics g, string t, Font f, Color c, float x, float y)
    { using var b = new SolidBrush(c); g.DrawString(t, f, b, x, y); }
    static void RightF(Graphics g, string t, Font f, Color c, float right, float y)
    { var s = g.MeasureString(t, f); using var b = new SolidBrush(c); g.DrawString(t, f, b, right - s.Width, y); }
    static void CenF(Graphics g, string t, Font f, Color c, RectangleF r)
    {
        var s = g.MeasureString(t, f); using var b = new SolidBrush(c);
        g.DrawString(t, f, b, r.X + (r.Width - s.Width) / 2, r.Y + (r.Height - s.Height) / 2);
    }

    static DateTime Epoch(double e) => DateTimeOffset.FromUnixTimeMilliseconds((long)(e * 1000)).LocalDateTime;
}

// ===========================================================================
static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--preview") { Preview(); return; }
        if (args.Length > 0 && args[0] == "--popup-preview") { PopupPreview(); return; }
        if (args.Length > 0 && args[0] == "--uninstall") { Installer.Uninstall(); return; }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayContext());
    }

    // ポップアップ見た目確認用（png出力）
    static void PopupPreview()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var s = new Snap
        {
            Found = true, Official = true, PctAvailable = true, Pct = 0.42,
            ResetEpoch = Util.NowEpoch() + 3600, WeekPct = 0.25, SonnetPct = 0.06,
            In = 18000, Out = 631000, Cw = 4_400_000, Cr = 122_700_000, Count = 369, TierLabel = "Premium"
        };
        s.ByModel.Add(("opus", 127_700_000));
        double now = Util.NowEpoch();
        double[] r = { 0.30, 0.55, 0.82, 0.20, 0.95, 0.45, 1.0, 0.62, 0.15, 0.40 };
        for (int i = 0; i < 10; i++) s.History.Add((now - (10 - i) * 5 * 3600, r[i]));
        using var f = new PopupForm();
        f.SetRemote("接続中", "1 / 32");
        using var b = f.RenderToBitmap(s);
        b.Save(Path.Combine(AppContext.BaseDirectory, "popup_preview.png"));
    }

    // アイコン見た目確認用（拡大してpng出力）
    static void Preview()
    {
        int sz = 256;
        double[] pcts = { 0.0, 0.30, 0.62, 0.95 };
        using var sheet = new Bitmap(sz * pcts.Length, sz);
        using (var sg = Graphics.FromImage(sheet))
        {
            sg.Clear(Color.FromArgb(20, 20, 24));
            for (int k = 0; k < pcts.Length; k++)
            {
                using var bmp = new Bitmap(sz, sz);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    int m = 24, wdt = 40;
                    var rect = new Rectangle(m, m, sz - 2 * m - 1, sz - 2 * m - 1);
                    using (var pen = new Pen(Color.FromArgb(60, 60, 64), wdt)) g.DrawArc(pen, rect, 0, 360);
                    float sweep = (float)(360 * pcts[k]);
                    var col = pcts[k] >= 1 ? Color.FromArgb(239,68,68) : pcts[k] >= .8 ? Color.FromArgb(249,115,22) : pcts[k] >= .5 ? Color.FromArgb(250,204,21) : Color.FromArgb(74,222,128);
                    if (sweep > 0) using (var pen = new Pen(col, wdt) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(pen, rect, -90, sweep);
                    TrayContext.DrawSpark(g, sz / 2f, sz / 2f, sz * 0.30f, Color.FromArgb(0xD9, 0x77, 0x57));
                }
                sg.DrawImage(bmp, k * sz, 0);
            }
        }
        sheet.Save(Path.Combine(AppContext.BaseDirectory, "icon_preview.png"));
    }
}

// ===========================================================================
// アンインストール（コントロールパネル / Setup から --uninstall で呼ばれる）
// ===========================================================================
static class Installer
{
    public const string AppName = "Claude Usage Tray";
    public const string RegUninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudeUsageTray";
    public const string RegRun = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunName = "ClaudeUsageTray";

    public static string StartMenuLnk => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");
    public static string DesktopLnk => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");
    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeUsageTray");

    public static void Uninstall()
    {
        // 起動中のトレイ常駐を終了
        try
        {
            int self = Environment.ProcessId;
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("ClaudeUsageTray"))
                if (p.Id != self) { try { p.Kill(); p.WaitForExit(2000); } catch { } }
        }
        catch { }
        // レジストリ・ショートカット・データ削除
        try { Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegRun)?.DeleteValue(RunName, false); } catch { }
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(RegUninstall, false); } catch { }
        try { if (File.Exists(StartMenuLnk)) File.Delete(StartMenuLnk); } catch { }
        try { if (File.Exists(DesktopLnk)) File.Delete(DesktopLnk); } catch { }
        try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch { }

        MessageBox.Show(AppName + " をアンインストールしました。", AppName,
            MessageBoxButtons.OK, MessageBoxIcon.Information);

        // 自身（インストールフォルダ）は実行中のため、終了後に別プロセスで遅延削除
        string dir = Path.GetDirectoryName(Environment.ProcessPath);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping 127.0.0.1 -n 2 >nul & rmdir /s /q \"{dir}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch { }
    }
}
