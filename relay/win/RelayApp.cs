using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using Microsoft.Win32;

namespace BluePhone
{
    /// <summary>
    /// 시작점.
    ///   (인수 없음)   창을 띄우고 서버를 시작
    ///   --tray         창 없이 알림 영역에서 시작 (로그인 시 자동 시작용)
    ///   --headless     창 · 알림 영역 없이 서버만 (install-windows.ps1 의 예약 작업용)
    ///   --init         설정 파일만 만들고 끝냄 (키가 없으면 새로 만듦)
    ///   --config 파일 · --port 번호   설정 파일 위치 · 포트 지정
    /// </summary>
    static class RelayApp
    {
        public static string Version
        {
            get
            {
                var v = typeof(RelayApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";
                var i = v.IndexOf('+'); return i > 0 ? v.Substring(0, i) : v;
            }
        }

        public static string ExePath => Assembly.GetExecutingAssembly().Location;

        /// <summary>실행 파일 옆에 relay.json 이 있으면 그것을, 없으면 %APPDATA%\BluePhoneRelay\relay.json</summary>
        public static string DefaultConfig
        {
            get
            {
                var local = Path.Combine(Path.GetDirectoryName(ExePath), "relay.json");
                if (File.Exists(local)) return local;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BluePhoneRelay", "relay.json");
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            Config cfg;
            try { cfg = Config.Load(args, DefaultConfig); }
            catch (Exception ex)
            {
                if (Config.Has(args, "--init", "--headless")) return 2;
                MessageBox.Show("설정을 읽을 수 없습니다.\n\n" + ex.Message, "파란전화기 중계 서버", MessageBoxButton.OK, MessageBoxImage.Warning);
                return 2;
            }
            if (Config.Has(args, "--init")) return 0;
            RelayUpdater.Cleanup(ExePath);
            if (Config.Has(args, "--headless")) return Headless(cfg, args);

            // 같은 설정으로는 하나만: 이미 떠 있으면 그 창을 앞으로
            var tag = "BluePhoneRelay-" + Hash(cfg.Path.ToLowerInvariant());
            using (var mutex = new Mutex(true, @"Local\" + tag, out bool first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + tag + "-show"))
            {
                if (!first && Config.Has(args, "--after-update"))
                {
                    // 업데이트 직후: 예전 버전이 끝날 때까지 기다림
                    try { first = mutex.WaitOne(20000); } catch (AbandonedMutexException) { first = true; }
                }
                if (!first) { show.Set(); return 0; }
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var win = new MainWindow(cfg);
                var t = new Thread(() =>
                {
                    while (show.WaitOne())
                        app.Dispatcher.BeginInvoke(new Action(win.ShowFront));
                }) { IsBackground = true };
                t.Start();
                if (!Config.Has(args, "--tray")) win.Show();
                app.Run();
                GC.KeepAlive(mutex);
                return 0;
            }
        }

        static int Headless(Config cfg, string[] args)
        {
            var server = new RelayServerHost(cfg, Version);
            // 업데이트 직후에는 예전 버전이 포트를 놓을 때까지 잠시 다시 시도
            for (int i = 0; ; i++)
            {
                try { server.Start(); break; }
                catch { if (i >= 20) return 3; Thread.Sleep(1000); server = new RelayServerHost(cfg, Version); }
            }
            if (cfg.AutoUpdate)
            {
                Thread.Sleep(TimeSpan.FromMinutes(1));
                while (true)
                {
                    try
                    {
                        var r = RelayUpdater.Check(Version).GetAwaiter().GetResult();
                        if (r != null)
                        {
                            RelayUpdater.Install(r, ExePath, Version).GetAwaiter().GetResult();
                            server.Stop();
                            RelayUpdater.Relaunch(ExePath, args);
                            return 0;
                        }
                    }
                    catch { }
                    Thread.Sleep(TimeSpan.FromHours(6));
                }
            }
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        static string Hash(string s)
        {
            using (var h = SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(s)), 0, 8).Replace("-", "");
        }

        // ───────────── 로그인 시 자동 시작 (HKCU\…\Run, 관리자 권한 필요 없음) ─────────────

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "BluePhoneRelay";

        static string RunCommand(string configPath)
        {
            var cmd = $"\"{ExePath}\" --tray";
            if (!string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(DefaultConfig), StringComparison.OrdinalIgnoreCase))
                cmd += $" --config \"{configPath}\"";
            return cmd;
        }

        public static bool AutoStart
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                        return k?.GetValue(RunName) is string v && v.IndexOf(ExePath, StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch { return false; }
            }
        }

        public static void SetAutoStart(bool on, string configPath)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, RunCommand(configPath));
                else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
            }
        }
    }
}
