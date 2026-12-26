using System;
using System.Security.Cryptography;
using System.Text;

namespace LockstepKit.Protocol.Server
{
    /// <summary>
    /// 데디 서버 입장 토큰 (HMAC-SHA256 서명).
    /// 방 배정기가 발급하고 게임 서버가 공유 비밀키로 서명·만료·방 ID를 검증합니다.
    /// </summary>
    public static class JoinToken
    {
        private const string Version = "v1";
        public const int ClockSkewSec = 30;
        public const int SecretBytes = 32;

        public enum Result { Ok, Missing, Malformed, BadSignature, WrongRoom, Expired }

        public static byte[] NewSecret()
        {
            var b = new byte[SecretBytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return b;
        }

        public static string Create(byte[] secret, string roomId, string accountId, long expiresUnix)
        {
            if (secret == null || secret.Length == 0) throw new ArgumentException(nameof(secret));
            if (string.IsNullOrEmpty(roomId) || roomId.IndexOf('|') >= 0) throw new ArgumentException(nameof(roomId));
            if (string.IsNullOrEmpty(accountId) || accountId.IndexOf('|') >= 0) throw new ArgumentException(nameof(accountId));
            byte[] payload = Encoding.UTF8.GetBytes(Version + "|" + roomId + "|" + accountId + "|" + expiresUnix);
            return ToBase64Url(payload) + "." + ToBase64Url(Sign(secret, payload));
        }

        public static Result Verify(byte[] secret, string roomId, string token, long nowUnix, out string accountId)
        {
            accountId = null;
            if (string.IsNullOrEmpty(token)) return Result.Missing;
            int dot = token.IndexOf('.');
            if (dot <= 0 || dot == token.Length - 1 || token.Length > 512) return Result.Malformed;

            byte[] payload, sig;
            try
            {
                payload = FromBase64Url(token.Substring(0, dot));
                sig = FromBase64Url(token.Substring(dot + 1));
            }
            catch (FormatException) { return Result.Malformed; }

            if (!FixedTimeEquals(sig, Sign(secret, payload))) return Result.BadSignature;

            string[] parts = Encoding.UTF8.GetString(payload).Split('|');
            if (parts.Length != 4 || parts[0] != Version || !long.TryParse(parts[3], out long exp)) return Result.Malformed;
            if (parts[1] != roomId) return Result.WrongRoom;
            if (nowUnix > exp + ClockSkewSec) return Result.Expired;

            accountId = parts[2];
            return Result.Ok;
        }

        /// <summary>
        /// 멀티룸 중계서버 라우팅용: 서명 검증 전 토큰 페이로드에서 방 ID만 미리 읽습니다.
        /// 반환된 값은 신뢰하지 않으며, 실제 서명·만료·방 ID 검증은 해당 방의 <see cref="Verify"/>가 수행합니다.
        /// </summary>
        public static bool TryPeekRoomId(string token, out string roomId)
        {
            roomId = null;
            if (string.IsNullOrEmpty(token) || token.Length > 512) return false;
            int dot = token.IndexOf('.');
            if (dot <= 0 || dot == token.Length - 1) return false;
            try
            {
                byte[] payload = FromBase64Url(token.Substring(0, dot));
                string[] parts = Encoding.UTF8.GetString(payload).Split('|');
                if (parts.Length != 4 || parts[0] != Version || string.IsNullOrEmpty(parts[1])) return false;
                roomId = parts[1];
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        public static string SecretToText(byte[] secret) => Convert.ToBase64String(secret);
        public static byte[] SecretFromText(string text) => Convert.FromBase64String(text.Trim());

        private static byte[] Sign(byte[] secret, byte[] payload)
        {
            using (var h = new HMACSHA256(secret)) return h.ComputeHash(payload);
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static string ToBase64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string s)
        {
            string t = s.Replace('-', '+').Replace('_', '/');
            switch (t.Length % 4) { case 2: t += "=="; break; case 3: t += "="; break; case 1: throw new FormatException(); }
            return Convert.FromBase64String(t);
        }
    }
}
