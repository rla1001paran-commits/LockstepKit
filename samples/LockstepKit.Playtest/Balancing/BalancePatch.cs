#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LockstepKit.Playtest.Balancing
{
    internal sealed class UnitStatOverride
    {
        public int? MaxHp { get; set; }
        public int? MaxShield { get; set; }
        public int? GroundDamage { get; set; }
        public int? AirDamage { get; set; }
        public int? GroundCooldownTicks { get; set; }
        public int? AirCooldownTicks { get; set; }
        public int? TrainTicks { get; set; }
        public int? SpeedPerTickMm { get; set; }
        public int? CostA { get; set; }
        public int? CostB { get; set; }
        public int? InterceptorDamage { get; set; }
        public int? InterceptorCooldownTicks { get; set; }
        public string Reason { get; set; }

        public UnitStatOverride Clone()
        {
            return new UnitStatOverride
            {
                MaxHp = MaxHp,
                MaxShield = MaxShield,
                GroundDamage = GroundDamage,
                AirDamage = AirDamage,
                GroundCooldownTicks = GroundCooldownTicks,
                AirCooldownTicks = AirCooldownTicks,
                TrainTicks = TrainTicks,
                SpeedPerTickMm = SpeedPerTickMm,
                CostA = CostA,
                CostB = CostB,
                InterceptorDamage = InterceptorDamage,
                InterceptorCooldownTicks = InterceptorCooldownTicks,
                Reason = Reason,
            };
        }

        public bool HasAnyChange(UnitKind kind)
        {
            ref readonly var d = ref StarCraftSpecs.GetDefaultSpec(kind);
            if (MaxHp.HasValue && MaxHp.Value != d.MaxHp) return true;
            if (MaxShield.HasValue && MaxShield.Value != d.MaxShield) return true;
            if (GroundDamage.HasValue && GroundDamage.Value != d.GroundDamage) return true;
            if (AirDamage.HasValue && AirDamage.Value != d.AirDamage) return true;
            if (GroundCooldownTicks.HasValue && GroundCooldownTicks.Value != d.GroundCooldownTicks) return true;
            if (AirCooldownTicks.HasValue && AirCooldownTicks.Value != d.AirCooldownTicks) return true;
            if (TrainTicks.HasValue && TrainTicks.Value != d.TrainTicks) return true;
            if (SpeedPerTickMm.HasValue && SpeedPerTickMm.Value != d.SpeedPerTickMm) return true;
            if (CostA.HasValue && CostA.Value != d.CostA) return true;
            if (CostB.HasValue && CostB.Value != d.CostB) return true;
            if (kind == UnitKind.Carrier)
            {
                ref readonly var ic = ref StarCraftSpecs.GetDefaultSpec(UnitKind.Interceptor);
                if (InterceptorDamage.HasValue && InterceptorDamage.Value != ic.GroundDamage) return true;
                if (InterceptorCooldownTicks.HasValue && InterceptorCooldownTicks.Value != ic.GroundCooldownTicks) return true;
            }
            return false;
        }
    }

    internal sealed class BalancePatchDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public string GeneratedAtUtc { get; set; } = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        public string BaseSpecsHash { get; set; }
        public string PatchedSpecsHash { get; set; }
        public double MaxDeltaRatio { get; set; } = 0.15;
        public bool AllowCostTuning { get; set; }
        public string Summary { get; set; }
        public Dictionary<string, UnitStatOverride> Units { get; set; } = new Dictionary<string, UnitStatOverride>(StringComparer.OrdinalIgnoreCase);

        public BalancePatchDocument Clone()
        {
            var copy = new BalancePatchDocument
            {
                SchemaVersion = SchemaVersion,
                GeneratedAtUtc = GeneratedAtUtc,
                BaseSpecsHash = BaseSpecsHash,
                PatchedSpecsHash = PatchedSpecsHash,
                MaxDeltaRatio = MaxDeltaRatio,
                AllowCostTuning = AllowCostTuning,
                Summary = Summary,
            };
            foreach (var kv in Units)
                copy.Units[kv.Key] = kv.Value.Clone();
            return copy;
        }
    }

    internal static class BalancePatch
    {
        public static readonly UnitKind[] AllPlayableCombatUnits = BuildPlayableList();

        public static string GetCanonicalName(UnitKind kind)
        {
            // UnitKind에 레거시 별칭(Infantry=10, Heavy=14, Ranger=15, Range=7)이 공존하므로 정식 스타크래프트 명칭 보장
            if ((int)kind == 10) return "Marine";
            if ((int)kind == 14) return "SiegeTank";
            if ((int)kind == 15) return "Goliath";
            return kind.ToString();
        }

        public static bool TryParseUnitKind(string name, out UnitKind kind)
        {
            if (string.Equals(name, "Marine", StringComparison.OrdinalIgnoreCase)) { kind = UnitKind.Marine; return true; }
            if (string.Equals(name, "SiegeTank", StringComparison.OrdinalIgnoreCase)) { kind = UnitKind.SiegeTank; return true; }
            if (string.Equals(name, "Goliath", StringComparison.OrdinalIgnoreCase)) { kind = UnitKind.Goliath; return true; }
            return Enum.TryParse(name, ignoreCase: true, out kind);
        }

        private static UnitKind[] BuildPlayableList()
        {
            var list = new List<UnitKind>(36);
            list.AddRange(StarCraftSpecs.TerranCombat);
            list.AddRange(StarCraftSpecs.ProtossCombat);
            list.AddRange(StarCraftSpecs.ZergCombat);
            return list.ToArray();
        }

        private static readonly JsonSerializerOptions _jsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNamingPolicy = null,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static BalancePatchDocument LoadFromFile(string path)
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<BalancePatchDocument>(json, _jsonOpts) ?? new BalancePatchDocument();
        }

        public static void SaveToFile(BalancePatchDocument doc, string path)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(doc, _jsonOpts);
            File.WriteAllText(path, json, Encoding.UTF8);
        }

        public static void LoadAndApplyFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException($"밸런스 패치 파일을 찾을 수 없습니다: {path}");
            var doc = LoadFromFile(path);
            ApplyToRuntimeSpecs(doc, doc.MaxDeltaRatio > 0 ? doc.MaxDeltaRatio : 0.25, doc.AllowCostTuning);
        }

        public static void ApplyToRuntimeSpecs(BalancePatchDocument doc, double maxDeltaRatio = 0.15, bool allowCost = false)
        {
            StarCraftSpecs.ResetSpecsToDefault();
            if (doc == null || doc.Units == null || doc.Units.Count == 0)
                return;

            maxDeltaRatio = Math.Max(0.02, Math.Min(0.50, maxDeltaRatio));

            foreach (var kv in doc.Units)
            {
                if (!TryParseUnitKind(kv.Key, out var kind)) continue;
                if (!StarCraftSpecs.IsPlayableCombatUnit(kind)) continue;
                var ov = kv.Value;
                if (ov == null) continue;

                ref readonly var d = ref StarCraftSpecs.GetDefaultSpec(kind);

                int costA = (allowCost && ov.CostA.HasValue && d.CostA > 0)
                    ? ClampStat(ov.CostA.Value, d.CostA, maxDeltaRatio, minFloor: 25, step: 5)
                    : d.CostA;
                int costB = (allowCost && ov.CostB.HasValue && d.CostB > 0)
                    ? ClampStat(ov.CostB.Value, d.CostB, maxDeltaRatio, minFloor: 25, step: 5)
                    : d.CostB;

                int trainTicks = ov.TrainTicks.HasValue
                    ? ClampStat(ov.TrainTicks.Value, d.TrainTicks, maxDeltaRatio, minFloor: 60, step: 5)
                    : d.TrainTicks;

                int maxHp = ov.MaxHp.HasValue
                    ? ClampStat(ov.MaxHp.Value, d.MaxHp, maxDeltaRatio, minFloor: 15, step: d.MaxHp >= 60 ? 5 : 1)
                    : d.MaxHp;

                int maxShield = (d.MaxShield > 0 && ov.MaxShield.HasValue)
                    ? ClampStat(ov.MaxShield.Value, d.MaxShield, maxDeltaRatio, minFloor: 10, step: d.MaxShield >= 60 ? 5 : 1)
                    : d.MaxShield;

                int gDmg = (d.GroundDamage > 0 && ov.GroundDamage.HasValue && !d.IsSuicide)
                    ? ClampStat(ov.GroundDamage.Value, d.GroundDamage, maxDeltaRatio, minFloor: 1, step: 1)
                    : d.GroundDamage;

                int aDmg = (d.AirDamage > 0 && ov.AirDamage.HasValue && !d.IsSuicide)
                    ? ClampStat(ov.AirDamage.Value, d.AirDamage, maxDeltaRatio, minFloor: 1, step: 1)
                    : d.AirDamage;

                int gCd = (d.GroundCooldownTicks > 0 && ov.GroundCooldownTicks.HasValue && !d.IsSuicide)
                    ? ClampStat(ov.GroundCooldownTicks.Value, d.GroundCooldownTicks, maxDeltaRatio, minFloor: 5, step: 1)
                    : d.GroundCooldownTicks;

                int aCd = (d.AirCooldownTicks > 0 && ov.AirCooldownTicks.HasValue && !d.IsSuicide)
                    ? ClampStat(ov.AirCooldownTicks.Value, d.AirCooldownTicks, maxDeltaRatio, minFloor: 5, step: 1)
                    : d.AirCooldownTicks;

                int spd = ov.SpeedPerTickMm.HasValue
                    ? ClampStat(ov.SpeedPerTickMm.Value, d.SpeedPerTickMm, Math.Min(0.10, maxDeltaRatio), minFloor: 80, step: 5)
                    : d.SpeedPerTickMm;

                var updated = new UnitSpec(
                    d.Kind, d.Race, d.ShortName, d.FullName,
                    d.ProducerBuilding, d.Role,
                    costA, costB, trainTicks, d.SpawnCount,
                    maxHp, maxShield, d.MaxEnergy, d.Armor, d.ArmorPerUpgrade,
                    d.Size, d.RadiusMm, spd, d.TurnRateDeg,
                    d.IsFlying, d.IsBio,
                    gDmg, d.GroundDamagePerUpgrade, d.GroundDamageType, d.GroundRangeMm, gCd,
                    aDmg, d.AirDamagePerUpgrade, d.AirDamageType, d.AirRangeMm, aCd,
                    d.MinRangeMm, d.Splash, d.SplashRadiusMm,
                    d.UsesProjectile, d.Projectile,
                    d.IsSuicide, d.CanStim, d.CanSiege, d.CanBurrow,
                    d.IsMedic, d.HasMines, d.HasYamato,
                    d.HasStorm, d.HasPlague, d.IsCarrier,
                    d.ColorR, d.ColorG, d.ColorB);

                StarCraftSpecs.SetSpecOverride(kind, in updated);

                // 캐리어 화력 오버라이드 시 인터셉터 스펙 동기 반영
                if (kind == UnitKind.Carrier && (ov.InterceptorDamage.HasValue || ov.InterceptorCooldownTicks.HasValue))
                {
                    ref readonly var icDef = ref StarCraftSpecs.GetDefaultSpec(UnitKind.Interceptor);
                    int icDmg = ov.InterceptorDamage.HasValue
                        ? ClampStat(ov.InterceptorDamage.Value, icDef.GroundDamage, maxDeltaRatio, minFloor: 2, step: 1)
                        : icDef.GroundDamage;
                    int icCd = ov.InterceptorCooldownTicks.HasValue
                        ? ClampStat(ov.InterceptorCooldownTicks.Value, icDef.GroundCooldownTicks, maxDeltaRatio, minFloor: 10, step: 1)
                        : icDef.GroundCooldownTicks;

                    var icUpdated = new UnitSpec(
                        icDef.Kind, icDef.Race, icDef.ShortName, icDef.FullName,
                        icDef.ProducerBuilding, icDef.Role,
                        icDef.CostA, icDef.CostB, icDef.TrainTicks, icDef.SpawnCount,
                        icDef.MaxHp, icDef.MaxShield, icDef.MaxEnergy, icDef.Armor, icDef.ArmorPerUpgrade,
                        icDef.Size, icDef.RadiusMm, icDef.SpeedPerTickMm, icDef.TurnRateDeg,
                        icDef.IsFlying, icDef.IsBio,
                        icDmg, icDef.GroundDamagePerUpgrade, icDef.GroundDamageType, icDef.GroundRangeMm, icCd,
                        icDmg, icDef.AirDamagePerUpgrade, icDef.AirDamageType, icDef.AirRangeMm, icCd,
                        icDef.MinRangeMm, icDef.Splash, icDef.SplashRadiusMm,
                        icDef.UsesProjectile, icDef.Projectile,
                        icDef.IsSuicide, icDef.CanStim, icDef.CanSiege, icDef.CanBurrow,
                        icDef.IsMedic, icDef.HasMines, icDef.HasYamato,
                        icDef.HasStorm, icDef.HasPlague, icDef.IsCarrier,
                        icDef.ColorR, icDef.ColorG, icDef.ColorB);
                    StarCraftSpecs.SetSpecOverride(UnitKind.Interceptor, in icUpdated);
                }
            }
        }

        public static void PruneNoOpOverrides(BalancePatchDocument doc, double maxDeltaRatio, bool allowCost)
        {
            ApplyToRuntimeSpecs(doc, maxDeltaRatio, allowCost);
            var clean = new Dictionary<string, UnitStatOverride>(StringComparer.OrdinalIgnoreCase);

            foreach (var kind in AllPlayableCombatUnits)
            {
                ref readonly var def = ref StarCraftSpecs.GetDefaultSpec(kind);
                ref readonly var cur = ref StarCraftSpecs.GetSpec(kind);
                string key = GetCanonicalName(kind);
                if (!doc.Units.TryGetValue(key, out var prevOv))
                    doc.Units.TryGetValue(kind.ToString(), out prevOv);

                var ov = new UnitStatOverride { Reason = prevOv?.Reason };
                bool changed = false;

                if (cur.MaxHp != def.MaxHp) { ov.MaxHp = cur.MaxHp; changed = true; }
                if (cur.MaxShield != def.MaxShield) { ov.MaxShield = cur.MaxShield; changed = true; }
                if (cur.GroundDamage != def.GroundDamage) { ov.GroundDamage = cur.GroundDamage; changed = true; }
                if (cur.AirDamage != def.AirDamage) { ov.AirDamage = cur.AirDamage; changed = true; }
                if (cur.GroundCooldownTicks != def.GroundCooldownTicks) { ov.GroundCooldownTicks = cur.GroundCooldownTicks; changed = true; }
                if (cur.AirCooldownTicks != def.AirCooldownTicks) { ov.AirCooldownTicks = cur.AirCooldownTicks; changed = true; }
                if (cur.TrainTicks != def.TrainTicks) { ov.TrainTicks = cur.TrainTicks; changed = true; }
                if (cur.SpeedPerTickMm != def.SpeedPerTickMm) { ov.SpeedPerTickMm = cur.SpeedPerTickMm; changed = true; }
                if (cur.CostA != def.CostA) { ov.CostA = cur.CostA; changed = true; }
                if (cur.CostB != def.CostB) { ov.CostB = cur.CostB; changed = true; }

                if (kind == UnitKind.Carrier)
                {
                    ref readonly var icDef = ref StarCraftSpecs.GetDefaultSpec(UnitKind.Interceptor);
                    ref readonly var icCur = ref StarCraftSpecs.GetSpec(UnitKind.Interceptor);
                    if (icCur.GroundDamage != icDef.GroundDamage) { ov.InterceptorDamage = icCur.GroundDamage; changed = true; }
                    if (icCur.GroundCooldownTicks != icDef.GroundCooldownTicks) { ov.InterceptorCooldownTicks = icCur.GroundCooldownTicks; changed = true; }
                }

                if (changed)
                    clean[key] = ov;
            }

            doc.Units = clean;
            doc.PatchedSpecsHash = $"0x{StarCraftSpecs.ComputeSpecsFingerprint():X8}";
        }

        public static double ComputeL2DeviationSquared(BalancePatchDocument doc)
        {
            if (doc == null || doc.Units == null || doc.Units.Count == 0) return 0.0;
            double sumSq = 0.0;
            foreach (var kv in doc.Units)
            {
                if (!TryParseUnitKind(kv.Key, out var kind) || !StarCraftSpecs.IsPlayableCombatUnit(kind))
                    continue;
                ref readonly var d = ref StarCraftSpecs.GetDefaultSpec(kind);
                var ov = kv.Value;
                if (ov.MaxHp.HasValue && d.MaxHp > 0) sumSq += Sq((ov.MaxHp.Value - d.MaxHp) / (double)d.MaxHp);
                if (ov.MaxShield.HasValue && d.MaxShield > 0) sumSq += Sq((ov.MaxShield.Value - d.MaxShield) / (double)d.MaxShield);
                if (ov.GroundDamage.HasValue && d.GroundDamage > 0) sumSq += Sq((ov.GroundDamage.Value - d.GroundDamage) / (double)d.GroundDamage);
                if (ov.AirDamage.HasValue && d.AirDamage > 0) sumSq += Sq((ov.AirDamage.Value - d.AirDamage) / (double)d.AirDamage);
                if (ov.GroundCooldownTicks.HasValue && d.GroundCooldownTicks > 0) sumSq += Sq((ov.GroundCooldownTicks.Value - d.GroundCooldownTicks) / (double)d.GroundCooldownTicks);
                if (ov.AirCooldownTicks.HasValue && d.AirCooldownTicks > 0) sumSq += Sq((ov.AirCooldownTicks.Value - d.AirCooldownTicks) / (double)d.AirCooldownTicks);
                if (ov.TrainTicks.HasValue && d.TrainTicks > 0) sumSq += Sq((ov.TrainTicks.Value - d.TrainTicks) / (double)d.TrainTicks);
                if (ov.CostA.HasValue && d.CostA > 0) sumSq += Sq((ov.CostA.Value - d.CostA) / (double)d.CostA);
                if (ov.CostB.HasValue && d.CostB > 0) sumSq += Sq((ov.CostB.Value - d.CostB) / (double)d.CostB);
                if (kind == UnitKind.Carrier)
                {
                    ref readonly var ic = ref StarCraftSpecs.GetDefaultSpec(UnitKind.Interceptor);
                    if (ov.InterceptorDamage.HasValue && ic.GroundDamage > 0)
                        sumSq += Sq((ov.InterceptorDamage.Value - ic.GroundDamage) / (double)ic.GroundDamage);
                    if (ov.InterceptorCooldownTicks.HasValue && ic.GroundCooldownTicks > 0)
                        sumSq += Sq((ov.InterceptorCooldownTicks.Value - ic.GroundCooldownTicks) / (double)ic.GroundCooldownTicks);
                }
            }
            return sumSq;
        }

        public static int ClampStat(int candidate, int baseline, double maxDeltaRatio, int minFloor, int step)
        {
            if (baseline <= 0) return 0;
            int rawMin = Math.Max(minFloor, (int)Math.Ceiling(baseline * (1.0 - maxDeltaRatio) - 1e-9));
            int rawMax = Math.Max(rawMin, (int)Math.Floor(baseline * (1.0 + maxDeltaRatio) + 1e-9));
            if (step > 1)
            {
                candidate = ((candidate + step / 2) / step) * step;
                int steppedMin = Math.Max(minFloor, ((rawMin + step - 1) / step) * step);
                int steppedMax = (rawMax / step) * step;
                if (steppedMin <= steppedMax)
                {
                    rawMin = steppedMin;
                    rawMax = steppedMax;
                }
            }
            if (candidate < rawMin) return rawMin;
            if (candidate > rawMax) return rawMax;
            return candidate;
        }

        private static double Sq(double x) => x * x;
    }
}
#endif
