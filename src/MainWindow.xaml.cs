using System;
using System.Collections.Generic;
using System.Windows.Controls.Primitives;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace BluePhone
{
    public partial class MainWindow : Window
    {
        readonly Core _core;
        readonly ListCollectionView _peers, _history;
        bool _hideOffline;
        bool _quitting;

        public MainWindow(Core core)
        {
            _core = core;
            InitializeComponent(); AppNameText.Text = AppInfo.Name; Title = AppInfo.Name;
            Chrome.Apply(this);

            var s = core.Settings;
            Width = Math.Max(MinWidth, s.WinWidth);
            Height = Math.Max(MinHeight, s.WinHeight);
            var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                              SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (s.WinLeft > -1e5 && vs.Contains(new Point(s.WinLeft + 40, s.WinTop + 20)))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = s.WinLeft; Top = s.WinTop;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                var wa = SystemParameters.WorkArea;
                Left = wa.Right - Width - 40; Top = wa.Top + (wa.Height - Height) / 2;
            }

            _peers = new ListCollectionView(core.Peers);
            _peers.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Peer.Group)));
            _peers.SortDescriptions.Add(new SortDescription(nameof(Peer.GroupOrder), ListSortDirection.Ascending));
            _peers.SortDescriptions.Add(new SortDescription(nameof(Peer.Group), ListSortDirection.Ascending));
            _peers.SortDescriptions.Add(new SortDescription(nameof(Peer.SortKey), ListSortDirection.Ascending));
            _peers.SortDescriptions.Add(new SortDescription(nameof(Peer.DisplayName), ListSortDirection.Ascending));
            _peers.IsLiveSorting = true;
            _peers.LiveSortingProperties.Add(nameof(Peer.SortKey));
            _peers.LiveSortingProperties.Add(nameof(Peer.DisplayName));
            _peers.LiveSortingProperties.Add(nameof(Peer.Group));
            _peers.LiveSortingProperties.Add(nameof(Peer.GroupOrder));
            _peers.IsLiveGrouping = true;
            _peers.LiveGroupingProperties.Add(nameof(Peer.Group));
            _peers.IsLiveFiltering = true;
            _peers.LiveFilteringProperties.Add(nameof(Peer.IsOnline));
            _peers.Filter = o => PeerFilter((Peer)o);
            PeerList.ItemsSource = _peers;

            _history = new ListCollectionView(core.History) { Filter = o => MsgFilter((ChatMessage)o) };
            HistoryList.ItemsSource = _history;

            core.StatusChanged += RefreshMe;
            core.UnreadChanged += RefreshCounts;
            core.Peers.CollectionChanged += (o, e) => RefreshCounts();
            core.History.CollectionChanged += (o, e) => RefreshCounts();
            foreach (var p in core.Peers) p.PropertyChanged += Peer_PropertyChanged;
            core.Peers.CollectionChanged += (o, e) =>
            {
                if (e.NewItems != null) foreach (Peer p in e.NewItems) p.PropertyChanged += Peer_PropertyChanged;
            };

            core.GroupsChanged += BuildGroupBar;
            core.BlockedChanged += () => { _peers.Refresh(); RefreshCounts(); QueueConversations(); };
            core.PeerRenamed += _ => QueueConversations();
            AvatarStore.Changed += _ => Dispatcher.BeginInvoke(new Action(QueueConversations));
            core.RoomsChanged += QueueConversations;
            core.TypingChanged += _ => QueueConversations();
            BuildGroupBar();
            RefreshMe();
            RefreshCounts();
            VersionLabel.Text = AppInfo.VersionText;

            InputBindings.Add(new KeyBinding(new Relay(() => { Search.Focus(); Search.SelectAll(); }), Key.F, ModifierKeys.Control));
            InputBindings.Add(new KeyBinding(new Relay(() => Compose_Click(null, null)), Key.N, ModifierKeys.Control));
            Application.Current.Exit += (o, e) => _quitting = true;
        }

        void Peer_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Peer.Status_)) RefreshCounts();
        }

        PeerGroup _groupFilter;

        /// <summary>그룹 필터 칩 (전체 · 즐겨찾기 · 사용자 그룹 · +)</summary>
        void BuildGroupBar()
        {
            GroupBar.Children.Clear();
            if (_groupFilter != null && !_core.Settings.Groups.Contains(_groupFilter)) _groupFilter = null;
            ToggleButton Chip(string text, bool on, Action click, PeerGroup g = null)
            {
                var b = new ToggleButton { Style = (Style)FindResource("FilterChip"), Content = new TextBlock { Text = text, FontSize = 12 }, IsChecked = on, Margin = new Thickness(0, 0, 6, 6) };
                b.Click += (s, e) => click();
                if (g != null)
                {
                    var cm = new ContextMenu();
                    var send = new MenuItem { Header = "그룹에 쪽지 보내기" , FontWeight = FontWeights.SemiBold };
                    send.Click += (s, e) => { var list = _core.GroupMembers(g); if (list.Count > 0) _core.Compose(list); };
                    var room = new MenuItem { Header = "그룹 대화 시작" };
                    room.Click += (s, e) =>
                    {
                        var list = _core.GroupMembers(g).Where(x => !_core.IsBlocked(x.Id)).ToList();
                        if (list.Count == 0) { Dialog.Alert(this, "그룹 대화", "그룹에 동료가 없습니다."); return; }
                        _core.OpenRoom(_core.CreateRoom(list, g.Name));
                    };
                    var ren = new MenuItem { Header = "이름 바꾸기…" };
                    ren.Click += (s, e) =>
                    {
                        var v = Dialog.Prompt(this, "그룹 이름 바꾸기", "새 이름을 입력하세요.", g.Name, "저장");
                        if (!string.IsNullOrWhiteSpace(v)) { g.Name = v.Trim(); _core.SaveGroups(); }
                    };
                    var del = new MenuItem { Header = "그룹 삭제" };
                    del.Click += (s, e) =>
                    {
                        if (Dialog.Confirm(this, "그룹 삭제", $"'{g.Name}' 그룹을 삭제할까요? 동료 목록에는 영향이 없습니다.", "삭제", danger: true))
                        { _core.Settings.Groups.Remove(g); _core.SaveGroups(); }
                    };
                    // 구성원 추가 · 빼기: 동료를 하나씩 체크 (메뉴가 닫히지 않아 여러 명을 연달아 고를 수 있음)
                    var members = new MenuItem { Header = "구성원 추가 · 빼기" };
                    members.Items.Add(new MenuItem { Header = "(불러오는 중)" });
                    members.SubmenuOpened += (s, e) =>
                    {
                        if (e.OriginalSource != members) return;
                        members.Items.Clear();
                        var peers = _core.Peers.Where(x => !_core.IsBlocked(x.Id)).OrderByDescending(x => g.Members.Contains(x.Id)).ThenBy(x => x.DisplayName).ToList();
                        if (peers.Count == 0) members.Items.Add(new MenuItem { Header = "동료가 없습니다", IsEnabled = false });
                        foreach (var p in peers)
                        {
                            var pp = p;
                            var mi = new MenuItem
                            {
                                Header = string.IsNullOrEmpty(p.Dept) ? p.DisplayName : $"{p.DisplayName}  · {p.Dept}",
                                IsChecked = g.Members.Contains(p.Id), StaysOpenOnClick = true,
                            };
                            mi.Click += (o, ev) =>
                            {
                                if (g.Members.Contains(pp.Id)) g.Members.Remove(pp.Id); else g.Members.Add(pp.Id);
                                mi.IsChecked = g.Members.Contains(pp.Id);
                                Store.SaveSettings(_core.Settings);
                                _peers.Refresh();
                                RefreshCounts();
                            };
                            members.Items.Add(mi);
                        }
                    };
                    // 메뉴를 닫을 때 그룹 표시(인원수 등)를 새로 그림
                    cm.Closed += (s, e) => _core.SaveGroups();
                    cm.Items.Add(send); cm.Items.Add(room); cm.Items.Add(members); cm.Items.Add(ren); cm.Items.Add(new Separator()); cm.Items.Add(del);
                    b.ContextMenu = cm;
                    b.ToolTip = $"{_core.GroupMembers(g).Count}명 · 오른쪽 클릭으로 구성원 추가 · 편집";
                }
                GroupBar.Children.Add(b);
                return b;
            }
            void Pick(PeerGroup g, bool favOnly) { _groupFilter = g; _favOnly = favOnly; BuildGroupBar(); _peers.Refresh(); RefreshCounts(); }
            Chip("전체", _groupFilter == null && !_favOnly, () => Pick(null, false));
            if (_core.Peers.Any(x => x.Favorite)) Chip("★ 즐겨찾기", _favOnly, () => Pick(null, true));
            else if (_favOnly) _favOnly = false;
            foreach (var g in _core.Settings.Groups)
            {
                var gg = g;
                Chip(g.Name, _groupFilter == g, () => Pick(gg, false), g);
            }
            var add = new Button { Style = (Style)FindResource("Icon"), Content = "\uE710", FontSize = 11, Width = 26, Height = 26, Margin = new Thickness(0, 0, 0, 6), ToolTip = "새 그룹 만들기" };
            add.Click += (s, e) => NewGroup(SelectedPeers());
            GroupBar.Children.Add(add);
            ApplyPeerGrouping();   // 그룹 이름이 바뀌거나 삭제돼도 제목 · 묶음을 맞춤
        }
        bool _favOnly;

        /// <summary>
        /// 전체 보기: 즐겨찾기 · 부서별 제목으로 묶음.
        /// 그룹(또는 즐겨찾기)을 고르면: 부서 제목 없이 그 그룹 이름 하나로만 묶어 구성원만 보여 줌.
        /// </summary>
        void ApplyPeerGrouping()
        {
            string title = _groupFilter != null ? _groupFilter.Name : _favOnly ? "즐겨찾기" : null;
            using (_peers.DeferRefresh())
            {
                _peers.GroupDescriptions.Clear();
                if (title == null) _peers.GroupDescriptions.Add(new PropertyGroupDescription(null, new SectionNames(_core)) { CustomSort = new SectionOrder(_core) });
                else _peers.GroupDescriptions.Add(new PropertyGroupDescription(null, new FixedGroup(title)));
            }
        }

        /// <summary>
        /// 전체 보기의 묶음: 즐겨찾기 → 내가 만든 그룹(만든 순서) → 부서별 → 부서 미지정.
        /// 그룹에 넣은 동료는 부서 대신 그 그룹 아래에 보임 (여러 그룹이면 각 그룹에 모두)
        /// </summary>
        sealed class SectionNames : System.Windows.Data.IValueConverter
        {
            readonly Core _core;
            public SectionNames(Core core) { _core = core; }
            public object Convert(object v, Type t, object p, System.Globalization.CultureInfo c)
            {
                if (!(v is Peer peer)) return "";
                var names = new List<string>();
                if (peer.Favorite) names.Add("즐겨찾기");
                foreach (var g in _core.Settings.Groups) if (g.Members.Contains(peer.Id) && !names.Contains(g.Name)) names.Add(g.Name);
                if (names.Count == 0) return peer.Group;
                return names.Count == 1 ? (object)names[0] : names;
            }
            public object ConvertBack(object v, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
        }

        sealed class SectionOrder : System.Collections.IComparer
        {
            readonly Core _core;
            public SectionOrder(Core core) { _core = core; }
            int Rank(string name)
            {
                if (name == "즐겨찾기") return 0;
                int i = _core.Settings.Groups.FindIndex(g => g.Name == name);
                if (i >= 0) return 1 + i;
                return name == "부서 미지정" ? 100000 : 10000;
            }
            public int Compare(object x, object y)
            {
                var a = (x as CollectionViewGroup)?.Name?.ToString() ?? "";
                var b = (y as CollectionViewGroup)?.Name?.ToString() ?? "";
                int r = Rank(a).CompareTo(Rank(b));
                return r != 0 ? r : string.Compare(a, b, StringComparison.CurrentCulture);
            }
        }

        sealed class FixedGroup : System.Windows.Data.IValueConverter
        {
            readonly string _name;
            public FixedGroup(string name) { _name = name; }
            public object Convert(object v, Type t, object p, System.Globalization.CultureInfo c) => _name;
            public object ConvertBack(object v, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
        }

        PeerGroup NewGroup(IEnumerable<Peer> members)
        {
            var name = Dialog.Prompt(this, "새 그룹", "그룹 이름을 입력하세요. (예: 개발팀, 점심 멤버)\n구성원은 그룹 버튼을 오른쪽 클릭 → 구성원 추가 · 빼기, 또는 동료를 오른쪽 클릭 → 그룹에 추가로 넣을 수 있습니다.", "", "만들기");
            if (string.IsNullOrWhiteSpace(name)) return null;
            var g = new PeerGroup { Name = name.Trim() };
            foreach (var p in members ?? new Peer[0]) g.Members.Add(p.Id);
            _core.Settings.Groups.Add(g);
            _core.SaveGroups();
            return g;
        }

        bool PeerFilter(Peer p)
        {
            if (_core.IsBlocked(p.Id)) return false;   // 차단한 동료는 목록에서 숨김
            if (_hideOffline && !p.IsOnline) return false;
            if (_favOnly && !p.Favorite) return false;
            if (_groupFilter != null && !_groupFilter.Members.Contains(p.Id)) return false;
            var q = Search?.Text?.Trim();
            if (string.IsNullOrEmpty(q)) return true;
            return Contains(p.DisplayName, q) || Contains(p.Dept, q) || Contains(p.Ip, q) || Contains(p.Host, q);
        }

        bool MsgFilter(ChatMessage m)
        {
            if (m.Chat) return false;   // 1:1 대화는 대화함에서 따로 관리
            var q = Search?.Text?.Trim();
            if (string.IsNullOrEmpty(q)) return true;
            return Contains(m.Who, q) || Contains(m.Text, q) || Contains(m.PeerDept, q) || m.Files.Any(f => Contains(f.Name, q));
        }

        static bool Contains(string s, string q) => s != null && s.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;

        void RefreshMe()
        {
            var s = _core.Settings;
            MyName.Text = string.IsNullOrWhiteSpace(s.Name) ? Environment.UserName : s.Name;
            MyDept.Text = string.Join(" · ", new[] { s.Dept, s.Note }.Where(x => !string.IsNullOrWhiteSpace(x)).DefaultIfEmpty(Environment.MachineName));
            MyInitial.Text = MyName.Text.Substring(0, 1).ToUpperInvariant();
            MyAvatar.Fill = Palette.Avatar(s.Id);
            MyPhoto.ImageSource = AvatarStore.Mine;
            MyDot.Fill = Status.Brush(_core.MyStatus);
            MyStatus.Text = Status.Label(_core.MyStatus);
        }

        void RefreshCounts()
        {
            int online = _core.Peers.Count(p => p.IsOnline && !_core.IsBlocked(p.Id));
            PeerCount.Text = online.ToString();
            int unread = _core.History.Count(m => !m.Outgoing && !m.Read && !m.Chat);
            UnreadBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
            UnreadText.Text = unread > 99 ? "99+" : unread.ToString();
            int chatUnread = _core.History.Count(m => !m.Outgoing && !m.Read && m.Chat);
            ChatBadge.Visibility = chatUnread > 0 ? Visibility.Visible : Visibility.Collapsed;
            ChatUnreadText.Text = chatUnread > 99 ? "99+" : chatUnread.ToString();
            QueueConversations();

            bool noPeers = _peers.IsEmpty;
            PeersEmpty.Visibility = noPeers ? Visibility.Visible : Visibility.Collapsed;
            bool searching = !string.IsNullOrWhiteSpace(Search.Text);
            bool inGroup = _groupFilter != null || _favOnly;
            PeersEmptyTitle.Text = searching ? "검색 결과가 없습니다"
                : _groupFilter != null ? $"'{_groupFilter.Name}' 그룹에 동료가 없습니다"
                : _favOnly ? "즐겨찾기한 동료가 없습니다"
                : "같은 네트워크의 동료를 찾는 중";
            PeersEmptyBody.Text = inGroup
                ? "그룹 버튼을 오른쪽 클릭 → 구성원 추가 · 빼기로 동료를 넣을 수 있습니다."
                : "상대 PC에서도 파란전화기가 실행 중이어야 합니다. 다른 대역이나 포트가 다른 PC는 IP 주소로 직접 추가하세요.";
            PeersEmptyBody.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            HistoryEmpty.Visibility = _history.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        }

        // ───────────── window ─────────────

        protected override void OnClosing(CancelEventArgs e)
        {
            SavePlacement();
            if (!_quitting) { e.Cancel = true; Hide(); }
            base.OnClosing(e);
        }

        public void SavePlacement()
        {
            if (WindowState != WindowState.Normal) return;
            var s = _core.Settings;
            s.WinLeft = Left; s.WinTop = Top; s.WinWidth = ActualWidth > 0 ? ActualWidth : Width; s.WinHeight = ActualHeight > 0 ? ActualHeight : Height;
            Store.SaveSettings(s);
        }

        void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        void Close_Click(object sender, RoutedEventArgs e) => Close();

        public void ShowTrayMenu(ContextMenu menu) => TrayMenu.OpenAtCursor(menu);

        public void OpenMoreMenu() => More_Click(null, null);

        void More_Click(object sender, RoutedEventArgs e)
        {
            var m = new ContextMenu { PlacementTarget = MoreBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            void Add(string text, Action a, bool check = false, string key = null)
            {
                var mi = new MenuItem { Header = text, IsChecked = check, InputGestureText = key ?? "" };
                mi.Click += (o, ev) => a();
                m.Items.Add(mi);
            }
            var up = Updater.Ready ?? _core.AvailableUpdate;
            if (up != null && Updater.IsNewer(up))
            {
                var mi = new MenuItem
                {
                    Header = Updater.Ready != null ? $"새 버전 {up.VersionText} 설치하고 다시 시작" : $"새 버전 {up.VersionText} 업데이트…",
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (System.Windows.Media.Brush)FindResource("Accent"),
                    Icon = new TextBlock { Text = "\uE896", FontFamily = (System.Windows.Media.FontFamily)FindResource("Glyph"), Foreground = (System.Windows.Media.Brush)FindResource("Accent") },
                };
                mi.Click += (o, ev) => _core.OpenUpdate();
                m.Items.Add(mi);
                m.Items.Add(new Separator());
            }
            else if (_core.UpdateBlocked)
            {
                // 외부 통신이 막혀 자동 업데이트가 안 됨 → 수동 설치 안내
                var mi = new MenuItem
                {
                    Header = "자동 업데이트가 되지 않습니다 — 직접 설치 안내…",
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (System.Windows.Media.Brush)FindResource("Accent"),
                    Icon = new TextBlock { Text = "", FontFamily = (System.Windows.Media.FontFamily)FindResource("Glyph"), Foreground = (System.Windows.Media.Brush)FindResource("Accent") },
                };
                mi.Click += (o, ev) => _core.ShowManualUpdate();
                m.Items.Add(mi);
                m.Items.Add(new Separator());
            }
            Add("새 쪽지", () => Compose_Click(null, null), key: "Ctrl+N");
            Add("동료 다시 찾기", () => _core.Rescan());
            Add("IP 주소로 동료 추가…", AddByAddress);
            Add("내 주소 복사 (IP:포트)", () =>
            {
                var addr = string.Join(", ", SettingsWindow.LocalIps().Select(ip => $"{ip}:{_core.Settings.Port}"));
                try { Clipboard.SetText(addr); } catch { }
                Dialog.Alert(this, "내 주소를 복사했습니다", $"{addr}\n\n동료에게 알려 주면 ⋯ 메뉴 › IP 주소로 동료 추가에서 이 주소로 나를 추가할 수 있습니다.");
            });
            Add("받은 파일 폴더 열기", () => _core.OpenDownloads());
            Add("모두 읽음 처리", _core.MarkAllRead);
            var theme = new MenuItem { Header = "테마" };
            foreach (var t in ChatLook.Themes)
            {
                var tt = t;
                bool on = (_core.Settings.ChatTheme ?? "light") == t.Id;
                var sw = new Grid { Width = 16, Height = 16 };
                sw.Children.Add(new System.Windows.Shapes.Ellipse { Fill = new System.Windows.Media.SolidColorBrush(t.Bg), Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x40, 0x80, 0x80, 0x80)), StrokeThickness = 1 });
                sw.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = new System.Windows.Media.SolidColorBrush(t.Out) });
                var mi = new MenuItem { Header = on ? t.Name + "  ✓" : t.Name, Icon = sw, FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal };
                mi.Click += (o, ev) => _core.SetChatLook(theme: tt.Id);
                theme.Items.Add(mi);
            }
            m.Items.Add(theme);
            var blocked = _core.Settings.Blocked;
            var bm = new MenuItem { Header = blocked.Count > 0 ? $"차단한 동료 ({blocked.Count})" : "차단한 동료" };
            if (blocked.Count == 0) bm.Items.Add(new MenuItem { Header = "차단한 동료가 없습니다", IsEnabled = false });
            foreach (var b in blocked.ToList())
            {
                var bb = b;
                var mi = new MenuItem { Header = $"{b.Name}  — 차단 해제" };
                mi.Click += (o, ev) =>
                {
                    if (Dialog.Confirm(this, "차단 해제", $"{bb.Name}님의 차단을 해제할까요? 다시 목록에 보이고 쪽지 · 대화를 받습니다.", "해제"))
                        _core.Unblock(bb.Id);
                };
                bm.Items.Add(mi);
            }
            m.Items.Add(bm);
            Add("오프라인 동료 숨기기", () => { _hideOffline = !_hideOffline; _peers.Refresh(); RefreshCounts(); }, _hideOffline);
            m.Items.Add(new Separator());
            Add("설정", () => _core.ShowSettings(this));
            Add($"업데이트 확인 (현재 {AppInfo.VersionText})", async () =>
            {
                var msg = await _core.CheckForUpdates(manual: true);
                if (msg != null && !msg.StartsWith("새 버전") && !msg.StartsWith("업데이트가")) Dialog.Alert(this, "업데이트 확인", msg);
            });
            Add("종료", _core.Quit);
            m.IsOpen = true;
        }

        void Status_Click(object sender, RoutedEventArgs e)
        {
            var m = new ContextMenu { PlacementTarget = StatusBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var st in new[] { Status.Online, Status.Busy, Status.Away, Status.Dnd })
            {
                var s = st;
                var dot = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Status.Brush(s) };
                var mi = new MenuItem { Header = Status.Label(s), Icon = dot };
                if (s == Status.Dnd) mi.ToolTip = "긴급 쪽지를 제외하고 알림 창을 띄우지 않습니다";
                if (_core.MyStatus == s) mi.FontWeight = FontWeights.SemiBold;
                mi.Click += (o, ev) => _core.SetStatus(s);
                m.Items.Add(mi);
            }
            m.Items.Add(new Separator());
            var edit = new MenuItem { Header = "프로필 편집…" };
            edit.Click += (o, ev) => _core.ShowSettings(this);
            m.Items.Add(edit);
            m.IsOpen = true;
        }

        // ───────────── search & tabs ─────────────

        void Search_Changed(object sender, TextChangedEventArgs e)
        {
            ClearSearch.Visibility = Search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            QueueConversations();
            _peers?.Refresh();
            _history?.Refresh();
            if (_peers != null) RefreshCounts();
        }

        void ClearSearch_Click(object sender, RoutedEventArgs e) { Search.Clear(); Search.Focus(); }

        void Tab_Changed(object sender, RoutedEventArgs e)
        {
            if (PeersPane == null) return;
            PeersPane.Visibility = TabPeers.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            HistoryPane.Visibility = TabHistory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ChatsPane.Visibility = TabChats.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (TabChats.IsChecked == true) BuildConversations();
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape && Search.Text.Length > 0) { Search.Clear(); e.Handled = true; }
            base.OnPreviewKeyDown(e);
        }

        // ───────────── peers ─────────────

        Peer[] SelectedPeers() => PeerList.SelectedItems.Cast<Peer>().ToArray();

        void PeerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int n = PeerList.SelectedItems.Count;
            ComposeText.Text = n > 1 ? $"{n}명에게 쪽지" : "쪽지 보내기";
        }

        void PeerList_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is Peer p) _core.OpenChat(p);
        }

        void PeerList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && PeerList.SelectedItems.Count > 0) _core.Compose(SelectedPeers());
        }

        void PeerMenu_Opened(object sender, RoutedEventArgs e)
        {
            var sel = SelectedPeers();
            PmSend.IsEnabled = sel.Length > 0;
            PmChat.IsEnabled = sel.Length == 1;
            PmRoom.IsEnabled = sel.Length >= 1;
            PmRoom.Header = sel.Length > 1 ? $"{sel.Length + 1}명 그룹 대화 시작" : "그룹 대화 시작";
            PmFav.IsEnabled = sel.Length > 0;
            PmFav.Header = sel.Length > 0 && sel.All(p => p.Favorite) ? "즐겨찾기 해제" : "즐겨찾기에 추가";
            PmGroup.IsEnabled = sel.Length > 0;
            PmGroup.Items.Clear();
            foreach (var g in _core.Settings.Groups)
            {
                var gg = g;
                bool all = sel.All(p => g.Members.Contains(p.Id));
                var mi = new MenuItem { Header = g.Name, IsChecked = all };
                mi.Click += (s, ev) =>
                {
                    foreach (var p in sel)
                    {
                        if (all) gg.Members.Remove(p.Id);
                        else if (!gg.Members.Contains(p.Id)) gg.Members.Add(p.Id);
                    }
                    _core.SaveGroups();
                    _peers.Refresh();
                };
                PmGroup.Items.Add(mi);
            }
            if (_core.Settings.Groups.Count > 0) PmGroup.Items.Add(new Separator());
            var create = new MenuItem { Header = "새 그룹 만들기…" };
            create.Click += (s, ev) => NewGroup(sel);
            PmGroup.Items.Add(create);
            PmSend.Header = sel.Length > 1 ? $"{sel.Length}명에게 쪽지 보내기" : "쪽지 보내기";
            PmCopy.IsEnabled = sel.Length == 1;
            PmBlock.IsEnabled = sel.Length > 0;
            PmBlock.Header = sel.Length > 1 ? $"{sel.Length}명 차단…" : "차단…";
            PmAlias.IsEnabled = sel.Length == 1;
            PmAlias.Header = sel.Length == 1 && !string.IsNullOrEmpty(sel[0].Alias) ? "별명 바꾸기…" : "별명 지정…";
            PmRemove.IsEnabled = sel.Length > 0 && sel.All(p => !p.IsOnline);
        }

        void PmSend_Click(object sender, RoutedEventArgs e) => _core.Compose(SelectedPeers());
        void PmRoom_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedPeers().Where(p => !_core.IsBlocked(p.Id)).ToList();
            if (sel.Count > 0) _core.OpenRoom(_core.CreateRoom(sel));
        }
        void PmChat_Click(object sender, RoutedEventArgs e) { var p = SelectedPeers().FirstOrDefault(); if (p != null) _core.OpenChat(p); }
        void PmFav_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedPeers();
            bool on = !sel.All(p => p.Favorite);
            foreach (var p in sel) if (p.Favorite != on) _core.ToggleFavorite(p);
            BuildGroupBar();
        }
        void PmBlock_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedPeers();
            if (sel.Length == 0) return;
            var names = string.Join(", ", sel.Select(p => p.DisplayName).Take(3)) + (sel.Length > 3 ? $" 외 {sel.Length - 3}명" : "");
            if (!Dialog.Confirm(this, "차단", $"{names}님을 차단할까요?\n목록에서 보이지 않고, 보내는 쪽지 · 대화를 받지 않습니다.\n위쪽 ⋯ 메뉴 › 차단한 동료에서 언제든 해제할 수 있습니다.", "차단", danger: true)) return;
            foreach (var p in sel) _core.Block(p);
        }

        void PmAlias_Click(object sender, RoutedEventArgs e)
        {
            var p = SelectedPeers().FirstOrDefault();
            if (p == null) return;
            var v = Dialog.Prompt(this, "별명 지정", $"{p.Name}님을 내 목록에서 어떻게 표시할까요? 비워 두면 상대가 정한 이름을 씁니다.", p.Alias ?? "", "저장");
            if (v != null) _core.SetAlias(p, v);
        }

        /// <summary>상단 제목줄의 업데이트 알림 (새 버전 번호 + 메뉴 버튼의 빨간 점)</summary>
        public void ShowUpdateBadge(ReleaseInfo r, bool ready)
        {
            bool on = r != null && Updater.IsNewer(r);
            bool wasOn = UpdateBadge.Visibility == Visibility.Visible;
            UpdateBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            MoreDot.Visibility = on || _core.UpdateBlocked ? Visibility.Visible : Visibility.Collapsed;
            VersionLabel.Visibility = on ? Visibility.Collapsed : Visibility.Visible;   // 좁은 제목줄: 새 버전 알림이 있으면 현재 버전은 툴팁으로
            if (!on) return;
            if (!wasOn)
                UpdateBadge.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0.5, TimeSpan.FromMilliseconds(600))
                    { AutoReverse = true, RepeatBehavior = new System.Windows.Media.Animation.RepeatBehavior(3) });
            UpdateBadgeText.Text = ready ? $"v{r.VersionText} 설치" : $"v{r.VersionText} 업데이트";
            UpdateBadge.ToolTip = ready
                ? $"새 버전 {r.VersionText} 를 받아 두었습니다. 누르면 변경 사항을 보고 바로 설치합니다."
                : $"새 버전 {r.VersionText} 이(가) 나왔습니다. 누르면 변경 사항을 보고 업데이트합니다.";
            UpdateBadge.ToolTip += $"\n현재 버전 {AppInfo.VersionText}";
        }

        void UpdateBadge_Click(object sender, MouseButtonEventArgs e) => _core.OpenUpdate();

        void PmCopy_Click(object sender, RoutedEventArgs e)
        {
            var p = SelectedPeers().FirstOrDefault();
            if (p != null) try { Clipboard.SetText(p.Ip ?? ""); } catch { }
        }
        void PmRemove_Click(object sender, RoutedEventArgs e)
        {
            foreach (var p in SelectedPeers()) _core.RemovePeer(p);
        }

        void Rescan_Click(object sender, RoutedEventArgs e) => _core.Rescan();
        void AddPeer_Click(object sender, RoutedEventArgs e) => AddByAddress();

        async void AddByAddress()
        {
            var text = "";
            while (true)
            {
                text = Dialog.Prompt(this, "IP 주소로 동료 추가",
                    $"상대 PC의 IP 주소와 포트를 입력하세요.\n예) 192.168.0.10:9082 · 포트를 생략하면 내 포트({_core.Settings.Port})를 씁니다.\n상대 포트는 상대 프로그램의 설정 › 네트워크에서 볼 수 있습니다.",
                    text, "추가");
                if (string.IsNullOrWhiteSpace(text)) return;
                try
                {
                    Cursor = System.Windows.Input.Cursors.Wait;
                    var p = await _core.AddByAddress(text);
                    Cursor = null;
                    _peers.Refresh(); RefreshCounts();
                    PeerList.SelectedItem = p;
                    PeerList.ScrollIntoView(p);
                    if (_core.IsBlocked(p.Id))
                        Dialog.Alert(this, "동료 추가", $"{p.DisplayName}님은 차단한 동료입니다. ⋯ 메뉴 › 차단한 동료에서 해제하면 목록에 보입니다.");
                    return;
                }
                catch (Exception ex)
                {
                    Cursor = null;
                    Dialog.Alert(this, "동료를 추가하지 못했습니다", ex.Message);
                }
            }
        }

        void Compose_Click(object sender, RoutedEventArgs e) => _core.Compose(TabPeers.IsChecked == true ? SelectedPeers() : new Peer[0]);

        void Broadcast_Click(object sender, RoutedEventArgs e)
        {
            var online = _core.Peers.Where(p => p.IsOnline && !_core.IsBlocked(p.Id)).ToArray();
            if (online.Length == 0)
            {
                Dialog.Alert(this, "접속 중인 동료가 없습니다", "전체 공지는 지금 접속해 있는 동료에게만 전달됩니다.");
                return;
            }
            _core.Compose(online, broadcast: true);
        }

        // ───────────── history ─────────────

        ChatMessage[] SelectedMsgs() => HistoryList.SelectedItems.Cast<ChatMessage>().ToArray();

        void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsActive) return;
            foreach (ChatMessage m in e.AddedItems)
                if (!m.Outgoing && !m.Read) _core.MarkRead(m);
        }

        void HistoryList_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is ChatMessage m) OpenMsg(m);
        }

        void HistoryList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) HmOpen_Click(null, null);
            else if (e.Key == Key.Delete) HmDelete_Click(null, null);
        }

        void HmOpen_Click(object sender, RoutedEventArgs e)
        {
            foreach (var m in SelectedMsgs().Take(6)) OpenMsg(m);
        }

        /// <summary>쪽지는 쪽지 창으로, 1:1 대화는 대화 창으로</summary>
        void OpenMsg(ChatMessage m)
        {
            if (m.Chat && _core.OpenChatFor(m) != null) return;
            _core.ShowPopup(m, activate: true);
        }

        void HmReply_Click(object sender, RoutedEventArgs e)
        {
            var m = SelectedMsgs().FirstOrDefault();
            if (m == null) return;
            if (m.Outgoing)
            {
                var targets = m.ToIds.Select(id => _core.Peers.FirstOrDefault(p => p.Id == id)).Where(p => p != null).ToArray();
                _core.Compose(targets);
            }
            else
            {
                var p = _core.PeerOf(m);
                if (p != null) _core.Compose(new[] { p }, quote: m.Text);
            }
        }

        // ───────────── 대화함 ─────────────

        bool _convQueued;

        /// <summary>여러 변경이 한꺼번에 와도 한 번만 다시 만들도록 모아서 처리</summary>
        void QueueConversations()
        {
            if (_convQueued) return;
            _convQueued = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { _convQueued = false; BuildConversations(); }));
        }

        void BuildConversations()
        {
            if (ChatList == null) return;
            var selected = ChatList.SelectedItems.Cast<Conversation>().Select(c => c.Key).ToList();
            var q = Search?.Text?.Trim();
            var rooms = _core.ActiveRooms.ToDictionary(r => r.Id);
            var list = _core.History.Where(m => m.Chat && !m.Broadcast)
                .Select(m => new { m, key = Core.KeyOf(m) })
                .Where(x => x.key != null && (Core.IsRoomKey(x.key) ? rooms.ContainsKey(x.m.Room) : !_core.IsBlocked(x.key)))
                .GroupBy(x => x.key)
                .Select(g =>
                {
                    var last = g.OrderByDescending(x => x.m.Ts).First().m;
                    var room = last.Room != null ? rooms[last.Room] : null;
                    return new Conversation
                    {
                        PeerId = room == null ? g.Key : null,
                        Peer = room == null ? _core.Peers.FirstOrDefault(p => p.Id == g.Key) : null,
                        Room = room,
                        Last = last,
                        Count = g.Count(),
                        Unread = g.Count(x => !x.m.Outgoing && !x.m.Read),
                        Mentioned = g.Any(x => !x.m.Read && x.m.MentionsMe),
                    };
                }).ToList();
            // 만들었지만 아직 대화가 없는 방도 보이도록
            foreach (var r in rooms.Values.Where(r => list.All(c => c.Room != r)))
                list.Add(new Conversation { Room = r });
            foreach (var c in list) c.Typing = _core.TypingText(c.Key);
            list = list
                .Where(c => string.IsNullOrEmpty(q) || Contains(c.Name, q) || _core.History.Any(m => Core.InChat(m, c.Key) && Contains(m.Text, q)))
                .OrderByDescending(c => c.Last?.Ts ?? c.Room?.CreatedTs ?? 0)
                .ToList();
            ChatList.ItemsSource = list;
            foreach (var c in list) if (selected.Contains(c.Key)) ChatList.SelectedItems.Add(c);
            ChatsEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            bool searching = !string.IsNullOrEmpty(q);
            ChatsEmptyTitle.Text = searching ? "검색 결과가 없습니다" : "아직 대화가 없어요";
            ChatsEmptyBody.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        }

        Conversation[] SelectedConvs() => ChatList.SelectedItems.Cast<Conversation>().ToArray();

        void OpenConversation(Conversation c)
        {
            if (c.Room != null) { _core.OpenRoom(c.Room); return; }
            var p = c.Peer ?? _core.Peers.FirstOrDefault(x => x.Id == c.PeerId);
            if (p != null) _core.OpenChat(p);
            else Dialog.Alert(this, "대화 창을 열 수 없습니다", "동료 목록에서 삭제된 동료입니다. 다시 접속하면 열 수 있습니다.");
        }

        void ChatList_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is Conversation c) OpenConversation(c);
        }

        void ChatList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) CmOpen_Click(null, null);
            else if (e.Key == Key.Delete) CmDelete_Click(null, null);
        }

        void CmOpen_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in SelectedConvs().Take(6)) OpenConversation(c);
        }

        void CmRead_Click(object sender, RoutedEventArgs e)
        {
            foreach (var c in SelectedConvs()) _core.MarkChatRead(c.Key);
        }

        void CmDelete_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedConvs();
            if (sel.Length == 0) return;
            var names = string.Join(", ", sel.Select(c => c.Name).Take(3)) + (sel.Length > 3 ? $" 외 {sel.Length - 3}개" : "");
            if (!Dialog.Confirm(this, "대화 내용 삭제", $"{names} 대화 내용을 내 PC에서 삭제할까요? 쪽지함의 쪽지는 지워지지 않습니다.\n그룹 대화방에서 아예 나가려면 대화 창의 사람 버튼 › 방 나가기를 누르세요.", "삭제", danger: true)) return;
            var keys = sel.Select(c => c.Key).ToList();
            var msgs = _core.History.Where(m => keys.Any(k => Core.InChat(m, k))).ToList();
            _core.DeleteHistory(msgs);
        }

        void HmChat_Click(object sender, RoutedEventArgs e)
        {
            var m = SelectedMsgs().FirstOrDefault();
            if (m == null) return;
            if (m.Room != null) _core.OpenChatFor(m);
            else { var p = _core.PeerOf(m); if (p != null) _core.OpenChat(p); }
        }

        void HmCancel_Click(object sender, RoutedEventArgs e)
        {
            var list = SelectedMsgs().Where(m => m.Scheduled).ToArray();
            if (list.Length == 0) return;
            if (Dialog.Confirm(this, "예약 취소", $"예약된 쪽지 {list.Length}개를 취소할까요?", "예약 취소", danger: true))
                foreach (var m in list) _core.CancelScheduled(m);
        }

        void HmCopy_Click(object sender, RoutedEventArgs e)
        {
            var text = string.Join("\n\n", SelectedMsgs().Select(m => m.Text));
            try { Clipboard.SetText(text); } catch { }
        }

        void HmDelete_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedMsgs();
            if (sel.Length == 0) return;
            if (Dialog.Confirm(this, "쪽지 삭제", sel.Length == 1 ? "선택한 쪽지를 삭제할까요?" : $"선택한 쪽지 {sel.Length}개를 삭제할까요?", "삭제", danger: true))
                _core.DeleteHistory(sel);
        }
    }

    public sealed class Relay : ICommand
    {
        readonly Action _a;
        public Relay(Action a) { _a = a; }
        public event EventHandler CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object p) => true;
        public void Execute(object p) => _a();
    }
}
