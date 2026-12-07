using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
#if MAC
using Avalonia.Threading;
#else
using System.Windows;
using System.Windows.Threading;
#endif

namespace BluePhone
{
    /// <summary>
    /// 개발용 화면 · 기능 점검 (BLUEPHONE_UITEST, --data 로 따로 띄운 경우에만). 결과는 데이터 폴더의 uitest.log
    /// 예) BLUEPHONE_UITEST="peers:2;room:안녕하세요;type:4000;perf;dump"
    /// </summary>
    static class UiTest
    {
        public static void Run(Core core)
        {
            var spec = Environment.GetEnvironmentVariable("BLUEPHONE_UITEST");
            if (string.IsNullOrWhiteSpace(spec) || !Store.CustomDir) return;
            core.TypingChanged += k => Log($"typing {Short(k)} = {core.TypingText(k) ?? "(없음)"}");
            Func<Task> run = async () =>
            {
                foreach (var step in spec.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0))
                {
                    try { await Step(core, step); }
                    catch (Exception ex) { Log($"{step}: {ex}"); }
                    await Task.Delay(1500);
                }
                Log("done");
            };
#if MAC
            Dispatcher.UIThread.Post(async () => await run(), DispatcherPriority.ApplicationIdle);
#else
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () => await run()));
#endif
        }

        static string Short(string key) => key == null ? "-" : key.Length > 13 ? key.Substring(0, 13) : key;

        static void Log(string s)
        {
            try { System.IO.File.AppendAllText(System.IO.Path.Combine(Store.Dir, "uitest.log"), DateTime.Now.ToString("HH:mm:ss ") + s + "\n"); } catch { }
        }

        static async Task<List<Peer>> WaitPeers(Core core, int n)
        {
            for (int i = 0; i < 80; i++)
            {
                var list = core.Peers.Where(x => x.IsOnline).ToList();
                if (list.Count >= n) return list;
                await Task.Delay(500);
            }
            throw new TimeoutException($"접속한 동료 {n}명을 찾지 못함");
        }

        static async Task<Peer> WaitPeer(Core core) => (await WaitPeers(core, 1)).First();

        static async Task<ChatRoom> WaitRoom(Core core)
        {
            for (int i = 0; i < 60; i++)
            {
                var r = core.ActiveRooms.FirstOrDefault();
                if (r != null) return r;
                await Task.Delay(500);
            }
            throw new TimeoutException("대화방 없음");
        }

        static async Task Step(Core core, string step)
        {
            var i = step.IndexOf(':');
            var cmd = i < 0 ? step : step.Substring(0, i);
            var arg = i < 0 ? "" : step.Substring(i + 1);
            switch (cmd)
            {
                case "peers":
                {
                    var list = await WaitPeers(core, int.TryParse(arg, out var n) ? n : 1);
                    Log("peers " + string.Join(", ", list.Select(p => p.DisplayName)));
                    break;
                }
                case "chat":
                {
                    var p = await WaitPeer(core);
                    core.OpenChat(p);
                    if (arg.Length > 0)
                    {
                        var m = await core.Send(new[] { p }, arg, null, false, false, chat: true);
                        Log($"chat sent to {p.DisplayName} secure={p.Secure} failed={m.Failed} pending={m.PendingTo.Count}");
                    }
                    break;
                }
                case "room":
                {
                    // 접속한 동료 모두와 그룹 대화방을 만들고 (이미 있으면 그 방) 메시지 보내기
                    var r = core.ActiveRooms.FirstOrDefault() ?? core.CreateRoom(await WaitPeers(core, 1));
                    core.OpenRoom(r);
                    if (arg.Length > 0)
                    {
                        var m = await core.SendRoom(r, arg, null, false);
                        Log($"room sent members={r.Count} secure={m.Secure} failed={m.Failed} pending={m.PendingTo.Count} meta={m.Meta}");
                    }
                    break;
                }
                case "openroom":
                    core.OpenRoom(await WaitRoom(core));
                    break;
                case "type":
                {
                    // 그룹 방(없으면 1:1)에 '입력 중' 알림을 arg ms 동안 보냄
                    var r = core.ActiveRooms.FirstOrDefault();
                    var key = r != null ? Typists.RoomKey(r.Id) : (await WaitPeer(core)).Id;
                    var until = DateTime.Now.AddMilliseconds(int.TryParse(arg, out var ms) ? ms : 4000);
                    while (DateTime.Now < until) { core.NotifyTyping(key, true); await Task.Delay(500); }
                    core.NotifyTyping(key, false);
                    break;
                }
                case "invite":
                {
                    var r = await WaitRoom(core);
                    var add = core.Peers.Where(p => p.IsOnline && r.Members.All(m => m.Id != p.Id)).ToList();
                    await core.InviteToRoom(r, add);
                    Log($"invited {add.Count} → members={r.Count}");
                    break;
                }
                case "mention":
                {
                    // 첫 구성원을 '@이름'으로 불러 보내기 (arg 가 all 이면 @모두)
                    var r = await WaitRoom(core);
                    var who = arg.StartsWith("all") ? Mention.AllName : core.MentionCandidates(r, "").First(x => x.Id != Mention.All).Name;
                    var text = "@" + who + " " + (arg.StartsWith("all") ? arg.Substring(3).TrimStart(':') : arg);
                    var m = await core.SendRoom(r, text, null, false);
                    Log($"mention sent '{text}' mentions={string.Join(",", m.Mentions ?? new List<string>())}");
                    break;
                }
                case "picker":
                {
                    var r = await WaitRoom(core);
                    var w = core.OpenRoom(r);
                    await Task.Delay(400);
                    Log("picker " + w?.TestMention(arg));
                    break;
                }
                case "newroom":
                {
                    // 이름을 고른 동료와 새 그룹 대화방
                    var names = arg.Split(',').Select(x => x.Trim()).ToList();
                    List<Peer> list = null;
                    for (int k = 0; k < 80; k++)
                    {
                        list = core.Peers.Where(p => p.IsOnline && names.Contains(p.DisplayName)).ToList();
                        if (list.Count >= names.Count) break;
                        await Task.Delay(500);
                    }
                    var r = core.CreateRoom(list);
                    core.OpenRoom(r);
                    Log($"newroom members={r.Count} ({string.Join(",", r.Members.Select(m => m.Name))})");
                    break;
                }
                case "watch":
                {
                    // arg ms 동안 새로 뜨는 알림 창을 기록
                    var seen = new HashSet<string>();
                    var until = DateTime.Now.AddMilliseconds(int.TryParse(arg, out var wm) ? wm : 20000);
                    while (DateTime.Now < until)
                    {
                        foreach (var s in core.PopupInfo) if (seen.Add(s)) Log("popup+ " + s);
                        await Task.Delay(300);
                    }
                    break;
                }
                case "popups":
                    foreach (var s in core.PopupInfo) Log("popup " + s);
                    break;
                case "leave":
                    await core.LeaveRoom(await WaitRoom(core));
                    break;
                case "perf":
                {
                    // 대화 창 여는 시간 (처음 · 닫았다가 다시)
                    var p = await WaitPeer(core);
                    for (int k = 0; k < 3; k++)
                    {
                        var sw = Stopwatch.StartNew();
                        var w = core.OpenChat(p);
                        var t1 = sw.ElapsedMilliseconds;
                        await Task.Delay(800);
                        Log($"perf open#{k + 1} {t1}ms");
                        w?.Close();
                        await Task.Delay(300);
                    }
                    break;
                }
                case "dump":
                {
                    foreach (var r in core.Settings.Rooms)
                        Log($"room {Short(r.Id)} left={r.Left} title={r.Title} members={string.Join(",", r.Members.Select(m => m.Name))}");
                    foreach (var m in core.History.Where(x => x.Room != null).Take(12))
                        Log($"  msg {(m.Outgoing ? "→" : "←")} {m.FromName}: {m.Text} sys={m.Sys} read={m.Read} meta={m.Meta} mentionsMe={m.MentionsMe} invitesMe={m.InvitesMe}");
                    break;
                }
                case "note":
                {
                    var p = await WaitPeer(core);
                    var m = await core.Send(new[] { p }, arg, null, false, false);
                    Log($"note sent to {p.DisplayName} via={p.Ip} failed={m.Failed} pending={m.PendingTo.Count}");
                    break;
                }
                case "noteall":
                {
                    // 온라인 · 오프라인 상관없이 아는 동료 모두에게 (오프라인이면 대기열)
                    var to = core.Peers.Where(x => x.Id != core.Settings.Id).ToList();
                    var m = await core.Send(to, arg, null, false, false);
                    Log($"noteall to {to.Count} failed={m.Failed} pending={m.PendingTo.Count}");
                    break;
                }
                case "file":
                {
                    var p = await WaitPeer(core);
                    var m = await core.Send(new[] { p }, "", new List<string> { arg }, false, false);
                    Log($"file sent failed={m.Failed}");
                    break;
                }
                case "getfile":
                {
                    // 받은 파일 중 가장 최근 것을 데이터 폴더에 받기
                    var m = core.History.FirstOrDefault(x => !x.Outgoing && x.Files != null && x.Files.Count > 0)
                            ?? throw new InvalidOperationException("받은 파일 없음");
                    var f = m.Files[0];
                    var dest = System.IO.Path.Combine(Store.Dir, "got_" + f.Name);
                    await core.DownloadFile(m, f, dest);
                    Log($"getfile {f.Name} from={m.PeerIp} size={(System.IO.File.Exists(dest) ? new System.IO.FileInfo(dest).Length : -1)}");
                    break;
                }
                case "relay":
                {
                    // relay:주소|키,주소|키  (빈 값이면 해제)
                    core.Settings.RelayServers = arg.Split(',').Where(x => x.Contains("|")).Select(x => x.Split('|'))
                        .Select(a => new RelayServer { Address = a[0], Key = Secret.Protect(a[1]) }).ToList();
                    core.ApplyRelays();
                    Store.SaveSettings(core.Settings);
                    break;
                }
                case "relaytest":
                {
                    foreach (var x in arg.Split(',').Where(x => x.Contains("|")).Select(x => x.Split('|')))
                    {
                        try { Log($"relaytest {x[0]} → {await RelayHub.Test(x[0], x[1], core.Settings.Id)}"); }
                        catch (Exception ex) { Log($"relaytest {x[0]} → 실패: {ex.Message}"); }
                    }
                    break;
                }
                case "relaystatus":
                {
                    foreach (var l in core.Net.Relay.Links) Log($"relay {l.Address} {l.State} {l.StatusText}");
                    foreach (var p in core.Peers) Log($"  peer {p.DisplayName} online={p.IsOnline} ip={p.Ip} via={p.ViaRelay} sub={p.SubText}");
                    break;
                }
                case "inbox":
                {
                    foreach (var m in core.History.Take(int.TryParse(arg, out var k) ? k : 8))
                        Log($"  hist {(m.Outgoing ? "→" : "←")} {m.FromName}: {m.Text} files={m.Files?.Count ?? 0} pending={m.PendingTo?.Count ?? 0} failed={m.Failed}");
                    break;
                }
                case "settings":
                {
                    var sw = new SettingsWindow(core);
                    sw.Show();
                    if (arg == "relay") sw.ScrollToRelay();
                    if (arg == "about") sw.ScrollToAbout();
                    break;
                }
#if MAC
                case "compose":
                    core.Compose((await WaitPeer(core)) is Peer cp ? new[] { cp } : null);
                    break;
                case "notice":
                    core.ShowNotice("안내 테스트", "**굵게** 와 링크 https://example.com 가 있는 안내입니다.", "확인", null);
                    break;
                case "update":
                    new UpdateWindow(core, AppInfo.VersionText, "- 첫째 변경\n- 둘째 변경").Show();
                    break;
#endif
#if !MAC
                case "chats":
                {
                    // 메인 창의 대화함 탭
                    var mw = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
                    if (mw != null) { mw.Show(); mw.TabChats.IsChecked = true; }
                    break;
                }
#endif
                case "updcheck":
                {
                    // 업데이트 확인 (arg=manual 이면 직접 확인). 외부 통신이 막혀도 멈추지 않는지 · 안내 상태 확인
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var msg = await core.CheckForUpdates(manual: arg == "manual");
                    Log($"updcheck {sw.ElapsedMilliseconds}ms -> {msg ?? "(조용히)"} | {core.UpdateStatusLine} | blocked={core.UpdateBlocked}");
                    break;
                }
#if !MAC
                case "moremenu":
                    Application.Current.Windows.OfType<MainWindow>().FirstOrDefault()?.OpenMoreMenu();
                    break;
#endif
                case "manualupdate":
                    core.ShowManualUpdate();
                    break;
#if !MAC
                case "stagefile":
                    try { var sr = Updater.StageFile(arg); Log($"stagefile ok {sr.VersionText}"); }
                    catch (Exception ex) { Log("stagefile 거절: " + ex.Message); }
                    break;
                case "applyupdate":
                    Log("applyupdate");
                    core.ApplyUpdateAndRestart();
                    break;
#endif
                case "wait":
                    await Task.Delay(int.TryParse(arg, out var w2) ? w2 : 2000);
                    break;
            }
            Log("ok " + step);
        }
    }
}
