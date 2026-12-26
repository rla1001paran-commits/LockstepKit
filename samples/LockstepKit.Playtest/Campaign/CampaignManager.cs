using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using LockstepKit.Playtest.Rendering;

namespace LockstepKit.Playtest.Campaign
{
    public sealed class CampaignMissionDef
    {
        public string Id;
        public string Title;
        public string Subtitle;
        public MapKind Map;
        public int PlayerCount;
        public RaceKind[] Races;
        public int[] Teams;
        public int FocusBaseXmm;
        public int FocusBaseYmm;
        public Action<PlaytestRtsSystem> SetupInitialForces;
        public Func<List<TriggerRule>> BuildTriggers;
    }

    public sealed class CampaignProgressData
    {
        public List<string> ClearedMissionIds { get; set; } = new List<string>();
    }

    /// <summary>
    /// 캠페인 미션 정의 · 트리거 실행 · 클리어 진행 저장을 통합 관리하는 캠페인 매니저.
    /// </summary>
    public sealed class CampaignManager
    {
        private readonly string _progressPath;
        public CampaignProgressData Progress { get; private set; } = new CampaignProgressData();
        public TriggerRuntime Triggers { get; } = new TriggerRuntime();
        public CampaignMissionDef ActiveMission { get; private set; }
        public bool IsActive => ActiveMission != null;

        public CampaignManager()
        {
            string appDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LockstepKit");
            _progressPath = Path.Combine(appDir, "campaign_progress.json");
            LoadProgress();
        }

        public bool IsMissionCleared(string missionId)
            => Progress?.ClearedMissionIds != null && Progress.ClearedMissionIds.Contains(missionId);

        public int GetClearedMask()
        {
            var all = GetAllMissions();
            int mask = 0;
            for (int i = 0; i < all.Length; i++)
                if (IsMissionCleared(all[i].Id)) mask |= (1 << i);
            return mask;
        }

        public static CampaignMissionDef[] GetAllMissions()
        {
            return new[]
            {
                CreateMission01CanyonOutpost(),
                CreateMission02CrossSanctum(),
                CreateMission03ZergOnslaught(),
            };
        }

        public static CampaignMissionDef CreateMissionByIndex(int idx)
        {
            switch (idx)
            {
                case 1: return CreateMission02CrossSanctum();
                case 2: return CreateMission03ZergOnslaught();
                default: return CreateMission01CanyonOutpost();
            }
        }

        public void MarkMissionCleared(string missionId)
        {
            if (string.IsNullOrEmpty(missionId)) return;
            if (!Progress.ClearedMissionIds.Contains(missionId))
            {
                Progress.ClearedMissionIds.Add(missionId);
                SaveProgress();
            }
        }

        public void StopCampaign()
        {
            ActiveMission = null;
            Triggers.Reset(null);
        }

        public void StartMission(CampaignMissionDef mission, PlaytestRtsSystem rts, OpenGlViewport glView, bool setupForces = true)
        {
            ActiveMission = mission;
            if (mission == null || rts == null) return;

            if (setupForces)
                mission.SetupInitialForces?.Invoke(rts);
            Triggers.Reset(mission.BuildTriggers?.Invoke());

            // 컷신 시작 카메라 초기 위치 세팅 (미션 본진 기준 자동 보정)
            if (glView != null)
            {
                glView.CamX = mission.FocusBaseXmm / 1000f - 6f;
                glView.CamZ = mission.FocusBaseYmm / 1000f;
                glView.CamDist = 28f;
                glView.CamPitchDeg = 36f;
                glView.CamYawDeg = -20f;
                glView.UpdateCameraMatrices();
            }

            // 틱 0 즉시 평가 (오프닝 컷신/레터박스/조작 잠금 트리거 즉시 발동)
            Triggers.EvaluateTick(rts, 0);
        }

        public void SkipIntroCutscene(PlaytestRtsSystem rts, OpenGlViewport glView)
        {
            if (!IsActive || !Triggers.ControlLocked) return;
            Triggers.SetFlag("intro_done", true);
            Triggers.ForceExitCutscene(glView, ActiveMission.FocusBaseXmm / 1000f, ActiveMission.FocusBaseYmm / 1000f);
            Triggers.EvaluateTick(rts, 400); // 플레이 전환 트리거 즉시 발동
        }

        private void LoadProgress()
        {
            try
            {
                if (File.Exists(_progressPath))
                {
                    var loaded = JsonSerializer.Deserialize<CampaignProgressData>(File.ReadAllText(_progressPath));
                    if (loaded != null) Progress = loaded;
                }
            }
            catch { }
        }

        private void SaveProgress()
        {
            try
            {
                string dir = Path.GetDirectoryName(_progressPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_progressPath, JsonSerializer.Serialize(Progress));
            }
            catch { }
        }

        /// <summary>
        /// 미션 01: 협곡 전초기지 — 오프닝 컷신 → 1차 침공 방어 → 아군 증원 트리거 → 적 지휘부 격파!
        /// </summary>
        public static CampaignMissionDef CreateMission01CanyonOutpost()
        {
            return new CampaignMissionDef
            {
                Id = "M01_CanyonOutpost",
                Title = "MISSION 01 · 협곡 전초기지",
                Subtitle = "프로토스·저그 연합 침공을 격퇴하고 협곡을 확보하라",
                Map = MapKind.CanyonOutpost,
                PlayerCount = 3,
                Races = new[]
                {
                    RaceKind.Terran,
                    RaceKind.Terran, RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran,
                    RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran, RaceKind.Protoss,
                },
                Teams = new[] { 0, 1, 2, 2, 0, 0, 0, 0, 0 },
                FocusBaseXmm = 128_000,
                FocusBaseYmm = 56_000,
                SetupInitialForces = rts =>
                {
                    // 북쪽 테란 전초기지 방어 병력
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

                    // 남서 프로토스 & 남동 저그 선봉대 (오프닝 컷신 → 본 전투 자연 연결)
                    for (int i = 0; i < 4; i++)
                        rts.SpawnUnit(2, UnitKind.Zealot, 96_000 + i * 3_600, 174_000);
                    for (int i = 0; i < 3; i++)
                        rts.SpawnUnit(2, UnitKind.Dragoon, 98_000 + i * 4_200, 180_000);
                    for (int i = 0; i < 6; i++)
                        rts.SpawnUnit(3, UnitKind.Zergling, 148_000 + (i % 3) * 3_200, 172_000 + (i / 3) * 3_200);
                    for (int i = 0; i < 3; i++)
                        rts.SpawnUnit(3, UnitKind.Hydralisk, 146_000 + i * 4_000, 178_000);
                },
                BuildTriggers = () =>
                {
                    var list = new List<TriggerRule>(16);

                    // ── [오프닝 컷신 트리거 시퀀스: 0s ~ 14s (0 ~ 280틱)] ──
                    list.Add(new TriggerRule("intro_begin")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.Always })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetControlLocked, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetLetterbox, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetAiEnabled, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CameraMove, CamX = 128f, CamZ = 78f, CamDist = 33f, CamPitch = 40f, CamYaw = 10f, CamSpeed = 1.2f }));

                    list.Add(new TriggerRule("intro_siege_and_wraith")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 28 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.DeploySiege, PlayerId = 1 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SpawnWave, PlayerId = 1, UnitKind = UnitKind.Wraith, Count = 2, WorldXmm = 128_000, WorldYmm = 56_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.IssueMove, PlayerId = 1, UnitKind = UnitKind.Wraith, WorldXmm = 128_000, WorldYmm = 108_000 }));

                    list.Add(new TriggerRule("intro_enemy_advance")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 80 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CameraMove, CamX = 128f, CamZ = 158f, CamDist = 42f, CamPitch = 42f, CamYaw = -10f, CamSpeed = 1.5f })
                        .Do(new TriggerAction { Kind = TriggerActionKind.IssueAttackMove, PlayerId = 2, FilterAnyCombat = true, WorldXmm = 128_000, WorldYmm = 98_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.IssueAttackMove, PlayerId = 3, FilterAnyCombat = true, WorldXmm = 128_000, WorldYmm = 98_000 }));

                    list.Add(new TriggerRule("intro_center_clash")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 155 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CameraMove, CamX = 128f, CamZ = 114f, CamDist = 38f, CamPitch = 46f, CamYaw = 12f, CamSpeed = 1.4f })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShockwaveAt, WorldXmm = 128_000, WorldYmm = 124_000 }));

                    list.Add(new TriggerRule("intro_finish_by_time")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 260 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetFlag, Key = "intro_done", BoolValue = true }));

                    // ── [본 전투 전환 트리거 (자동 종료 또는 스킵 모두 여기로 합류!)] ──
                    list.Add(new TriggerRule("enter_playable_phase")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetLetterbox, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetControlLocked, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetAiEnabled, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetObjective, Key = "obj_defend", Text = "1차 연합 침공 방어 및 중앙 협곡 확보", BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetObjective, Key = "obj_destroy", Text = "남서 프로토스 · 남동 저그 기지 격파", BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "전투 개시! 협곡 전초기지를 사수하고 적 기지를 격파하세요!" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.GroundPing, WorldXmm = 128_000, WorldYmm = 84_000, R = 0.28f, G = 0.88f, B = 1.0f }));

                    // ── [중간 동적 이벤트: 아군 증원군 도착 (1차 교전 정리 또는 일정 시간 경과)] ──
                    list.Add(new TriggerRule("mid_reinforcements")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 700 })
                        .When(new TriggerCondition
                        {
                            Kind = TriggerConditionKind.UnitCountInArea,
                            Op = CompareOp.AtMost,
                            PlayerId = -1,
                            FilterAnyCombat = true,
                            AreaXmm = 128_000,
                            AreaYmm = 104_000,
                            AreaRadiusMm = 34_000,
                            Value = 3
                        })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_defend" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SpawnWave, PlayerId = 1, UnitKind = UnitKind.Battlecruiser, Count = 1, WorldXmm = 128_000, WorldYmm = 44_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SpawnWave, PlayerId = 1, UnitKind = UnitKind.SiegeTank, Count = 2, WorldXmm = 128_000, WorldYmm = 64_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShockwaveAt, WorldXmm = 128_000, WorldYmm = 50_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.GroundPing, WorldXmm = 128_000, WorldYmm = 54_000, R = 0.30f, G = 0.94f, B = 0.56f })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "1차 방어 성공! 아군 증원(배틀크루저 + 시즈탱크 2기) 도착!" }));

                    // ── [승리 조건: 적(P2·P3) 기지 전멸] ──
                    list.Add(new TriggerRule("mission_victory")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.PlayerUnitCount, Op = CompareOp.Equal, PlayerId = -1, UnitKind = UnitKind.Base, Value = 0 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_defend" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_destroy" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "임무 완수! 협곡 전초기지 작전 성공!" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.EndMission, BoolValue = true }));

                    // ── [패배 조건: 아군(P1) 기지 전멸] ──
                    list.Add(new TriggerRule("mission_defeat")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.PlayerUnitCount, Op = CompareOp.Equal, PlayerId = 1, UnitKind = UnitKind.Base, Value = 0 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "작전 실패 — 북쪽 전초기지가 함락되었습니다." })
                        .Do(new TriggerAction { Kind = TriggerActionKind.EndMission, BoolValue = false }));

                    return list;
                }
            };
        }

        /// <summary>
        /// 미션 02: 십자 성소의 탈환 (프로토스 기동전) — 중앙 성소 확보 시 프로토스 황금 함대 워프인 증원!
        /// </summary>
        public static CampaignMissionDef CreateMission02CrossSanctum()
        {
            return new CampaignMissionDef
            {
                Id = "M02_CrossSanctum",
                Title = "MISSION 02 · 십자 성소의 탈환",
                Subtitle = "중앙 십자 고지 성소를 점령해 황금 함대를 소환하고 적 연합을 격파하라",
                Map = MapKind.CrossArena4P,
                PlayerCount = 4,
                Races = new[]
                {
                    RaceKind.Protoss,
                    RaceKind.Protoss, RaceKind.Terran, RaceKind.Zerg, RaceKind.Terran,
                    RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran, RaceKind.Protoss,
                },
                Teams = new[] { 0, 1, 2, 2, 2, 0, 0, 0, 0 },
                FocusBaseXmm = 128_000,
                FocusBaseYmm = 42_000,
                SetupInitialForces = rts =>
                {
                    // 아군 프로토스 선봉대 (북쪽 기지 인근)
                    var b1 = rts.FindBase(1);
                    int bx = b1 != null ? b1.Xmm : 128_000;
                    int by = b1 != null ? b1.Ymm : 42_000;
                    rts.SpawnUnit(1, UnitKind.Barracks, bx - 10_000, by + 6_000);
                    rts.SpawnUnit(1, UnitKind.Factory, bx + 10_000, by + 6_000);
                    for (int i = 0; i < 6; i++)
                        rts.SpawnUnit(1, UnitKind.Zealot, bx - 9_000 + i * 3_600, by + 16_000);
                    for (int i = 0; i < 4; i++)
                        rts.SpawnUnit(1, UnitKind.Dragoon, bx - 6_000 + i * 4_000, by + 20_000);
                    rts.SpawnUnit(1, UnitKind.DarkTemplar, bx - 4_000, by + 18_000);
                    rts.SpawnUnit(1, UnitKind.DarkTemplar, bx + 4_000, by + 18_000);

                    // 중앙 십자 성소(128, 128)를 점거 중인 적 수비대
                    rts.SpawnUnit(2, UnitKind.Turret, 122_000, 122_000);
                    rts.SpawnUnit(2, UnitKind.Turret, 134_000, 134_000);
                    for (int i = 0; i < 4; i++)
                        rts.SpawnUnit(2, UnitKind.Marine, 122_000 + i * 4_000, 126_000);
                    rts.SpawnUnit(2, UnitKind.SiegeTank, 128_000, 128_000);
                    for (int i = 0; i < 4; i++)
                        rts.SpawnUnit(3, UnitKind.Hydralisk, 122_000 + i * 4_000, 132_000);
                },
                BuildTriggers = () =>
                {
                    var list = new List<TriggerRule>(12);

                    list.Add(new TriggerRule("m2_intro_begin")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.Always })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetControlLocked, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetLetterbox, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetAiEnabled, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CameraMove, CamX = 128f, CamZ = 128f, CamDist = 34f, CamPitch = 40f, CamYaw = 14f, CamSpeed = 1.3f }));

                    list.Add(new TriggerRule("m2_intro_sanctum_pulse")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 55 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.DeploySiege, PlayerId = 2 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShockwaveAt, WorldXmm = 128_000, WorldYmm = 128_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.GroundPing, WorldXmm = 128_000, WorldYmm = 128_000, R = 0.98f, G = 0.82f, B = 0.24f }));

                    list.Add(new TriggerRule("m2_intro_pan_home")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 125 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CameraMove, CamX = 128f, CamZ = 56f, CamDist = 42f, CamPitch = 46f, CamYaw = 0f, CamSpeed = 1.6f }));

                    list.Add(new TriggerRule("m2_intro_finish")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 200 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetFlag, Key = "intro_done", BoolValue = true }));

                    list.Add(new TriggerRule("m2_playable")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetLetterbox, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetControlLocked, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetAiEnabled, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetObjective, Key = "obj_sanctum", Text = "중앙 십자 성소(128,128)에 프로토스 병력 4기 진입", BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetObjective, Key = "obj_destroy", Text = "적 연합 사령부 모두 파괴", BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "작전 개시! 중앙 십자 성소를 탈환해 황금 함대를 소환하세요!" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.GroundPing, WorldXmm = 128_000, WorldYmm = 128_000, R = 0.98f, G = 0.82f, B = 0.24f }));

                    // 중앙 십자 성소 점령 시 프로토스 황금 함대 워프인!
                    list.Add(new TriggerRule("m2_sanctum_captured")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition
                        {
                            Kind = TriggerConditionKind.UnitCountInArea,
                            Op = CompareOp.AtLeast,
                            PlayerId = 1,
                            FilterAnyCombat = true,
                            AreaXmm = 128_000,
                            AreaYmm = 128_000,
                            AreaRadiusMm = 22_000,
                            Value = 4
                        })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_sanctum" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SpawnWave, PlayerId = 1, UnitKind = UnitKind.Carrier, Count = 2, WorldXmm = 128_000, WorldYmm = 122_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SpawnWave, PlayerId = 1, UnitKind = UnitKind.Archon, Count = 2, WorldXmm = 128_000, WorldYmm = 132_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShockwaveAt, WorldXmm = 128_000, WorldYmm = 128_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.GroundPing, WorldXmm = 128_000, WorldYmm = 128_000, R = 0.28f, G = 0.92f, B = 1.0f })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "십자 성소 탈환! 캐리어 2기 · 아콘 2기 워프인 지원!" }));

                    list.Add(new TriggerRule("m2_victory")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.PlayerUnitCount, Op = CompareOp.Equal, PlayerId = -1, UnitKind = UnitKind.Base, Value = 0 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_sanctum" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_destroy" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "임무 완수! 십자 성소가 프로토스의 손으로 돌아왔습니다!" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.EndMission, BoolValue = true }));

                    list.Add(new TriggerRule("m2_defeat")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.PlayerUnitCount, Op = CompareOp.Equal, PlayerId = 1, UnitKind = UnitKind.Base, Value = 0 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "작전 실패 — 아군 넥서스가 파괴되었습니다." })
                        .Do(new TriggerAction { Kind = TriggerActionKind.EndMission, BoolValue = false }));

                    return list;
                }
            };
        }

        /// <summary>
        /// 미션 03: 군단의 대공세 (저그 총력전) — 대규모 저그 군단 집결 시 울트라·가디언 각성 증원!
        /// </summary>
        public static CampaignMissionDef CreateMission03ZergOnslaught()
        {
            return new CampaignMissionDef
            {
                Id = "M03_ZergOnslaught",
                Title = "MISSION 03 · 군단의 대공세",
                Subtitle = "저그 군단을 집결시켜 더 헌터의 테란·프로토스 연합을 완전히 섬멸하라",
                Map = MapKind.Hunters8P,
                PlayerCount = 4,
                Races = new[]
                {
                    RaceKind.Zerg,
                    RaceKind.Zerg, RaceKind.Terran, RaceKind.Protoss, RaceKind.Terran,
                    RaceKind.Protoss, RaceKind.Zerg, RaceKind.Terran, RaceKind.Protoss,
                },
                Teams = new[] { 0, 1, 2, 2, 2, 0, 0, 0, 0 },
                FocusBaseXmm = 128_000,
                FocusBaseYmm = 32_000,
                SetupInitialForces = rts =>
                {
                    var b1 = rts.FindBase(1);
                    int bx = b1 != null ? b1.Xmm : 128_000;
                    int by = b1 != null ? b1.Ymm : 32_000;
                    rts.SpawnUnit(1, UnitKind.Barracks, bx - 9_000, by + 5_000);
                    rts.SpawnUnit(1, UnitKind.Starport, bx + 9_000, by + 5_000);
                    for (int i = 0; i < 8; i++)
                        rts.SpawnUnit(1, UnitKind.Zergling, bx - 10_000 + (i % 4) * 3_500, by + 13_000 + (i / 4) * 3_000);
                    for (int i = 0; i < 4; i++)
                        rts.SpawnUnit(1, UnitKind.Hydralisk, bx - 6_000 + i * 4_000, by + 18_000);
                    for (int i = 0; i < 3; i++)
                        rts.SpawnUnit(1, UnitKind.Mutalisk, bx - 4_000 + i * 4_000, by + 10_000);
                },
                BuildTriggers = () =>
                {
                    var list = new List<TriggerRule>(12);

                    list.Add(new TriggerRule("m3_intro_begin")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.Always })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetControlLocked, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetLetterbox, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetAiEnabled, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CameraMove, CamX = 128f, CamZ = 48f, CamDist = 36f, CamPitch = 40f, CamYaw = -12f, CamSpeed = 1.4f }));

                    list.Add(new TriggerRule("m3_intro_muta_sortie")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 40 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.IssueMove, PlayerId = 1, UnitKind = UnitKind.Mutalisk, WorldXmm = 128_000, WorldYmm = 118_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CameraMove, CamX = 128f, CamZ = 124f, CamDist = 44f, CamPitch = 44f, CamYaw = 14f, CamSpeed = 1.3f }));

                    list.Add(new TriggerRule("m3_intro_finish")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.ElapsedTicksAtLeast, Value = 190 })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetFlag, Key = "intro_done", BoolValue = true }));

                    list.Add(new TriggerRule("m3_playable")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetLetterbox, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetControlLocked, BoolValue = false })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetAiEnabled, BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetObjective, Key = "obj_swarm", Text = "저그 전투 병력 20기 이상 집결 (군단 각성)", BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SetObjective, Key = "obj_destroy", Text = "테란·프로토스 연합 기지 3곳 섬멸", BoolValue = true })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "군단의 대공세! 병력을 불려 연합군을 짓밟으세요!" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.GroundPing, WorldXmm = 128_000, WorldYmm = 42_000, R = 0.84f, G = 0.36f, B = 1.0f }));

                    // 병력 20기 집결 시 울트라리스크 2기 + 가디언 3기 군단 각성 증원!
                    list.Add(new TriggerRule("m3_swarm_awakened")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition
                        {
                            Kind = TriggerConditionKind.PlayerUnitCount,
                            Op = CompareOp.AtLeast,
                            PlayerId = 1,
                            FilterAnyCombat = true,
                            Value = 20
                        })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_swarm" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SpawnWave, PlayerId = 1, UnitKind = UnitKind.Ultralisk, Count = 2, WorldXmm = 128_000, WorldYmm = 48_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.SpawnWave, PlayerId = 1, UnitKind = UnitKind.Guardian, Count = 3, WorldXmm = 128_000, WorldYmm = 44_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShockwaveAt, WorldXmm = 128_000, WorldYmm = 46_000 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.GroundPing, WorldXmm = 128_000, WorldYmm = 48_000, R = 0.84f, G = 0.36f, B = 1.0f })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "군단 각성! 울트라리스크 2기 · 가디언 3기 합류!" }));

                    list.Add(new TriggerRule("m3_victory")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.PlayerUnitCount, Op = CompareOp.Equal, PlayerId = -1, UnitKind = UnitKind.Base, Value = 0 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_swarm" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.CompleteObjective, Key = "obj_destroy" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "최종 승리! 군단이 더 헌터를 완전히 장악했습니다!" })
                        .Do(new TriggerAction { Kind = TriggerActionKind.EndMission, BoolValue = true }));

                    list.Add(new TriggerRule("m3_defeat")
                        .When(new TriggerCondition { Kind = TriggerConditionKind.FlagIs, Key = "intro_done", ExpectedBool = true })
                        .When(new TriggerCondition { Kind = TriggerConditionKind.PlayerUnitCount, Op = CompareOp.Equal, PlayerId = 1, UnitKind = UnitKind.Base, Value = 0 })
                        .Do(new TriggerAction { Kind = TriggerActionKind.ShowBanner, Text = "작전 실패 — 군단의 해처리가 파괴되었습니다." })
                        .Do(new TriggerAction { Kind = TriggerActionKind.EndMission, BoolValue = false }));

                    return list;
                }
            };
        }
    }
}
