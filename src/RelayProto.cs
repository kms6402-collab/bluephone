using System;
using System.Security.Cryptography;
using System.Text;

namespace BluePhone
{
    /// <summary>
    /// 파란전화기 ↔ 중계 서버(BluePhoneRelay) 사이의 약속. 파란전화기(Windows · macOS)와 중계 서버가 함께 쓴다.
    ///
    /// 연결: TCP → 암호 채널(Channel, ECDH P-256 + AES-256 + HMAC) → 접속 키로 서로 확인 → 중계
    ///  · 제어 프레임 : UTF-8 JSON ('{' 로 시작)
    ///      파란전화기 → 서버 : hi · auth · announce(내 접속 정보) · ping · bye
    ///      서버 → 파란전화기 : challenge · ok/denied · peers(접속 중인 동료 목록) · peer(새로 들어옴) · gone(나감) · pong
    ///  · 데이터 프레임 : [2][상대 ID 길이 1B][상대 ID][흐름 번호 8B][op 1B][내용]
    ///      내용은 두 파란전화기가 직접 맺은 암호 채널의 암호문 → 중계 서버는 열어 볼 수 없고 받는 사람에게 넘기기만 함.
    ///      서버는 '상대 ID'를 보낸 사람 ID로 바꿔 받는 사람에게 전달한다.
    /// </summary>
    public static class RelayProto
    {
        public const int Version = 1;
        public const int DefaultPort = 9650;

        public const byte DataKind = 2;
        public const byte OpData = 0, OpClose = 1, OpUnreachable = 2;
        /// <summary>흐름을 연 쪽이 맨 처음 보내는 용도 표시 (내용 1B = Kind*). 중계 서버는 이것으로 허용 · 차단을 정하고 상대에게 넘기지 않음</summary>
        public const byte OpOpen = 3;
        /// <summary>중계 서버 → 연 쪽: 이 용도는 서버에서 막아 두었음 (내용 1B = Kind*)</summary>
        public const byte OpDenied = 4;

        /// <summary>흐름 용도: 기타(접속 알림 · 읽음 · 프로필 사진) · 쪽지 · 대화 · 파일 받기</summary>
        public const byte KindOther = 0, KindNote = 1, KindChat = 2, KindFile = 3;
        /// <summary>파일 전송을 막았을 때 파일이 아닌 흐름 하나가 넘을 수 없는 크기 (쪽지 · 대화는 이보다 훨씬 작음)</summary>
        public const long NonFileLimit = 1024 * 1024;

        public static string KindName(byte kind) =>
            kind == KindNote ? "쪽지" : kind == KindChat ? "대화" : kind == KindFile ? "파일 전송" : "이 기능";
        /// <summary>흐름을 연 쪽이 보낸 프레임 표시 (op 의 맨 위 비트)</summary>
        public const byte FromOpener = 0x80;
        /// <summary>한 데이터 프레임에 담는 최대 내용</summary>
        public const int MaxChunk = 256 * 1024;

        /// <summary>접속 키 확인 값. 키 자체는 보내지 않고, 서로 낸 난수와 이 연결만의 값(SessionId)으로 HMAC 을 만들어 비교</summary>
        public static string Proof(string key, string role, string nonce, string cnonce, string id, byte[] session)
        {
            using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(key ?? "")))
            {
                var msg = role + "|" + nonce + "|" + cnonce + "|" + id + "|" + Convert.ToBase64String(session ?? new byte[0]);
                return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes(msg)));
            }
        }

        public static string Nonce()
        {
            var b = new byte[24];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return Convert.ToBase64String(b);
        }

        /// <summary>시간 차로 알아내지 못하도록 끝까지 비교</summary>
        public static bool Same(string a, string b)
        {
            if (a == null || b == null) return false;
            var x = Encoding.UTF8.GetBytes(a); var y = Encoding.UTF8.GetBytes(b);
            int d = x.Length ^ y.Length;
            for (int i = 0; i < Math.Min(x.Length, y.Length); i++) d |= x[i] ^ y[i];
            return d == 0;
        }

        public static byte[] DataFrame(string peer, long sid, byte op, byte[] buf, int off, int count)
        {
            var id = Encoding.UTF8.GetBytes(peer ?? "");
            if (id.Length > 255) throw new ArgumentException("ID 가 너무 깁니다");
            var f = new byte[2 + id.Length + 8 + 1 + count];
            f[0] = DataKind;
            f[1] = (byte)id.Length;
            Buffer.BlockCopy(id, 0, f, 2, id.Length);
            Buffer.BlockCopy(BitConverter.GetBytes(sid), 0, f, 2 + id.Length, 8);
            f[2 + id.Length + 8] = op;
            if (count > 0) Buffer.BlockCopy(buf, off, f, 2 + id.Length + 9, count);
            return f;
        }

        /// <summary>데이터 프레임 풀기. 내용은 f[bodyOff..] </summary>
        public static bool ParseData(byte[] f, out string peer, out long sid, out byte op, out int bodyOff)
        {
            peer = null; sid = 0; op = 0; bodyOff = 0;
            if (f == null || f.Length < 2 || f[0] != DataKind) return false;
            int n = f[1];
            if (f.Length < 2 + n + 9) return false;
            peer = Encoding.UTF8.GetString(f, 2, n);
            sid = BitConverter.ToInt64(f, 2 + n);
            op = f[2 + n + 8];
            bodyOff = 2 + n + 9;
            return true;
        }
    }
}
