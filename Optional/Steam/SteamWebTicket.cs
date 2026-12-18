using System;
using System.Text;
using Steamworks;
using LockstepKit.Optional.Steam;

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// [H3-DSb · D11] 방 배정 관리자에 낼 Steam 웹 API 티켓 — <c>GetAuthTicketForWebApi("lockstep-room")</c>.
    ///
    /// <para>🔑 <c>GetAuthSessionTicket</c>(P2P 용)과 다른 티켓이다. 관리자는 용도 문자열 <see cref="Identity"/> 로만 확인한다
    /// (관리자 <c>-identity</c> 기본값과 같아야 한다).</para>
    /// <para>티켓은 <c>GetTicketForWebApiResponse_t</c> 콜백이 와야 유효하다 — <see cref="IsDone"/> 이 될 때까지 기다린다.
    /// 다 쓰면 <see cref="Dispose"/> 로 티켓을 취소한다.</para>
    /// <para>개발용: <see cref="lk_AllocatorDirectory.UseDevTicket"/> 이면 Steam 을 부르지 않고 <c>dev:&lt;가짜 Steam ID&gt;</c> 를 만든다
    /// (관리자 <c>-auth dev</c> 와 짝). 가짜 ID 에 프로세스 번호를 섞어 한 PC 의 에디터 + 빌드가 '같은 계정 중복'으로 막히지 않게 한다.</para>
    /// </summary>
    public sealed class lk_SteamWebTicket : IDisposable
    {
        public const string Identity = "lockstep-room";

        /// <summary>내 Steam 접속 국가(예: KR) — 관리자 주소 표(D6)를 고르는 값. Steam 이 없으면 빈 문자열.</summary>
        public static string Country => lk_SteamManager.IsInitialized ? (SteamUtils.GetIPCountry() ?? string.Empty) : string.Empty;

        public bool IsDone { get; private set; }
        public bool Ok { get; private set; }
        /// <summary>관리자에 보낼 값 — 티켓 바이트의 16진 문자열 또는 <c>dev:&lt;id&gt;</c>. 로그에 남기지 않는다.</summary>
        public string Ticket { get; private set; }
        /// <summary>실패 사유(로그용) — steam_unavailable · ticket_failed_&lt;결과&gt;</summary>
        public string Error { get; private set; }

        private HAuthTicket _handle = HAuthTicket.Invalid;
        private Callback<GetTicketForWebApiResponse_t> _callback;

        private lk_SteamWebTicket() { }

        public static lk_SteamWebTicket Request()
        {
            var t = new lk_SteamWebTicket();

            if (lk_AllocatorDirectory.UseDevTicket())
            {
                ulong baseId = lk_SteamManager.IsInitialized ? SteamUser.GetSteamID().m_SteamID : 76561190000000000UL;
                ulong pid = (ulong)System.Diagnostics.Process.GetCurrentProcess().Id;
                t.Finish(true, "dev:" + (baseId + pid % 1000000UL), "");
                return t;
            }

            if (!lk_SteamManager.IsInitialized)
            {
                t.Finish(false, null, "steam_unavailable");
                return t;
            }

            t._callback = Callback<GetTicketForWebApiResponse_t>.Create(t.OnResponse);
            t._handle = SteamUser.GetAuthTicketForWebApi(Identity);
            if (t._handle == HAuthTicket.Invalid) t.Finish(false, null, "ticket_request_failed");
            return t;
        }

        private void OnResponse(GetTicketForWebApiResponse_t cb)
        {
            if (IsDone || cb.m_hAuthTicket != _handle) return;
            if (cb.m_eResult != EResult.k_EResultOK || cb.m_cubTicket <= 0 || cb.m_rgubTicket == null)
            {
                Finish(false, null, "ticket_failed_" + cb.m_eResult);
                return;
            }

            var sb = new StringBuilder(cb.m_cubTicket * 2);
            for (int i = 0; i < cb.m_cubTicket; i++) sb.Append(cb.m_rgubTicket[i].ToString("X2"));
            Finish(true, sb.ToString(), "");
        }

        private void Finish(bool ok, string ticket, string error)
        {
            Ok = ok;
            Ticket = ticket;
            Error = error;
            IsDone = true;
        }

        /// <summary>시간 초과 등으로 기다리기를 그만둘 때 — 실패로 마무리한다.</summary>
        public void Abandon(string reason)
        {
            if (!IsDone) Finish(false, null, reason);
        }

        public void Dispose()
        {
            _callback?.Dispose();
            _callback = null;
            if (_handle != HAuthTicket.Invalid && lk_SteamManager.IsInitialized) SteamUser.CancelAuthTicket(_handle);
            _handle = HAuthTicket.Invalid;
        }
    }
}
