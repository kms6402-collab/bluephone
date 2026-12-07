using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BluePhone
{
    using Packet = Dictionary<string, object>;

    // 중계 서버 본체 — 콘솔판(.NET 8, Linux · Windows)과 Windows 창 프로그램(.NET Framework 4.8)이 함께 쓴다.
    //  · 사내망 밖의 파란전화기끼리 쪽지 · 대화 · 파일을 주고받도록 "넘겨 주기"만 한다.
    //  · 내용은 두 파란전화기가 직접 맺은 암호(종단 간 암호)라 서버는 열어 볼 수 없다.
    //  · 메시지 · 접속 기록 등 어떤 로그도 저장하지 않는다. (설정 파일 relay.json 만 읽고 씀)
    //  · 같은 포트로 http://서버:포트/health 를 열면 상태(JSON)를 돌려준다.

    static class NetService
    {
        public const string AppTag = "bluephone";
        public static string Str(Packet p, string k) => p != null && p.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        public static bool Bool(Packet p, string k) => p != null && p.TryGetValue(k, out var v) && v is bool b && b;
    }

    /// <summary>relay.json · 명령줄 · 환경 변수</summary>
    sealed class Config
    {
        public int Port = RelayProto.DefaultPort;
        public string Key;
        public int MaxClients = 500;
        /// <summary>중계로 주고받을 수 있는 기능 (끄면 서버가 그 용도의 연결을 거절)</summary>
        public bool AllowNote = true, AllowChat = true, AllowFile = true;
        /// <summary>GitHub 에 새 버전이 올라오면 받아서 바꿈</summary>
        public bool AutoUpdate = true;
        public string Path;
        public bool KeyCreated;

        public static string NewKey()
        {
            const string abc = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            var b = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            var sb = new StringBuilder();
            for (int i = 0; i < 32; i++) { if (i > 0 && i % 8 == 0) sb.Append('-'); sb.Append(abc[b[i] % abc.Length]); }
            return sb.ToString();
        }

        public static string Arg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++) if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        public static bool Has(string[] args, params string[] names) => args.Any(a => names.Contains(a, StringComparer.OrdinalIgnoreCase));

        /// <summary>설정 읽기. 우선순위: 명령줄 > 환경 변수 > 설정 파일. 키가 없으면 새로 만들어 저장</summary>
        public static Config Load(string[] args, string defaultPath)
        {
            var c = new Config();
            c.Path = System.IO.Path.GetFullPath(Arg(args, "--config") ?? defaultPath);
            if (File.Exists(c.Path))
            {
                // 주석(// …) 줄과 끝 쉼표는 지우고 읽음 (relay.example.json 을 그대로 복사해 써도 되도록)
                var lines = File.ReadAllLines(c.Path, Encoding.UTF8).Where(l => !l.TrimStart().StartsWith("//"));
                var text = Regex.Replace(string.Join("\n", lines), @",(\s*[}\]])", "$1");
                var r = string.IsNullOrWhiteSpace(text) ? new Packet() : Store.Json.Deserialize<Packet>(text) ?? new Packet();
                if (int.TryParse(NetService.Str(r, "port"), out var port)) c.Port = port;
                c.Key = NetService.Str(r, "key");
                if (int.TryParse(NetService.Str(r, "maxClients"), out var max)) c.MaxClients = max;
                c.AllowNote = Flag(r, "allowNotes", true);
                c.AllowChat = Flag(r, "allowChat", true);
                c.AllowFile = Flag(r, "allowFiles", true);
                c.AutoUpdate = Flag(r, "autoUpdate", true);
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("BLUEPHONE_RELAY_PORT"), out var ep)) c.Port = ep;
            var ek = Environment.GetEnvironmentVariable("BLUEPHONE_RELAY_KEY");
            if (!string.IsNullOrWhiteSpace(ek)) c.Key = ek;
            if (Arg(args, "--port") is string ap) { if (!int.TryParse(ap, out var v)) throw new ArgumentException("--port 는 숫자여야 합니다."); c.Port = v; }
            if (Arg(args, "--key") is string ak) c.Key = ak;
            if (Arg(args, "--max") is string am && int.TryParse(am, out var mx)) c.MaxClients = mx;

            if (c.Port < 1 || c.Port > 65535) throw new ArgumentException("포트는 1 ~ 65535 사이여야 합니다.");
            if (c.MaxClients < 1) c.MaxClients = 1;
            c.Key = c.Key?.Trim();
            if (c.Key != null && c.Key.StartsWith("여기에")) c.Key = null;   // 예시 파일의 자리 표시 그대로면 새 키를 만듦
            bool save = Has(args, "--save", "--init");
            if (string.IsNullOrEmpty(c.Key)) { c.Key = NewKey(); c.KeyCreated = true; save = true; }
            else if (c.Key.Length < 8) throw new ArgumentException("접속 키는 8자 이상이어야 합니다.");
            if (save && !Has(args, "--health")) c.Save();
            return c;
        }

        static bool Flag(Packet r, string k, bool def) => bool.TryParse(NetService.Str(r, k), out var b) ? b : def;
        static string J(bool b) => b ? "true" : "false";

        public void Save()
        {
            var json = "{\n" +
                       $"  \"port\": {Port},\n" +
                       $"  \"key\": {Store.Json.Serialize(Key)},\n" +
                       $"  \"maxClients\": {MaxClients},\n" +
                       $"  \"allowNotes\": {J(AllowNote)},\n" +
                       $"  \"allowChat\": {J(AllowChat)},\n" +
                       $"  \"allowFiles\": {J(AllowFile)},\n" +
                       $"  \"autoUpdate\": {J(AutoUpdate)}\n" +
                       "}\n";
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
            var tmp = Path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            if (File.Exists(Path)) File.Replace(tmp, Path, null); else File.Move(tmp, Path);
#if !NETFRAMEWORK
            // 키가 든 파일이므로 다른 사용자는 읽지 못하게 (Linux · macOS)
            if (!OperatingSystem.IsWindows())
                try { File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
#endif
        }
    }

    /// <summary>접속한 파란전화기 하나. 보낼 프레임은 줄을 세워 한 작업이 차례로 보냄</summary>
    sealed class Client
    {
        public string Id;
        public Channel Ch;
        public TcpClient Tcp;
        public Packet Hello;
        public DateTime LastHeard = DateTime.UtcNow;
        public volatile bool Closed;

        readonly ConcurrentQueue<byte[]> _out = new ConcurrentQueue<byte[]>();
        readonly SemaphoreSlim _items = new SemaphoreSlim(0);
        readonly SemaphoreSlim _space = new SemaphoreSlim(64);

        public void Close()
        {
            if (Closed) return;
            Closed = true;
            _items.Release();
            try { Tcp.Close(); } catch { }
        }

        /// <summary>보낼 줄에 넣음. 받는 쪽이 30초 넘게 받지 못하면(멈춤) 연결을 끊음</summary>
        public async Task Enqueue(byte[] frame)
        {
            if (Closed) return;
            if (!await _space.WaitAsync(30000).ConfigureAwait(false)) { Close(); return; }
            _out.Enqueue(frame);
            _items.Release();
        }

        public async Task WriteLoop()
        {
            try
            {
                while (true)
                {
                    await _items.WaitAsync().ConfigureAwait(false);
                    if (Closed) break;
                    if (!_out.TryDequeue(out var f)) continue;
                    _space.Release();
                    await Ch.SendBytes(f).ConfigureAwait(false);
                }
            }
            catch { }
            Close();
        }
    }

    sealed class RelayServerHost
    {
        readonly Config _cfg;
        readonly string _version;
        readonly ConcurrentDictionary<string, Client> _clients = new ConcurrentDictionary<string, Client>();
        /// <summary>중계 중인 흐름 (연 사람 · 받는 사람 · 흐름 번호) → 용도 · 보낸 양. 내용은 보지 않음</summary>
        readonly ConcurrentDictionary<string, StreamInfo> _streams = new ConcurrentDictionary<string, StreamInfo>();

        sealed class StreamInfo { public byte Kind; public long Bytes; public bool Denied; }
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        TcpListener _listener;
        int _pending;

        public DateTime Started { get; } = DateTime.UtcNow;
        public int Port => _cfg.Port;
        public int ClientCount => _clients.Count;
        /// <summary>접속 인원이 바뀜 (창 · 제목 표시용)</summary>
        public event Action Changed;

        public RelayServerHost(Config cfg, string version) { _cfg = cfg; _version = version; }

        public void Start()
        {
            try
            {
                _listener = new TcpListener(IPAddress.IPv6Any, _cfg.Port);
                _listener.Server.DualMode = true;   // IPv4 · IPv6 모두
                _listener.Start(256);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied) { throw; }
            catch
            {
                _listener = new TcpListener(IPAddress.Any, _cfg.Port);
                _listener.Start(256);
            }
            Task.Run(AcceptLoop);
            Task.Run(Watchdog);
        }

        public void Stop()
        {
            _cts.Cancel();
            try { _listener?.Stop(); } catch { }
            foreach (var c in _clients.Values) c.Close();
        }

        void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

        public bool Allows(byte kind) =>
            kind == RelayProto.KindNote ? _cfg.AllowNote : kind == RelayProto.KindChat ? _cfg.AllowChat : kind == RelayProto.KindFile ? _cfg.AllowFile : true;

        void AddPolicy(Packet p)
        {
            p["allowNote"] = _cfg.AllowNote;
            p["allowChat"] = _cfg.AllowChat;
            p["allowFile"] = _cfg.AllowFile;
        }

        /// <summary>허용 기능을 바꾼 뒤 호출: 접속 중인 파란전화기에 바로 알림</summary>
        public void PolicyChanged()
        {
            var p = new Packet { ["t"] = "policy" };
            AddPolicy(p);
            Broadcast(null, p);
        }

        async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch when (_cts.IsCancellationRequested) { return; }
                catch { await Task.Delay(100).ConfigureAwait(false); continue; }
                // 인증 전 연결이 너무 많으면 받지 않음 (자원 보호)
                if (Interlocked.Increment(ref _pending) > 200) { Interlocked.Decrement(ref _pending); c.Close(); continue; }
                _ = Task.Run(() => Handle(c));
            }
        }

        /// <summary>오래 소식이 없는 연결 정리 (파란전화기는 15초마다 ping)</summary>
        async Task Watchdog()
        {
            while (!_cts.IsCancellationRequested)
            {
                try { await Task.Delay(20000, _cts.Token).ConfigureAwait(false); } catch { return; }
                foreach (var c in _clients.Values)
                    if ((DateTime.UtcNow - c.LastHeard).TotalSeconds > 75) c.Close();
            }
        }

        static async Task<T> Within<T>(Task<T> t, int ms)
        {
            if (await Task.WhenAny(t, Task.Delay(ms)).ConfigureAwait(false) != t) throw new TimeoutException();
            return await t.ConfigureAwait(false);
        }

        static async Task<byte[]> ReadExact(Stream s, int n)
        {
            var b = new byte[n]; int got = 0;
            while (got < n) { int r = await s.ReadAsync(b, got, n - got).ConfigureAwait(false); if (r <= 0) return null; got += r; }
            return b;
        }

        async Task Handle(TcpClient tcp)
        {
            bool counted = true;
            Client me = null;
            try
            {
                tcp.NoDelay = true;
                var ns = tcp.GetStream();
                var head = await Within(ReadExact(ns, 4), 10000).ConfigureAwait(false);
                if (head == null) return;
                var h = Encoding.ASCII.GetString(head);
                if (h == "GET " || h == "HEAD") { await Http(ns, h).ConfigureAwait(false); return; }

                // 파란전화기: 암호 채널 → 접속 키 확인
                var stream = new PrefixStream(head, ns);
                var (ch, first) = await Within(Channel.Accept(stream), 10000).ConfigureAwait(false);
                if (!ch.Secure || NetService.Str(first, "t") != "hi") return;
                var nonce = RelayProto.Nonce();
                await ch.SendJson(new Packet { ["t"] = "challenge", ["nonce"] = nonce, ["v"] = RelayProto.Version }).ConfigureAwait(false);
                var auth = await Within(ch.RecvJson(), 10000).ConfigureAwait(false);
                var id = NetService.Str(auth, "id");
                var cnonce = NetService.Str(auth, "cnonce") ?? "";
                if (NetService.Str(auth, "t") != "auth" || !ValidId(id)
                    || !RelayProto.Same(NetService.Str(auth, "proof"), RelayProto.Proof(_cfg.Key, "client", nonce, cnonce, id, ch.SessionId)))
                {
                    await Task.Delay(1000).ConfigureAwait(false);   // 키 맞히기 시도를 느리게
                    await ch.SendJson(new Packet { ["t"] = "denied", ["reason"] = "key" }).ConfigureAwait(false);
                    return;
                }
                bool probe = NetService.Bool(auth, "probe");
                if (!probe && !_clients.ContainsKey(id) && _clients.Count >= _cfg.MaxClients)
                {
                    await ch.SendJson(new Packet { ["t"] = "denied", ["reason"] = "full" }).ConfigureAwait(false);
                    return;
                }
                var okp = new Packet
                {
                    ["t"] = "ok", ["ver"] = _version, ["clients"] = _clients.Count + (probe || _clients.ContainsKey(id) ? 0 : 1),
                    ["proof"] = RelayProto.Proof(_cfg.Key, "relay", nonce, cnonce, id, ch.SessionId),
                };
                AddPolicy(okp);
                await ch.SendJson(okp).ConfigureAwait(false);
                if (probe) { await Task.Delay(300).ConfigureAwait(false); return; }   // '연결 확인' 버튼: 목록에 올리지 않음

                me = new Client { Id = id, Ch = ch, Tcp = tcp };
                Interlocked.Decrement(ref _pending); counted = false;
                // 같은 ID 가 다시 접속하면(재연결) 예전 연결을 닫음
                _clients.AddOrUpdate(id, me, (k, old) => { old.Close(); return me; });
                RaiseChanged();
                _ = Task.Run(me.WriteLoop);
                var list = _clients.Values.Where(x => x != me && x.Hello != null).Select(x => (object)x.Hello).ToList();
                await me.Enqueue(Json(new Packet { ["t"] = "peers", ["list"] = list })).ConfigureAwait(false);
                await ReadLoop(me).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                if (counted) Interlocked.Decrement(ref _pending);
                if (me != null)
                {
                    me.Close();
                    // 다른 연결로 바뀐 게 아니면 목록에서 빼고 모두에게 '나감' 알림
                    if (((ICollection<KeyValuePair<string, Client>>)_clients).Remove(new KeyValuePair<string, Client>(me.Id, me)))
                    {
                        if (me.Hello != null) Broadcast(me, new Packet { ["t"] = "gone", ["id"] = me.Id });
                        foreach (var k in _streams.Keys.Where(k => k.StartsWith(me.Id + "\n") || k.Contains("\n" + me.Id + "\n")).ToList())
                            _streams.TryRemove(k, out _);
                    }
                    RaiseChanged();
                }
                try { tcp.Close(); } catch { }
            }
        }

        static bool ValidId(string id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_');

        static byte[] Json(Packet p) => Encoding.UTF8.GetBytes(Store.Json.Serialize(p));

        void Broadcast(Client from, Packet p)
        {
            var f = Json(p);
            foreach (var c in _clients.Values) if (c != from) _ = c.Enqueue(f);
        }

        async Task ReadLoop(Client me)
        {
            while (!me.Closed)
            {
                var b = await me.Ch.RecvBytes().ConfigureAwait(false);
                if (b == null) return;
                me.LastHeard = DateTime.UtcNow;
                if (b.Length > 0 && b[0] == RelayProto.DataKind) { await Forward(me, b).ConfigureAwait(false); continue; }
                Packet p;
                try { p = Store.Json.Deserialize<Packet>(Encoding.UTF8.GetString(b)); } catch { continue; }
                switch (NetService.Str(p, "t"))
                {
                    case "announce":
                        if (p.TryGetValue("hello", out var v) && v is Packet hello)
                        {
                            hello["id"] = me.Id;   // 서버가 확인한 ID 로 (사칭 방지)
                            hello.Remove("reply");
                            if (Encoding.UTF8.GetByteCount(Store.Json.Serialize(hello)) > 8192) break;
                            me.Hello = hello;
                            Broadcast(me, new Packet { ["t"] = "peer", ["hello"] = hello });
                        }
                        break;
                    case "ping":
                    {
                        var pong = new Packet { ["t"] = "pong", ["ts"] = p.TryGetValue("ts", out var ts) ? ts : 0, ["clients"] = _clients.Count };
                        AddPolicy(pong);
                        await me.Enqueue(Json(pong)).ConfigureAwait(false);
                        break;
                    }
                    case "bye":
                        return;
                }
            }
        }

        /// <summary>
        /// 데이터 프레임을 받는 사람에게 넘김 (내용은 열지 않음). 받는 사람이 없으면 보낸 쪽에 '닿지 않음'.
        /// 흐름을 연 쪽이 처음 보내는 용도 표시(OpOpen)로 허용 · 차단을 정하고, 파일 전송을 막았을 때는
        /// 파일이 아닌 흐름이 큰 데이터를 나르지 못하게 양을 잼 (용도를 속이거나 표시하지 않은 경우 대비)
        /// </summary>
        async Task Forward(Client from, byte[] f)
        {
            if (!RelayProto.ParseData(f, out var target, out var sid, out var op, out var off)) return;
            bool opener = (op & RelayProto.FromOpener) != 0;
            var b = (byte)(op & 0x7F);
            var key = opener ? from.Id + "\n" + target + "\n" + sid : target + "\n" + from.Id + "\n" + sid;

            if (b == RelayProto.OpOpen)
            {
                if (!opener) return;
                var kind = f.Length > off ? f[off] : RelayProto.KindOther;
                var info = new StreamInfo { Kind = kind };
                _streams[key] = info;
                if (!Allows(kind)) { info.Denied = true; await Deny(from.Id, target, sid, kind, closeOther: false).ConfigureAwait(false); }
                return;   // 용도 표시는 상대에게 넘기지 않음
            }

            _streams.TryGetValue(key, out var st);
            if (b == RelayProto.OpData)
            {
                if (st == null && opener) { st = new StreamInfo { Kind = RelayProto.KindOther }; _streams[key] = st; }   // 용도 표시가 없는 예전 파란전화기
                if (st != null)
                {
                    if (st.Denied) return;
                    if (!_cfg.AllowFile && st.Kind != RelayProto.KindFile)
                    {
                        st.Bytes += f.Length - off;
                        if (st.Bytes > RelayProto.NonFileLimit)
                        {
                            st.Denied = true;
                            var openerId = opener ? from.Id : target;
                            var otherId = opener ? target : from.Id;
                            await Deny(openerId, otherId, sid, RelayProto.KindFile, closeOther: true).ConfigureAwait(false);
                            return;
                        }
                    }
                }
            }
            else if (b == RelayProto.OpClose) _streams.TryRemove(key, out _);

            if (target != from.Id && _clients.TryGetValue(target, out var to) && !to.Closed)
            {
                await to.Enqueue(RelayProto.DataFrame(from.Id, sid, op, f, off, f.Length - off)).ConfigureAwait(false);
                return;
            }
            if (b == RelayProto.OpData)
            {
                var back = (byte)(((op & RelayProto.FromOpener) ^ RelayProto.FromOpener) | RelayProto.OpUnreachable);
                await from.Enqueue(RelayProto.DataFrame(target, sid, back, new byte[0], 0, 0)).ConfigureAwait(false);
            }
        }

        /// <summary>막힌 흐름: 연 쪽에 '막아 두었음', 필요하면 받는 쪽 흐름도 닫음</summary>
        async Task Deny(string openerId, string otherId, long sid, byte kind, bool closeOther)
        {
            if (_clients.TryGetValue(openerId, out var o))
                await o.Enqueue(RelayProto.DataFrame(otherId, sid, RelayProto.OpDenied, new[] { kind }, 0, 1)).ConfigureAwait(false);
            if (closeOther && _clients.TryGetValue(otherId, out var t))
                await t.Enqueue(RelayProto.DataFrame(openerId, sid, (byte)(RelayProto.OpClose | RelayProto.FromOpener), new byte[0], 0, 0)).ConfigureAwait(false);
        }

        /// <summary>헬스 체크: GET /health → 200 + 상태 JSON (접속한 사람 ID · 주소 같은 정보는 내보내지 않음)</summary>
        async Task Http(NetworkStream s, string head)
        {
            var buf = new List<byte>(Encoding.ASCII.GetBytes(head));
            var one = new byte[1];
            var until = DateTime.UtcNow.AddSeconds(5);
            while (buf.Count < 4096 && DateTime.UtcNow < until)
            {
                var r = await Within(s.ReadAsync(one, 0, 1), 5000).ConfigureAwait(false);
                if (r <= 0) break;
                buf.Add(one[0]);
                int n = buf.Count;
                if (n >= 4 && buf[n - 4] == '\r' && buf[n - 3] == '\n' && buf[n - 2] == '\r' && buf[n - 1] == '\n') break;
            }
            var line = Encoding.ASCII.GetString(buf.ToArray()).Split('\n')[0].Trim();
            var parts = line.Split(' ');
            var path = parts.Length > 1 ? parts[1].Split('?')[0] : "/";
            string status, body;
            if (path == "/health" || path == "/" || path == "/healthz")
            {
                status = "200 OK";
                body = Store.Json.Serialize(new Packet
                {
                    ["status"] = "ok",
                    ["service"] = "bluephone-relay",
                    ["version"] = _version,
                    ["port"] = _cfg.Port,
                    ["clients"] = _clients.Count,
                    ["uptimeSec"] = (long)(DateTime.UtcNow - Started).TotalSeconds,
                    ["logging"] = false,
                    // 자동 업데이트: off(꺼짐) · pending(아직 확인 전) · ok · unreachable(업데이트 서버에 연결 못 함 — 직접 업데이트 필요)
                    ["update"] = !_cfg.AutoUpdate ? "off" : RelayUpdater.FailSince != null ? "unreachable" : RelayUpdater.LastOk != null ? "ok" : "pending",
                });
            }
            else { status = "404 Not Found"; body = "{\"status\":\"not found\"}"; }
            var bytes = Encoding.UTF8.GetBytes(body);
            var resp = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            await s.WriteAsync(resp, 0, resp.Length).ConfigureAwait(false);
            if (!head.StartsWith("HEAD")) await s.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await s.FlushAsync().ConfigureAwait(false);
        }
    }

    /// <summary>앞에서 미리 읽은 몇 바이트(HTTP 인지 확인용)를 다시 돌려주는 스트림</summary>
    sealed class PrefixStream : Stream
    {
        readonly byte[] _prefix; int _pos; readonly Stream _inner;
        public PrefixStream(byte[] prefix, Stream inner) { _prefix = prefix; _inner = inner; }
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override int Read(byte[] b, int o, int c)
        {
            if (_pos < _prefix.Length) { int n = Math.Min(c, _prefix.Length - _pos); Buffer.BlockCopy(_prefix, _pos, b, o, n); _pos += n; return n; }
            return _inner.Read(b, o, c);
        }
        public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct)
        {
            if (_pos < _prefix.Length) return Task.FromResult(Read(b, o, c));
            return _inner.ReadAsync(b, o, c, ct);
        }
        public override void Write(byte[] b, int o, int c) => _inner.Write(b, o, c);
        public override Task WriteAsync(byte[] b, int o, int c, CancellationToken ct) => _inner.WriteAsync(b, o, c, ct);
    }
}
