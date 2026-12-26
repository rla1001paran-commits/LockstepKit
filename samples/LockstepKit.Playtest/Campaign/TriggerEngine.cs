using System;
using System.Collections.Generic;
using LockstepKit.Playtest.Rendering;

namespace LockstepKit.Playtest.Campaign
{
    public enum TriggerConditionKind : byte
    {
        Always = 0,
        ElapsedTicksAtLeast = 1,
        UnitCountInArea = 2,
        PlayerUnitCount = 3,
        ResourceAtLeast = 4,
        FlagIs = 5,
        ObjectiveCompleted = 6,
    }

    public enum CompareOp : byte
    {
        AtLeast = 0, // >=
        AtMost = 1,  // <=
        Equal = 2,   // ==
    }

    public enum TriggerActionKind : byte
    {
        SetFlag = 0,
        SetObjective = 1,
        CompleteObjective = 2,
        ShowBanner = 3,
        SetLetterbox = 4,
        SetControlLocked = 5,
        CameraMove = 6,
        ShockwaveAt = 7,
        GroundPing = 8,
        SpawnWave = 9,
        IssueMove = 10,
        IssueAttackMove = 11,
        DeploySiege = 12,
        SetAiEnabled = 13,
        EndMission = 14,
    }

    public sealed class MissionObjective
    {
        public string Id;
        public string Text;
        public bool IsCompleted;
        public bool IsPrimary = true;
    }

    public struct TriggerCondition
    {
        public TriggerConditionKind Kind;
        public CompareOp Op;
        public int PlayerId;        // 0 = all players, >0 = specific player, -1 = all enemies of P1
        public UnitKind UnitKind;   // UnitKind.Marine + FilterAnyCombat=true = any combat unit
        public bool FilterAnyCombat;
        public bool FilterBuildingsOnly;
        public int AreaXmm, AreaYmm, AreaRadiusMm;
        public int Value;
        public string Key;
        public bool ExpectedBool;
    }

    public struct TriggerAction
    {
        public TriggerActionKind Kind;
        public string Key;
        public string Text;
        public bool BoolValue;
        public int PlayerId;
        public UnitKind UnitKind;
        public bool FilterAnyCombat;
        public int Count;
        public int WorldXmm, WorldYmm;
        public float CamX, CamZ, CamDist, CamPitch, CamYaw, CamSpeed;
        public float R, G, B;
    }

    public sealed class TriggerRule
    {
        public string Id;
        public bool Preserve;
        public int CooldownTicks;
        public readonly List<TriggerCondition> Conditions = new List<TriggerCondition>(4);
        public readonly List<TriggerAction> Actions = new List<TriggerAction>(4);

        internal bool FiredOnce;
        internal int LastFiredTick = -999999;

        public TriggerRule(string id, bool preserve = false, int cooldownTicks = 0)
        {
            Id = id;
            Preserve = preserve;
            CooldownTicks = cooldownTicks;
        }

        public TriggerRule When(TriggerCondition cond) { Conditions.Add(cond); return this; }
        public TriggerRule Do(TriggerAction act) { Actions.Add(act); return this; }
    }

    /// <summary>
    /// 20Hz 결정론 틱 기반 트리거 평가·실행 엔진.
    /// 컷신 카메라 연출, 웨이브 스폰, 미션 목표, 승패 판정까지 하나의 데이터 기반 파이프라인으로 처리합니다.
    /// </summary>
    public sealed class TriggerRuntime
    {
        private readonly List<TriggerRule> _rules = new List<TriggerRule>(32);
        private readonly Dictionary<string, bool> _flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        private readonly List<MissionObjective> _objectives = new List<MissionObjective>(8);

        public IReadOnlyList<MissionObjective> Objectives => _objectives;
        public bool ControlLocked { get; private set; }
        public bool LetterboxTarget { get; private set; }
        public float Letterbox01 { get; private set; }
        public bool AiEnabled { get; private set; }
        public int MissionResult { get; private set; } // 0=진행중, 1=승리, 2=패배
        public string ActiveBannerText { get; private set; }
        public float BannerTimer { get; private set; }

        // 카메라 보간 상태 (ControlLocked 중일 때만 카메라 자동 제어)
        private bool _hasCameraTarget;
        private float _tgtCamX, _tgtCamZ, _tgtDist, _tgtPitch, _tgtYaw, _camSpeed = 1.6f;

        // UI/뷰포트 콜백 (선택적 연결)
        public Action<float, float, float> OnShockwave;
        public Action<int, int, float, float, float> OnGroundPing;
        public Action<string> OnToast;
        public Action<bool> OnAiToggled;
        public Action<bool> OnMissionEnded;

        public void Reset(IEnumerable<TriggerRule> rules)
        {
            _rules.Clear();
            _flags.Clear();
            _objectives.Clear();
            ControlLocked = false;
            LetterboxTarget = false;
            Letterbox01 = 0f;
            AiEnabled = false;
            MissionResult = 0;
            ActiveBannerText = null;
            BannerTimer = 0f;
            _hasCameraTarget = false;

            if (rules != null)
            {
                foreach (var r in rules)
                {
                    r.FiredOnce = false;
                    r.LastFiredTick = -999999;
                    _rules.Add(r);
                }
            }
        }

        public void SetFlag(string key, bool val)
        {
            if (!string.IsNullOrEmpty(key)) _flags[key] = val;
        }

        public bool GetFlag(string key)
            => !string.IsNullOrEmpty(key) && _flags.TryGetValue(key, out bool v) && v;

        public void EvaluateTick(PlaytestRtsSystem rts, int tick)
        {
            if (rts == null || MissionResult != 0) return;

            for (int i = 0; i < _rules.Count; i++)
            {
                var rule = _rules[i];
                if (!rule.Preserve && rule.FiredOnce) continue;
                if (rule.Preserve && tick - rule.LastFiredTick < rule.CooldownTicks) continue;

                if (CheckAllConditions(rule, rts, tick))
                {
                    rule.FiredOnce = true;
                    rule.LastFiredTick = tick;
                    ExecuteActions(rule, rts, tick);
                    if (MissionResult != 0) break;
                }
            }
        }

        public void UpdateVisuals(float dt, OpenGlViewport glView)
        {
            float tgtLb = LetterboxTarget ? 1f : 0f;
            Letterbox01 += (tgtLb - Letterbox01) * Math.Min(1f, dt * 4.5f);
            if (Math.Abs(Letterbox01 - tgtLb) < 0.005f) Letterbox01 = tgtLb;

            if (BannerTimer > 0f)
            {
                BannerTimer = Math.Max(0f, BannerTimer - dt);
                if (BannerTimer <= 0f) ActiveBannerText = null;
            }

            if (ControlLocked && _hasCameraTarget && glView != null)
            {
                float k = Math.Min(1f, dt * _camSpeed);
                glView.CamX += (_tgtCamX - glView.CamX) * k;
                glView.CamZ += (_tgtCamZ - glView.CamZ) * k;
                glView.CamDist += (_tgtDist - glView.CamDist) * k;
                glView.CamPitchDeg += (_tgtPitch - glView.CamPitchDeg) * k;
                glView.CamYawDeg += (_tgtYaw - glView.CamYawDeg) * k;
                glView.UpdateCameraMatrices();
            }
        }

        public void ForceExitCutscene(OpenGlViewport glView, float focusX, float focusZ)
        {
            ControlLocked = false;
            LetterboxTarget = false;
            Letterbox01 = 0f;
            _hasCameraTarget = false;
            if (glView != null)
            {
                glView.CamX = focusX;
                glView.CamZ = focusZ;
                glView.CamDist = 82f;
                glView.CamPitchDeg = 52f;
                glView.CamYawDeg = 0f;
                glView.UpdateCameraMatrices();
            }
        }

        private bool CheckAllConditions(TriggerRule rule, PlaytestRtsSystem rts, int tick)
        {
            for (int i = 0; i < rule.Conditions.Count; i++)
            {
                if (!CheckCondition(rule.Conditions[i], rts, tick))
                    return false;
            }
            return true;
        }

        private bool CheckCondition(in TriggerCondition c, PlaytestRtsSystem rts, int tick)
        {
            switch (c.Kind)
            {
                case TriggerConditionKind.Always:
                    return true;

                case TriggerConditionKind.ElapsedTicksAtLeast:
                    return tick >= c.Value;

                case TriggerConditionKind.FlagIs:
                    return GetFlag(c.Key) == c.ExpectedBool;

                case TriggerConditionKind.ObjectiveCompleted:
                    for (int i = 0; i < _objectives.Count; i++)
                        if (_objectives[i].Id == c.Key) return _objectives[i].IsCompleted == c.ExpectedBool;
                    return !c.ExpectedBool;

                case TriggerConditionKind.ResourceAtLeast:
                    return rts.GetResourceA(c.PlayerId) >= c.Value;

                case TriggerConditionKind.PlayerUnitCount:
                {
                    int cnt = CountMatchingUnits(rts, c, checkArea: false);
                    return Compare(cnt, c.Op, c.Value);
                }

                case TriggerConditionKind.UnitCountInArea:
                {
                    int cnt = CountMatchingUnits(rts, c, checkArea: true);
                    return Compare(cnt, c.Op, c.Value);
                }

                default:
                    return false;
            }
        }

        private static int CountMatchingUnits(PlaytestRtsSystem rts, in TriggerCondition c, bool checkArea)
        {
            int cnt = 0;
            long r2 = (long)c.AreaRadiusMm * c.AreaRadiusMm;
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                if (c.PlayerId > 0 && u.OwnerId != c.PlayerId) continue;
                if (c.PlayerId == -1 && !rts.IsEnemy(1, u.OwnerId)) continue;

                if (c.FilterBuildingsOnly)
                {
                    if (!PlaytestRtsSystem.IsBuilding(u.Kind)) continue;
                }
                else if (c.FilterAnyCombat)
                {
                    if (!PlaytestRtsSystem.IsCombatUnit(u.Kind)) continue;
                }
                else
                {
                    if (u.Kind != c.UnitKind) continue;
                }

                if (checkArea)
                {
                    long dx = u.Xmm - c.AreaXmm, dy = u.Ymm - c.AreaYmm;
                    if (dx * dx + dy * dy > r2) continue;
                }
                cnt++;
            }
            return cnt;
        }

        private static bool Compare(int actual, CompareOp op, int expected)
        {
            switch (op)
            {
                case CompareOp.AtLeast: return actual >= expected;
                case CompareOp.AtMost: return actual <= expected;
                default: return actual == expected;
            }
        }

        private void ExecuteActions(TriggerRule rule, PlaytestRtsSystem rts, int tick)
        {
            for (int i = 0; i < rule.Actions.Count; i++)
            {
                var a = rule.Actions[i];
                switch (a.Kind)
                {
                    case TriggerActionKind.SetFlag:
                        SetFlag(a.Key, a.BoolValue);
                        break;

                    case TriggerActionKind.SetObjective:
                        UpsertObjective(a.Key, a.Text, isPrimary: a.BoolValue);
                        break;

                    case TriggerActionKind.CompleteObjective:
                        for (int k = 0; k < _objectives.Count; k++)
                            if (_objectives[k].Id == a.Key) _objectives[k].IsCompleted = true;
                        break;

                    case TriggerActionKind.ShowBanner:
                        ActiveBannerText = a.Text;
                        BannerTimer = 4.2f;
                        OnToast?.Invoke(a.Text);
                        break;

                    case TriggerActionKind.SetLetterbox:
                        LetterboxTarget = a.BoolValue;
                        break;

                    case TriggerActionKind.SetControlLocked:
                        ControlLocked = a.BoolValue;
                        if (!ControlLocked) _hasCameraTarget = false;
                        break;

                    case TriggerActionKind.CameraMove:
                        _hasCameraTarget = true;
                        _tgtCamX = a.CamX;
                        _tgtCamZ = a.CamZ;
                        _tgtDist = a.CamDist;
                        _tgtPitch = a.CamPitch;
                        _tgtYaw = a.CamYaw;
                        _camSpeed = a.CamSpeed > 0.05f ? a.CamSpeed : 1.6f;
                        break;

                    case TriggerActionKind.ShockwaveAt:
                    {
                        float wx = a.WorldXmm / 1000f;
                        float wz = a.WorldYmm / 1000f;
                        float wy = rts.Terrain.GetVisualHeightM(wx, wz) + 1.8f;
                        OnShockwave?.Invoke(wx, wy, wz);
                        break;
                    }

                    case TriggerActionKind.GroundPing:
                        OnGroundPing?.Invoke(a.WorldXmm, a.WorldYmm, a.R, a.G, a.B);
                        break;

                    case TriggerActionKind.SpawnWave:
                        for (int k = 0; k < a.Count; k++)
                        {
                            int ox = (k - a.Count / 2) * 3_200;
                            rts.SpawnUnit(a.PlayerId, a.UnitKind, a.WorldXmm + ox, a.WorldYmm);
                        }
                        break;

                    case TriggerActionKind.IssueMove:
                    case TriggerActionKind.IssueAttackMove:
                    {
                        var ids = new List<int>(16);
                        for (int uIdx = 0; uIdx < rts.Units.Count; uIdx++)
                        {
                            var u = rts.Units[uIdx];
                            if (u.Hp <= 0 || u.OwnerId != a.PlayerId || !PlaytestRtsSystem.IsCombatUnit(u.Kind)) continue;
                            if (!a.FilterAnyCombat && u.Kind != a.UnitKind) continue;
                            ids.Add(u.Id);
                        }
                        if (ids.Count > 0)
                            rts.IssueMove(a.PlayerId, ids.ToArray(), a.WorldXmm, a.WorldYmm, attackMove: a.Kind == TriggerActionKind.IssueAttackMove);
                        break;
                    }

                    case TriggerActionKind.DeploySiege:
                    {
                        var tanks = new List<int>(8);
                        for (int uIdx = 0; uIdx < rts.Units.Count; uIdx++)
                        {
                            var u = rts.Units[uIdx];
                            if (u.Hp > 0 && u.OwnerId == a.PlayerId && u.Kind == UnitKind.SiegeTank && !u.IsSieged)
                                tanks.Add(u.Id);
                        }
                        if (tanks.Count > 0)
                            rts.IssueSmartSpecialAbility(a.PlayerId, tanks.ToArray(), tick);
                        break;
                    }

                    case TriggerActionKind.SetAiEnabled:
                        AiEnabled = a.BoolValue;
                        OnAiToggled?.Invoke(a.BoolValue);
                        break;

                    case TriggerActionKind.EndMission:
                        MissionResult = a.BoolValue ? 1 : 2;
                        ControlLocked = false;
                        LetterboxTarget = false;
                        OnMissionEnded?.Invoke(a.BoolValue);
                        return;
                }
            }
        }

        private void UpsertObjective(string id, string text, bool isPrimary)
        {
            for (int i = 0; i < _objectives.Count; i++)
            {
                if (_objectives[i].Id == id)
                {
                    _objectives[i].Text = text;
                    return;
                }
            }
            _objectives.Add(new MissionObjective { Id = id, Text = text, IsPrimary = isPrimary });
        }
    }
}
