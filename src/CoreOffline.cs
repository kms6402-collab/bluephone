using System;
using System.Globalization;
using System.Linq;

namespace BluePhone
{
    /// <summary>
    /// 외부 통신이 막힌 곳 (회사 방화벽 · 망 분리) 대응 — Windows · macOS 판 공통.
    /// 원칙: 파란전화기 실행과 사내 통신은 인터넷이 없어도 항상 된다. 인터넷이 필요한 기능(자동 업데이트 · 중계 서버)은
    /// 실패해도 조용히 넘어가되, 오래 막혀 있으면 한 번만 알려 주고 수동으로 할 방법을 안내한다.
    /// </summary>
    public sealed partial class Core
    {
        /// <summary>이 기간 넘게 업데이트 서버에 연결하지 못하면 안내 (시험용: 환경 변수 BLUEPHONE_UPDATE_OFFLINE_DAYS)</summary>
        static double OfflineDays =>
            double.TryParse(Environment.GetEnvironmentVariable("BLUEPHONE_UPDATE_OFFLINE_DAYS"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 7;

        /// <summary>중계 서버에 이 시간 넘게 한 번도 연결되지 않으면 안내 (시험용: 환경 변수 BLUEPHONE_RELAY_NOTICE_SEC)</summary>
        static double RelayNoticeSeconds =>
            double.TryParse(Environment.GetEnvironmentVariable("BLUEPHONE_RELAY_NOTICE_SEC"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 120;

        public static string ReleasesUrl => AppInfo.RepoUrl + "/releases/latest";

#if MAC
        const string AssetFile = "BluePhone-mac.pkg";
#else
        const string AssetFile = "BluePhone.exe";
#endif

        /// <summary>업데이트 확인 상태가 바뀜 (설정 화면 · 메뉴가 구독)</summary>
        public event Action UpdateStatusChanged;

        static string Stamp(DateTime t) => t.ToString("o", CultureInfo.InvariantCulture);
        static DateTime? ParseStamp(string s) =>
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : (DateTime?)null;
        static string Short(DateTime t) => t.ToString("M월 d일 HH:mm", CultureInfo.GetCultureInfo("ko-KR"));

        /// <summary>업데이트 서버에 오래(기본 7일) 연결하지 못함 → 자동 업데이트가 사실상 안 되는 상태</summary>
        public bool UpdateBlocked =>
            ParseStamp(Settings.UpdateFailSince) is DateTime since && (DateTime.Now - since).TotalDays >= OfflineDays;

        /// <summary>설정 › 정보에 보여 줄 한 줄</summary>
        public string UpdateStatusLine
        {
            get
            {
                var fail = ParseStamp(Settings.UpdateFailSince);
                var ok = ParseStamp(Settings.UpdateOkAt);
                if (fail is DateTime f)
                    return $"업데이트 서버에 연결할 수 없음 ({Short(f)}부터)" + (ok is DateTime o ? $" · 마지막 확인 {Short(o)}" : "");
                return ok is DateTime k ? $"마지막 확인 {Short(k)}" : "";
            }
        }

        /// <summary>수동 설치 안내 (안내 창 · 설정 화면 공통)</summary>
        public static string ManualUpdateText =>
            "업데이트 서버(github.com)에 연결할 수 없어 **자동 업데이트가 되지 않습니다.** 회사에서 외부 통신을 막은 경우일 수 있습니다.\n\n" +
            "파란전화기는 인터넷 없이도 그대로 쓸 수 있습니다. 새 버전은 이렇게 직접 설치하세요.\n\n" +
            $"1. 인터넷이 되는 PC에서 {ReleasesUrl} 를 열어 **{AssetFile}** 을 받습니다.\n" +
            "2. USB · 사내 공유 폴더 등으로 이 PC에 옮깁니다.\n" +
#if MAC
            "3. 설정 › 정보 › **파일로 업데이트** 에서 받은 설치 파일을 고르거나, 설치 파일을 바로 열어 설치합니다.\n\n" +
#else
            "3. 설정 › 정보 › **파일로 업데이트** 에서 받은 파일을 고르면 바꾸고 다시 시작합니다.\n\n" +
#endif
            "설정 · 대화 기록 · 바꿔 둔 파일 이름은 그대로 유지됩니다.";

        public void OpenReleasesPage()
        {
#if MAC
            Native.Open(ReleasesUrl);
#else
            try { System.Diagnostics.Process.Start(ReleasesUrl); } catch { }
#endif
        }

        /// <summary>수동 설치 안내 창</summary>
        public void ShowManualUpdate() => ShowNotice("새 버전 직접 설치", ManualUpdateText, "받는 곳 열기", OpenReleasePageAction);

        void OpenReleasePageAction() => OpenReleasesPage();

        /// <summary>업데이트 확인 결과 기록. 실패가 오래 이어지면 한 번만 안내</summary>
        void UpdateCheckDone(bool ok, string error)
        {
            if (ok)
            {
                Settings.UpdateOkAt = Stamp(DateTime.Now);
                Settings.UpdateFailSince = "";
                Settings.UpdateError = "";
                Settings.UpdateOfflineNoticed = false;
            }
            else
            {
                if (ParseStamp(Settings.UpdateFailSince) == null) Settings.UpdateFailSince = Stamp(DateTime.Now);
                Settings.UpdateError = error ?? "";
            }
            bool notice = !ok && Settings.AutoUpdate && UpdateBlocked && !Settings.UpdateOfflineNoticed;
            if (notice) Settings.UpdateOfflineNoticed = true;
            try { Store.SaveSettings(Settings); } catch { }
            UpdateStatusChanged?.Invoke();
            _main?.ShowUpdateBadge(AvailableUpdate, Updater.Ready != null);   // ⋯ 메뉴의 점 표시 갱신
            if (notice) ShowNotice("자동 업데이트 안 됨", ManualUpdateText, "받는 곳 열기", OpenReleasePageAction);
        }

        // ───────────── 중계 서버에 연결되지 않을 때 ─────────────

        DateTime? _relayDownSince;
        bool _relayEverOnline, _relayNoticed;

        /// <summary>
        /// 중계 서버를 등록했는데 실행 후 한 번도 연결되지 않은 채 2분이 지나면 (하루 한 번) 안내.
        /// 사내 통신은 그대로 되므로 막지 않고 알려만 준다.
        /// </summary>
        void CheckRelayReachable()
        {
            var hub = Net.Relay;
            if (hub.Links.Count == 0) { _relayDownSince = null; return; }
            if (hub.AnyOnline) { _relayEverOnline = true; _relayDownSince = null; return; }
            if (_relayEverOnline || _relayNoticed) return;   // 연결됐다가 끊긴 경우는 "연결이 끊겼습니다" 알림으로 안내
            _relayDownSince ??= DateTime.Now;
            if ((DateTime.Now - _relayDownSince.Value).TotalSeconds < RelayNoticeSeconds) return;
            if (hub.Links.Any(l => l.State == RelayState.Connecting && l.LastCheck == default)) return;   // 아직 첫 시도 중
            _relayNoticed = true;
            var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (Settings.RelayNoticeDate == today) return;
            Settings.RelayNoticeDate = today;
            try { Store.SaveSettings(Settings); } catch { }
            var addrs = string.Join(", ", hub.Links.Select(l => l.Address));
            ShowNotice("중계 서버 연결 안 됨",
                $"등록한 중계 서버({addrs})에 연결되지 않아 **외부 동료와는 통신할 수 없습니다.**\n\n" +
                "사내 동료와의 쪽지 · 대화 · 파일은 그대로 쓸 수 있습니다.\n\n" +
                "회사에서 외부 통신을 막은 경우일 수 있습니다. 전산 담당자에게 위 주소 · 포트(TCP)로 나가는 연결이 허용되는지 확인해 주세요. 상태는 설정 › 중계 서버에서 볼 수 있습니다.");
        }
    }
}
