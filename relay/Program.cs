using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BluePhone
{
    /// <summary>파란전화기 중계 서버 — 콘솔판 (Linux 서비스 · 명령줄용). 본체는 Server.cs</summary>
    static class Program
    {
        static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";

        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            if (Config.Has(args, "--help", "-h", "/?")) { Help(); return 0; }
            if (Config.Has(args, "--version", "-v")) { Console.WriteLine(Version); return 0; }
            if (Config.Has(args, "--gen-key")) { Console.WriteLine(Config.NewKey()); return 0; }

            Config cfg;
            try { cfg = Config.Load(args, Path.Combine(AppContext.BaseDirectory, "relay.json")); }
            catch (Exception ex) { Console.Error.WriteLine("설정 오류: " + ex.Message); return 2; }

            if (Config.Has(args, "--health")) return Health(cfg.Port).GetAwaiter().GetResult();
            if (Config.Has(args, "--init"))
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
            if (OperatingSystem.IsWindows())
            {
                void Title() { try { Console.Title = $"파란전화기 중계 서버 v{Version} · 포트 {cfg.Port} · 접속 {server.ClientCount}명"; } catch { } }
                server.Changed += Title; Title();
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

            var exe = Environment.ProcessPath;
            if (exe != null && Path.GetFileName(exe).StartsWith("BluePhoneRelay", StringComparison.OrdinalIgnoreCase))
            {
                RelayUpdater.Cleanup(exe);
                if (cfg.AutoUpdate && !Config.Has(args, "--no-update")) _ = Task.Run(() => UpdateLoop(server, exe, args));
            }
            Console.WriteLine(cfg.AutoUpdate ? "  자동 업데이트: 켜짐 (끄려면 relay.json 의 autoUpdate 를 false 로)" : "  자동 업데이트: 꺼짐");

            var quit = new ManualResetEventSlim();
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; quit.Set(); };
            AppDomain.CurrentDomain.ProcessExit += (s, e) => quit.Set();
            quit.Wait();
            server.Stop();
            return 0;
        }

        /// <summary>2분 뒤, 이후 6시간마다 새 버전 확인 → 받아서 바꾸고 다시 시작 (systemd 아래에서는 끝내면 자동으로 다시 시작됨)</summary>
        static async Task UpdateLoop(RelayServerHost server, string exe, string[] args)
        {
            await Task.Delay(TimeSpan.FromMinutes(2));
            bool warned = false;
            while (true)
            {
                try
                {
                    var r = await RelayUpdater.Check(Version);
                    warned = false;
                    if (r != null)
                    {
                        await RelayUpdater.Install(r, exe, Version);
                        Console.WriteLine($"업데이트: v{Version} → v{r.Version} — 다시 시작합니다");
                        server.Stop();
                        if (Environment.GetEnvironmentVariable("INVOCATION_ID") == null) RelayUpdater.Relaunch(exe, args);
                        Environment.Exit(0);
                    }
                }
                catch
                {
                    // 외부 통신이 막혀 있어도 중계는 그대로 — 처음 실패했을 때 한 번만 수동 업데이트 방법을 알려 줌
                    if (!warned)
                    {
                        warned = true;
                        Console.WriteLine($"자동 업데이트: {RelayUpdater.LastError} — 중계는 그대로 동작합니다.");
                        Console.WriteLine($"  새 버전은 인터넷이 되는 PC에서 {RelayUpdater.ReleasesUrl} 의 linux-x64.tar.gz 를 받아 옮긴 뒤 sudo bash install.sh 포트 로 설치하세요.");
                    }
                }
                await Task.Delay(TimeSpan.FromHours(6));
            }
        }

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
  --no-update        자동 업데이트 하지 않음 (relay.json 의 autoUpdate 를 false 로 둔 것과 같음)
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
                var req = Encoding.ASCII.GetBytes("GET /health HTTP/1.0\r\nHost: localhost\r\n\r\n");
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
}
