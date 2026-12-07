using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace BluePhone
{
    public partial class MainWindow : Window
    {
        readonly Config _cfg;
        RelayServerHost _server;
        string _error;
        readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        WinForms.NotifyIcon _tray;
        WinForms.ToolStripMenuItem _trayToggle;
        bool _quitting, _trayHintShown;

        internal MainWindow(Config cfg)
        {
            _cfg = cfg;
            InitializeComponent();
            try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(typeof(MainWindow).Assembly.GetManifestResourceStream("icon.ico")); } catch { }
            PortBox.Text = cfg.Port.ToString();
            KeyBox.Text = cfg.Key;
            AutoStartBox.IsChecked = RelayApp.AutoStart;
            AutoUpdateBox.IsChecked = cfg.AutoUpdate;
            AllowNoteBox.IsChecked = cfg.AllowNote;
            AllowChatBox.IsChecked = cfg.AllowChat;
            AllowFileBox.IsChecked = cfg.AllowFile;
            VerText.Text = "v" + RelayApp.Version;
            RefreshUpdate();
            SetupTray();
            _timer.Tick += (s, e) => Refresh();
            _timer.Start();
            StartServer();
            _ = UpdateLoop();
        }

        // ───────────── 서버 ─────────────

        bool StartServer()
        {
            StopServer();
            var s = new RelayServerHost(_cfg, RelayApp.Version);
            try
            {
                s.Start();
                _server = s;
                _error = null;
                s.Changed += () => Dispatcher.BeginInvoke(new Action(Refresh));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _error = $"포트 {_cfg.Port} 를 이미 다른 프로그램이 쓰고 있습니다.";
            }
            catch (Exception ex)
            {
                _error = $"포트 {_cfg.Port} 를 열 수 없습니다. ({ex.Message})";
            }
            Refresh();
            return _server != null;
        }

        void StopServer()
        {
            _server?.Stop();
            _server = null;
        }

        void Refresh()
        {
            bool on = _server != null;
            if (on)
            {
                StateText.Text = "실행 중";
                StateSub.Text = $"포트 {_cfg.Port} · 접속 {_server.ClientCount}명 · {Uptime(DateTime.UtcNow - _server.Started)}";
                Dot.Fill = new SolidColorBrush(Color.FromRgb(0x1A, 0x7F, 0x37));
            }
            else if (_error != null)
            {
                StateText.Text = "시작하지 못했습니다";
                StateSub.Text = _error;
                Dot.Fill = new SolidColorBrush(Color.FromRgb(0xCF, 0x22, 0x2E));
            }
            else
            {
                StateText.Text = "중지됨";
                StateSub.Text = "지금은 파란전화기가 접속할 수 없습니다.";
                Dot.Fill = new SolidColorBrush(Color.FromRgb(0x8C, 0x95, 0x9F));
            }
            ToggleBtn.Content = on ? "중지" : "시작";
            if (_trayToggle != null) _trayToggle.Text = on ? "중지" : "시작";
            HealthRun.Text = $"http://localhost:{_cfg.Port}/health";
            AddrText.Text = "이 PC 주소  " + string.Join(" · ", LocalIps().DefaultIfEmpty("확인할 수 없음"));
            if (_tray != null)
            {
                var tip = on ? $"파란전화기 중계 서버 · 포트 {_cfg.Port} · 접속 {_server.ClientCount}명" : "파란전화기 중계 서버 · " + (_error != null ? "오류" : "중지됨");
                _tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
        }

        static string Uptime(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "방금 시작";
            if (t.TotalHours < 1) return $"{(int)t.TotalMinutes}분째";
            if (t.TotalDays < 1) return $"{(int)t.TotalHours}시간 {t.Minutes}분째";
            return $"{(int)t.TotalDays}일 {t.Hours}시간째";
        }

        static string[] LocalIps()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
                    .Select(a => a.Address.ToString()).Distinct().Take(4).ToArray();
            }
            catch { return new string[0]; }
        }

        void Toggle_Click(object sender, RoutedEventArgs e) => ToggleServer();

        void ToggleServer()
        {
            if (_server != null) { StopServer(); _error = null; Refresh(); }
            else StartServer();
        }

        // ───────────── 포트 ─────────────

        void PortBox_PreviewTextInput(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsDigit);

        void PortBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (PortApply != null) PortApply.IsEnabled = PortBox.Text.Trim() != _cfg.Port.ToString();
        }

        void PortBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && PortApply.IsEnabled) { ApplyPort(); e.Handled = true; }
            if (e.Key == Key.Escape) { PortBox.Text = _cfg.Port.ToString(); e.Handled = true; }
        }

        void PortApply_Click(object sender, RoutedEventArgs e) => ApplyPort();

        void ApplyPort()
        {
            if (!int.TryParse(PortBox.Text.Trim(), out var port) || port < 1 || port > 65535)
            {
                MessageBox.Show(this, "포트는 1 ~ 65535 사이의 숫자로 넣어 주세요.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                PortBox.Focus(); PortBox.SelectAll();
                return;
            }
            var old = _cfg.Port;
            bool wasOn = _server != null;
            _cfg.Port = port;
            if (wasOn && !StartServer())
            {
                // 새 포트를 열 수 없으면 원래대로
                var why = _error;
                _cfg.Port = old;
                StartServer();
                PortBox.Text = old.ToString();
                MessageBox.Show(this, why + "\n원래 포트 " + old + " 로 계속 실행합니다.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!Save()) return;
            PortApply.IsEnabled = false;
            Refresh();
        }

        // ───────────── 접속 키 ─────────────

        void Copy_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(_cfg.Key); } catch { return; }
            CopyBtn.Content = "복사됨";
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            t.Tick += (s, a) => { t.Stop(); CopyBtn.Content = "복사"; };
            t.Start();
        }

        void NewKey_Click(object sender, RoutedEventArgs e)
        {
            var r = MessageBox.Show(this,
                "새 키를 만들면 지금 접속해 있는 파란전화기는 모두 끊어지고,\n각 파란전화기 설정에 새 키를 다시 넣어야 접속할 수 있습니다.\n\n새 키를 만들까요?",
                Title, MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (r != MessageBoxResult.OK) return;
            var old = _cfg.Key;
            _cfg.Key = Config.NewKey();
            if (!Save()) { _cfg.Key = old; return; }
            KeyBox.Text = _cfg.Key;
            if (_server != null) StartServer();   // 예전 키로 접속한 연결을 끊음
        }

        bool Save()
        {
            try { _cfg.Save(); return true; }
            catch (Exception ex)
            {
                MessageBox.Show(this, "설정 파일을 저장할 수 없습니다.\n" + _cfg.Path + "\n\n" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        // ───────────── 허용할 기능 ─────────────

        void Allow_Click(object sender, RoutedEventArgs e)
        {
            _cfg.AllowNote = AllowNoteBox.IsChecked == true;
            _cfg.AllowChat = AllowChatBox.IsChecked == true;
            _cfg.AllowFile = AllowFileBox.IsChecked == true;
            Save();
            _server?.PolicyChanged();
        }

        // ───────────── 자동 업데이트 ─────────────

        void AutoUpdate_Click(object sender, RoutedEventArgs e)
        {
            _cfg.AutoUpdate = AutoUpdateBox.IsChecked == true;
            Save();
            RefreshUpdate();
            if (_cfg.AutoUpdate) _ = CheckUpdate();
        }

        /// <summary>시작 1분 뒤, 이후 6시간마다 확인</summary>
        async System.Threading.Tasks.Task UpdateLoop()
        {
            await System.Threading.Tasks.Task.Delay(TimeSpan.FromMinutes(1));
            while (!_quitting)
            {
                if (_cfg.AutoUpdate) await CheckUpdate();
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromHours(6));
            }
        }

        bool _updating;

        async System.Threading.Tasks.Task CheckUpdate()
        {
            if (_updating) return;
            _updating = true;
            try
            {
                var r = await RelayUpdater.Check(RelayApp.Version);
                if (r == null) return;
                await RelayUpdater.Install(r, RelayApp.ExePath, RelayApp.Version);
                // 새 버전으로 다시 시작 (창이 떠 있었으면 그대로, 아니면 알림 영역에서)
                var args = new System.Collections.Generic.List<string> { "--after-update", "--config", _cfg.Path };
                if (!IsVisible) args.Add("--tray");
                _quitting = true;
                StopServer();
                RelayUpdater.Relaunch(RelayApp.ExePath, args);
                Quit();
            }
            catch { }
            finally { _updating = false; RefreshUpdate(); }
        }

        /// <summary>
        /// 업데이트 확인 결과 한 줄. 외부 통신이 막혀 확인이 안 되면 그 사실과 직접 받는 곳을 알려 줌
        /// (중계는 인터넷 연결과 상관없이 그대로 동작)
        /// </summary>
        void RefreshUpdate()
        {
            UpdInfo.Inlines.Clear();
            bool fail = false;
            string t;
            if (_updating) t = "업데이트 확인 중… ";
            else if (!_cfg.AutoUpdate) t = "자동 업데이트가 꺼져 있습니다. ";
            else if (RelayUpdater.FailSince is DateTime f)
            {
                t = $"업데이트 서버(github.com)에 연결할 수 없습니다 ({f:M월 d일 HH:mm}부터). 새 버전은 인터넷이 되는 PC에서 받아 이 실행 파일과 바꿔 주세요. ";
                fail = true;
            }
            else if (RelayUpdater.LastOk is DateTime o) t = $"최신 버전입니다 (확인 {o:M월 d일 HH:mm}). ";
            else t = "";
            UpdInfo.Inlines.Add(new System.Windows.Documents.Run(t));
            if (!_updating)
            {
                var check = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("지금 확인"));
                check.Click += async (s, e) => await ManualCheck();
                UpdInfo.Inlines.Add(check);
            }
            if (fail)
            {
                UpdInfo.Inlines.Add(new System.Windows.Documents.Run(" · "));
                var rel = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("받는 곳 열기"));
                rel.Click += (s, e) => { try { System.Diagnostics.Process.Start(RelayUpdater.ReleasesUrl); } catch { } };
                UpdInfo.Inlines.Add(rel);
            }
        }

        async System.Threading.Tasks.Task ManualCheck()
        {
            if (_updating) return;
            UpdInfo.Inlines.Clear();
            UpdInfo.Inlines.Add(new System.Windows.Documents.Run("업데이트 확인 중…"));
            await CheckUpdate();
        }

        // ───────────── 자동 시작 · 링크 ─────────────

        void AutoStart_Click(object sender, RoutedEventArgs e)
        {
            try { RelayApp.SetAutoStart(AutoStartBox.IsChecked == true, _cfg.Path); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "자동 시작을 설정할 수 없습니다.\n" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            AutoStartBox.IsChecked = RelayApp.AutoStart;
        }

        void Health_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(HealthRun.Text) { UseShellExecute = true }); } catch { }
        }

        // ───────────── 알림 영역 ─────────────

        void SetupTray()
        {
            System.Drawing.Icon icon;
            using (var s = typeof(MainWindow).Assembly.GetManifestResourceStream("icon.ico"))
                icon = new System.Drawing.Icon(s, WinForms.SystemInformation.SmallIconSize);
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("열기", null, (s, e) => ShowFront());
            _trayToggle = new WinForms.ToolStripMenuItem("중지", null, (s, e) => ToggleServer());
            menu.Items.Add(_trayToggle);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("끝내기", null, (s, e) => Quit());
            _tray = new WinForms.NotifyIcon { Icon = icon, Visible = true, ContextMenuStrip = menu, Text = "파란전화기 중계 서버" };
            _tray.MouseClick += (s, e) => { if (e.Button == WinForms.MouseButtons.Left) ShowFront(); };
        }

        internal void ShowFront()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            // 실행 중이면 창만 닫고 알림 영역에서 계속 실행
            if (!_quitting && _server != null)
            {
                e.Cancel = true;
                Hide();
                if (!_trayHintShown)
                {
                    _trayHintShown = true;
                    _tray.ShowBalloonTip(3000, "파란전화기 중계 서버", "알림 영역에서 계속 실행됩니다. 끝내려면 아이콘을 오른쪽 클릭하세요.", WinForms.ToolTipIcon.None);
                }
                return;
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            Quit();
            base.OnClosed(e);
        }

        void Quit()
        {
            if (_quitting && _tray == null) return;
            _quitting = true;
            _timer.Stop();
            StopServer();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            Application.Current.Shutdown();
        }
    }
}
