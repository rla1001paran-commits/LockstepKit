using System.Text;
using UnityEngine;
using Steamworks;
using LockstepKit.Core;   // lk_CloudStorage · lk_DebugLogger

namespace LockstepKit.Optional.Steam
{
    /// <summary>
    /// 스팀 클라우드를 계정 단위 저장소로 쓴다 (<see cref="lk_CloudStorage.Ilk_Backend"/> 구현).
    ///
    /// <para>── 무엇을 푸는가 ──────────────────────────────────────────────
    /// <c>persistentDataPath</c> 는 PC 단위라 자리를 옮기면 값이 초기화된다.
    /// 제보 코드는 <b>이력이 갈리고</b>(같은 사람의 제보가 두 사람이 된다),
    /// 유저명은 다시 입력해야 한다. 스팀 클라우드는 계정 단위라 이걸 그대로 해결한다.</para>
    ///
    /// <para>🔑 <b>우리가 동기화를 구현하지 않는다.</b> 스팀 클라이언트가 알아서 올리고 내린다.
    /// 여기서는 읽고 쓰기만 한다.</para>
    ///
    /// <para>🔴 <b>Steamworks 설정이 선행이다.</b> 파트너 사이트에서 앱의 Steam 클라우드를 켜고
    /// 바이트/파일 수 쿼터를 잡은 뒤 <b>게시</b>해야 한다. 꺼져 있으면 <see cref="IsAvailable"/> 이
    /// 거짓이 되어 <b>조용히 아무 일도 일어나지 않는다</b> — 그래서 초기화 때 이유를 로그로 남긴다.</para>
    ///
    /// <para>⚠️ <b>오토클라우드(경로 지정)는 쓰지 않는다.</b> 경로를 지정하면
    /// <c>persistentDataPath</c> 가 통째로 올라가 PC 종속인 디버그 설정
    /// (<c>lk_DebugUser.json</c>)과 크래시 마커(<c>trace_mark.txt</c>)까지 따라다닌다.</para>
    /// </summary>
    public sealed class lk_SteamCloudStorage : lk_CloudStorage.Ilk_Backend
    {
        /// <summary>설정 JSON 은 수백 바이트다. 그보다 크면 우리 파일이 아니라고 본다.</summary>
        private const int MaxBytes = 4 * 1024;

        public bool IsAvailable
        {
            get
            {
                if (!lk_SteamManager.IsInitialized) return false;

                // 🔑 둘 다 참이어야 실제로 동기화된다.
                //   App  — 파트너 사이트에서 켜는 값 (우리가 통제)
                //   계정 — 유저가 스팀 설정에서 끌 수 있는 값 (통제 불가)
                return SteamRemoteStorage.IsCloudEnabledForApp()
                       && SteamRemoteStorage.IsCloudEnabledForAccount();
            }
        }

        public string Read(string fileName)
        {
            if (!IsAvailable) return null;
            if (!SteamRemoteStorage.FileExists(fileName)) return null;

            int size = SteamRemoteStorage.GetFileSize(fileName);
            if (size <= 0 || size > MaxBytes)
            {
                Debug.LogWarning($"[SteamCloud] '{fileName}' 크기가 이상하다 ({size}B) — 무시한다");
                return null;
            }

            var buffer = new byte[size];
            int read = SteamRemoteStorage.FileRead(fileName, buffer, size);
            if (read != size)
            {
                Debug.LogWarning($"[SteamCloud] '{fileName}' 읽기 실패 ({read}/{size}B)");
                return null;
            }

            return Encoding.UTF8.GetString(buffer, 0, read);
        }

        public bool Write(string fileName, string content)
        {
            if (!IsAvailable || string.IsNullOrEmpty(content)) return false;

            var bytes = Encoding.UTF8.GetBytes(content);
            if (bytes.Length > MaxBytes)
            {
                Debug.LogWarning($"[SteamCloud] '{fileName}' 이 너무 크다 ({bytes.Length}B) — 올리지 않는다");
                return false;   // 크기 문제는 재시도해도 같다
            }

            if (SteamRemoteStorage.FileWrite(fileName, bytes, bytes.Length)) return true;

            // 🔑 부팅 직후에는 <b>정상적으로도 한 번 실패</b>한다(클라우드 상태 수신 전).
            //   그래서 경고 수준을 낮추고 재시도에 맡긴다 — 예전엔 여기서 끝나 영영 안 올라갔다.
            lk_DebugLogger.Log(lk_LogCat.Core,
                $"[SteamCloud] '{fileName}' 쓰기 보류 — 잠시 뒤 다시 시도한다");
            return false;
        }

        /// <summary>
        /// 왜 클라우드를 못 쓰는지 사람이 읽는 형태로. 초기화 로그에 쓴다.
        ///
        /// <para>🔑 이 구분이 없으면 "PC 마다 값이 다르다" 는 제보를 받았을 때
        /// <b>우리 설정 문제인지 그 사람 설정 문제인지</b> 물어봐야 한다.</para>
        /// </summary>
        public static string DescribeAvailability()
        {
            if (!lk_SteamManager.IsInitialized) return "스팀 미초기화";
            if (!SteamRemoteStorage.IsCloudEnabledForApp()) return "앱 클라우드 꺼짐(Steamworks 설정)";
            if (!SteamRemoteStorage.IsCloudEnabledForAccount()) return "계정 클라우드 꺼짐(유저 설정)";
            return "사용 가능";
        }
    }
}
