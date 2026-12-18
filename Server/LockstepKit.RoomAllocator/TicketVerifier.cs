using System.Net.Http;
using System.Text.Json;

namespace LockstepKit.RoomAllocator
{
    /// <summary>Steam 티켓 확인 결과. 성공이면 <see cref="SteamId"/>.</summary>
    public readonly record struct TicketResult(bool Ok, string SteamId, string Error);

    /// <summary>클라가 보낸 Steam 티켓을 확인해 Steam ID 를 돌려준다 (H3-DSb · D11).</summary>
    public interface ITicketVerifier
    {
        string Describe { get; }
        Task<TicketResult> VerifyAsync(string ticket);
    }

    /// <summary>
    /// [개발 전용] <c>dev:&lt;숫자 Steam ID&gt;</c> 를 그대로 믿는다 — 퍼블리셔 키 없이 로컬에서 흐름을 시험하는 용도.
    /// ⚠️ 운영에서 켜면 누구나 아무 Steam ID 로 들어온다. 시작 로그에 경고가 찍힌다.
    /// </summary>
    public sealed class DevTicketVerifier : ITicketVerifier
    {
        public string Describe => "dev (⚠️ 개발용 — 'dev:<SteamID>' 를 그대로 믿음, 운영 금지)";

        public Task<TicketResult> VerifyAsync(string ticket)
        {
            if (ticket != null && ticket.StartsWith("dev:", StringComparison.Ordinal))
            {
                string id = ticket.Substring(4);
                if (id.Length is > 0 and <= 20 && id.All(char.IsAsciiDigit)) return Task.FromResult(new TicketResult(true, id, ""));
            }
            return Task.FromResult(new TicketResult(false, "", "bad_dev_ticket"));
        }
    }

    /// <summary>
    /// Steam Web API <c>ISteamUserAuth/AuthenticateUserTicket</c> 로 확인한다 — 퍼블리셔 Web API 키가 필요하다.
    /// <para>🔑 키는 이 관리자에만 있다(D11). 키는 요청 주소가 아니라 <c>x-webapi-key</c> 헤더로 보낸다 — 주소가 어디 로그에 남아도 키는 남지 않게.
    /// 403 은 그 IP 에 속도 제한을 부르므로 재시도하지 않는다. 발급 · 허용 IP 는 <c>Docs/02_시스템/네트워크/Steam_퍼블리셔_WebAPI_키_발급_안내.md</c>.</para>
    /// <para>⚠️ 2026-11-25 기준 실제 키로 호출해 본 적 없음 — 응답 형식은 Steam 문서 기준. 키 발급 후 첫 확인 필요.</para>
    /// </summary>
    public sealed class SteamTicketVerifier : ITicketVerifier
    {
        public const string DefaultEndpoint = "https://partner.steam-api.com/ISteamUserAuth/AuthenticateUserTicket/v1/";
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        private readonly string _endpoint;
        private readonly string _key;
        private readonly string _appId;
        private readonly string _identity;

        /// <param name="endpoint">비우면 실제 Steam. 시험 때만 가짜 Steam 주소(<c>-steamapi</c>)를 넣는다.</param>
        public SteamTicketVerifier(string key, string appId, string identity, string endpoint = null)
        {
            _key = key;
            _appId = appId;
            _identity = identity;
            _endpoint = string.IsNullOrEmpty(endpoint) ? DefaultEndpoint : endpoint;
        }

        public string Describe => $"steam (appid={_appId}, identity='{_identity}'" +
                                  (_endpoint == DefaultEndpoint ? ")" : $", ⚠️ 시험용 주소 {_endpoint})");

        public async Task<TicketResult> VerifyAsync(string ticket)
        {
            // 티켓은 16진 문자열이다 — 그 밖의 글자는 주소에 넣지 않는다.
            if (string.IsNullOrEmpty(ticket) || ticket.Length > 4096 || !ticket.All(Uri.IsHexDigit))
                return new TicketResult(false, "", "bad_ticket");

            string url = $"{_endpoint}?appid={Uri.EscapeDataString(_appId)}&ticket={ticket}&identity={Uri.EscapeDataString(_identity)}";
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Add("x-webapi-key", _key);
                using var res = await _http.SendAsync(req);
                if (!res.IsSuccessStatusCode) return new TicketResult(false, "", $"steam_http_{(int)res.StatusCode}");
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var root = doc.RootElement.GetProperty("response");
                if (root.TryGetProperty("error", out var err))
                    return new TicketResult(false, "", "steam_error_" + (err.TryGetProperty("errorcode", out var c) ? c.ToString() : "?"));
                var p = root.GetProperty("params");
                if (p.TryGetProperty("result", out var r) && r.GetString() != "OK") return new TicketResult(false, "", "steam_not_ok");
                if (p.TryGetProperty("publisherbanned", out var pb) && pb.ValueKind == JsonValueKind.True) return new TicketResult(false, "", "publisher_banned");
                var sidEl = p.GetProperty("steamid");   // 문자열 또는 숫자로 올 수 있다(안내 문서 §4.2 ❓)
                string steamId = sidEl.ValueKind == JsonValueKind.Number ? sidEl.GetRawText() : sidEl.GetString();
                if (!ulong.TryParse(steamId, out _)) return new TicketResult(false, "", "steam_bad_id");
                return string.IsNullOrEmpty(steamId) ? new TicketResult(false, "", "steam_no_id") : new TicketResult(true, steamId, "");
            }
            // 예외 메시지에는 요청 정보가 섞일 수 있어 종류만 남긴다. 연결 문제와 응답 형식 문제를 나눠 운영에서 원인을 바로 가른다.
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return new TicketResult(false, "", e is TaskCanceledException ? "steam_timeout" : "steam_unreachable");
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // 응답 형식이 예상(키 발급 안내 §4.2)과 다르다 — 키 발급 뒤 첫 호출에서 이게 나오면 형식부터 확인
                return new TicketResult(false, "", "steam_bad_response");
            }
        }
    }
}
