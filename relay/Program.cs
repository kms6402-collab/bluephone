using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace BluePhone
{
    using Packet = Dictionary<string, object>;

    /// <summary>
    /// 파란전화기 중계 서버.
    ///  · 사내망 밖의 파란전화기끼리 쪽지 · 대화 · 파일을 주고받도록 "넘겨 주기"만 한다.
    ///  · 내용은 두 파란전화기가 직접 맺은 암호(종단 간 암호)라 서버는 열어 볼 수 없다.
    ///  · 메시지 · 접속 기록 등 어떤 로그도 디스크에 저장하지 않는다. (설정 파일 relay.json 만 읽음)
    ///  · 같은 포트로 http://서버:포트/health 를 열면 상태(JSON)를 돌려준다 — 모니터링 · 헬스 체크용.
    /// </summary>
    static class Program
    {
        static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            if (Has(args, "--help", "-h", "/?")) { Help(); return 0; }
            if (Has(args, "--version", "-v")) { Console.WriteLine(Version); return 0; }
            if (Has(args, "--gen-key")) { Console.WriteLine(Config.NewKey()); return 0; }

            Config cfg;
            try { cfg = Config.Load(args); }
            catch (Exception ex) { Console.Error.WriteLine("설정 오류: " + ex.Message); return 2; }

            if (Has(args, "--health")) return Health(cfg.Port).GetAwaiter().GetResult();
            if (Has(args, "--init"))
            {
                // 설치 스크립트용: 설정 파일만 만들고 (키가 없으면 새로 만듦) 끝냄
                Console.WriteLine($"설정 저장: {cfg.Path} (포트 {cfg.Port})");
                return 0;
            }

            var server = new RelayServerHost(cfg, Version);
            try { server.Start(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"포트 {cfg.Port} 를 열 수 없습니다: {ex.Message}");
                Console.Error.WriteLine("다른 프로그램이 같은 포트를 쓰고 있는지 확인하거나 --port 로 바꿔 주세요.");
                return 3;
            }

            Console.WriteLine($"파란전화기 중계 서버 v{Version}");
            Console.WriteLine($"  포트        : {cfg.Port} (TCP)");
            Console.WriteLine($"  설정 파일   : {cfg.Path}");
            if (cfg.KeyCreated)
            {
                Console.WriteLine();
                Console.WriteLine("  ★ 접속 키를 새로 만들어 설정 파일에 저장했습니다. 파란전화기 설정 › 중계 서버에 이 키를 넣어 주세요.");
                Console.WriteLine($"     {cfg.Key}");
                Console.WriteLine();
            }
            Console.WriteLine($"  상태 확인   : http://<이 서버 주소>:{cfg.Port}/health");
            Console.WriteLine("  기록(로그)  : 저장하지 않음 — 메시지 내용은 종단 간 암호라 이 서버에서 볼 수 없습니다");
            Console.WriteLine("  끝내기      : Ctrl+C");

            var quit = new ManualResetEventSlim();
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; quit.Set(); };
            AppDomain.CurrentDomain.ProcessExit += (s, e) => quit.Set();
            quit.Wait();
            server.Stop();
            return 0;
        }

        static bool Has(string[] args, params string[] names) => args.Any(a => names.Contains(a, StringComparer.OrdinalIgnoreCase));

        static void Help()
        {
            Console.WriteLine($@"파란전화기 중계 서버 v{Version}

사용법: BluePhoneRelay [옵션]

  --port <번호>      받을 포트 (기본 {RelayProto.DefaultPort})
  --key <키>         접속 키 (파란전화기 설정 › 중계 서버에 같은 키를 넣음)
  --config <파일>    설정 파일 위치 (기본: 실행 파일 옆 relay.json)
  --max <인원>       동시에 접속할 수 있는 최대 인원 (기본 500)
  --save             위 옵션을 설정 파일에 저장
  --init             설정 파일만 저장하고 끝냄 (설치 스크립트용)
  --gen-key          새 접속 키를 만들어 보여 주고 끝냄
  --health           이 PC 에서 돌고 있는 중계 서버 상태를 확인 (정상이면 종료 코드 0)
  --version          버전

환경 변수 BLUEPHONE_RELAY_PORT · BLUEPHONE_RELAY_KEY 로도 지정할 수 있습니다.
우선순위: 명령줄 > 환경 변수 > 설정 파일. 키가 하나도 없으면 새로 만들어 설정 파일에 저장합니다.");
        }

        static async Task<int> Health(int port)
        {
            try
            {
                using var c = new TcpClient();
                var connect = c.ConnectAsync(IPAddress.Loopback, port);
                if (await Task.WhenAny(connect, Task.Delay(3000)) != connect) throw new TimeoutException("응답 없음");
                await connect;
                var s = c.GetStream();
                var req = Encoding.ASCII.GetBytes($"GET /health HTTP/1.0\r\nHost: localhost\r\n\r\n");
                await s.WriteAsync(req);
                using var r = new StreamReader(s);
                var text = await r.ReadToEndAsync();
                var body = text.Substring(Math.Max(0, text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4));
                Console.WriteLine(body.Trim());
                return text.StartsWith("HTTP/1.1 200") || text.StartsWith("HTTP/1.0 200") ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{{\"status\":\"down\",\"error\":\"{ex.Message.Replace("\"", "'")}\"}}");
                return 1;
            }
        }
    }

    /// <summary>relay.json · 명령줄 · 환경 변수</summary>
    sealed class Config
    {
        public int Port = RelayProto.DefaultPort;
        public string Key;
        public int MaxClients = 500;
        public string Path;
        public bool KeyCreated;

        public static string NewKey()
        {
            const string abc = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            var b = RandomNumberGenerator.GetBytes(32);
            var sb = new StringBuilder();
            for (int i = 0; i < 32; i++) { if (i > 0 && i % 8 == 0) sb.Append('-'); sb.Append(abc[b[i] % abc.Length]); }
            return sb.ToString();
        }

        static string Arg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++) if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        public static Config Load(string[] args)
        {
            var c = new Config();
            c.Path = Arg(args, "--config") ?? System.IO.Path.Combine(AppContext.BaseDirectory, "relay.json");
            c.Path = System.IO.Path.GetFullPath(c.Path);
            if (File.Exists(c.Path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(c.Path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var r = doc.RootElement;
                if (r.TryGetProperty("port", out var p) && p.TryGetInt32(out var port)) c.Port = port;
                if (r.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String) c.Key = k.GetString();
                if (r.TryGetProperty("maxClients", out var m) && m.TryGetInt32(out var max)) c.MaxClients = max;
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("BLUEPHONE_RELAY_PORT"), out var ep)) c.Port = ep;
            var ek = Environment.GetEnvironmentVariable("BLUEPHONE_RELAY_KEY");
            if (!string.IsNullOrWhiteSpace(ek)) c.Key = ek;
            if (Arg(args, "--port") is string ap) c.Port = int.TryParse(ap, out var v) ? v : throw new ArgumentException("--port 는 숫자여야 합니다.");
            if (Arg(args, "--key") is string ak) c.Key = ak;
            if (Arg(args, "--max") is string am && int.TryParse(am, out var mx)) c.MaxClients = mx;

            if (c.Port < 1 || c.Port > 65535) throw new ArgumentException("포트는 1 ~ 65535 사이여야 합니다.");
            if (c.MaxClients < 1) c.MaxClients = 1;
            c.Key = c.Key?.Trim();
            if (c.Key != null && c.Key.StartsWith("여기에")) c.Key = null;   // 예시 파일의 자리 표시 그대로면 새 키를 만듦
            bool save = args.Any(a => string.Equals(a, "--save", StringComparison.OrdinalIgnoreCase) || string.Equals(a, "--init", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(c.Key)) { c.Key = NewKey(); c.KeyCreated = true; save = true; }
            else if (c.Key.Length < 8) throw new ArgumentException("접속 키는 8자 이상이어야 합니다.");
            if (save && !args.Any(a => a.Equals("--health", StringComparison.OrdinalIgnoreCase))) c.Save();
            return c;
        }

        void Save()
        {
            var json = JsonSerializer.Serialize(new { port = Port, key = Key, maxClients = MaxClients }, new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
            File.WriteAllText(Path, json + Environment.NewLine);
            // 키가 든 파일이므로 다른 사용자는 읽지 못하게 (Linux · macOS)
            if (!OperatingSystem.IsWindows())
                try { File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
    }

    /// <summary>접속한 파란전화기 하나</summary>
    sealed class Client
    {
        public string Id;
        public Channel Ch;
        public TcpClient Tcp;
        public Packet Hello;
        public DateTime LastHeard = DateTime.UtcNow;
        public readonly Channel<byte[]> Out = System.Threading.Channels.Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        public volatile bool Closed;

        public void Close()
        {
            if (Closed) return;
            Closed = true;
            Out.Writer.TryComplete();
            try { Tcp.Close(); } catch { }
        }

        /// <summary>보낼 줄에 넣음. 받는 쪽이 30초 넘게 받지 못하면(멈춤) 연결을 끊음</summary>
        public async Task Enqueue(byte[] frame)
        {
            if (Closed) return;
            try
            {
                if (Out.Writer.TryWrite(frame)) return;
                using var cts = new CancellationTokenSource(30000);
                await Out.Writer.WriteAsync(frame, cts.Token).ConfigureAwait(false);
            }
            catch { Close(); }
        }
    }

    sealed class RelayServerHost
    {
        readonly Config _cfg;
        readonly string _version;
        readonly ConcurrentDictionary<string, Client> _clients = new ConcurrentDictionary<string, Client>();
        readonly DateTime _started = DateTime.UtcNow;
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        TcpListener _listener;
        int _pending;

        public RelayServerHost(Config cfg, string version) { _cfg = cfg; _version = version; }

        public void Start()
        {
            try
            {
                _listener = new TcpListener(IPAddress.IPv6Any, _cfg.Port);
                _listener.Server.DualMode = true;   // IPv4 · IPv6 모두
                _listener.Start(256);
            }
            catch
            {
                _listener = new TcpListener(IPAddress.Any, _cfg.Port);
                _listener.Start(256);
            }
            Task.Run(AcceptLoop);
            Task.Run(Watchdog);
            UpdateTitle();
        }

        public void Stop()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            foreach (var c in _clients.Values) c.Close();
        }

        void UpdateTitle()
        {
            if (!OperatingSystem.IsWindows()) return;
            try { Console.Title = $"파란전화기 중계 서버 v{_version} · 포트 {_cfg.Port} · 접속 {_clients.Count}명"; } catch { }
        }

        async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch when (_cts.IsCancellationRequested) { return; }
                catch { continue; }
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
                await ch.SendJson(new Packet
                {
                    ["t"] = "ok", ["ver"] = _version, ["clients"] = _clients.Count + (probe || _clients.ContainsKey(id) ? 0 : 1),
                    ["proof"] = RelayProto.Proof(_cfg.Key, "relay", nonce, cnonce, id, ch.SessionId),
                }).ConfigureAwait(false);
                if (probe) { await Task.Delay(300).ConfigureAwait(false); return; }   // '연결 확인' 버튼: 목록에 올리지 않음

                me = new Client { Id = id, Ch = ch, Tcp = tcp };
                Interlocked.Decrement(ref _pending); counted = false;
                // 같은 ID 가 다시 접속하면(재연결) 예전 연결을 닫음
                _clients.AddOrUpdate(id, me, (k, old) => { old.Close(); return me; });
                UpdateTitle();
                _ = Task.Run(() => Writer(me));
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
                    if (_clients.TryRemove(new KeyValuePair<string, Client>(me.Id, me)) && me.Hello != null)
                        Broadcast(me, new Packet { ["t"] = "gone", ["id"] = me.Id });
                    UpdateTitle();
                }
                try { tcp.Close(); } catch { }
            }
        }

        static bool ValidId(string id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_');

        static byte[] Json(Packet p) => Encoding.UTF8.GetBytes(Store.Json.Serialize(p));

        async Task Writer(Client c)
        {
            try
            {
                await foreach (var f in c.Out.Reader.ReadAllAsync().ConfigureAwait(false))
                    await c.Ch.SendBytes(f).ConfigureAwait(false);
            }
            catch { }
            c.Close();
        }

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
                        await me.Enqueue(Json(new Packet { ["t"] = "pong", ["ts"] = p.TryGetValue("ts", out var ts) ? ts : 0, ["clients"] = _clients.Count })).ConfigureAwait(false);
                        break;
                    case "bye":
                        return;
                }
            }
        }

        /// <summary>데이터 프레임을 받는 사람에게 넘김 (내용은 열지 않음). 받는 사람이 없으면 보낸 쪽에 '닿지 않음'</summary>
        async Task Forward(Client from, byte[] f)
        {
            if (!RelayProto.ParseData(f, out var target, out var sid, out var op, out var off)) return;
            if (target != from.Id && _clients.TryGetValue(target, out var to) && !to.Closed)
            {
                await to.Enqueue(RelayProto.DataFrame(from.Id, sid, op, f, off, f.Length - off)).ConfigureAwait(false);
                return;
            }
            if ((op & 0x7F) == RelayProto.OpData)
            {
                var back = (byte)(((op & RelayProto.FromOpener) ^ RelayProto.FromOpener) | RelayProto.OpUnreachable);
                await from.Enqueue(RelayProto.DataFrame(target, sid, back, Array.Empty<byte>(), 0, 0)).ConfigureAwait(false);
            }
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
                body = JsonSerializer.Serialize(new
                {
                    status = "ok",
                    service = "bluephone-relay",
                    version = _version,
                    port = _cfg.Port,
                    clients = _clients.Count,
                    uptimeSec = (long)(DateTime.UtcNow - _started).TotalSeconds,
                    logging = false,
                });
            }
            else { status = "404 Not Found"; body = "{\"status\":\"not found\"}"; }
            var bytes = Encoding.UTF8.GetBytes(body);
            var resp = $"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(resp)).ConfigureAwait(false);
            if (!head.StartsWith("HEAD")) await s.WriteAsync(bytes).ConfigureAwait(false);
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
