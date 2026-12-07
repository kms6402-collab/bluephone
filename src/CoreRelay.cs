using System;
using System.Collections.Generic;
using System.Linq;

namespace BluePhone
{
    using Packet = Dictionary<string, object>;

    /// <summary>
    /// 중계 서버(외부 동료) 연결 — Windows · macOS 판 공통.
    /// 외부 동료는 주소가 "relay:ID" 이고, 중계 서버가 모두 끊기면 바로 오프라인이 되어 다른 길로는 보내지 않음.
    /// </summary>
    public sealed partial class Core
    {
        /// <summary>중계 서버 연결 상태가 바뀜 (설정 화면이 구독)</summary>
        public event Action RelayChanged;
        bool _relayWasOnline;

        /// <summary>설정의 중계 서버 목록을 적용 (바뀐 서버만 다시 연결)</summary>
        public void ApplyRelays()
        {
            var hub = Net.Relay;
            hub.MyId = Settings.Id;
            hub.HelloFactory = MakeHello;
            hub.KeyOf = Secret.Unprotect;
            hub.Configure(Settings.RelayServers);
            OnRelayChanged();
        }

        /// <summary>어느 중계 서버로도 닿지 않게 된 외부 동료 → 오프라인 (보낼 메시지는 대기열에 보관)</summary>
        void OnRelayGone(string id)
        {
            var p = Peers.FirstOrDefault(x => x.Id == id);
            if (p != null && p.ViaRelay && p.IsOnline) p.Status_ = Status.Offline;
        }

        void OnRelayChanged()
        {
            var hub = Net.Relay;
            bool any = hub.AnyOnline;
            if (_relayWasOnline && !any && hub.Links.Count > 0)
                Notify("중계 서버 연결이 끊겼습니다", "외부 동료와는 중계 서버가 복구될 때까지 통신할 수 없습니다. 보낸 메시지는 보관했다가 복구되면 전달합니다.");
            _relayWasOnline = any;
            if (!any)
                foreach (var p in Peers.Where(x => x.ViaRelay && x.IsOnline).ToList()) p.Status_ = Status.Offline;
            RelayChanged?.Invoke();
            CheckRelayReachable();
        }

        /// <summary>
        /// 한동안 소식이 없는 동료 정리. 중계로 연결된 동료는 중계 서버가 알려 주는 접속 상태를 따르고,
        /// 직접 연결이 끊긴 동료가 중계 서버에 있으면 (사무실 → 재택 등) 중계 연결로 바꿈
        /// </summary>
        void Expire(Peer p)
        {
            if (p.ViaRelay)
            {
                if (Net.Relay.Reachable(p.Id)) return;
            }
            else if (Net.Relay.HelloOf(p.Id) is Packet h)
            {
                p.LastSeenTs = 0;   // 직접 연결 기록이 오래됐으므로 중계 정보로 바꿈
                OnHello(h, RelayHub.Addr(p.Id));
                if (p.ViaRelay) return;
            }
            p.Status_ = Status.Offline;
        }

        /// <summary>중계로 온 접속 알림인데 같은 사내망에서 직접 연결 중인 동료면 직접 연결을 계속 씀</summary>
        bool KeepDirect(Peer p, string addr) =>
            RelayHub.IsRelay(addr) && p.IsOnline && !string.IsNullOrEmpty(p.Ip) && !RelayHub.IsRelay(p.Ip)
            && DateTimeOffset.Now.ToUnixTimeMilliseconds() - p.LastSeenTs < 60_000;

        /// <summary>파일을 받을 주소: 보낸 사람의 지금 주소 (중계 ↔ 직접 연결이 바뀌었을 수 있음)</summary>
        (string ip, int port) SourceOf(ChatMessage m)
        {
            var p = Peers.FirstOrDefault(x => x.Id == m.PeerId);
            return p != null && p.IsOnline && !string.IsNullOrEmpty(p.Ip) ? (p.Ip, p.Port) : (m.PeerIp, m.PeerPort);
        }
    }
}
