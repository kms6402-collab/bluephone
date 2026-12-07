using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace BluePhone
{
    using Packet = Dictionary<string, object>;

    /// <summary>
    /// 중계 서버 자동 업데이트 — 파란전화기와 같은 GitHub 릴리스에서 중계 서버 파일을 찾아 받는다.
    ///   Windows: BluePhoneRelay-v1.2.0-win.exe      Linux: BluePhoneRelay-v1.2.0-linux-x64
    /// 받은 파일은 SHA-256(.sha256)으로 확인한 뒤 실행 중인 파일과 바꾸고 다시 시작한다.
    /// </summary>
    static class RelayUpdater
    {
        public const string Repo = "kms6402-collab/bluephone";
        static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        static string Suffix => IsWindows ? "-win.exe" : "-linux-x64";

        public sealed class Release { public Version Version; public string Url, ShaUrl, Name; }

        static HttpClient NewClient(string ver)
        {
#if NETFRAMEWORK
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
#endif
            var h = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            h.DefaultRequestHeaders.UserAgent.ParseAdd("BluePhoneRelay-Updater/" + ver);
            return h;
        }

        /// <summary>시험용: BLUEPHONE_UPDATE_HOST 로 업데이트 서버를 바꿔 외부 통신이 막힌 상황을 재현</summary>
        static string ApiHost => Environment.GetEnvironmentVariable("BLUEPHONE_UPDATE_HOST") ?? "api.github.com";

        public static string ReleasesUrl => $"https://github.com/{Repo}/releases/latest";

        /// <summary>마지막으로 확인에 성공한 때 · 연결하지 못하기 시작한 때 (외부 통신이 막힌 곳 안내용)</summary>
        public static DateTime? LastOk { get; private set; }
        public static DateTime? FailSince { get; private set; }
        public static string LastError { get; private set; }

        /// <summary>새 버전이 있으면 그 정보, 없으면 null. 결과(성공 · 실패)를 기록함</summary>
        public static async Task<Release> Check(string current)
        {
            try
            {
                var r = await CheckCore(current).ConfigureAwait(false);
                LastOk = DateTime.Now; FailSince = null; LastError = null;
                return r;
            }
            catch (Exception ex)
            {
                if (FailSince == null) FailSince = DateTime.Now;
                LastError = ex is HttpRequestException || ex is TaskCanceledException || ex is WebException
                    ? "업데이트 서버(github.com)에 연결할 수 없습니다" : ex.Message;
                throw;
            }
        }

        static async Task<Release> CheckCore(string current)
        {
            using (var h = NewClient(current))
            {
                var json = await h.GetStringAsync($"https://{ApiHost}/repos/{Repo}/releases/latest").ConfigureAwait(false);
                var rel = Store.Json.Deserialize<Packet>(json);
                if (rel == null || !rel.TryGetValue("assets", out var a) || !(a is IEnumerable assets)) return null;
                var rx = new Regex("^BluePhoneRelay-v(\\d+\\.\\d+\\.\\d+)" + Regex.Escape(Suffix) + "$", RegexOptions.IgnoreCase);
                Release best = null;
                var urls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in assets)
                    if (o is Packet asset && NetService.Str(asset, "name") is string n && NetService.Str(asset, "browser_download_url") is string u)
                        urls[n] = u;
                foreach (var kv in urls)
                {
                    var m = rx.Match(kv.Key);
                    if (!m.Success || !urls.TryGetValue(kv.Key + ".sha256", out var sha)) continue;
                    var v = Version.Parse(m.Groups[1].Value);
                    if (best == null || v > best.Version) best = new Release { Version = v, Url = kv.Value, ShaUrl = sha, Name = kv.Key };
                }
                if (best == null || !Version.TryParse(current, out var cur) || best.Version <= cur) return null;
                return best;
            }
        }

        /// <summary>받아서 확인한 뒤 실행 파일을 바꿈. 바꾼 실행 파일 경로를 돌려줌 (이름은 그대로)</summary>
        public static async Task<string> Install(Release r, string exe, string current)
        {
            using (var h = NewClient(current))
            {
                var data = await h.GetByteArrayAsync(r.Url).ConfigureAwait(false);
                var shaText = await h.GetStringAsync(r.ShaUrl).ConfigureAwait(false);
                var want = shaText.Trim().Split(' ', '\t')[0].ToLowerInvariant();
                string got;
                using (var sha = SHA256.Create()) got = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                if (got != want) throw new InvalidDataException("받은 파일의 해시가 맞지 않습니다.");

                var fresh = exe + ".new";
                File.WriteAllBytes(fresh, data);
#if !NETFRAMEWORK
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(fresh, File.GetUnixFileMode(exe) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
#endif
                // 실행 중인 파일은 지울 수 없지만 이름은 바꿀 수 있음 → 옛 파일은 .old 로 두고 다음 실행 때 정리
                var old = exe + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(exe, old);
                try { File.Move(fresh, exe); }
                catch { File.Move(old, exe); throw; }
                return exe;
            }
        }

        /// <summary>지난 업데이트에서 남은 .old · .new 파일 정리</summary>
        public static void Cleanup(string exe)
        {
            foreach (var f in new[] { exe + ".old", exe + ".new" })
                for (int i = 0; i < 10 && File.Exists(f); i++)
                {
                    try { File.Delete(f); } catch { System.Threading.Thread.Sleep(500); }
                }
        }

        /// <summary>같은 인수로 새 버전을 실행</summary>
        public static void Relaunch(string exe, IEnumerable<string> args)
        {
            var list = new List<string>();
            foreach (var a in args) list.Add(a.IndexOf(' ') >= 0 || a.Length == 0 ? "\"" + a + "\"" : a);
            Process.Start(new ProcessStartInfo(exe, string.Join(" ", list)) { UseShellExecute = false });
        }
    }
}
