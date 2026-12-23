using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClaudeSetup;

static class Cfg
{
    public const string AppName = "Claude Usage Tray";
    public const string Version = "1.1.0";
    public const string ExeName = "ClaudeUsageTray.exe";
    public const string RegUninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudeUsageTray";
    public const string RegRun = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunName = "ClaudeUsageTray";

    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ClaudeUsageTray");
    public static string ExePath => Path.Combine(InstallDir, ExeName);
    public static string StartMenuLnk => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");
    public static string DesktopLnk => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");

    public static bool Installed => File.Exists(ExePath);
}

static class Act
{
    public static void Install(bool autostart, bool desktop)
    {
        // 起動中を終了
        foreach (var p in Process.GetProcessesByName("ClaudeUsageTray"))
            try { p.Kill(); p.WaitForExit(3000); } catch { }

        Directory.CreateDirectory(Cfg.InstallDir);
        // 埋め込みアプリを展開
        using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.exe"))
        using (var dst = File.Create(Cfg.ExePath))
            src.CopyTo(dst);

        long sizeKb = new FileInfo(Cfg.ExePath).Length / 1024;

        CreateShortcut(Cfg.StartMenuLnk);
        if (desktop) CreateShortcut(Cfg.DesktopLnk);
        else { try { if (File.Exists(Cfg.DesktopLnk)) File.Delete(Cfg.DesktopLnk); } catch { } }

        using (var k = Registry.CurrentUser.CreateSubKey(Cfg.RegUninstall))
        {
            k.SetValue("DisplayName", Cfg.AppName);
            k.SetValue("DisplayVersion", Cfg.Version);
            k.SetValue("Publisher", "Claude Usage Tray");
            k.SetValue("InstallLocation", Cfg.InstallDir);
            k.SetValue("DisplayIcon", Cfg.ExePath);
            k.SetValue("UninstallString", $"\"{Cfg.ExePath}\" --uninstall");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            k.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
        }

        using (var r = Registry.CurrentUser.CreateSubKey(Cfg.RegRun))
        {
            if (autostart) r.SetValue(Cfg.RunName, $"\"{Cfg.ExePath}\"");
            else r.DeleteValue(Cfg.RunName, false);
        }
    }

    public static void Launch()
        => Process.Start(new ProcessStartInfo { FileName = Cfg.ExePath, UseShellExecute = true });

    public static void Uninstall()
    {
        if (Cfg.Installed)
            try { Process.Start(new ProcessStartInfo { FileName = Cfg.ExePath, Arguments = "--uninstall", UseShellExecute = true }); }
            catch { }
    }

    static void CreateShortcut(string lnk)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        dynamic sh = Activator.CreateInstance(t);
        dynamic s = sh.CreateShortcut(lnk);
        s.TargetPath = Cfg.ExePath;
        s.WorkingDirectory = Cfg.InstallDir;
        s.IconLocation = Cfg.ExePath + ",0";
        s.Description = Cfg.AppName;
        s.Save();
        try { Marshal.FinalReleaseComObject(s); Marshal.FinalReleaseComObject(sh); } catch { }
    }
}

class SetupForm : Form
{
    static readonly Color BG = Color.FromArgb(0x16, 0x17, 0x1b);
    static readonly Color CARD = Color.FromArgb(0x20, 0x22, 0x28);
    static readonly Color FG = Color.FromArgb(0xec, 0xee, 0xf2);
    static readonly Color SUB = Color.FromArgb(0x9a, 0x9e, 0xa8);
    static readonly Color ACCENT = Color.FromArgb(0xd9, 0x77, 0x57);

    public SetupForm()
    {
        Text = Cfg.AppName + " セットアップ";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new System.Drawing.Size(460, 300);
        BackColor = BG; ForeColor = FG;
        Font = new System.Drawing.Font("Yu Gothic UI", 9.5f);

        var title = new Label { Text = Cfg.AppName, AutoSize = true, ForeColor = FG,
            Font = new System.Drawing.Font("Yu Gothic UI", 16, System.Drawing.FontStyle.Bold),
            Location = new System.Drawing.Point(24, 22) };
        var ver = new Label { Text = "v" + Cfg.Version, AutoSize = true, ForeColor = SUB,
            Location = new System.Drawing.Point(28, 58) };
        var desc = new Label { AutoSize = false, ForeColor = SUB,
            Text = "Claudeの5時間レート制限枠をタスクトレイに常駐表示します。\nインストール先（管理者不要）:\n" + Cfg.InstallDir,
            Location = new System.Drawing.Point(26, 86), Size = new System.Drawing.Size(410, 64) };
        Controls.Add(title); Controls.Add(ver); Controls.Add(desc);

        if (Cfg.Installed)
        {
            var lbl = new Label { Text = "インストール済みです。", AutoSize = true, ForeColor = FG,
                Location = new System.Drawing.Point(26, 158) };
            Controls.Add(lbl);
            AddButton("開く", 26, 210, false, (s, e) => { Act.Launch(); Close(); });
            AddButton("再インストール", 120, 210, false, (s, e) => DoInstall(true, false));
            AddButton("アンインストール", 250, 210, false, (s, e) => { Act.Uninstall(); Close(); });
            AddButton("閉じる", 372, 210, true, (s, e) => Close());
        }
        else
        {
            _autostart = new CheckBox { Text = "Windows起動時に自動で開始する", Checked = true, AutoSize = true,
                ForeColor = FG, Location = new System.Drawing.Point(26, 158) };
            _desktop = new CheckBox { Text = "デスクトップにショートカットを作成", Checked = true, AutoSize = true,
                ForeColor = FG, Location = new System.Drawing.Point(26, 184) };
            Controls.Add(_autostart); Controls.Add(_desktop);
            AddButton("インストール", 26, 222, true, (s, e) => DoInstall(_autostart.Checked, _desktop.Checked));
            AddButton("閉じる", 372, 222, false, (s, e) => Close());
        }
    }

    CheckBox _autostart, _desktop;

    void AddButton(string text, int x, int y, bool accent, EventHandler onClick)
    {
        var b = new Button
        {
            Text = text, Location = new System.Drawing.Point(x, y), AutoSize = true,
            FlatStyle = FlatStyle.Flat, ForeColor = accent ? System.Drawing.Color.FromArgb(26, 26, 26) : FG,
            BackColor = accent ? ACCENT : CARD, Padding = new Padding(8, 4, 8, 4)
        };
        b.FlatAppearance.BorderSize = 0;
        b.Click += onClick;
        Controls.Add(b);
    }

    void DoInstall(bool autostart, bool desktop)
    {
        try
        {
            Enabled = false;
            Act.Install(autostart, desktop);
            Act.Launch();
            MessageBox.Show("インストールが完了しました。タスクトレイに常駐します。", Cfg.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        catch (Exception ex)
        {
            Enabled = true;
            MessageBox.Show("インストールに失敗しました:\n" + ex.Message, Cfg.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // サイレントインストール（テスト/自動配布用）
        if (Array.IndexOf(args, "/silent") >= 0)
        {
            try { Act.Install(autostart: true, desktop: false); Act.Launch(); }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "claudesetup_err.txt"),
                    ex + "\n\nRESOURCES:\n" + string.Join("\n", Assembly.GetExecutingAssembly().GetManifestResourceNames())); }
                catch { }
            }
            return;
        }
        if (Array.IndexOf(args, "/uninstall") >= 0) { Act.Uninstall(); return; }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new SetupForm());
    }
}
