using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace ClaudeUsageTray;

// ===========================================================================
// スマホからの接続（claude remote-control を画面なしで常駐させる）
// ===========================================================================
class RemoteControl
{
    public enum St { Off, Starting, Ready, Reconnecting, Held, NeedConsent, Untrusted, NoClaude, NoFolder, Retrying }

    readonly string _cfgFile;
    readonly object _gate = new();           // 設定の変更と起動・停止を直列にする
    readonly AutoResetEvent _wake = new(false);
    readonly IntPtr _job;
    Process _proc;                           // 自分が起動したものだけを持つ
    Thread _loop;
    volatile bool _enabled, _quit;
    volatile St _state = St.Off;
    volatile int _active, _max;             // Capacity: 会話数 / 上限
    string _folder;

    public string LogFile { get; }
    public event Action Changed;             // 別スレッドから呼ばれる

    public bool Enabled => _enabled;
    public string Folder => _folder;
    public St State => _state;
    public string Capacity => _state == St.Ready ? $"{_active} / {_max}" : null;

    public RemoteControl(string dataDir)
    {
        _cfgFile = Path.Combine(dataDir, "remote.json");
        LogFile = Path.Combine(dataDir, "remote-control.log");
        try
        {
            using var d = JsonDocument.Parse(File.ReadAllText(_cfgFile));
            if (d.RootElement.TryGetProperty("folder", out var f)) _folder = f.GetString();
            if (d.RootElement.TryGetProperty("enabled", out var e)) _enabled = e.ValueKind == JsonValueKind.True;
        }
        catch { }
        _job = CreateJob();
    }

    public string StatusText => _state switch
    {
        St.Off          => "オフ",
        St.Starting     => "起動中",
        St.Ready        => _active > 0 ? "接続中" : "待ち受け中",
        St.Reconnecting => "再接続中",
        St.Held         => "ほかで起動済み（空くのを待機中）",
        St.NeedConsent  => "初回の確認が必要",
        St.Untrusted    => "フォルダが信頼済みでない",
        St.NoClaude     => "claude.exe が見つからない",
        St.NoFolder     => "フォルダが見つからない",
        _               => "停止した（自動で起動し直します）",
    };

    // 利用者がターミナルで 1 回だけ済ませる必要があるときの案内
    public string Help => _state switch
    {
        St.NeedConsent => $"初回だけ、ターミナルで確認に答える必要があります。\n\ncd \"{_folder}\"\nclaude remote-control\n\ny と答えたら Ctrl+C で止めてください。",
        St.Untrusted   => $"このフォルダはまだ信頼済みになっていません。\nターミナルで次を実行し、信頼するかの確認に答えてください。\n\ncd \"{_folder}\"\nclaude",
        St.NoClaude    => "Windows 版の Claude Code（claude.exe）が PATH に見つかりません。",
        _ => null,
    };

    public void Start()
    {
        _loop = new Thread(Loop) { IsBackground = true, Name = "remote-control" };
        _loop.Start();
    }

    public void SetEnabled(bool on)
    {
        lock (_gate) { _enabled = on; Save(); if (!on) StopProcess(); }
        if (!on) Set(St.Off);
        _wake.Set();
    }

    public void SetFolder(string folder)
    {
        lock (_gate) { _folder = folder; Save(); StopProcess(); }
        _wake.Set();
    }

    public void Quit()
    {
        _quit = true;
        lock (_gate) StopProcess();
        _wake.Set();
    }

    void Save()
    {
        try { File.WriteAllText(_cfgFile, JsonSerializer.Serialize(new { enabled = _enabled, folder = _folder })); } catch { }
    }

    void Set(St s, int active = 0, int max = 0)
    {
        if (_state == s && _active == active && _max == max) return;
        _active = active; _max = max; _state = s;
        Changed?.Invoke();
    }

    // --- 起動し続けるループ ---
    void Loop()
    {
        int wait = 10;
        while (!_quit)
        {
            if (!_enabled) { Set(St.Off); _wake.WaitOne(); wait = 10; continue; }

            Process p = null;
            string exe = FindClaude();
            if (exe == null) Set(St.NoClaude);
            else if (string.IsNullOrEmpty(_folder) || !Directory.Exists(_folder)) Set(St.NoFolder);
            else
            {
                lock (_gate)
                {
                    if (!_enabled || _quit) continue;
                    Set(St.Starting);
                    p = _proc = Launch(exe, _folder);
                }
            }

            bool wasReady = false;
            if (p != null)
            {
                var err = new Thread(() => Pump(p.StandardError)) { IsBackground = true };
                err.Start();
                wasReady = Pump(p.StandardOutput);
                p.WaitForExit();
                err.Join(1000);
                lock (_gate) { if (_proc == p) _proc = null; }
                Log($"-- 終了（コード {p.ExitCode}）");
                p.Dispose();
            }
            if (_quit) return;
            if (!_enabled) continue;

            // 利用者の操作が要るものはゆっくり、それ以外は 10 秒から倍々（最大 5 分）で起動し直す
            bool needsUser = _state is St.NeedConsent or St.Untrusted or St.NoClaude or St.NoFolder;
            if (!needsUser && _state != St.Held) Set(St.Retrying);
            if (wasReady || _state == St.Held) wait = 10;
            bool woken = _wake.WaitOne(TimeSpan.FromSeconds(needsUser ? 300 : wait));
            wait = woken ? 10 : Math.Min(wait * 2, 300);
        }
    }

    Process Launch(string exe, string folder)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("remote-control");
        psi.ArgumentList.Add("--no-create-session-in-dir");   // 起動し直すたびに空の会話を増やさない

        // Claude Code の中から起動されたときに引き継いだ変数を外す（利用者が Windows に設定したものは残す）
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            foreach (DictionaryEntry e in Environment.GetEnvironmentVariables(t)) own.Add((string)e.Key);
        foreach (var k in psi.Environment.Keys.ToList())
            if ((k.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase)) && !own.Contains(k))
                psi.Environment.Remove(k);

        try
        {
            lock (_logLock) _recent.Clear();
            Log($"-- 起動 {folder}");
            SetConsoleCtrlHandler(IntPtr.Zero, false);        // 「Ctrl+C を無視」を子に引き継がせない
            var p = Process.Start(psi);
            AssignProcessToJobObject(_job, p.Handle);         // このアプリが落ちたら一緒に終わらせる
            p.StandardInput.Close();
            return p;
        }
        catch (Exception ex) { Log("起動できない: " + ex.Message); return null; }
    }

    // 出力を読んで状態に直す。待ち受けまで進んだら true
    bool Pump(StreamReader r)
    {
        bool ready = false;
        try
        {
            string line, lastCap = null;
            while ((line = r.ReadLine()) != null)
            {
                line = Regex.Replace(line, @"\x1b\][^\x07\x1b]*(\x07|\x1b\\)|\x1b\[[0-9;?]*[A-Za-z]", "").Trim();
                if (line.Length == 0) continue;
                var cap = Regex.Match(line, @"Capacity:\s*(\d+)/(\d+)");
                if (!cap.Success) LogOnce(line);
                else if (cap.Value != lastCap) { Log(line); lastCap = cap.Value; }   // 会話数の変化は必ず残す
                if (cap.Success) { ready = true; Set(St.Ready, int.Parse(cap.Groups[1].Value), int.Parse(cap.Groups[2].Value)); }
                else if (line.Contains("Reconnecting")) Set(St.Reconnecting);
                else if (line.Contains("already served")) Set(St.Held);
                else if (line.Contains("Remote Control did not start") && line.Contains("Enable Remote Control?")) Set(St.NeedConsent);
                else if (line.Contains("Workspace not trusted")) Set(St.Untrusted);
            }
        }
        catch { }
        return ready;
    }

    // --- 停止 ---
    // 強制終了すると、同じフォルダでしばらく起動し直せなくなる。先に Ctrl+C を送って自分で終わらせる
    void StopProcess()
    {
        var p = _proc;
        if (p == null) return;
        try
        {
            if (p.HasExited) return;
            FreeConsole();
            if (AttachConsole((uint)p.Id))
            {
                SetConsoleCtrlHandler(IntPtr.Zero, true);
                GenerateConsoleCtrlEvent(0, 0);
                p.WaitForExit(5000);
                FreeConsole();
                SetConsoleCtrlHandler(IntPtr.Zero, false);
            }
            if (!p.HasExited) { Log("-- Ctrl+C で止まらないので強制終了"); p.Kill(true); p.WaitForExit(3000); }
        }
        catch { }
    }

    static string FindClaude()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new List<string>();
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'));
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "").Split(';'));
        dirs.Add(Path.Combine(home, ".local", "bin"));
        foreach (var d in dirs)
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            try { var f = Path.Combine(d.Trim().Trim('"'), "claude.exe"); if (File.Exists(f)) return f; } catch { }
        }
        return null;
    }

    // --- ログ（1 MB を超えたら作り直す） ---
    readonly object _logLock = new();
    readonly Queue<string> _recent = new();

    void LogOnce(string line)    // 画面の描き直しで同じ行が続くのを省く
    {
        lock (_logLock)
        {
            if (_recent.Contains(line)) return;
            _recent.Enqueue(line);
            if (_recent.Count > 12) _recent.Dequeue();
        }
        Log(line);
    }

    void Log(string line)
    {
        lock (_logLock)
        {
            try
            {
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 1_000_000) File.Delete(LogFile);
                File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch { }
        }
    }

    // --- Win32 ---
    static IntPtr CreateJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.Basic.LimitFlags = 0x2000 | 0x800;   // KILL_ON_JOB_CLOSE | BREAKAWAY_OK
        SetInformationJobObject(job, 9, ref info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;   // IO_COUNTERS
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attr, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint len);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint ev, uint group);
}
