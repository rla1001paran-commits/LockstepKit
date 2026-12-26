using System;
using System.Collections.Generic;
using LockstepKit.Playtest.Rendering;

namespace LockstepKit.Playtest
{
    public enum CutsceneEventKind : byte
    {
        CameraMove = 0,      // 목표 카메라 위치·거리·피치·요로 부드럽게 이동
        SpawnWave = 1,       // 특정 진영 부대 소환 (연출용)
        OrderMove = 2,       // 특정 진영 전투 유닛 이동 명령
        OrderAttackMove = 3, // 특정 진영 전투 유닛 공격이동 명령
        DeploySiege = 4,     // 시즈 탱크 일제 시즈 모드 전개
        Finish = 5,          // 컷신 종료
    }

    public struct CutsceneEvent
    {
        public float TriggerSec;
        public CutsceneEventKind Kind;
        public float CamX, CamZ, CamDist, CamPitch, CamYaw;
        public float LerpSpeed;
        public int PlayerId;
        public UnitKind UnitKind;
        public int Count;
        public int WorldXmm, WorldYmm;
        public bool Fired;
    }

    /// <summary>
    /// 대사 없는 순수 인게임 유닛 행동 + 카메라 애니메이션 기반 캠페인 시퀀스 이벤트 연출기.
    /// - 전용 캠페인 맵(CanyonOutpost)에서 시네마틱 레터박스와 함께 타임라인 이벤트를 순차 실행합니다.
    /// </summary>
    public sealed class CampaignCutsceneSequencer
    {
        private readonly List<CutsceneEvent> _events = new List<CutsceneEvent>(24);

        public bool IsActive { get; private set; }
        public float ElapsedSec { get; private set; }
        public float DurationSec { get; private set; } = 19.0f;
        public float Letterbox01 { get; private set; }

        // 현재 보간 목표 카메라
        private float _tgtCamX = 128f, _tgtCamZ = 60f, _tgtDist = 32f, _tgtPitch = 40f, _tgtYaw = 0f;
        private float _camSpeed = 1.8f;

        public void Start(PlaytestRtsSystem rts, OpenGlViewport glView)
        {
            _events.Clear();
            ElapsedSec = 0f;
            Letterbox01 = 0f;
            IsActive = true;

            // 캠페인 전용 맵(협곡 전초기지) 세팅: P1(테란 수비) vs P2(프로토스) + P3(저그) 연합 침공!
            rts.ActivePlayerCount = 3;
            rts.SelectedMap = MapKind.CanyonOutpost;
            rts.ConfiguredRaces[1] = RaceKind.Terran;
            rts.ConfiguredRaces[2] = RaceKind.Protoss;
            rts.ConfiguredRaces[3] = RaceKind.Zerg;
            rts.ConfiguredTeams[1] = 1;
            rts.ConfiguredTeams[2] = 2;
            rts.ConfiguredTeams[3] = 2;
            rts.SimAiPlayerMask = 0; // 컷신 중에는 시퀀스 이벤트가 연출 제어
            rts.ResetForSimulation();

            // 초기 북쪽 전초기지 수비군 배치 (테란 커맨드센터 + 터렛 + 배럭 + 마린·시즈탱크)
            rts.SpawnUnit(1, UnitKind.Barracks, 114_000, 58_000);
            rts.SpawnUnit(1, UnitKind.Factory, 142_000, 58_000);
            rts.SpawnUnit(1, UnitKind.Turret, 112_000, 78_000);
            rts.SpawnUnit(1, UnitKind.Turret, 144_000, 78_000);

            for (int i = 0; i < 6; i++)
                rts.SpawnUnit(1, UnitKind.Marine, 116_000 + i * 4_500, 74_000);
            rts.SpawnUnit(1, UnitKind.Medic, 124_000, 71_000);
            rts.SpawnUnit(1, UnitKind.Medic, 132_000, 71_000);
            rts.SpawnUnit(1, UnitKind.SiegeTank, 118_000, 80_000);
            rts.SpawnUnit(1, UnitKind.SiegeTank, 128_000, 82_000);
            rts.SpawnUnit(1, UnitKind.SiegeTank, 138_000, 80_000);

            // 남서 프로토스 선봉대 & 남동 저그 선봉대 초기 배치
            for (int i = 0; i < 5; i++)
                rts.SpawnUnit(2, UnitKind.Zealot, 96_000 + i * 3_500, 174_000);
            for (int i = 0; i < 4; i++)
                rts.SpawnUnit(2, UnitKind.Dragoon, 98_000 + i * 4_200, 180_000);
            rts.SpawnUnit(2, UnitKind.HighTemplar, 104_000, 184_000);

            for (int i = 0; i < 8; i++)
                rts.SpawnUnit(3, UnitKind.Zergling, 148_000 + (i % 4) * 3_000, 172_000 + (i / 4) * 3_200);
            for (int i = 0; i < 4; i++)
                rts.SpawnUnit(3, UnitKind.Hydralisk, 146_000 + i * 4_000, 178_000);

            // ── 타임라인 시퀀스 이벤트 등록 (대사 없음 · 순수 카메라 + 유닛 액션!) ──
            // Scene 1 (0.0s): 북쪽 테란 고지대 요새 저공 패닝 & 시즈 탱크 전개
            _tgtCamX = 128f; _tgtCamZ = 66f; _tgtDist = 30f; _tgtPitch = 36f; _tgtYaw = -16f; _camSpeed = 1.6f;
            if (glView != null)
            {
                glView.CamX = 120f; glView.CamZ = 56f; glView.CamDist = 26f; glView.CamPitchDeg = 34f; glView.CamYawDeg = -22f;
                glView.UpdateCameraMatrices();
            }
            Add(0.2f, CutsceneEventKind.CameraMove, camX: 128f, camZ: 78f, dist: 33f, pitch: 40f, yaw: 10f, speed: 1.1f);
            Add(1.4f, CutsceneEventKind.DeploySiege, playerId: 1);
            Add(2.2f, CutsceneEventKind.SpawnWave, playerId: 1, unitKind: UnitKind.Wraith, count: 3, wx: 128_000, wy: 56_000);
            Add(2.5f, CutsceneEventKind.OrderMove, playerId: 1, unitKind: UnitKind.Wraith, wx: 128_000, wy: 108_000);

            // Scene 2 (4.5s): 남쪽 협곡으로 카메라 글라이드 — 프로토스 & 저그 협공 진군!
            Add(4.5f, CutsceneEventKind.CameraMove, camX: 128f, camZ: 162f, dist: 40f, pitch: 42f, yaw: -12f, speed: 1.5f);
            Add(5.0f, CutsceneEventKind.OrderAttackMove, playerId: 2, wx: 128_000, wy: 96_000);
            Add(5.2f, CutsceneEventKind.OrderAttackMove, playerId: 3, wx: 128_000, wy: 96_000);
            Add(6.2f, CutsceneEventKind.SpawnWave, playerId: 3, unitKind: UnitKind.Mutalisk, count: 4, wx: 168_000, wy: 178_000);
            Add(6.5f, CutsceneEventKind.OrderAttackMove, playerId: 3, unitKind: UnitKind.Mutalisk, wx: 128_000, wy: 84_000);

            // Scene 3 (9.0s): 협곡 중앙 격돌 클로즈업 트래킹 (시즈 포격 + 스톰 + 공간왜곡!)
            Add(9.0f, CutsceneEventKind.CameraMove, camX: 128f, camZ: 118f, dist: 36f, pitch: 46f, yaw: 14f, speed: 1.4f);
            Add(10.5f, CutsceneEventKind.SpawnWave, playerId: 1, unitKind: UnitKind.Battlecruiser, count: 1, wx: 128_000, wy: 44_000);
            Add(10.8f, CutsceneEventKind.OrderAttackMove, playerId: 1, unitKind: UnitKind.Battlecruiser, wx: 128_000, wy: 124_000);
            Add(12.2f, CutsceneEventKind.SpawnWave, playerId: 2, unitKind: UnitKind.Carrier, count: 1, wx: 86_000, wy: 190_000);
            Add(12.5f, CutsceneEventKind.OrderAttackMove, playerId: 2, unitKind: UnitKind.Carrier, wx: 128_000, wy: 118_000);

            // Scene 4 (14.8s): 웅장한 줌아웃 오르빗 → 플레이어 조작 전환
            Add(14.8f, CutsceneEventKind.CameraMove, camX: 128f, camZ: 102f, dist: 48f, pitch: 50f, yaw: 0f, speed: 1.2f);
            Add(18.8f, CutsceneEventKind.Finish);
            DurationSec = 19.0f;
        }

        private void Add(float sec, CutsceneEventKind kind,
            float camX = 0f, float camZ = 0f, float dist = 38f, float pitch = 46f, float yaw = 0f, float speed = 1.5f,
            int playerId = 1, UnitKind unitKind = UnitKind.Marine, int count = 1, int wx = 0, int wy = 0)
        {
            _events.Add(new CutsceneEvent
            {
                TriggerSec = sec,
                Kind = kind,
                CamX = camX, CamZ = camZ, CamDist = dist, CamPitch = pitch, CamYaw = yaw, LerpSpeed = speed,
                PlayerId = playerId, UnitKind = unitKind, Count = count, WorldXmm = wx, WorldYmm = wy,
            });
        }

        /// <summary>매 프레임 업데이트. 컷신이 종료되면 true를 반환합니다.</summary>
        public bool Update(float dt, PlaytestRtsSystem rts, OpenGlViewport glView, int tick)
        {
            if (!IsActive) return true;
            ElapsedSec += dt;

            // 시네마틱 레터박스 부드러운 등장/퇴장
            float targetBox = ElapsedSec < DurationSec - 1.2f ? 1f : 0f;
            Letterbox01 += (targetBox - Letterbox01) * Math.Min(1f, dt * 4.5f);

            for (int i = 0; i < _events.Count; i++)
            {
                var ev = _events[i];
                if (ev.Fired || ElapsedSec < ev.TriggerSec) continue;
                ev.Fired = true;
                _events[i] = ev;

                switch (ev.Kind)
                {
                    case CutsceneEventKind.CameraMove:
                        _tgtCamX = ev.CamX; _tgtCamZ = ev.CamZ;
                        _tgtDist = ev.CamDist; _tgtPitch = ev.CamPitch; _tgtYaw = ev.CamYaw;
                        _camSpeed = ev.LerpSpeed;
                        break;

                    case CutsceneEventKind.SpawnWave:
                        if (rts != null)
                        {
                            for (int k = 0; k < ev.Count; k++)
                            {
                                int ox = (k - ev.Count / 2) * 3_600;
                                rts.SpawnUnit(ev.PlayerId, ev.UnitKind, ev.WorldXmm + ox, ev.WorldYmm);
                            }
                        }
                        break;

                    case CutsceneEventKind.OrderMove:
                    case CutsceneEventKind.OrderAttackMove:
                        if (rts != null)
                        {
                            var ids = new List<int>(16);
                            for (int u = 0; u < rts.Units.Count; u++)
                            {
                                var unit = rts.Units[u];
                                if (unit.Hp <= 0 || unit.OwnerId != ev.PlayerId || !PlaytestRtsSystem.IsCombatUnit(unit.Kind)) continue;
                                if (ev.UnitKind != UnitKind.Marine && unit.Kind != ev.UnitKind) continue;
                                ids.Add(unit.Id);
                            }
                            if (ids.Count > 0)
                                rts.IssueMove(ev.PlayerId, ids.ToArray(), ev.WorldXmm, ev.WorldYmm, attackMove: ev.Kind == CutsceneEventKind.OrderAttackMove);
                        }
                        break;

                    case CutsceneEventKind.DeploySiege:
                        if (rts != null)
                        {
                            var tanks = new List<int>(8);
                            for (int u = 0; u < rts.Units.Count; u++)
                            {
                                var unit = rts.Units[u];
                                if (unit.Hp > 0 && unit.OwnerId == ev.PlayerId && unit.Kind == UnitKind.SiegeTank && !unit.IsSieged)
                                    tanks.Add(unit.Id);
                            }
                            if (tanks.Count > 0)
                                rts.IssueSmartSpecialAbility(ev.PlayerId, tanks.ToArray(), tick);
                        }
                        break;

                    case CutsceneEventKind.Finish:
                        IsActive = false;
                        return true;
                }
            }

            if (glView != null)
            {
                float k = Math.Min(1f, dt * _camSpeed);
                glView.CamX += (_tgtCamX - glView.CamX) * k;
                glView.CamZ += (_tgtCamZ - glView.CamZ) * k;
                glView.CamDist += (_tgtDist - glView.CamDist) * k;
                glView.CamPitchDeg += (_tgtPitch - glView.CamPitchDeg) * k;
                glView.CamYawDeg += (_tgtYaw - glView.CamYawDeg) * k;
                glView.UpdateCameraMatrices();
            }

            if (ElapsedSec >= DurationSec)
            {
                IsActive = false;
                return true;
            }
            return false;
        }

        public void Skip()
        {
            IsActive = false;
            Letterbox01 = 0f;
        }
    }
}
