using UnityEngine;
using Steamworks;
using LockstepKit.Core;

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// 스팀 Stats 를 카운터 저장소로 쓴다 (<see cref="lk_Telemetry.Ilk_CounterSink"/> 구현).
    ///
    /// <para>🔑 <b>밸브가 보관을 보장한다</b>는 것이 전부다. 드라이브 업로드가 실패해도
    /// 이 숫자는 남으므로 "몇 판 중 몇 번" 의 <b>분모</b>가 살아남는다.</para>
    ///
    /// <para>🔴 <b>Steamworks 관리자에 카운터를 먼저 정의</b>해야 한다
    /// (<c>matches_started</c> · <c>matches_finished</c> · <c>desync_matches</c>, 타입 INT).
    /// 정의되지 않은 이름은 <c>SetStat</c> 이 실패하고 <b>조용히 0 으로 남는다</b> —
    /// 그래서 실패를 로그로 남긴다.</para>
    ///
    /// <para>⚠️ <c>RequestCurrentStats</c> 는 최신 SDK 에서 폐기됐다(래퍼에도 바인딩이 없다).
    /// 초기화 후 자동으로 수신되므로 <c>GetStat</c> 을 바로 부른다. 다만 <b>수신 전에는
    /// <c>GetStat</c> 이 실패</b>하므로, 그때는 증가분을 버리지 않고 <b>보류했다가 다음에 합산</b>한다.</para>
    /// </summary>
    public sealed class lk_SteamStats : lk_Telemetry.Ilk_CounterSink
    {
        /// <summary>
        /// 아직 서버 값을 못 읽어 반영하지 못한 증가분.
        ///
        /// <para>🔑 이게 없으면 <b>부팅 직후의 증가가 통째로 사라진다.</b>
        /// 매치 시작은 스팀 통계 수신보다 먼저 일어날 수 있다.</para>
        /// </summary>
        private readonly System.Collections.Generic.Dictionary<string, int> _pending
            = new System.Collections.Generic.Dictionary<string, int>(4);

        public bool IsAvailable => lk_SteamManager.IsInitialized;

        public void Increment(string name, int by)
        {
            if (!IsAvailable || by == 0) return;

            if (!SteamUserStats.GetStat(name, out int current))
            {
                // 아직 서버 값을 못 받았다 — 버리지 않고 쌓아 둔다.
                _pending.TryGetValue(name, out int held);
                _pending[name] = held + by;
                return;
            }

            int total = current + by + TakePending(name);
            if (!SteamUserStats.SetStat(name, total))
            {
                Debug.LogWarning($"[SteamStats] '{name}' 설정 실패 — " +
                                 "Steamworks 관리자에 이 이름의 INT 통계가 정의돼 있는지 확인할 것");
            }
        }

        public void Flush()
        {
            if (!IsAvailable) return;

            // 보류분이 남아 있으면 지금 한 번 더 반영을 시도한다.
            if (_pending.Count > 0) RetryPending();

            if (!SteamUserStats.StoreStats())
            {
                Debug.LogWarning("[SteamStats] StoreStats 실패 — 다음 기회에 다시 시도된다");
            }
        }

        private int TakePending(string name)
        {
            if (!_pending.TryGetValue(name, out int held)) return 0;
            _pending.Remove(name);
            return held;
        }

        private void RetryPending()
        {
            // 순회 중 제거를 피하려고 키를 먼저 복사한다.
            var keys = new string[_pending.Count];
            _pending.Keys.CopyTo(keys, 0);

            for (int i = 0; i < keys.Length; i++)
            {
                string name = keys[i];
                if (!SteamUserStats.GetStat(name, out int current)) continue;   // 아직도 못 읽는다

                int held = TakePending(name);
                if (held == 0) continue;

                if (!SteamUserStats.SetStat(name, current + held))
                {
                    Debug.LogWarning($"[SteamStats] 보류분 '{name}' 반영 실패 ({held})");
                }
            }
        }
    }
}
