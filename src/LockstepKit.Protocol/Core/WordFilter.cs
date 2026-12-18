using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using LockstepKit.Core;

namespace LockstepKit.Protocol
{
    /// <summary>
    /// 비속어(금칙어) 판정. 목록은 <c>StreamingAssets/Banned/*.ndt</c> 두 개다.
    ///
    /// <code>
    ///   common_banned_words.ndt     → 채팅 (걸린 부분만 '*' 로 가린다)
    ///   common_banned_nickname.ndt  → 로비 유저명 (걸리면 호스트 생성·입장을 막는다)
    /// </code>
    ///
    /// ── 왜 StreamingAssets 인가 ────────────────────────────────────────
    /// <c>.ndt</c> 는 Unity 가 아는 확장자가 아니라 <b>Resources 에 넣어도 TextAsset 이 되지 않는다</b>
    /// (빌드에 아예 안 실린다). StreamingAssets 는 파일이 <b>그대로</b> 복사되므로 확장자를 바꾸지 않아도 되고,
    /// 목록이 갱신됐을 때 <b>빌드 없이 파일만 교체</b>할 수 있다 — 금칙어 목록에는 이게 크다.
    ///
    /// ⚠️ <b>표시 전용이다. 시뮬레이션은 이 클래스를 절대 부르지 않는다.</b>
    ///    목록 파일이 클라마다 다를 수 있으므로(교체 가능하다는 것이 곧 그 뜻이다)
    ///    sim 분기에 쓰면 그 자리에서 desync 다. 채팅·유저명은 sim 밖이라 안전하다.
    ///
    /// ── 판정 규칙 ──────────────────────────────────────────────────────
    /// · <b>대소문자 무시</b> — 목록에 <c>C8</c> 과 <c>c밸</c> 이 섞여 있다.
    /// · <b>영문/숫자로 시작·끝나는 항목은 단어 경계를 요구</b>한다 (정규식 <c>\b</c> 와 같은 규칙).
    ///   이게 없으면 <c>anal</c> 이 "analysis" 를, <c>cock</c> 이 "cocktail" 을, <c>butt</c> 가 "button" 을
    ///   때린다 — 셋 다 목록에 실제로 들어 있다. 한글 항목은 조사가 붙으므로 경계를 요구하지 않는다.
    /// · 유저명은 <b>공백을 지운 형태도</b> 함께 본다 ("씨 발"). 채팅은 보지 않는다 —
    ///   공백을 지우면 "각씨 발음" 처럼 <b>멀쩡한 두 단어가 붙어</b> 엉뚱한 곳이 가려진다.
    ///   유저명은 한 덩어리라 그 위험이 없다.
    ///
    /// ── 목록을 못 읽으면 통과시킨다 ────────────────────────────────────
    /// 파일이 없거나 깨졌을 때 전부 막으면 <b>아무도 방을 못 만든다</b>. 경고만 남기고 무동작이 된다.
    /// </summary>
    public static class WordFilter
    {
        #region 상수

        /// <summary>채팅에서 걸린 글자를 덮는 문자.</summary>
        public const char MaskChar = '*';

        private const string FolderName = "Banned";

        /// <summary>
        /// 목록 폴더(<c>Banned/</c>)가 들어 있는 기준 폴더. 받는 쪽이 꽂는다 —
        /// Unity = <c>Application.streamingAssetsPath</c> (<c>ProtocolUnityBinding</c>) · 서버 = 서버 프로그램 폴더.
        /// 공용 어셈블리는 Unity 를 참조하지 않아 직접 읽지 못한다 (H3-DSc 2-0). 비어 있으면 필터 무동작 + 경고.
        /// </summary>
        public static string BaseDirectory { get; set; }
        private const string ChatListFile = "common_banned_words.ndt";
        private const string NameListFile = "common_banned_nickname.ndt";

        #endregion

        #region 목록 한 벌

        /// <summary>
        /// 금칙어 한 벌. <b>첫 글자로 버킷을 나눈다</b> — 목록이 7천 줄이라
        /// 전수 비교하면 한 줄 채팅에 백만 번을 돈다. 버킷을 나누면 자리당 수십 번이다.
        /// </summary>
        private sealed class BannedList
        {
            private readonly Dictionary<char, List<string>> _buckets = new Dictionary<char, List<string>>(256);

            public int Count { get; private set; }
            public bool IsEmpty => Count == 0;

            /// <summary>소문자로 접어 담는다. 빈 항목은 버린다 — 담으면 <b>모든 문자열에 매칭</b>된다.</summary>
            public void Add(string word)
            {
                if (string.IsNullOrEmpty(word)) return;

                string lowered = word.ToLowerInvariant();
                char key = lowered[0];

                if (!_buckets.TryGetValue(key, out var bucket))
                {
                    bucket = new List<string>(8);
                    _buckets[key] = bucket;
                }

                bucket.Add(lowered);
                Count++;
            }

            /// <summary>
            /// 버킷을 <b>긴 것부터</b> 정렬한다. 같은 자리에서 여럿이 걸릴 때 긴 쪽을 집어야
            /// 가려지는 범위가 제대로 덮인다 ("씨발놈" 이 목록에 있는데 "씨발" 만 가리지 않도록).
            /// </summary>
            public void Optimize()
            {
                foreach (var bucket in _buckets.Values)
                    bucket.Sort((a, b) => b.Length.CompareTo(a.Length));
            }

            /// <summary><paramref name="index"/> 자리에서 시작하는 금칙어가 있으면 그 길이를 준다.</summary>
            public bool TryMatchAt(string text, int index, out int length)
            {
                length = 0;

                if (!_buckets.TryGetValue(char.ToLowerInvariant(text[index]), out var bucket))
                    return false;

                for (int i = 0; i < bucket.Count; i++)
                {
                    string word = bucket[i];
                    if (!MatchesAt(text, index, word)) continue;

                    length = word.Length;
                    return true;
                }

                return false;
            }
        }

        #endregion

        #region 상태

        private static BannedList _chatList;
        private static BannedList _nameList;
        private static bool _loaded;

        /// <summary>목록을 읽었는가 (진단용).</summary>
        public static bool IsLoaded => _loaded;

        /// <summary>읽어 들인 채팅 금칙어 수 (진단용).</summary>
        public static int ChatWordCount => _chatList?.Count ?? 0;

        /// <summary>읽어 들인 유저명 금칙어 수 (진단용).</summary>
        public static int NameWordCount => _nameList?.Count ?? 0;

        #endregion

        #region 공개 API

        /// <summary>
        /// 목록을 미리 읽어 둔다. <b>로비를 열 때 한 번</b> 부른다 —
        /// 첫 채팅에서 1만 5천 줄을 파싱하면 그 프레임이 튄다.
        /// </summary>
        public static void Preload() => EnsureLoaded();

        /// <summary>
        /// 채팅 한 줄에서 금칙어를 <see cref="MaskChar"/> 로 덮는다.
        /// 걸린 게 없으면 <b>받은 문자열을 그대로</b> 돌려준다 (할당 0 — 대부분의 줄이 이 경로다).
        /// </summary>
        public static string MaskChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            EnsureLoaded();
            if (_chatList.IsEmpty) return text;

            StringBuilder sb = null;
            int i = 0;

            while (i < text.Length)
            {
                if (_chatList.TryMatchAt(text, i, out int length))
                {
                    // 첫 적중에서만 버퍼를 만든다.
                    if (sb == null)
                    {
                        sb = new StringBuilder(text.Length);
                        sb.Append(text, 0, i);
                    }

                    sb.Append(MaskChar, length);
                    i += length;
                    continue;
                }

                sb?.Append(text[i]);
                i++;
            }

            return sb == null ? text : sb.ToString();
        }

        /// <summary>
        /// 유저명으로 쓸 수 있는가. 걸리면 <c>false</c> + 걸린 단어를 준다
        /// (<b>로그 전용</b>이다 — 화면에 그대로 뿌리면 금칙어를 UI 가 대신 출력하는 꼴이 된다).
        /// </summary>
        public static bool IsNicknameAllowed(string name, out string matchedWord)
        {
            matchedWord = null;

            if (string.IsNullOrEmpty(name)) return true;

            EnsureLoaded();
            if (_nameList.IsEmpty) return true;

            if (TryFind(_nameList, name, out matchedWord)) return false;

            // 공백 우회("씨 발"). 지울 공백이 없으면 null 이 와서 다시 볼 것도 없다.
            string packed = RemoveWhitespace(name);
            if (packed != null && TryFind(_nameList, packed, out matchedWord)) return false;

            return true;
        }

        #endregion

        #region 매칭

        private static bool TryFind(BannedList list, string text, out string matchedWord)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (!list.TryMatchAt(text, i, out int length)) continue;

                matchedWord = text.Substring(i, length);
                return true;
            }

            matchedWord = null;
            return false;
        }

        /// <summary>
        /// <paramref name="index"/> 부터가 <paramref name="lowered"/>(소문자로 접힌 금칙어)와 같은가.
        /// 비교하면서 원문을 소문자로 접는다 — 줄마다 소문자 사본을 만들지 않으려는 것.
        /// </summary>
        private static bool MatchesAt(string text, int index, string lowered)
        {
            if (index + lowered.Length > text.Length) return false;

            for (int k = 0; k < lowered.Length; k++)
            {
                if (char.ToLowerInvariant(text[index + k]) != lowered[k]) return false;
            }

            // 단어 경계 — 금칙어 <b>자신의</b> 끝이 영문/숫자일 때만 따진다 (정규식 \b 와 같은 규칙).
            // '!' 같은 기호 항목은 앞뒤가 무엇이든 걸려야 하므로 여기서 걸러지면 안 된다.
            if (IsWordChar(lowered[0]) && index > 0 && IsWordChar(text[index - 1]))
                return false;

            int after = index + lowered.Length;
            if (IsWordChar(lowered[lowered.Length - 1]) && after < text.Length && IsWordChar(text[after]))
                return false;

            return true;
        }

        /// <summary>
        /// 경계 판정에 쓰는 "단어 문자". <b>ASCII 영숫자만</b>이다 —
        /// 한글까지 넣으면 "fuck하지마" 처럼 한글이 바로 붙은 경우를 놓친다.
        /// </summary>
        private static bool IsWordChar(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
        }

        /// <summary>공백을 지운 사본. 지울 게 없으면 <c>null</c> (재검사를 건너뛴다).</summary>
        private static string RemoveWhitespace(string text)
        {
            bool hasWhitespace = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (!char.IsWhiteSpace(text[i])) continue;
                hasWhitespace = true;
                break;
            }

            if (!hasWhitespace) return null;

            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsWhiteSpace(text[i])) continue;
                sb.Append(text[i]);
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        #endregion

        #region 로드

        private static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;                     // 실패해도 다시 시도하지 않는다 (매 줄 파일을 두드리지 않게)

            _chatList = LoadList(ChatListFile);
            _nameList = LoadList(NameListFile);

            KitLog.Info(LogCategory.Data,
                $"[WordFilter] 금칙어 목록 로드 — 채팅 {ChatWordCount}개 · 유저명 {NameWordCount}개");
        }

        /// <summary>
        /// <c>.ndt</c> 한 벌을 읽는다.
        ///
        /// <para>포맷은 탭으로 나뉜 텍스트다. 앞머리에 <c>NVER:</c> · <c>[Table]</c> · <c>#map</c> 같은
        /// 헤더가 붙고, 그 뒤가 <c>번호 TAB 단어</c> 다. <b>번호 자리가 숫자인 줄만</b> 데이터로 본다 —
        /// 헤더 줄 수를 세어 건너뛰면 파일마다 줄 수가 달라(실제로 두 파일이 한 줄 다르다) 어긋난다.</para>
        ///
        /// <para>인코딩은 UTF-16 LE(BOM) 이지만 BOM 으로 자동 판별하므로, 나중에 UTF-8 로 다시 저장해도 읽힌다.</para>
        /// </summary>
        private static BannedList LoadList(string fileName)
        {
            var list = new BannedList();
            string path = ResolvePath(fileName);

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                // 목록이 없으면 필터는 무동작이 된다 — 막아 버리면 로비 자체를 못 쓴다.
                KitLog.Warning(LogCategory.Data,
                    $"[WordFilter] 금칙어 파일이 없어 해당 필터가 동작하지 않습니다 — {path}");
                return list;
            }

            try
            {
                using (var reader = EncodingHelper.CreateUTF8Reader(path))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        int tab = line.IndexOf('\t');
                        if (tab <= 0) continue;

                        if (!IsAllDigits(line, 0, tab)) continue;   // 헤더 줄

                        list.Add(line.Substring(tab + 1).Trim());
                    }
                }
            }
            catch (Exception e)
            {
                KitLog.Error(LogCategory.Data,
                    $"[WordFilter] 금칙어 파일을 읽지 못했습니다 → 해당 필터 무동작: {path}\n{e.Message}");
                return new BannedList();
            }

            list.Optimize();
            return list;
        }

        private static bool IsAllDigits(string text, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (text[i] < '0' || text[i] > '9') return false;
            }
            return true;
        }

        private static string ResolvePath(string fileName)
        {
            if (string.IsNullOrEmpty(BaseDirectory)) return null;   // 아직 아무도 꽂지 않음 → 경고 후 무동작
            try { return Path.Combine(BaseDirectory, FolderName, fileName); }
            catch { return null; }
        }

        #endregion
    }
}
