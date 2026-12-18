using System.Text;
using LockstepKit.Core;

namespace LockstepKit.Protocol
{
    /// <summary>
    /// 채팅 한 줄 정리 — 방 채팅(<c>ChatService</c>) · 로비 전체 채팅(<c>IGlobalChat</c>) · 데디 서버 채팅 중계(<c>ServerRoom</c>) 공용.
    ///
    /// <para>세 경로가 달라도(호스트 릴레이 · 스팀 로비 · 서버 중계) <b>화면에 그리는 규칙은 같아야 한다</b> —
    /// 한쪽만 태그를 막으면 그쪽으로 남의 화면을 깨뜨리는 줄이 들어온다. 그래서 한 곳에 둔다.</para>
    /// <para>서버·클라이언트 공용 어셈블리(LockstepKit.Protocol)에 위치합니다.</para>
    /// </summary>
    public static class ChatText
    {
        /// <summary>한 줄 최대 길이. 넘으면 잘린다 — 거부하지 않는 이유는 입력 도중 길이를 세게 하지 않으려는 것.</summary>
        public const int MaxMessageLength = 160;

        /// <summary>TMP 태그를 무력화할 때 '&lt;' 뒤에 끼우는 폭 0 공백.</summary>
        private const char ZeroWidthSpace = '​';

        /// <summary>
        /// 표시 전에 한 번 거른다.
        ///
        /// <para>🔑 <b>'&lt;' 뒤에 폭 0 공백을 끼운다.</b> TMP 는 <c>&lt;color&gt;</c> 같은 태그를 해석하므로
        /// 걸러내지 않으면 남의 채팅 한 줄로 내 화면 글자색·크기가 바뀌고, 닫히지 않은 태그 하나로
        /// 그 아래 줄들이 통째로 사라진다. 지우지 않고 끼우는 이유는 "&lt;3" 같은 정상 입력을 살리려는 것.</para>
        ///
        /// <para>비속어 가리기는 <b>맨 마지막</b>이다 — 길이 절단·제어문자 제거가 끝난 문자열을 봐야
        /// 화면에 뜨는 것과 검사한 것이 같아진다.</para>
        /// </summary>
        /// <param name="buffer">재사용 버퍼 (호출자 소유 — 매번 new 하지 않는다).</param>
        /// <param name="maskProfanity">사람이 친 말인가. 시스템 줄은 false.</param>
        public static string Sanitize(StringBuilder buffer, string raw, bool maskProfanity)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

            buffer.Clear();

            for (int i = 0; i < raw.Length && buffer.Length < MaxMessageLength; i++)
            {
                char c = raw[i];

                // 줄바꿈·탭은 한 칸 공백으로 (한 줄 레이아웃이 깨진다)
                if (c == '\n' || c == '\r' || c == '\t')
                {
                    buffer.Append(' ');
                    continue;
                }

                if (char.IsControl(c)) continue;

                buffer.Append(c);

                if (c == '<') buffer.Append(ZeroWidthSpace);
            }

            string clean = buffer.ToString().Trim();
            return maskProfanity ? WordFilter.MaskChat(clean) : clean;
        }
    }
}
