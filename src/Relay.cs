using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BluePhone
{
    using Packet = Dictionary<string, object>;

    /// <summary>설정에 저장하는 중계 서버 한 개 (최대 3개 — 모두 동시에 연결해 이중화)</summary>
    public sealed class RelayServer
    {
        /// <summary>주소:포트 (예: relay.example.com:9650)</summary>
        public string Address { get; set; } = "";
        /// <summary>접속 키 (Secret 으로 암호화해 저장)</summary>
        public string Key { get; set; } = "";
        public bool Enabled { get; set; } = true;
    }

    public enum RelayState { Connecting, Online, Failed }

    /// <summary>
    /// 중계 서버들과의 연결 묶음. 등록한 서버(최대 3개)에 모두 연결해 두고,
    /// 외부 동료에게 보낼 때는 그 동료가 접속해 있는 서버 중 응답이 빠른 곳을 씀.
    /// 서버가 모두 끊기면 외부 동료는 바로 '오프라인' — 다른 길로 보내지 않고 대기열에 보관했다가 복구되면 전달.
    /// 외부 동료의 주소는 "relay:동료ID" 로 표시해 기존 쪽지 · 대화 · 파일 코드가 그대로 이 길을 씀.
    /// </summary>
    public sealed class RelayHub : IDisposable
    {
        public const string Prefix = "relay:";
        public const int MaxServers = 3;
        public static bool IsRelay(string addr) => addr != null && addr.StartsWith(Prefix, StringComparison.Ordinal);
        public static string Addr(string id) => Prefix + id;
        public static string IdOf(string addr) => IsRelay(addr) ? addr.Substring(Prefix.Length) : null;

        readonly object _lock = new object();
        List<RelayLink> _links = new List<RelayLink>();
        bool _disposed;

        public string MyId { get; set; }
        public Func<Packet> HelloFactory { get; set; }
        /// <summary>암호를 푼 접속 키 (설정에는 암호화된 값이 있음)</summary>
        public Func<string, string> KeyOf { get; set; } = k => k;

        /// <summary>중계로 동료 접속 정보를 받음 (hello, "relay:ID")</summary>
        public event Action<Packet, string> HelloReceived;
        /// <summary>어느 중계 서버로도 닿지 않게 된 동료</summary>
        public event Action<string> PeerGone;
        /// <summary>중계 서버 연결 상태가 바뀜 (설정 화면 · 알림용)</summary>
        public event Action Changed;
        /// <summary>상대가 중계로 연 흐름 (흐름, "relay:ID")</summary>
        public Func<Stream, string, Task> Incoming { get; set; }

        public IReadOnlyList<RelayLink> Links { get { lock (_lock) return _links.ToList(); } }
        public bool AnyOnline => Links.Any(l => l.State == RelayState.Online);

        /// <summary>설정 적용: 바뀐 서버만 다시 연결</summary>
        public void Configure(IEnumerable<RelayServer> servers)
        {
            if (_disposed) return;
            var want = (servers ?? Enumerable.Empty<RelayServer>())
                .Where(r => r != null && r.Enabled && !string.IsNullOrWhiteSpace(r.Address))
                .Take(MaxServers).ToList();
            List<RelayLink> stop;
            lock (_lock)
            {
                var keep = new List<RelayLink>();
                foreach (var w in want)
                {
                    var addr = w.Address.Trim(); var key = KeyOf(w.Key) ?? "";
                    var old = _links.FirstOrDefault(l => l.Address == addr && l.Key == key && !keep.Contains(l));
                    keep.Add(old ?? new RelayLink(this, addr, key));
                }
                stop = _links.Where(l => !keep.Contains(l)).ToList();
                _links = keep;
            }
            foreach (var l in stop) l.Stop();
            foreach (var l in Links) l.Start();
            RaiseChanged();
        }

        /// <summary>중계 서버가 알려 준 그 동료의 접속 정보 (없으면 null)</summary>
        public Packet HelloOf(string id)
        {
            if (id == null) return null;
            foreach (var l in Links)
                if (l.State == RelayState.Online && l.Present.TryGetValue(id, out var h)) return h;
            return null;
        }

        public bool Reachable(string id) => id != null && Links.Any(l => l.State == RelayState.Online && l.Present.ContainsKey(id));

        /// <summary>외부 동료에게 가는 흐름 열기. 닿는 서버가 없으면 바로 실패 (다른 길로 보내지 않음)</summary>
        public Stream Open(string id, byte kind)
        {
            var reach = Links.Where(l => l.State == RelayState.Online && l.Present.ContainsKey(id)).ToList();
            if (reach.Count == 0) throw new IOException("중계 서버로 상대에게 연결할 수 없습니다.");
            var link = reach.Where(l => l.Allows(kind)).OrderBy(l => l.RttMs < 0 ? int.MaxValue : l.RttMs).FirstOrDefault();
            if (link == null) throw new RelayBlockedException(kind);
            return link.OpenStream(id, kind);
        }

        /// <summary>그 외부 동료에게 이 용도로 보낼 수 있는지 (중계 서버 설정). 직접 연결 동료는 해당 없음</summary>
        public bool Allows(string id, byte kind) =>
            Links.Any(l => l.State == RelayState.Online && l.Present.ContainsKey(id) && l.Allows(kind));

        /// <summary>내 접속 정보(이름 · 상태 등)를 모든 중계 서버에 알림</summary>
        public void Announce(Packet hello)
        {
            foreach (var l in Links) l.Announce(hello);
        }

        public void Bye()
        {
            foreach (var l in Links) l.SayBye();
        }

        internal void OnHello(Packet h, string id) => HelloReceived?.Invoke(h, Addr(id));
        internal void OnGone(string id) { if (!Reachable(id)) PeerGone?.Invoke(id); }
        internal void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

        public void Dispose()
        {
            _disposed = true;
            List<RelayLink> all;
            lock (_lock) { all = _links; _links = new List<RelayLink>(); }
            foreach (var l in all) { l.SayBye(); l.Stop(); }
        }

        /// <summary>
        /// '연결 확인' 버튼: 실제로 접속 · 키 확인 · 응답 시간을 재고 끊음 (다른 동료에게 접속 알림은 가지 않음)
        /// </summary>
        public static async Task<string> Test(string address, string key, string myId)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            RelayLink.Conn c;
            try { c = await RelayLink.Connect(address, key, myId, probe: true).ConfigureAwait(false); }
            catch (RelayAuthException) { throw; }
            catch (Exception ex) { throw new IOException(RelayLink.Describe(ex), ex); }
            using (c)
            {
                var ms = sw.ElapsedMilliseconds;
                return $"정상 · 응답 {ms}ms · 접속 {c.Clients}명 · 서버 v{c.ServerVersion}";
            }
        }
    }

    /// <summary>중계 서버 하나와의 연결 (끊기면 다시 연결)</summary>
    public sealed class RelayLink
    {
        readonly RelayHub _hub;
        public string Address { get; }
        internal string Key { get; }
        public RelayState State { get; private set; } = RelayState.Connecting;
        /// <summary>마지막 문제 (정상이면 null)</summary>
        public string Error { get; private set; }
        public int RttMs { get; private set; } = -1;
        /// <summary>서버에 접속해 있는 파란전화기 수</summary>
        public int Clients { get; private set; }
        public DateTime? OnlineSince { get; private set; }
        /// <summary>중계 서버가 허용한 기능</summary>
        public bool AllowNote { get; private set; } = true;
        public bool AllowChat { get; private set; } = true;
        public bool AllowFile { get; private set; } = true;

        public bool Allows(byte kind) =>
            kind == RelayProto.KindNote ? AllowNote : kind == RelayProto.KindChat ? AllowChat : kind == RelayProto.KindFile ? AllowFile : true;

        void SetPolicy(Packet p)
        {
            if (p == null || !p.ContainsKey("allowFile")) return;
            AllowNote = NetService.Bool(p, "allowNote");
            AllowChat = NetService.Bool(p, "allowChat");
            AllowFile = NetService.Bool(p, "allowFile");
        }

        string Blocked
        {
            get
            {
                var off = new List<string>();
                if (!AllowNote) off.Add("쪽지"); if (!AllowChat) off.Add("대화"); if (!AllowFile) off.Add("파일");
                return off.Count == 0 ? "" : " · 꺼짐: " + string.Join(" · ", off);
            }
        }
        public DateTime LastCheck { get; private set; }

        internal readonly ConcurrentDictionary<string, Packet> Present = new ConcurrentDictionary<string, Packet>();
        readonly ConcurrentDictionary<string, RelayStream> _mine = new ConcurrentDictionary<string, RelayStream>();    // 내가 연 흐름
        readonly ConcurrentDictionary<string, RelayStream> _theirs = new ConcurrentDictionary<string, RelayStream>();  // 상대가 연 흐름
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        Conn _conn;
        int _started;
        string _lastHello;

        internal RelayLink(RelayHub hub, string address, string key) { _hub = hub; Address = address; Key = key; }

        public string StatusText =>
            State == RelayState.Online ? $"연결됨 · {RttMs}ms · 접속 {Clients}명{Blocked}"
            : State == RelayState.Connecting ? (Error == null ? "연결 중…" : "다시 연결 중… (" + Error + ")")
            : "연결 안 됨 — " + (Error ?? "알 수 없는 문제");

        internal void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            Task.Run(Loop);
        }

        internal void Stop()
        {
            _cts.Cancel();
            _conn?.Dispose();
        }

        void Set(RelayState st, string err)
        {
            State = st; Error = err; LastCheck = DateTime.Now;
            if (st == RelayState.Online) OnlineSince = DateTime.Now; else if (st == RelayState.Failed) OnlineSince = null;
            _hub.RaiseChanged();
        }

        async Task Loop()
        {
            int delay = 2000;
            while (!_cts.IsCancellationRequested)
            {
                bool authFail = false;
                try
                {
                    if (State != RelayState.Connecting) Set(RelayState.Connecting, Error);
                    var c = await Connect(Address, Key, _hub.MyId, probe: false).ConfigureAwait(false);
                    if (_cts.IsCancellationRequested) { c.Dispose(); break; }
                    _conn = c;
                    Clients = c.Clients; RttMs = c.RttMs;
                    SetPolicy(c.Policy);
                    Set(RelayState.Online, null);
                    delay = 2000;
                    _lastHello = null;
                    var hello = _hub.HelloFactory?.Invoke();
                    if (hello != null) { _lastHello = Store.Json.Serialize(hello); await Send(c, new Packet { ["t"] = "announce", ["hello"] = hello }).ConfigureAwait(false); }
                    _ = Task.Run(() => PingLoop(c));
                    await ReadLoop(c).ConfigureAwait(false);
                    if (!_cts.IsCancellationRequested) Set(RelayState.Failed, "중계 서버와 연결이 끊겼습니다.");
                }
                catch (RelayAuthException ex) { authFail = true; if (!_cts.IsCancellationRequested) Set(RelayState.Failed, ex.Message); }
                catch (Exception ex) { if (!_cts.IsCancellationRequested) Set(RelayState.Failed, Describe(ex)); }
                Drop();
                if (_cts.IsCancellationRequested) break;
                try { await Task.Delay(authFail ? 60000 : delay, _cts.Token).ConfigureAwait(false); } catch { break; }
                delay = Math.Min(delay * 2, 30000);
            }
            Drop();
        }

        internal static string Describe(Exception ex)
        {
            if (ex is AggregateException ae && ae.InnerException != null) ex = ae.InnerException;
            if (ex is SocketException se)
                return se.SocketErrorCode == SocketError.HostNotFound ? "주소를 찾을 수 없습니다."
                     : se.SocketErrorCode == SocketError.ConnectionRefused ? "서버가 연결을 거부했습니다 (중계 서버가 꺼져 있거나 포트가 다름)."
                     : "연결할 수 없습니다 (" + se.SocketErrorCode + ") — 회사 방화벽이 외부 연결을 막고 있을 수 있습니다.";
            if (ex is TimeoutException) return ex.Message;
            if (ex is ArgumentException) return ex.Message;
            return ex.Message;
        }

        /// <summary>연결이 끊기면: 이 서버로만 닿던 동료는 오프라인, 진행 중인 흐름은 실패</summary>
        void Drop()
        {
            var c = _conn; _conn = null;
            c?.Dispose();
            RttMs = -1;
            var gone = Present.Keys.ToList();
            Present.Clear();
            foreach (var id in gone) _hub.OnGone(id);
            var err = new IOException("중계 서버와 연결이 끊겼습니다.");
            foreach (var s in _mine.Values.Concat(_theirs.Values).ToList()) s.Fail(err);
            _mine.Clear(); _theirs.Clear();
        }

        async Task PingLoop(Conn c)
        {
            while (!c.Closed && !_cts.IsCancellationRequested)
            {
                try { await Task.Delay(15000, _cts.Token).ConfigureAwait(false); } catch { return; }
                if (c.Closed) return;
                // 40초 넘게 응답이 없으면 끊긴 것으로 보고 다시 연결 (헬스 체크)
                if ((DateTime.UtcNow - c.LastHeard).TotalSeconds > 40) { c.Dispose(); return; }
                try { await Send(c, new Packet { ["t"] = "ping", ["ts"] = DateTimeOffset.Now.ToUnixTimeMilliseconds() }).ConfigureAwait(false); }
                catch { c.Dispose(); return; }
            }
        }

        async Task ReadLoop(Conn c)
        {
            while (!_cts.IsCancellationRequested)
            {
                var b = await c.Ch.RecvBytes().ConfigureAwait(false);
                if (b == null) return;
                c.LastHeard = DateTime.UtcNow;
                if (b.Length > 0 && b[0] == RelayProto.DataKind) { OnData(b); continue; }
                Packet p;
                try { p = Store.Json.Deserialize<Packet>(Encoding.UTF8.GetString(b)); } catch { continue; }
                OnControl(p);
            }
        }

        void OnControl(Packet p)
        {
            switch (NetService.Str(p, "t"))
            {
                case "peers":
                    foreach (var h in NetService.ObjList(p, "list")) AddPeer(h);
                    break;
                case "peer":
                    if (p.TryGetValue("hello", out var v) && v is Packet h1) AddPeer(h1);
                    break;
                case "gone":
                {
                    var id = NetService.Str(p, "id");
                    if (id != null && Present.TryRemove(id, out _))
                    {
                        foreach (var s in _mine.Values.Where(x => x.Peer == id).ToList()) s.Fail(new IOException("상대가 중계 서버에서 나갔습니다."));
                        _hub.OnGone(id);
                    }
                    break;
                }
                case "policy":
                    SetPolicy(p);
                    _hub.RaiseChanged();
                    break;
                case "pong":
                {
                    SetPolicy(p);
                    var ts = NetService.Long(p, "ts");
                    if (ts > 0) RttMs = (int)Math.Max(0, DateTimeOffset.Now.ToUnixTimeMilliseconds() - ts);
                    Clients = NetService.Int(p, "clients", Clients);
                    LastCheck = DateTime.Now;
                    _hub.RaiseChanged();
                    break;
                }
            }
        }

        void AddPeer(Packet h)
        {
            var id = NetService.Str(h, "id");
            if (string.IsNullOrEmpty(id) || id == _hub.MyId) return;
            Present[id] = h;
            _hub.OnHello(h, id);
        }

        void OnData(byte[] f)
        {
            if (!RelayProto.ParseData(f, out var peer, out var sid, out var op, out var off)) return;
            bool fromOpener = (op & RelayProto.FromOpener) != 0;
            op &= 0x7F;
            var key = peer + "/" + sid;
            if (fromOpener)
            {
                // 상대가 연 흐름 → 처음 보는 흐름이면 받는 쪽 처리 시작
                if (!_theirs.TryGetValue(key, out var s))
                {
                    if (op != RelayProto.OpData) return;
                    s = new RelayStream(this, peer, sid, opener: false) { ReadTimeoutMs = 20000 };
                    _theirs[key] = s;
                    var handler = _hub.Incoming;
                    var addr = RelayHub.Addr(peer);
                    _ = Task.Run(async () =>
                    {
                        try { if (handler != null) await handler(s, addr).ConfigureAwait(false); }
                        catch { }
                        finally { s.Dispose(); }
                    });
                }
                s.Deliver(op, f, off);
            }
            else if (_mine.TryGetValue(key, out var s)) s.Deliver(op, f, off);
        }

        internal RelayStream OpenStream(string peer, byte kind)
        {
            var sid = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0) & long.MaxValue;
            var s = new RelayStream(this, peer, sid, opener: true) { Kind = kind };
            _mine[peer + "/" + sid] = s;
            return s;
        }

        internal void Forget(RelayStream s)
        {
            var key = s.Peer + "/" + s.Sid;
            if (s.Opener) _mine.TryRemove(key, out _); else _theirs.TryRemove(key, out _);
        }

        internal Task SendData(RelayStream s, byte op, byte[] buf, int off, int count)
        {
            var c = _conn;
            if (c == null || c.Closed || State != RelayState.Online) throw new IOException("중계 서버와 연결이 끊겼습니다.");
            if (s.Opener) op |= RelayProto.FromOpener;
            return c.SendBytes(RelayProto.DataFrame(s.Peer, s.Sid, op, buf, off, count));
        }

        /// <summary>접속 정보가 바뀌었을 때만 보냄 (중계 서버가 모두에게 전하므로 같은 내용을 반복하지 않음 — 접속 여부는 연결 자체로 앎)</summary>
        internal void Announce(Packet hello)
        {
            var c = _conn;
            if (c == null || State != RelayState.Online || hello == null) return;
            var copy = new Packet(hello); copy.Remove("t"); copy.Remove("reply");
            var json = Store.Json.Serialize(copy);
            if (json == _lastHello) return;
            _lastHello = json;
            hello = copy;
            _ = Task.Run(async () => { try { await Send(c, new Packet { ["t"] = "announce", ["hello"] = hello }).ConfigureAwait(false); } catch { } });
        }

        internal void SayBye()
        {
            var c = _conn;
            if (c == null || State != RelayState.Online) return;
            try { Send(c, new Packet { ["t"] = "bye" }).Wait(1500); } catch { }
        }

        static Task Send(Conn c, Packet p) => c.SendBytes(Encoding.UTF8.GetBytes(Store.Json.Serialize(p)));

        // ───────────── 접속 · 키 확인 ─────────────

        internal sealed class Conn : IDisposable
        {
            public TcpClient Tcp; public Channel Ch;
            public int Clients, RttMs; public string ServerVersion; public Packet Policy;
            public DateTime LastHeard = DateTime.UtcNow;
            public volatile bool Closed;
            readonly SemaphoreSlim _send = new SemaphoreSlim(1, 1);

            public async Task SendBytes(byte[] b)
            {
                await _send.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (Closed) throw new IOException("중계 서버와 연결이 끊겼습니다.");
                    await Ch.SendBytes(b).ConfigureAwait(false);
                }
                catch { Dispose(); throw; }
                finally { _send.Release(); }
            }

            public void Dispose()
            {
                Closed = true;
                try { Tcp?.Close(); } catch { }
            }
        }

        static async Task<T> Within<T>(Task<T> t, int ms, string what)
        {
            if (await Task.WhenAny(t, Task.Delay(ms)).ConfigureAwait(false) != t) throw new TimeoutException(what);
            return await t.ConfigureAwait(false);
        }

        internal static async Task<Conn> Connect(string address, string key, string myId, bool probe)
        {
            if (!NetService.TrySplit(address, out var host, out var port, RelayProto.DefaultPort))
                throw new ArgumentException("주소 형식이 올바르지 않습니다 (예: relay.example.com:9650).");
            if (string.IsNullOrEmpty(key)) throw new RelayAuthException("접속 키를 입력해 주세요.");
            var c = new Conn { Tcp = new TcpClient() };
            try
            {
                c.Tcp.NoDelay = true;
                var connect = c.Tcp.ConnectAsync(host, port);
                if (await Task.WhenAny(connect, Task.Delay(8000)).ConfigureAwait(false) != connect) throw new TimeoutException("응답이 없습니다 — 주소 · 포트가 맞는지, 회사 방화벽이 외부 연결을 막고 있지 않은지 확인해 주세요.");
                await connect.ConfigureAwait(false);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var ch = await Within(Channel.ConnectSecure(c.Tcp.GetStream()), 8000, "중계 서버가 응답하지 않습니다.").ConfigureAwait(false);
                if (ch == null || ch.SessionId == null) throw new IOException("파란전화기 중계 서버가 아닙니다.");
                c.Ch = ch;
                await ch.SendJson(new Packet { ["app"] = NetService.AppTag, ["t"] = "hi", ["v"] = RelayProto.Version, ["ver"] = AppInfo.VersionText }).ConfigureAwait(false);
                var chal = await Within(ch.RecvJson(), 8000, "중계 서버가 응답하지 않습니다.").ConfigureAwait(false);
                var nonce = NetService.Str(chal, "nonce");
                if (NetService.Str(chal, "t") != "challenge" || string.IsNullOrEmpty(nonce)) throw new IOException("파란전화기 중계 서버가 아닙니다.");
                var cnonce = RelayProto.Nonce();
                await ch.SendJson(new Packet
                {
                    ["t"] = "auth", ["id"] = myId, ["cnonce"] = cnonce, ["probe"] = probe,
                    ["proof"] = RelayProto.Proof(key, "client", nonce, cnonce, myId, ch.SessionId),
                }).ConfigureAwait(false);
                var r = await Within(ch.RecvJson(), 8000, "중계 서버가 응답하지 않습니다.").ConfigureAwait(false);
                var t = NetService.Str(r, "t");
                if (t == "denied") throw new RelayAuthException(NetService.Str(r, "reason") == "full" ? "중계 서버의 접속 인원이 가득 찼습니다." : "접속 키가 맞지 않습니다.");
                if (t != "ok") throw new IOException("중계 서버 응답이 올바르지 않습니다.");
                // 서버도 같은 키를 아는지 확인 (가짜 서버 · 중간 가로채기 방지)
                if (!RelayProto.Same(NetService.Str(r, "proof"), RelayProto.Proof(key, "relay", nonce, cnonce, myId, ch.SessionId)))
                    throw new RelayAuthException("중계 서버 확인에 실패했습니다 (접속 키가 다르거나 중간에서 가로챈 연결).");
                c.RttMs = (int)sw.ElapsedMilliseconds / 3;
                c.Clients = NetService.Int(r, "clients");
                c.ServerVersion = NetService.Str(r, "ver") ?? "?";
                c.Policy = r;
                return c;
            }
            catch { c.Dispose(); throw; }
        }
    }

    public sealed class RelayAuthException : Exception { public RelayAuthException(string m) : base(m) { } }

    /// <summary>중계 서버에서 그 기능(쪽지 · 대화 · 파일 전송)을 꺼 두어 보낼 수 없음 — 대기열에 넣지 않고 바로 실패 처리</summary>
    public sealed class RelayBlockedException : IOException
    {
        public byte Kind { get; }
        public RelayBlockedException(byte kind) : base(Text(kind)) { Kind = kind; }
        public static string Text(byte kind) =>
            kind == RelayProto.KindOther ? "중계 서버에서 파일 전송을 꺼 두어 큰 내용은 보낼 수 없습니다."
            : $"중계 서버에서 {RelayProto.KindName(kind)} 기능을 꺼 두었습니다.";
    }

    /// <summary>
    /// 중계 서버를 거치는 가상의 연결 하나. 기존 TCP 연결처럼 Channel(종단 간 암호)을 그 위에 올려 씀.
    /// 쓰기는 모아 두었다가 Flush 때 한 프레임으로 보냄 (Channel 은 프레임마다 Flush)
    /// </summary>
    public sealed class RelayStream : Stream
    {
        readonly RelayLink _link;
        public string Peer { get; }
        public long Sid { get; }
        public bool Opener { get; }
        /// <summary>흐름 용도 (연 쪽이 처음에 중계 서버에 알림)</summary>
        public byte Kind { get; set; } = RelayProto.KindOther;
        public int ReadTimeoutMs { get; set; } = 60000;
        int _announced;

        readonly ConcurrentQueue<byte[]> _q = new ConcurrentQueue<byte[]>();
        readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        readonly MemoryStream _pending = new MemoryStream();
        byte[] _cur; int _pos;
        volatile bool _eof;
        Exception _fail;
        int _disposed;

        internal RelayStream(RelayLink link, string peer, long sid, bool opener) { _link = link; Peer = peer; Sid = sid; Opener = opener; }

        internal void Deliver(byte op, byte[] f, int off)
        {
            if (op == RelayProto.OpData)
            {
                var b = new byte[f.Length - off];
                Buffer.BlockCopy(f, off, b, 0, b.Length);
                _q.Enqueue(b);
            }
            else if (op == RelayProto.OpUnreachable) { _fail = new IOException("상대가 중계 서버에 접속해 있지 않습니다."); _eof = true; }
            else if (op == RelayProto.OpDenied) { _fail = new RelayBlockedException(f.Length > off ? f[off] : Kind); _eof = true; }
            else _eof = true;
            _signal.Release();
        }

        internal void Fail(Exception e) { if (_fail == null) _fail = e; _eof = true; _signal.Release(); }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            while (true)
            {
                if (_cur != null && _pos < _cur.Length)
                {
                    int n = Math.Min(count, _cur.Length - _pos);
                    Buffer.BlockCopy(_cur, _pos, buffer, offset, n);
                    _pos += n;
                    return n;
                }
                if (_q.TryDequeue(out var next)) { _cur = next; _pos = 0; continue; }
                if (_eof)
                {
                    if (_q.TryDequeue(out next)) { _cur = next; _pos = 0; continue; }
                    if (_fail is RelayBlockedException) throw _fail;
                    if (_fail != null) throw new IOException(_fail.Message, _fail);
                    return 0;
                }
                if (!await _signal.WaitAsync(ReadTimeoutMs, ct).ConfigureAwait(false))
                    throw new TimeoutException("중계 서버를 거친 응답이 없습니다.");
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_fail is RelayBlockedException) throw _fail;
            if (_fail != null) throw new IOException(_fail.Message, _fail);
            lock (_pending) _pending.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Write(buffer, offset, count);
            return PendingSize() >= RelayProto.MaxChunk ? FlushAsync(ct) : Task.CompletedTask;
        }

        long PendingSize() { lock (_pending) return _pending.Length; }

        public override async Task FlushAsync(CancellationToken ct)
        {
            if (Opener && Interlocked.Exchange(ref _announced, 1) == 0)
                await _link.SendData(this, RelayProto.OpOpen, new[] { Kind }, 0, 1).ConfigureAwait(false);
            byte[] data;
            lock (_pending)
            {
                if (_pending.Length == 0) return;
                data = _pending.ToArray();
                _pending.SetLength(0);
            }
            for (int off = 0; off < data.Length; off += RelayProto.MaxChunk)
                await _link.SendData(this, RelayProto.OpData, data, off, Math.Min(RelayProto.MaxChunk, data.Length - off)).ConfigureAwait(false);
        }

        public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _link.Forget(this);
                if (!_eof || _fail == null)
                    _ = Task.Run(async () => { try { await _link.SendData(this, RelayProto.OpClose, new byte[0], 0, 0).ConfigureAwait(false); } catch { } });
                _eof = true;
                _signal.Release();
            }
            base.Dispose(disposing);
        }
    }
}
