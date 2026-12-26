using System;

namespace LockstepKit.Playtest
{
    public sealed partial class PlaytestRtsSystem
    {
        #region 패시브 타이머 (쉴드·에너지·저그 재생·스팀·모프·플레이그)

        private void UpdateUnitPassiveTimers(int tick)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                u.PrevXmm = u.Xmm;
                u.PrevYmm = u.Ymm;
                u.PrevFacingDeg = u.FacingDeg;
                if (u.CooldownLeft > 0) u.CooldownLeft--;
                if (u.StimTicksLeft > 0) u.StimTicksLeft--;
                if (u.MinePlaceCooldown > 0) u.MinePlaceCooldown--;

                // 시즈모드 / 러커 버로우 변신 타이머 완료 처리
                if (u.MorphTicksLeft > 0)
                {
                    u.MorphTicksLeft--;
                    if (u.MorphTicksLeft == 0)
                    {
                        if (u.Kind == UnitKind.SiegeTank) u.IsSieged = !u.IsSieged;
                        else if (u.Kind == UnitKind.Lurker) u.IsBurrowed = !u.IsBurrowed;
                    }
                }

                // 프로토스 쉴드 자동 재생 (비피격 7초 후 +1/2틱)
                if (u.MaxShield > 0 && !u.IsUnderConstruction && u.Hp > 0)
                {
                    if (u.ShieldRegenDelayTicks > 0) u.ShieldRegenDelayTicks--;
                    else if (u.Shield < u.MaxShield && (tick & 1) == 0) u.Shield++;
                }

                // 액티브 클로킹 에너지 소모 (레이스·고스트) & 에너지 자동 회복
                if (u.RevealTicksLeft > 0) u.RevealTicksLeft--;
                if (u.IsCloaked && u.Hp > 0)
                {
                    u.Energy -= StarCraftSpecs.CloakDrainPerTick;
                    if (u.Energy <= 0)
                    {
                        u.Energy = 0;
                        u.IsCloaked = false;
                    }
                }
                else if (u.MaxEnergy > 0 && u.Energy < u.MaxEnergy && u.Hp > 0)
                {
                    u.Energy = Math.Min(u.MaxEnergy, u.Energy + 1);
                }

                // 저그 생체 자연 체력 재생 (+1 HP / 20틱)
                if (u.Hp > 0 && u.Hp < u.MaxHp && !u.IsUnderConstruction && GetPlayerRace(u.OwnerId) == RaceKind.Zerg)
                {
                    u.RegenAccum++;
                    if (u.RegenAccum >= 20)
                    {
                        u.RegenAccum = 0;
                        u.Hp++;
                    }
                }

                // 디파일러 플레이그 지속 피해 (10틱마다 -10 HP, 최소 1 HP 유지!)
                if (u.PlagueTicksLeft > 0 && u.Hp > 0)
                {
                    u.PlagueTicksLeft--;
                    if (u.PlagueTicksLeft % 10 == 0 && u.Hp > 1 && u.StasisTicksLeft <= 0)
                    {
#if DEBUG
                        int prevHp = u.Hp;
#endif
                        u.Hp = Math.Max(1, u.Hp - 10);
#if DEBUG
                        if (DebugTelemetry != null && prevHp > u.Hp && u.DebugPlagueOwnerId > 0)
                            DebugTelemetry.RecordCombatImpact(u.DebugPlagueOwnerId, UnitKind.Defiler, u, prevHp - u.Hp, killed: false);
#endif
                    }
                }

                // 신규 상태이상 타이머 (매트릭스 · 이레디에이트 · 락다운/마엘스트롬 · 스테이시스 · 인스네어 · 애시드스포어 · 소환수 수명)
                if (u.MatrixTicksLeft > 0)
                {
                    u.MatrixTicksLeft--;
                    if (u.MatrixTicksLeft == 0) u.MatrixHp = 0;
                }
                if (u.LockdownTicksLeft > 0) u.LockdownTicksLeft--;
                if (u.StasisTicksLeft > 0) u.StasisTicksLeft--;
                if (u.EnsnareTicksLeft > 0) u.EnsnareTicksLeft--;
                if (u.AcidSporeTicksLeft > 0)
                {
                    u.AcidSporeTicksLeft--;
                    if (u.AcidSporeTicksLeft == 0) u.AcidSpores = 0;
                }
                if (u.IrradiateTicksLeft > 0 && u.Hp > 0)
                {
                    u.IrradiateTicksLeft--;
                    if (u.IrradiateTicksLeft % 10 == 0)
                    {
                        long ir2 = (long)StarCraftSpecs.IrradiateRadiusMm * StarCraftSpecs.IrradiateRadiusMm;
                        for (int j = 0; j < _units.Count; j++)
                        {
                            var b = _units[j];
                            if (b.Hp <= 0 || IsBuilding(b.Kind) || b.StasisTicksLeft > 0) continue;
                            bool isBio = b.Kind == UnitKind.Worker || (StarCraftSpecs.HasCombatSpec(b.Kind) && StarCraftSpecs.GetSpec(b.Kind).IsBio);
                            if (!isBio) continue;
                            long bdx = b.Xmm - u.Xmm, bdy = b.Ymm - u.Ymm;
                            if (bdx * bdx + bdy * bdy <= ir2)
                            {
#if DEBUG
                                SetDebugDamageContext(u.DebugIrradiateOwnerId, UnitKind.ScienceVessel);
#endif
                                ApplyStarCraftDamage(b, 12, DamageType.Spell);
                            }
                        }
                    }
                }
                if (u.LifeTicksLeft > 0 && u.Hp > 0)
                {
                    u.LifeTicksLeft--;
                    if (u.LifeTicksLeft == 0) u.Hp = 0;
                }

                if (!u.IsFlying)
                {
                    u.InShallowWater = Terrain.GetTerrainAtMm(u.Xmm, u.Ymm) == TileTerrain.ShallowWater;
                    u.HeightLevel = Terrain.GetHeightAtMm(u.Xmm, u.Ymm);
                }
                else
                {
                    u.InShallowWater = false;
                    u.HeightLevel = 3;
                }
            }
        }

        #endregion

        #region 스마트 [D] 특수 기믹 명령 (스팀팩·시즈·버로우·마인·스톰·야마토·플레이그·회복)

        public void IssueSmartSpecialAbility(int playerId, int[] unitIds, int tick)
        {
            if (_winnerPlayerId != 0 || unitIds == null || unitIds.Length == 0) return;
            bool anySpecialUsed = false;

            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;

                // 1) 마린·파이어뱃: 스팀팩!
                if ((u.Kind == UnitKind.Marine || u.Kind == UnitKind.Firebat) && u.Hp > StarCraftSpecs.StimHpCost + 4 && u.StimTicksLeft < 40)
                {
                    u.Hp -= StarCraftSpecs.StimHpCost;
                    u.StimTicksLeft = StarCraftSpecs.StimDurationTicks;
                    anySpecialUsed = true;
                }
                // 2) 시즈 탱크: 시즈 모드 토글!
                else if (u.Kind == UnitKind.SiegeTank && u.MorphTicksLeft <= 0)
                {
                    u.MorphTicksLeft = StarCraftSpecs.MorphDurationTicks;
                    if (!u.IsSieged) { u.Order = UnitOrder.Idle; u.Path.Clear(); }
                    anySpecialUsed = true;
                }
                // 3) 러커: 버로우 모드 토글!
                else if (u.Kind == UnitKind.Lurker && u.MorphTicksLeft <= 0)
                {
                    u.MorphTicksLeft = StarCraftSpecs.MorphDurationTicks;
                    if (!u.IsBurrowed) { u.Order = UnitOrder.Idle; u.Path.Clear(); }
                    anySpecialUsed = true;
                }
                // 4) 벌처: 스파이더 마인 매설!
                else if (u.Kind == UnitKind.Vulture && u.MinesLeft > 0 && u.MinePlaceCooldown <= 0)
                {
                    PlantSpiderMine(u);
                    anySpecialUsed = true;
                }
                // 4.5) 레이스: 클로킹 토글!
                else if (u.Kind == UnitKind.Wraith)
                {
                    if (u.IsCloaked)
                    {
                        u.IsCloaked = false;
                        anySpecialUsed = true;
                    }
                    else if (u.Energy >= StarCraftSpecs.CloakActivateEnergy)
                    {
                        u.Energy -= StarCraftSpecs.CloakActivateEnergy;
                        u.IsCloaked = true;
                        anySpecialUsed = true;
                    }
                }
                // 5) 마법 유닛 즉시 시전 시도 (고스트는 미시전 시 클로킹 토글!)
                else if (TryAutoCastSpell(u, tick))
                {
                    anySpecialUsed = true;
                }
                else if (u.Kind == UnitKind.Ghost)
                {
                    if (u.IsCloaked)
                    {
                        u.IsCloaked = false;
                        anySpecialUsed = true;
                    }
                    else if (u.Energy >= StarCraftSpecs.CloakActivateEnergy)
                    {
                        u.Energy -= StarCraftSpecs.CloakActivateEnergy;
                        u.IsCloaked = true;
                        anySpecialUsed = true;
                    }
                }
            }

            if (!anySpecialUsed)
                IssueHealAbility(playerId, unitIds);
        }

        public void IssueHealAbility(int playerId, int[] unitIds)
        {
            if (_winnerPlayerId != 0 || unitIds == null || unitIds.Length == 0) return;
            if (!CanAfford(playerId, HealCostA, HealCostB)) return;

            bool anyHealed = false;
            for (int i = 0; i < unitIds.Length; i++)
            {
                var u = FindUnit(unitIds[i]);
                if (u == null || u.OwnerId != playerId || u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                if (u.Hp < u.MaxHp || u.Shield < u.MaxShield)
                {
                    u.Hp = Math.Min(u.MaxHp, u.Hp + HealAmount);
                    if (u.MaxShield > 0) u.Shield = Math.Min(u.MaxShield, u.Shield + HealAmount);
                    anyHealed = true;
                }
            }
            if (anyHealed) SpendResources(playerId, HealCostA, HealCostB);
        }

        #endregion

        #region 유닛 고유 기믹 (메딕·마인·캐리어·인터셉터·자동 시즈/버로우/스팀/마법)

        private void PlantSpiderMine(UnitState vulture)
        {
            vulture.MinesLeft--;
            vulture.MinePlaceCooldown = 45;
            var mine = SpawnUnit(vulture.OwnerId, UnitKind.SpiderMine, vulture.Xmm, vulture.Ymm, false, false);
            mine.IsBurrowed = true; // 매설 상태는 은폐! (추격 시작 시 지면 부상)
            mine.Order = UnitOrder.HoldPosition;
        }

        private void UpdateSpiderMine(UnitState mine, int tick)
        {
            // 적 지상 유닛이 감지 반경 내에 들어오면 지면 부상(은폐 해제) 후 추격 자폭 스플래시!
            UnitState target = FindNearestGroundEnemyForMine(mine, StarCraftSpecs.SpiderMineTriggerMm);
            if (target == null) return;
            mine.IsBurrowed = false;

            long dx = target.Xmm - mine.Xmm, dy = target.Ymm - mine.Ymm;
            long detR = mine.RadiusMm + target.RadiusMm + 1_100;
            if (dx * dx + dy * dy <= detR * detR)
            {
#if DEBUG
                SetDebugDamageContext(mine.OwnerId, UnitKind.Vulture);
#endif
                ApplyRadialSplashDamage(mine.OwnerId, mine.Xmm, mine.Ymm, StarCraftSpecs.SpiderMineSplashMm,
                    StarCraftSpecs.SpiderMineDamage, DamageType.Explosive, groundOnly: true, airOnly: false, tick, effectStyle: 3);
                mine.Hp = 0;
            }
            else
            {
                MoveStepWithTerrain(mine, target.Xmm, target.Ymm, tick);
            }
        }

        private UnitState FindNearestGroundEnemyForMine(UnitState mine, int rangeMm)
        {
            long bestD2 = (long)rangeMm * rangeMm;
            UnitState best = null;
            for (int i = 0; i < _units.Count; i++)
            {
                var o = _units[i];
                if (o.Hp <= 0 || !IsEnemy(mine.OwnerId, o.OwnerId)) continue;
                if (o.IsFlying || IsBuilding(o.Kind) || o.Kind == UnitKind.SpiderMine || o.Kind == UnitKind.Vulture) continue;
                long dx = o.Xmm - mine.Xmm, dy = o.Ymm - mine.Ymm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && o.Id < best.Id)) { bestD2 = d2; best = o; }
            }
            return best;
        }

        private void UpdateCarrierLogic(UnitState carrier, int tick)
        {
            int curInterceptors = 0;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp > 0 && u.Kind == UnitKind.Interceptor && u.ParentUnitId == carrier.Id)
                    curInterceptors++;
            }
            if (curInterceptors < StarCraftSpecs.CarrierMaxInterceptors)
            {
                carrier.CarrierSpawnTimer++;
                if (carrier.CarrierSpawnTimer >= 45)
                {
                    carrier.CarrierSpawnTimer = 0;
                    var ic = SpawnUnit(carrier.OwnerId, UnitKind.Interceptor, carrier.Xmm + _rng.Range(-1_000, 1_001), carrier.Ymm + _rng.Range(-1_000, 1_001), false, false);
                    ic.ParentUnitId = carrier.Id;
                }
            }
        }

        private void UpdateInterceptor(UnitState ic, int tick)
        {
            var carrier = FindUnit(ic.ParentUnitId);
            if (carrier == null || carrier.Hp <= 0) { ic.Hp = 0; return; }

            // 캐리어의 지정 대상 또는 캐리어 반경 15.5m 이내 최인접 적 공략
            UnitState target = carrier.Order == UnitOrder.AttackUnit ? FindUnit(carrier.TargetUnitId) : null;
            if (target == null || target.Hp <= 0 || !IsEnemy(ic.OwnerId, target.OwnerId))
                target = FindNearestAttackableEnemyFromPoint(ic, carrier.Xmm, carrier.Ymm, 15_500);

            if (target != null)
            {
                long dx = target.Xmm - ic.Xmm, dy = target.Ymm - ic.Ymm;
                long range = 4_200 + target.RadiusMm;
                if (dx * dx + dy * dy <= range * range)
                {
                    if (ic.CooldownLeft <= 0)
                        TryAttack(ic, target, tick);
                    // 사격 후 타겟 주위 선회 기동
                    int angIdx = (tick / 8 + ic.Id) & 7;
                    int[,] orbit = { { 2_800, 0 }, { 2_000, 2_000 }, { 0, 2_800 }, { -2_000, 2_000 }, { -2_800, 0 }, { -2_000, -2_000 }, { 0, -2_800 }, { 2_000, -2_000 } };
                    MoveFlyingStep(ic, target.Xmm + orbit[angIdx, 0], target.Ymm + orbit[angIdx, 1]);
                }
                else
                {
                    MoveFlyingStep(ic, target.Xmm, target.Ymm);
                }
            }
            else
            {
                // 대기 중: 캐리어 주위 호위 선회
                int angIdx = (tick / 10 + ic.Id) & 7;
                int[,] orbit = { { 2_200, 0 }, { 1_600, 1_600 }, { 0, 2_200 }, { -1_600, 1_600 }, { -2_200, 0 }, { -1_600, -1_600 }, { 0, -2_200 }, { 1_600, -1_600 } };
                MoveFlyingStep(ic, carrier.Xmm + orbit[angIdx, 0], carrier.Ymm + orbit[angIdx, 1]);
            }
        }

        private bool TryUpdateMedicHeal(UnitState medic, int tick)
        {
            if (medic.Order == UnitOrder.Move || medic.Energy < 5) return false;
            UnitState best = null;
            long bestD2 = 14_000L * 14_000L;
            for (int i = 0; i < _units.Count; i++)
            {
                var o = _units[i];
                if (o.Id == medic.Id || o.OwnerId != medic.OwnerId || o.Hp <= 0 || o.Hp >= o.MaxHp) continue;
                if (IsBuilding(o.Kind) || o.IsFlying) continue;
                bool isBio = o.Kind == UnitKind.Worker || (StarCraftSpecs.HasCombatSpec(o.Kind) && StarCraftSpecs.GetSpec(o.Kind).IsBio);
                if (!isBio) continue;
                long dx = o.Xmm - medic.Xmm, dy = o.Ymm - medic.Ymm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && o.Id < best.Id)) { bestD2 = d2; best = o; }
            }
            if (best == null) return false;

            long hdx = best.Xmm - medic.Xmm, hdy = best.Ymm - medic.Ymm;
            long reach = medic.RadiusMm + best.RadiusMm + 2_600;
            if (hdx * hdx + hdy * hdy <= reach * reach)
            {
                TurnTowards(medic, hdx, hdy);
                medic.Energy -= 5;
#if DEBUG
                int prevAllyHp = best.Hp;
#endif
                best.Hp = Math.Min(best.MaxHp, best.Hp + 3);
#if DEBUG
                if (DebugTelemetry != null && best.Hp > prevAllyHp)
                    DebugTelemetry.RecordSupportImpact(medic.OwnerId, UnitKind.Medic, best, best.Hp - prevAllyHp);
#endif
                if (tick % 3 == 0)
                {
                    _recentEffects.Add(new AttackEffect
                    {
                        FromXmm = medic.Xmm, FromYmm = medic.Ymm, ToXmm = best.Xmm, ToYmm = best.Ymm,
                        OwnerId = medic.OwnerId, SpawnTick = tick, EffectStyle = 2,
                    });
                }
            }
            else ChaseWithPathfinding(medic, best.Xmm, best.Ymm, tick);
            return true;
        }

        private void TryAutoCombatGimmick(UnitState u, UnitState target, int tick)
        {
            long dx = target.Xmm - u.Xmm, dy = target.Ymm - u.Ymm;
            long d2 = dx * dx + dy * dy;

            // 마린·파이어뱃: 교전 시 스팀팩 자동 발동!
            if ((u.Kind == UnitKind.Marine || u.Kind == UnitKind.Firebat) && u.StimTicksLeft == 0 && u.Hp > 24 && d2 <= 10_000L * 10_000L)
            {
                u.Hp -= StarCraftSpecs.StimHpCost;
                u.StimTicksLeft = StarCraftSpecs.StimDurationTicks;
            }
            // 벌처: 적 지상 유닛 접근 시 스파이더 마인 자동 매설!
            else if (u.Kind == UnitKind.Vulture && u.MinesLeft > 0 && u.MinePlaceCooldown <= 0 && !target.IsFlying && !IsBuilding(target.Kind) && d2 <= 12_500L * 12_500L)
            {
                PlantSpiderMine(u);
            }
            // 시즈 탱크: 적정 사거리(7m~20.5m)에 적 포착 시 자동 시즈 모드 전환! 너무 가까우면(4m 이하) 자동 해제!
            else if (u.Kind == UnitKind.SiegeTank && u.MorphTicksLeft <= 0 && !target.IsFlying)
            {
                if (!u.IsSieged && d2 >= 7_500L * 7_500L && d2 <= 20_500L * 20_500L)
                    u.MorphTicksLeft = StarCraftSpecs.MorphDurationTicks;
                else if (u.IsSieged && d2 < (long)StarCraftSpecs.SiegeMinRangeMm * StarCraftSpecs.SiegeMinRangeMm)
                    u.MorphTicksLeft = StarCraftSpecs.MorphDurationTicks;
            }
            // 러커: 적 지상 사거리(12m) 내 포착 시 자동 버로우!
            else if (u.Kind == UnitKind.Lurker && u.MorphTicksLeft <= 0 && !target.IsFlying)
            {
                if (!u.IsBurrowed && d2 <= 11_800L * 11_800L)
                    u.MorphTicksLeft = StarCraftSpecs.MorphDurationTicks;
            }
            // 레이스·고스트: 교전 돌입 시 에너지 충분하면 자동 클로킹!
            else if (StarCraftSpecs.CanActiveCloak(u.Kind) && !u.IsCloaked && u.RevealTicksLeft <= 0
                && u.Energy >= StarCraftSpecs.CloakActivateEnergy + 150 && d2 <= 13_500L * 13_500L)
            {
                u.Energy -= StarCraftSpecs.CloakActivateEnergy;
                u.IsCloaked = true;
            }
        }

        private bool TryAutoCastSpell(UnitState u, int tick)
        {
            if (u.MaxEnergy <= 0 || u.Order == UnitOrder.Move) return false;

            // 1) 하이템플러: 사이오닉 스톰 (적 2기 이상 밀집 또는 최인접 적)
            if (u.Kind == UnitKind.HighTemplar && u.Energy >= StarCraftSpecs.StormEnergyCost)
            {
                var tgt = FindSpellClusterTarget(u, StarCraftSpecs.StormRangeMm, StarCraftSpecs.StormRadiusMm, requireNotPlagued: false);
                if (tgt != null)
                {
                    u.Energy -= StarCraftSpecs.StormEnergyCost;
                    TurnTowards(u, tgt.Xmm - u.Xmm, tgt.Ymm - u.Ymm);
                    _spellZones.Add(new SpellZoneState
                    {
                        Id = _nextSpellZoneId++, OwnerId = u.OwnerId, Kind = SpellZoneKind.PsionicStorm,
                        Xmm = tgt.Xmm, Ymm = tgt.Ymm, RadiusMm = StarCraftSpecs.StormRadiusMm,
                        TicksLeft = StarCraftSpecs.StormDurationTicks, PulseCooldown = 0,
                        DamagePerPulse = StarCraftSpecs.StormDamagePerPulse,
                    });
                    _recentEffects.Add(new AttackEffect
                    {
                        FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = tgt.Xmm, ToYmm = tgt.Ymm,
                        OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, RadiusMm = StarCraftSpecs.StormRadiusMm,
                    });
                    return true;
                }
            }
            // 2) 디파일러: 플레이그!
            else if (u.Kind == UnitKind.Defiler && u.Energy >= StarCraftSpecs.PlagueEnergyCost)
            {
                var tgt = FindSpellClusterTarget(u, StarCraftSpecs.PlagueRangeMm, StarCraftSpecs.PlagueRadiusMm, requireNotPlagued: true);
                if (tgt != null)
                {
                    u.Energy -= StarCraftSpecs.PlagueEnergyCost;
                    TurnTowards(u, tgt.Xmm - u.Xmm, tgt.Ymm - u.Ymm);
                    _spellZones.Add(new SpellZoneState
                    {
                        Id = _nextSpellZoneId++, OwnerId = u.OwnerId, Kind = SpellZoneKind.Plague,
                        Xmm = tgt.Xmm, Ymm = tgt.Ymm, RadiusMm = StarCraftSpecs.PlagueRadiusMm,
                        TicksLeft = 18, PulseCooldown = 0, DamagePerPulse = 0,
                    });
                    // 반경 내 적에게 즉시 플레이그 감염!
                    long r2 = (long)StarCraftSpecs.PlagueRadiusMm * StarCraftSpecs.PlagueRadiusMm;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var e = _units[i];
                        if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId)) continue;
                        long dx = e.Xmm - tgt.Xmm, dy = e.Ymm - tgt.Ymm;
                        if (dx * dx + dy * dy <= r2)
                        {
                            e.PlagueTicksLeft = StarCraftSpecs.PlagueDurationTicks;
                            e.RevealTicksLeft = Math.Max(e.RevealTicksLeft, StarCraftSpecs.PlagueDurationTicks);
#if DEBUG
                            e.DebugPlagueOwnerId = u.OwnerId;
#endif
                        }
                    }
                    return true;
                }
            }
            // 3) 배틀크루저: 야마토 포 (에너지 150 → 고체력 적/건물에 260 데미지 투사체!)
            else if (u.Kind == UnitKind.Battlecruiser && u.Energy >= StarCraftSpecs.YamatoEnergyCost)
            {
                UnitState best = null;
                int bestHp = 110;
                long maxD2 = (long)StarCraftSpecs.YamatoRangeMm * StarCraftSpecs.YamatoRangeMm;
                for (int i = 0; i < _units.Count; i++)
                {
                    var e = _units[i];
                    if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || e.StasisTicksLeft > 0 || !IsUnitDetectedBy(e, u.OwnerId)) continue;
                    long dx = e.Xmm - u.Xmm, dy = e.Ymm - u.Ymm;
                    if (dx * dx + dy * dy > maxD2) continue;
                    int effHp = e.Hp + e.Shield;
                    if (effHp > bestHp || (effHp == bestHp && best != null && e.Id < best.Id))
                    { bestHp = effHp; best = e; }
                }
                if (best != null)
                {
                    u.Energy -= StarCraftSpecs.YamatoEnergyCost;
                    TurnTowards(u, best.Xmm - u.Xmm, best.Ymm - u.Ymm);
                    SpawnProjectile(u, best, StarCraftSpecs.YamatoDamage, DamageType.Spell, ProjectileKind.Yamato, 0, 1_150, false, false, 0);
                    return true;
                }
            }
            // 4) 고스트: 핵미사일 (에너지 175 · 밀집/건물) & 락다운 (에너지 100 · 적 기계 정지)
            else if (u.Kind == UnitKind.Ghost)
            {
                if (u.Energy >= StarCraftSpecs.NukeEnergyCost)
                {
                    UnitState nukeTgt = FindSpellClusterTarget(u, 16_500, 7_500, requireNotPlagued: false);
                    if (nukeTgt == null)
                    {
                        var eb = FindNearestEnemyBase(u.OwnerId, u.Xmm, u.Ymm);
                        if (eb != null)
                        {
                            long dx = eb.Xmm - u.Xmm, dy = eb.Ymm - u.Ymm;
                            if (dx * dx + dy * dy <= 16_500L * 16_500L) nukeTgt = eb;
                        }
                    }
                    if (nukeTgt != null)
                    {
                        u.Energy -= StarCraftSpecs.NukeEnergyCost;
                        TurnTowards(u, nukeTgt.Xmm - u.Xmm, nukeTgt.Ymm - u.Ymm);
                        _spellZones.Add(new SpellZoneState
                        {
                            Id = _nextSpellZoneId++, OwnerId = u.OwnerId, Kind = SpellZoneKind.NuclearStrike,
                            Xmm = nukeTgt.Xmm, Ymm = nukeTgt.Ymm, RadiusMm = StarCraftSpecs.NukeRadiusMm,
                            TicksLeft = StarCraftSpecs.NukeCountdownTicks, PulseCooldown = 0, DamagePerPulse = StarCraftSpecs.NukeDamage,
                        });
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = nukeTgt.Xmm, ToYmm = nukeTgt.Ymm,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, RadiusMm = 3_500,
                        });
                        return true;
                    }
                }
                if (u.Energy >= StarCraftSpecs.LockdownEnergyCost)
                {
                    UnitState bestMech = null; int bestScore = 0;
                    const long r2 = 15_000L * 15_000L;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var e = _units[i];
                        if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || IsBuilding(e.Kind) || e.LockdownTicksLeft > 15 || e.StasisTicksLeft > 0 || !IsUnitDetectedBy(e, u.OwnerId)) continue;
                        if (!StarCraftSpecs.HasCombatSpec(e.Kind) || StarCraftSpecs.GetSpec(e.Kind).IsBio) continue;
                        long dx = e.Xmm - u.Xmm, dy = e.Ymm - u.Ymm;
                        if (dx * dx + dy * dy > r2) continue;
                        int sc = e.MaxHp + e.MaxShield;
                        if (sc > bestScore || (sc == bestScore && bestMech != null && e.Id < bestMech.Id)) { bestScore = sc; bestMech = e; }
                    }
                    if (bestMech != null)
                    {
                        u.Energy -= StarCraftSpecs.LockdownEnergyCost;
                        TurnTowards(u, bestMech.Xmm - u.Xmm, bestMech.Ymm - u.Ymm);
                        bestMech.LockdownTicksLeft = StarCraftSpecs.LockdownDurationTicks;
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = bestMech.Xmm, ToYmm = bestMech.Ymm,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, ToAir = bestMech.IsFlying,
                        });
                        return true;
                    }
                }
            }
            // 5) 사이언스 베슬: EMP (쉴드/에너지 제거) · 이레디에이트 (생체 방사능) · 디펜시브 매트릭스 (아군 250 보호막)
            else if (u.Kind == UnitKind.ScienceVessel)
            {
                if (u.Energy >= StarCraftSpecs.EmpEnergyCost)
                {
                    UnitState empTgt = null; int bestVal = 90;
                    const long r2 = 15_500L * 15_500L;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var e = _units[i];
                        if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || e.StasisTicksLeft > 0 || !IsUnitDetectedBy(e, u.OwnerId)) continue;
                        int val = e.Shield + e.Energy / 10;
                        if (val < bestVal) continue;
                        long dx = e.Xmm - u.Xmm, dy = e.Ymm - u.Ymm;
                        if (dx * dx + dy * dy > r2) continue;
                        bestVal = val; empTgt = e;
                    }
                    if (empTgt != null)
                    {
                        u.Energy -= StarCraftSpecs.EmpEnergyCost;
                        TurnTowards(u, empTgt.Xmm - u.Xmm, empTgt.Ymm - u.Ymm);
                        long er2 = (long)StarCraftSpecs.EmpRadiusMm * StarCraftSpecs.EmpRadiusMm;
                        for (int i = 0; i < _units.Count; i++)
                        {
                            var e = _units[i];
                            if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || e.StasisTicksLeft > 0) continue;
                            long dx = e.Xmm - empTgt.Xmm, dy = e.Ymm - empTgt.Ymm;
                            if (dx * dx + dy * dy <= er2)
                            {
#if DEBUG
                                if (DebugTelemetry != null && e.Shield > 0)
                                    DebugTelemetry.RecordCombatImpact(u.OwnerId, UnitKind.ScienceVessel, e, e.Shield, killed: false);
#endif
                                e.Shield = 0; e.Energy = 0; e.ShieldRegenDelayTicks = 140;
                                e.IsCloaked = false;
                                e.RevealTicksLeft = Math.Max(e.RevealTicksLeft, StarCraftSpecs.EmpRevealDurationTicks);
                            }
                        }
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = empTgt.Xmm, ToYmm = empTgt.Ymm,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, RadiusMm = StarCraftSpecs.EmpRadiusMm,
                            FromAir = true, ToAir = empTgt.IsFlying, HitSurface = 3, DmgType = DamageType.Spell,
                        });
                        return true;
                    }
                }
                if (u.Energy >= StarCraftSpecs.IrradiateEnergyCost)
                {
                    UnitState bioTgt = null; int bestHp = 35;
                    const long r2 = 15_000L * 15_000L;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var e = _units[i];
                        if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || IsBuilding(e.Kind) || e.IrradiateTicksLeft > 20 || e.StasisTicksLeft > 0 || !IsUnitDetectedBy(e, u.OwnerId)) continue;
                        if (!StarCraftSpecs.HasCombatSpec(e.Kind) || !StarCraftSpecs.GetSpec(e.Kind).IsBio) continue;
                        long dx = e.Xmm - u.Xmm, dy = e.Ymm - u.Ymm;
                        if (dx * dx + dy * dy > r2) continue;
                        if (e.Hp > bestHp || (e.Hp == bestHp && bioTgt != null && e.Id < bioTgt.Id)) { bestHp = e.Hp; bioTgt = e; }
                    }
                    if (bioTgt != null)
                    {
                        u.Energy -= StarCraftSpecs.IrradiateEnergyCost;
                        TurnTowards(u, bioTgt.Xmm - u.Xmm, bioTgt.Ymm - u.Ymm);
                        bioTgt.IrradiateTicksLeft = StarCraftSpecs.IrradiateDurationTicks;
                        bioTgt.RevealTicksLeft = Math.Max(bioTgt.RevealTicksLeft, StarCraftSpecs.IrradiateDurationTicks);
#if DEBUG
                        bioTgt.DebugIrradiateOwnerId = u.OwnerId;
#endif
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = bioTgt.Xmm, ToYmm = bioTgt.Ymm,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 2, FromAir = true, ToAir = bioTgt.IsFlying,
                        });
                        return true;
                    }
                }
                if (u.Energy >= StarCraftSpecs.MatrixEnergyCost)
                {
                    UnitState ally = null; int bestScore = 0;
                    const long r2 = 15_000L * 15_000L;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var a = _units[i];
                        if (a.Id == u.Id || a.OwnerId != u.OwnerId || a.Hp <= 0 || !IsCombatUnit(a.Kind) || a.MatrixHp > 0) continue;
                        if (a.Hp >= a.MaxHp * 90 / 100) continue;
                        long dx = a.Xmm - u.Xmm, dy = a.Ymm - u.Ymm;
                        if (dx * dx + dy * dy > r2) continue;
                        int sc = a.MaxHp + (a.MaxHp - a.Hp) * 2;
                        if (sc > bestScore || (sc == bestScore && ally != null && a.Id < ally.Id)) { bestScore = sc; ally = a; }
                    }
                    if (ally != null)
                    {
                        u.Energy -= StarCraftSpecs.MatrixEnergyCost;
                        ally.MatrixHp = StarCraftSpecs.MatrixShieldHp;
                        ally.MatrixTicksLeft = StarCraftSpecs.MatrixDurationTicks;
#if DEBUG
                        ally.DebugMatrixOwnerId = u.OwnerId;
#endif
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = ally.Xmm, ToYmm = ally.Ymm,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 2, FromAir = true, ToAir = ally.IsFlying,
                        });
                        return true;
                    }
                }
            }
            // 6) 다크 아콘: 마인드 컨트롤 (적 고급 유닛 탈취) · 피드백 (에너지 폭파) · 마엘스트롬 (생체 광역 마비)
            else if (u.Kind == UnitKind.DarkArchon)
            {
                if (u.Energy >= StarCraftSpecs.MindControlEnergyCost && CountUnits(u.OwnerId) < MaxUnitsPerPlayer)
                {
                    UnitState mcTgt = null; int bestVal = 140;
                    const long r2 = 14_000L * 14_000L;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var e = _units[i];
                        if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || !IsCombatUnit(e.Kind) || e.StasisTicksLeft > 0 || !IsUnitDetectedBy(e, u.OwnerId)) continue;
                        int val = e.MaxHp + e.MaxShield;
                        if (val < bestVal) continue;
                        long dx = e.Xmm - u.Xmm, dy = e.Ymm - u.Ymm;
                        if (dx * dx + dy * dy > r2) continue;
                        if (val > bestVal || (val == bestVal && mcTgt != null && e.Id < mcTgt.Id)) { bestVal = val; mcTgt = e; }
                    }
                    if (mcTgt != null)
                    {
                        u.Energy -= StarCraftSpecs.MindControlEnergyCost;
                        u.Shield = 0; // 스타 원작 마인드 컨트롤 쉴드 0 소모!
                        u.ShieldRegenDelayTicks = 140;
                        TurnTowards(u, mcTgt.Xmm - u.Xmm, mcTgt.Ymm - u.Ymm);
#if DEBUG
                        DebugTelemetry?.RecordUnitStolen(u.OwnerId, UnitKind.DarkArchon, mcTgt);
#endif
                        mcTgt.OwnerId = u.OwnerId;
                        mcTgt.Order = UnitOrder.Idle;
                        mcTgt.TargetUnitId = -1;
                        mcTgt.Path.Clear();
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = mcTgt.Xmm, ToYmm = mcTgt.Ymm,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, RadiusMm = 2_400, ToAir = mcTgt.IsFlying,
                        });
                        return true;
                    }
                }
                if (u.Energy >= StarCraftSpecs.FeedbackEnergyCost)
                {
                    UnitState fbTgt = null; int bestEn = 400;
                    const long r2 = 15_000L * 15_000L;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var e = _units[i];
                        if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || e.Energy < bestEn || e.StasisTicksLeft > 0 || !IsUnitDetectedBy(e, u.OwnerId)) continue;
                        long dx = e.Xmm - u.Xmm, dy = e.Ymm - u.Ymm;
                        if (dx * dx + dy * dy > r2) continue;
                        bestEn = e.Energy; fbTgt = e;
                    }
                    if (fbTgt != null)
                    {
                        u.Energy -= StarCraftSpecs.FeedbackEnergyCost;
                        TurnTowards(u, fbTgt.Xmm - u.Xmm, fbTgt.Ymm - u.Ymm);
                        int dmg = Math.Max(10, fbTgt.Energy / 10);
                        fbTgt.Energy = 0;
#if DEBUG
                        SetDebugDamageContext(u.OwnerId, UnitKind.DarkArchon);
#endif
                        ApplyStarCraftDamage(fbTgt, dmg, DamageType.Spell);
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = fbTgt.Xmm, ToYmm = fbTgt.Ymm,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, ToAir = fbTgt.IsFlying, DmgType = DamageType.Spell,
                        });
                        return true;
                    }
                }
                if (u.Energy >= StarCraftSpecs.MaelstromEnergyCost)
                {
                    var tgt = FindSpellClusterTarget(u, 14_500, StarCraftSpecs.MaelstromRadiusMm, requireNotPlagued: false);
                    if (tgt != null)
                    {
                        long mr2 = (long)StarCraftSpecs.MaelstromRadiusMm * StarCraftSpecs.MaelstromRadiusMm;
                        int hitBio = 0;
                        for (int i = 0; i < _units.Count; i++)
                        {
                            var e = _units[i];
                            if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || IsBuilding(e.Kind) || e.StasisTicksLeft > 0) continue;
                            if (!StarCraftSpecs.HasCombatSpec(e.Kind) || !StarCraftSpecs.GetSpec(e.Kind).IsBio) continue;
                            long dx = e.Xmm - tgt.Xmm, dy = e.Ymm - tgt.Ymm;
                            if (dx * dx + dy * dy <= mr2) { e.LockdownTicksLeft = StarCraftSpecs.MaelstromDurationTicks; hitBio++; }
                        }
                        if (hitBio > 0)
                        {
                            u.Energy -= StarCraftSpecs.MaelstromEnergyCost;
                            TurnTowards(u, tgt.Xmm - u.Xmm, tgt.Ymm - u.Ymm);
                            _recentEffects.Add(new AttackEffect
                            {
                                FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = tgt.Xmm, ToYmm = tgt.Ymm,
                                OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, RadiusMm = StarCraftSpecs.MaelstromRadiusMm,
                            });
                            return true;
                        }
                    }
                }
            }
            // 7) 아비터: 스테이시스 필드 (8초 무적 동결) & 리콜 (아군 최대 8기 소환)
            else if (u.Kind == UnitKind.Arbiter)
            {
                if (u.Energy >= StarCraftSpecs.StasisEnergyCost)
                {
                    var tgt = FindSpellClusterTarget(u, 15_000, StarCraftSpecs.StasisRadiusMm, requireNotPlagued: false);
                    if (tgt != null)
                    {
                        long sr2 = (long)StarCraftSpecs.StasisRadiusMm * StarCraftSpecs.StasisRadiusMm;
                        int frozen = 0;
                        for (int i = 0; i < _units.Count; i++)
                        {
                            var e = _units[i];
                            if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || IsBuilding(e.Kind) || e.StasisTicksLeft > 0) continue;
                            long dx = e.Xmm - tgt.Xmm, dy = e.Ymm - tgt.Ymm;
                            if (dx * dx + dy * dy <= sr2) { e.StasisTicksLeft = StarCraftSpecs.StasisDurationTicks; frozen++; }
                        }
                        if (frozen > 0)
                        {
                            u.Energy -= StarCraftSpecs.StasisEnergyCost;
                            TurnTowards(u, tgt.Xmm - u.Xmm, tgt.Ymm - u.Ymm);
                            _recentEffects.Add(new AttackEffect
                            {
                                FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = tgt.Xmm, ToYmm = tgt.Ymm,
                                OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, RadiusMm = StarCraftSpecs.StasisRadiusMm,
                                FromAir = true, ToAir = tgt.IsFlying, HitSurface = 3,
                            });
                            return true;
                        }
                    }
                }
                if (u.Energy >= StarCraftSpecs.RecallEnergyCost)
                {
                    // 적 기지/교전 근처에 있을 때 멀리 있는 아군 전투 유닛 최대 8기를 아비터 위치로 순간이동 리콜!
                    var nearEnemy = FindNearestAttackableEnemy(u, 22_000);
                    if (nearEnemy != null)
                    {
                        int recalled = 0;
                        const long farD2 = 30_000L * 30_000L;
                        for (int i = 0; i < _units.Count && recalled < 8; i++)
                        {
                            var a = _units[i];
                            if (a.Id == u.Id || a.OwnerId != u.OwnerId || a.Hp <= 0 || !IsCombatUnit(a.Kind) || a.StasisTicksLeft > 0) continue;
                            long dx = a.Xmm - u.Xmm, dy = a.Ymm - u.Ymm;
                            if (dx * dx + dy * dy < farD2) continue;
                            int ox = ((recalled % 3) - 1) * 1_600;
                            int oy = ((recalled / 3) - 1) * 1_600;
                            int rx = Clamp(u.Xmm + ox, 3_000, MapWidthMm - 3_000);
                            int ry = Clamp(u.Ymm + oy, 3_000, MapHeightMm - 3_000);
                            if (!a.IsFlying && !Terrain.IsPassableAtMm(rx, ry))
                            {
                                var safe = Terrain.FindNearestPassableTile(rx / TerrainMap.TileSizeMm, ry / TerrainMap.TileSizeMm);
                                rx = safe.X * TerrainMap.TileSizeMm + 500;
                                ry = safe.Y * TerrainMap.TileSizeMm + 500;
                            }
                            a.Xmm = rx; a.Ymm = ry; a.PrevXmm = rx; a.PrevYmm = ry;
                            a.Path.Clear(); a.PathIndex = 0; a.Order = UnitOrder.Idle;
                            recalled++;
                        }
                        if (recalled > 0)
                        {
                            u.Energy -= StarCraftSpecs.RecallEnergyCost;
                            _recentEffects.Add(new AttackEffect
                            {
                                FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = u.Xmm, ToYmm = u.Ymm,
                                OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 5, RadiusMm = 4_800,
                                FromAir = true, HitSurface = 3,
                            });
                            return true;
                        }
                    }
                }
            }
            // 8) 퀸: 브루들링 (지상 적 즉사 + 브루들링 2기 소환) & 인스네어 (광역 이속/공속 둔화)
            else if (u.Kind == UnitKind.Queen)
            {
                if (u.Energy >= StarCraftSpecs.BroodlingEnergyCost)
                {
                    UnitState brTgt = null; int bestHp = 60;
                    const long r2 = 15_000L * 15_000L;
                    for (int i = 0; i < _units.Count; i++)
                    {
                        var e = _units[i];
                        if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || IsBuilding(e.Kind) || e.IsFlying || e.StasisTicksLeft > 0 || !IsUnitDetectedBy(e, u.OwnerId)) continue;
                        if (e.Kind == UnitKind.Archon || e.Kind == UnitKind.DarkArchon || e.Kind == UnitKind.Reaver) continue;
                        long dx = e.Xmm - u.Xmm, dy = e.Ymm - u.Ymm;
                        if (dx * dx + dy * dy > r2) continue;
                        if (e.MaxHp > bestHp || (e.MaxHp == bestHp && brTgt != null && e.Id < brTgt.Id)) { bestHp = e.MaxHp; brTgt = e; }
                    }
                    if (brTgt != null)
                    {
                        u.Energy -= StarCraftSpecs.BroodlingEnergyCost;
                        TurnTowards(u, brTgt.Xmm - u.Xmm, brTgt.Ymm - u.Ymm);
                        int bx = brTgt.Xmm, by = brTgt.Ymm;
#if DEBUG
                        if (DebugTelemetry != null && brTgt.Hp > 0)
                            DebugTelemetry.RecordCombatImpact(u.OwnerId, UnitKind.Queen, brTgt, brTgt.Hp + brTgt.Shield, killed: true);
#endif
                        brTgt.Hp = 0; // 즉사!
                        for (int b = 0; b < 2; b++)
                        {
                            var br = SpawnUnit(u.OwnerId, UnitKind.Broodling, bx + (b == 0 ? -700 : 700), by + (b == 0 ? -500 : 500), false, false);
                            br.LifeTicksLeft = StarCraftSpecs.BroodlingLifeTicks;
                        }
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = bx, ToYmm = by,
                            OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 4, FromAir = true, HitSurface = 1,
                        });
                        return true;
                    }
                }
                if (u.Energy >= StarCraftSpecs.EnsnareEnergyCost)
                {
                    var tgt = FindSpellClusterTarget(u, 15_000, StarCraftSpecs.EnsnareRadiusMm, requireNotPlagued: false);
                    if (tgt != null)
                    {
                        long er2 = (long)StarCraftSpecs.EnsnareRadiusMm * StarCraftSpecs.EnsnareRadiusMm;
                        int coated = 0;
                        for (int i = 0; i < _units.Count; i++)
                        {
                            var e = _units[i];
                            if (e.Hp <= 0 || !IsEnemy(u.OwnerId, e.OwnerId) || IsBuilding(e.Kind) || e.EnsnareTicksLeft > 20 || e.StasisTicksLeft > 0) continue;
                            long dx = e.Xmm - tgt.Xmm, dy = e.Ymm - tgt.Ymm;
                            if (dx * dx + dy * dy <= er2)
                            {
                                e.EnsnareTicksLeft = StarCraftSpecs.EnsnareDurationTicks;
                                e.RevealTicksLeft = Math.Max(e.RevealTicksLeft, StarCraftSpecs.EnsnareDurationTicks);
                                coated++;
                            }
                        }
                        if (coated > 0)
                        {
                            u.Energy -= StarCraftSpecs.EnsnareEnergyCost;
                            TurnTowards(u, tgt.Xmm - u.Xmm, tgt.Ymm - u.Ymm);
                            _recentEffects.Add(new AttackEffect
                            {
                                FromXmm = u.Xmm, FromYmm = u.Ymm, ToXmm = tgt.Xmm, ToYmm = tgt.Ymm,
                                OwnerId = u.OwnerId, SpawnTick = tick, EffectStyle = 2, RadiusMm = StarCraftSpecs.EnsnareRadiusMm,
                                FromAir = true, ToAir = tgt.IsFlying,
                            });
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private UnitState FindSpellClusterTarget(UnitState caster, int castRangeMm, int zoneRadiusMm, bool requireNotPlagued)
        {
            long castD2 = (long)castRangeMm * castRangeMm;
            long zoneD2 = (long)zoneRadiusMm * zoneRadiusMm;
            UnitState best = null;
            int bestScore = 0;

            for (int i = 0; i < _units.Count; i++)
            {
                var e = _units[i];
                if (e.Hp <= 0 || !IsEnemy(caster.OwnerId, e.OwnerId) || IsBuilding(e.Kind) || !IsUnitVisibleToPlayer(e, caster.OwnerId)) continue;
                if (requireNotPlagued && e.PlagueTicksLeft > 20) continue;
                long dx = e.Xmm - caster.Xmm, dy = e.Ymm - caster.Ymm;
                if (dx * dx + dy * dy > castD2) continue;

                int score = 1;
                for (int j = 0; j < _units.Count; j++)
                {
                    if (j == i) continue;
                    var o = _units[j];
                    if (o.Hp <= 0 || !IsEnemy(caster.OwnerId, o.OwnerId) || IsBuilding(o.Kind)) continue;
                    long ox = o.Xmm - e.Xmm, oy = o.Ymm - e.Ymm;
                    if (ox * ox + oy * oy <= zoneD2) score++;
                }
                if (score > bestScore || (score == bestScore && best != null && e.Id < best.Id))
                { bestScore = score; best = e; }
            }
            return bestScore >= 1 ? best : null;
        }

        #endregion

        #region 스타크래프트 전투 규칙 (대지/대공·크기상성·고정방어·쉴드·스플래시·투사체·장판)

        private bool HasAnyWeapon(UnitState u)
        {
            if (u.Kind == UnitKind.Worker) return true;
            if (u.Kind == UnitKind.Turret) return true;
            if (u.Kind == UnitKind.Carrier) return false; // 캐리어는 인터셉터가 공격
            if (u.Kind == UnitKind.Lurker) return true;
            if (StarCraftSpecs.HasCombatSpec(u.Kind))
            {
                ref readonly var sp = ref StarCraftSpecs.GetSpec(u.Kind);
                return sp.GroundDamage > 0 || sp.AirDamage > 0;
            }
            return false;
        }

        private bool CanAttackTarget(UnitState attacker, UnitState target)
        {
            if (attacker == null || target == null || target.Hp <= 0 || target.StasisTicksLeft > 0 || !IsEnemy(attacker.OwnerId, target.OwnerId))
                return false;
            if (!IsUnitDetectedBy(target, attacker.OwnerId))
                return false;
            if (attacker.Kind == UnitKind.Worker) return !target.IsFlying;
            if (attacker.Kind == UnitKind.Turret)
            {
                StarCraftSpecs.GetBuildingStats(UnitKind.Turret, GetPlayerRace(attacker.OwnerId), out _, out _, out _, out int gDmg, out int aDmg, out _, out _, out _);
                return target.IsFlying ? aDmg > 0 : gDmg > 0;
            }
            if (!StarCraftSpecs.HasCombatSpec(attacker.Kind)) return false;
            ref readonly var sp = ref StarCraftSpecs.GetSpec(attacker.Kind);
            if (attacker.Kind == UnitKind.Lurker && !attacker.IsBurrowed)
            {
                // 러커는 버로우 상태에서만 공격 가능하지만, 색적/자동 버로우를 위해 지상 적은 대상 허용
                return !target.IsFlying;
            }
            return target.IsFlying ? sp.AirDamage > 0 : sp.GroundDamage > 0;
        }

        private int GetEffectiveMaxRangeMm(UnitState u)
        {
            if (u.Kind == UnitKind.SiegeTank && u.IsSieged) return StarCraftSpecs.SiegeRangeMm;
            if (u.Kind == UnitKind.Marine && u.OwnerId >= 1 && u.OwnerId <= MaxPlayers && _playerAuto[u.OwnerId].WeaponLv >= 1)
                return u.AttackRangeMm + 1_400; // 마린 U-238 사거리 업그레이드 효과!
            return u.AttackRangeMm;
        }

        private int GetWeaponRangeAgainst(UnitState attacker, UnitState target, out int minRangeMm)
        {
            minRangeMm = 0;
            if (attacker.Kind == UnitKind.SiegeTank && attacker.IsSieged)
            {
                minRangeMm = StarCraftSpecs.SiegeMinRangeMm;
                return StarCraftSpecs.SiegeRangeMm;
            }
            if (attacker.Kind == UnitKind.Worker || attacker.Kind == UnitKind.Turret)
                return attacker.AttackRangeMm;
            ref readonly var sp = ref StarCraftSpecs.GetSpec(attacker.Kind);
            int r = target.IsFlying ? sp.AirRangeMm : sp.GroundRangeMm;
            if (attacker.Kind == UnitKind.Marine && attacker.OwnerId >= 1 && attacker.OwnerId <= MaxPlayers && _playerAuto[attacker.OwnerId].WeaponLv >= 1)
                r += 1_400;
            return r;
        }

        private bool IsInAttackRange(UnitState a, UnitState b)
        {
            if (!CanAttackTarget(a, b)) return false;
            if (a.Kind == UnitKind.Lurker && !a.IsBurrowed) return false;
            long dx = a.Xmm - b.Xmm, dy = a.Ymm - b.Ymm;
            long d2 = dx * dx + dy * dy;
            int r = GetWeaponRangeAgainst(a, b, out int minR) + b.RadiusMm;
            if (!a.IsFlying && !b.IsFlying && a.HeightLevel > b.HeightLevel) r += 1_800;
            if (minR > 0 && d2 < (long)minR * minR) return false;
            return d2 <= (long)r * r;
        }

        private UnitState FindNearestAttackableEnemy(UnitState self, int maxRangeMm)
            => FindNearestAttackableEnemyFromPoint(self, self.Xmm, self.Ymm, maxRangeMm);

        private UnitState FindNearestAttackableEnemyFromPoint(UnitState self, int ox, int oy, int maxRangeMm)
        {
            long bestDistSq = (long)maxRangeMm * maxRangeMm;
            UnitState best = null;
            for (int i = 0; i < _units.Count; i++)
            {
                var other = _units[i];
                if (other.Hp <= 0 || !CanAttackTarget(self, other)) continue;
                if (!FogOfWar.IsVisibleAtMm(self.OwnerId, other.Xmm, other.Ymm)) continue;
                long dx = other.Xmm - ox, dy = other.Ymm - oy;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestDistSq || (d2 == bestDistSq && best != null && other.Id < best.Id))
                { bestDistSq = d2; best = other; }
            }
            return best;
        }

        private void TryAttack(UnitState attacker, UnitState target, int tick)
        {
            TurnTowards(attacker, (long)target.Xmm - attacker.Xmm, (long)target.Ymm - attacker.Ymm);
            attacker.ProgressTicks = 0;
            attacker.ProgressAnchorXmm = attacker.Xmm;
            attacker.ProgressAnchorYmm = attacker.Ymm;

            if (attacker.CooldownLeft > 0) return;
            // 고지대/안개 속 공격 시 피격자 시야에 사격 지점 잠시 노출 (스타 정통 규칙)
            FogOfWar.RevealSpot(target.OwnerId, attacker.Xmm, attacker.Ymm);

            int wLv = (attacker.OwnerId >= 1 && attacker.OwnerId <= MaxPlayers) ? _playerAuto[attacker.OwnerId].WeaponLv : 0;
            int baseDmg, cd;
            DamageType dmgType;
            SplashKind splash = SplashKind.None;
            int splashRadius = 0;
            bool usesProj = false;
            ProjectileKind projKind = ProjectileKind.DragoonBolt;
            bool isSuicide = false;

            if (attacker.Kind == UnitKind.Worker)
            {
                baseDmg = 5; dmgType = DamageType.Normal; cd = 15;
            }
            else if (attacker.Kind == UnitKind.Turret)
            {
                StarCraftSpecs.GetBuildingStats(UnitKind.Turret, GetPlayerRace(attacker.OwnerId), out _, out _, out _, out int gD, out int aD, out _, out cd, out dmgType);
                baseDmg = (target.IsFlying ? aD : gD) + wLv * 2;
                if (target.IsFlying && GetPlayerRace(attacker.OwnerId) == RaceKind.Terran)
                { usesProj = true; projKind = ProjectileKind.Missile; }
            }
            else if (attacker.Kind == UnitKind.SiegeTank && attacker.IsSieged)
            {
#if DEBUG
                baseDmg = StarCraftSpecs.GetEffectiveSiegeDamage() + wLv * StarCraftSpecs.SiegeDamagePerUpgrade;
                cd = StarCraftSpecs.GetEffectiveSiegeCooldownTicks();
#else
                baseDmg = StarCraftSpecs.SiegeDamage + wLv * StarCraftSpecs.SiegeDamagePerUpgrade;
                cd = StarCraftSpecs.SiegeCooldownTicks;
#endif
                dmgType = DamageType.Explosive;
                splash = SplashKind.Radial;
                splashRadius = StarCraftSpecs.SiegeSplashRadiusMm;
            }
            else
            {
                ref readonly var sp = ref StarCraftSpecs.GetSpec(attacker.Kind);
                if (target.IsFlying)
                {
                    baseDmg = sp.AirDamage + wLv * sp.AirDamagePerUpgrade;
                    dmgType = sp.AirDamageType;
                    cd = sp.AirCooldownTicks;
                }
                else
                {
                    baseDmg = sp.GroundDamage + wLv * sp.GroundDamagePerUpgrade;
                    dmgType = sp.GroundDamageType;
                    cd = sp.GroundCooldownTicks;
                }
                splash = sp.Splash;
                splashRadius = sp.SplashRadiusMm;
                usesProj = sp.UsesProjectile && (sp.Projectile != ProjectileKind.Missile || target.IsFlying);
                projKind = sp.Projectile;
                isSuicide = sp.IsSuicide;
            }

            if (attacker.StimTicksLeft > 0) cd = Math.Max(4, cd * 60 / 100);
            if (attacker.EnsnareTicksLeft > 0) cd = cd * 130 / 100;
            if (attacker.AcidSpores > 0) cd = cd * (100 + attacker.AcidSpores * 10) / 100;
            attacker.CooldownLeft = cd;

            bool highGround = !attacker.IsFlying && !target.IsFlying && attacker.HeightLevel > target.HeightLevel;
            if (highGround) baseDmg = baseDmg * 120 / 100;
            else if (!attacker.IsFlying && !target.IsFlying && attacker.HeightLevel < target.HeightLevel) baseDmg = Math.Max(1, baseDmg * 80 / 100);

#if DEBUG
            SetDebugDamageContext(attacker.OwnerId, attacker.Kind);
#endif

            // 1) 투사체 발사 유닛 (드라군·리버 스캐럽·뮤탈 쓰리쿠션·가디언·발키리·디바우러·대공 미사일)
            if (usesProj)
            {
                int projSpd = projKind == ProjectileKind.Scarab ? 780 : (projKind == ProjectileKind.GuardianAcid || projKind == ProjectileKind.AcidSpore ? 700 : 1_050);
                int bounces = splash == SplashKind.Bounce3 ? 2 : 0;
                SpawnProjectile(attacker, target, baseDmg, dmgType, projKind,
                    splash == SplashKind.Radial ? splashRadius : 0, projSpd,
                    airOnly: target.IsFlying && (projKind == ProjectileKind.Missile || projKind == ProjectileKind.HaloRocket || projKind == ProjectileKind.AcidSpore),
                    groundOnly: projKind == ProjectileKind.Scarab || projKind == ProjectileKind.GuardianAcid,
                    bounces: bounces);
                return;
            }

            // 2) 직선 관통 스플래시 (파이어뱃 화염 / 러커 가시)
            if (splash == SplashKind.Line)
            {
                ApplyLineSplashDamage(attacker, target, splashRadius, baseDmg, dmgType, tick);
                return;
            }

            // 3) 원형 스플래시 (시즈모드 탱크 / 아콘 / 커세어 / 감염된 테란 자폭)
            if (splash == SplashKind.Radial)
            {
                bool gOnly = attacker.Kind == UnitKind.SiegeTank || attacker.Kind == UnitKind.InfestedTerran;
                bool aOnly = attacker.Kind == UnitKind.Corsair;
                byte surf = GetHitSurface(target);
                ApplyRadialSplashDamage(attacker.OwnerId, target.Xmm, target.Ymm, splashRadius, baseDmg, dmgType, gOnly, aOnly, tick,
                    effectStyle: (attacker.Kind == UnitKind.SiegeTank || isSuicide) ? (byte)3 : (byte)1);
                _recentEffects.Add(new AttackEffect
                {
                    FromXmm = attacker.Xmm, FromYmm = attacker.Ymm, ToXmm = target.Xmm, ToYmm = target.Ymm,
                    OwnerId = attacker.OwnerId, SpawnTick = tick, HighGroundBonus = highGround,
                    EffectStyle = (attacker.Kind == UnitKind.SiegeTank || isSuicide) ? (byte)3 : (byte)1,
                    RadiusMm = splashRadius, FromAir = attacker.IsFlying, ToAir = target.IsFlying,
                    HitSurface = surf, DmgType = dmgType, AttackerKind = attacker.Kind, AttackerId = attacker.Id,
                });
                if (isSuicide) attacker.Hp = 0;
                return;
            }

            // 4) 단일 타격 (+ 스커지 대공 자폭)
            byte hitSurf = GetHitSurface(target);
            ApplyStarCraftDamage(target, baseDmg, dmgType);
            _recentEffects.Add(new AttackEffect
            {
                FromXmm = attacker.Xmm, FromYmm = attacker.Ymm, ToXmm = target.Xmm, ToYmm = target.Ymm,
                OwnerId = attacker.OwnerId, SpawnTick = tick, HighGroundBonus = highGround,
                EffectStyle = isSuicide ? (byte)3 : (byte)0,
                RadiusMm = isSuicide ? 2_800 : 0, FromAir = attacker.IsFlying, ToAir = target.IsFlying,
                HitSurface = hitSurf, DmgType = dmgType, AttackerKind = attacker.Kind, AttackerId = attacker.Id,
            });
            if (isSuicide) attacker.Hp = 0;
        }

        private byte GetHitSurface(UnitState target)
        {
            if (target == null) return 2;
            if (target.Shield > 0) return 3; // 프로토스 쉴드 (최우선 시안 육각 파편!)
            if (IsBuilding(target.Kind)) return 4; // 건물 (콘크리트/장갑 파편)
            var race = GetPlayerRace(target.OwnerId);
            if (race == RaceKind.Zerg) return 1; // 저그 유기체 (녹/보라 체액 파편)
            if (target.Kind == UnitKind.Vulture || target.Kind == UnitKind.SiegeTank || target.Kind == UnitKind.Goliath ||
                target.Kind == UnitKind.Wraith || target.Kind == UnitKind.Valkyrie || target.Kind == UnitKind.ScienceVessel || target.Kind == UnitKind.Battlecruiser ||
                target.Kind == UnitKind.Dragoon || target.Kind == UnitKind.Reaver || target.Kind == UnitKind.Observer ||
                target.Kind == UnitKind.Corsair || target.Kind == UnitKind.Scout || target.Kind == UnitKind.Arbiter ||
                target.Kind == UnitKind.Carrier || target.Kind == UnitKind.Interceptor)
                return 2; // 기계/장갑 (금속 스파크)
            return 0; // 테란·프로토스 생체 (적색/생체 파편)
        }

#if DEBUG
        private int _debugDmgOwnerId;
        private UnitKind _debugDmgSourceKind;

        private void SetDebugDamageContext(int ownerId, UnitKind sourceKind)
        {
            _debugDmgOwnerId = ownerId;
            if (sourceKind == UnitKind.Interceptor) _debugDmgSourceKind = UnitKind.Carrier;
            else if (sourceKind == UnitKind.SpiderMine) _debugDmgSourceKind = UnitKind.Vulture;
            else if (sourceKind == UnitKind.Broodling) _debugDmgSourceKind = UnitKind.Queen;
            else _debugDmgSourceKind = sourceKind;
        }
#endif

        /// <summary>
        /// 스타크래프트 브루드워 정통 피해 공식 (100% 정수 결정론):
        /// 1) 쉴드가 있으면 공격타입 무관 100% 피해 - 쉴드방어(ArmorLv) → 잔여 피해는 HP로 이월
        /// 2) HP 피해 = max(1, (dmg - (기본방어 + 업그레이드방어)) × 크기상성배율 / 100)
        /// </summary>
        private void ApplyStarCraftDamage(UnitState target, int rawDamage, DamageType dmgType)
        {
            if (target == null || target.Hp <= 0 || rawDamage <= 0 || target.StasisTicksLeft > 0) return;

            // 디바우러 애시드 스포어: 중첩당 추가 피해 +1!
            if (target.AcidSpores > 0) rawDamage += target.AcidSpores;

            // 사이언스 베슬 디펜시브 매트릭스 선차감
            if (target.MatrixHp > 0 && target.MatrixTicksLeft > 0)
            {
                int abs = Math.Min(target.MatrixHp, rawDamage);
                target.MatrixHp -= abs;
                rawDamage -= abs;
#if DEBUG
                if (DebugTelemetry != null && abs > 0 && target.DebugMatrixOwnerId > 0)
                    DebugTelemetry.RecordSupportImpact(target.DebugMatrixOwnerId, UnitKind.ScienceVessel, target, abs);
#endif
                if (target.MatrixHp <= 0) target.MatrixTicksLeft = 0;
                if (rawDamage <= 0) return;
            }

#if DEBUG
            int beforeEhp = target.Hp + target.Shield;
#endif
            if (dmgType == DamageType.Spell)
            {
                int rem = rawDamage;
                if (target.Shield > 0)
                {
                    target.ShieldRegenDelayTicks = 140;
                    int absorb = Math.Min(target.Shield, rem);
                    target.Shield -= absorb;
                    rem -= absorb;
                }
                if (rem > 0) target.Hp = Math.Max(0, target.Hp - rem);
#if DEBUG
                if (DebugTelemetry != null)
                {
                    int dealtSpell = beforeEhp - (target.Hp + target.Shield);
                    if (dealtSpell > 0)
                        DebugTelemetry.RecordCombatImpact(_debugDmgOwnerId, _debugDmgSourceKind, target, dealtSpell, killed: target.Hp <= 0);
                }
#endif
                return;
            }

            int armorLv = (target.OwnerId >= 1 && target.OwnerId <= MaxPlayers) ? _playerAuto[target.OwnerId].ArmorLv : 0;
            int remainingRaw = rawDamage;

            // 1) 프로토스 쉴드 선차감 (쉴드는 진동/폭발 감쇠 없이 100% 적용!)
            if (target.Shield > 0)
            {
                target.ShieldRegenDelayTicks = 140;
                int shieldDmg = Math.Max(1, remainingRaw - armorLv);
                if (target.Shield >= shieldDmg)
                {
                    target.Shield -= shieldDmg;
#if DEBUG
                    if (DebugTelemetry != null)
                    {
                        int dealtSh = beforeEhp - (target.Hp + target.Shield);
                        if (dealtSh > 0)
                            DebugTelemetry.RecordCombatImpact(_debugDmgOwnerId, _debugDmgSourceKind, target, dealtSh, killed: false);
                    }
#endif
                    return;
                }
                remainingRaw = Math.Max(0, remainingRaw - target.Shield);
                target.Shield = 0;
                if (remainingRaw <= 0)
                {
#if DEBUG
                    if (DebugTelemetry != null)
                    {
                        int dealtShOnly = beforeEhp - (target.Hp + target.Shield);
                        if (dealtShOnly > 0)
                            DebugTelemetry.RecordCombatImpact(_debugDmgOwnerId, _debugDmgSourceKind, target, dealtShOnly, killed: false);
                    }
#endif
                    return;
                }
            }

            // 2) HP 방어력 차감 + 크기 × 공격타입 상성 배율
            UnitSize size = UnitSize.Medium;
            int armorPerUpg = 1;
            if (IsBuilding(target.Kind)) size = UnitSize.Large;
            else if (target.Kind == UnitKind.Worker) size = UnitSize.Small;
            else if (StarCraftSpecs.HasCombatSpec(target.Kind))
            {
                ref readonly var sp = ref StarCraftSpecs.GetSpec(target.Kind);
                size = sp.Size;
                armorPerUpg = sp.ArmorPerUpgrade;
            }

            int totalArmor = target.Armor + armorLv * armorPerUpg;
            int afterArmor = Math.Max(1, remainingRaw - totalArmor);
            int multPct = StarCraftSpecs.GetDamageTypeMultiplierPct(dmgType, size);
            int finalDmg = Math.Max(1, afterArmor * multPct / 100);
            target.Hp = Math.Max(0, target.Hp - finalDmg);
#if DEBUG
            if (DebugTelemetry != null)
            {
                int dealtTotal = beforeEhp - (target.Hp + target.Shield);
                if (dealtTotal > 0)
                    DebugTelemetry.RecordCombatImpact(_debugDmgOwnerId, _debugDmgSourceKind, target, dealtTotal, killed: target.Hp <= 0);
            }
#endif
        }

        private void ApplyRadialSplashDamage(int ownerId, int cx, int cy, int radiusMm, int baseDmg, DamageType dmgType, bool groundOnly, bool airOnly, int tick, byte effectStyle)
        {
            long r2 = (long)radiusMm * radiusMm;
            long innerR2 = (long)(radiusMm / 2) * (radiusMm / 2);
            byte repSurface = 2;
            bool pickedSurf = false;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || !IsEnemy(ownerId, u.OwnerId)) continue;
                if (groundOnly && u.IsFlying) continue;
                if (airOnly && !u.IsFlying) continue;
                long dx = u.Xmm - cx, dy = u.Ymm - cy;
                long d2 = dx * dx + dy * dy;
                if (d2 > r2) continue;
                if (!pickedSurf) { repSurface = GetHitSurface(u); pickedSurf = true; }
                // 중심 50% 반경: 100% 피해, 외곽 반경: 50% 피해 (스타크래프트 스플래시 감쇠!)
                int dmg = d2 <= innerR2 ? baseDmg : Math.Max(1, baseDmg / 2);
                ApplyStarCraftDamage(u, dmg, dmgType);
            }
            if (effectStyle == 3)
            {
                _recentEffects.Add(new AttackEffect
                {
                    FromXmm = cx, FromYmm = cy, ToXmm = cx, ToYmm = cy,
                    OwnerId = ownerId, SpawnTick = tick, EffectStyle = 3, RadiusMm = radiusMm,
                    ToAir = airOnly, HitSurface = repSurface, DmgType = dmgType,
                });
            }
        }

        private void ApplyLineSplashDamage(UnitState attacker, UnitState primaryTarget, int lengthMm, int baseDmg, DamageType dmgType, int tick)
        {
            long ldx = primaryTarget.Xmm - attacker.Xmm;
            long ldy = primaryTarget.Ymm - attacker.Ymm;
            int len = Math.Max(1, IntSqrt(ldx * ldx + ldy * ldy));
            int endX = attacker.Xmm + (int)(ldx * lengthMm / len);
            int endY = attacker.Ymm + (int)(ldy * lengthMm / len);
            const long lineWidthMm = 1_850;

            byte lineSurf = GetHitSurface(primaryTarget);
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || !IsEnemy(attacker.OwnerId, u.OwnerId) || u.IsFlying) continue;
                long ux = u.Xmm - attacker.Xmm, uy = u.Ymm - attacker.Ymm;
                long proj = (ux * ldx + uy * ldy) / len;
                if (proj < -500 || proj > lengthMm + u.RadiusMm) continue;
                long perp = Math.Abs(ux * ldy - uy * ldx) / len;
                if (perp <= lineWidthMm + u.RadiusMm)
                    ApplyStarCraftDamage(u, baseDmg, dmgType);
            }

            _recentEffects.Add(new AttackEffect
            {
                FromXmm = attacker.Xmm, FromYmm = attacker.Ymm, ToXmm = endX, ToYmm = endY,
                OwnerId = attacker.OwnerId, SpawnTick = tick,
                EffectStyle = attacker.Kind == UnitKind.Lurker ? (byte)4 : (byte)1,
                HitSurface = lineSurf, DmgType = dmgType, AttackerKind = attacker.Kind, AttackerId = attacker.Id,
            });
        }

        private void SpawnProjectile(UnitState src, UnitState tgt, int dmg, DamageType dmgType, ProjectileKind kind, int splashRadius, int speedMm, bool airOnly, bool groundOnly, int bounces)
        {
            _projectiles.Add(new ProjectileState
            {
                Id = _nextProjectileId++,
                OwnerId = src.OwnerId,
                SourceUnitId = src.Id,
                TargetUnitId = tgt.Id,
                Xmm = src.Xmm, Ymm = src.Ymm,
                PrevXmm = src.Xmm, PrevYmm = src.Ymm,
                TargetXmm = tgt.Xmm, TargetYmm = tgt.Ymm,
                SpeedPerTickMm = speedMm,
                Damage = dmg,
                DmgType = dmgType,
                SplashRadiusMm = splashRadius,
                AirOnly = airOnly,
                GroundOnly = groundOnly,
                IsHoming = true,
                Kind = kind,
                BouncesLeft = bounces,
                LifeTicks = 80,
#if DEBUG
                DebugSourceKind = src.Kind,
#endif
            });
        }

        private void UpdateProjectiles(int tick)
        {
            for (int i = _projectiles.Count - 1; i >= 0; i--)
            {
                var p = _projectiles[i];
                p.PrevXmm = p.Xmm;
                p.PrevYmm = p.Ymm;
                p.LifeTicks--;
                if (p.LifeTicks <= 0) { _projectiles.RemoveAt(i); continue; }

                var tgt = FindUnit(p.TargetUnitId);
                if (p.IsHoming && tgt != null && tgt.Hp > 0)
                {
                    p.TargetXmm = tgt.Xmm;
                    p.TargetYmm = tgt.Ymm;
                }

                long dx = p.TargetXmm - p.Xmm, dy = p.TargetYmm - p.Ymm;
                long d2 = dx * dx + dy * dy;
                int spd = p.SpeedPerTickMm;

                if (d2 <= (long)spd * spd)
                {
                    p.Xmm = p.TargetXmm;
                    p.Ymm = p.TargetYmm;

                    // 착탄 처리!
#if DEBUG
                    SetDebugDamageContext(p.OwnerId, p.DebugSourceKind);
#endif
                    if (p.SplashRadiusMm > 0)
                    {
                        ApplyRadialSplashDamage(p.OwnerId, p.Xmm, p.Ymm, p.SplashRadiusMm, p.Damage, p.DmgType, p.GroundOnly, p.AirOnly, tick, effectStyle: 3);
                        // 디바우러 애시드 스포어: 범위 내 적 공중 유닛에 산성 포자 중첩 (+1, 최대 9)!
                        if (p.Kind == ProjectileKind.AcidSpore)
                        {
                            long sr2 = (long)p.SplashRadiusMm * p.SplashRadiusMm;
                            for (int uIdx = 0; uIdx < _units.Count; uIdx++)
                            {
                                var e = _units[uIdx];
                                if (e.Hp <= 0 || !e.IsFlying || !IsEnemy(p.OwnerId, e.OwnerId) || e.StasisTicksLeft > 0) continue;
                                long edx = e.Xmm - p.Xmm, edy = e.Ymm - p.Ymm;
                                if (edx * edx + edy * edy <= sr2)
                                {
                                    e.AcidSpores = Math.Min(9, e.AcidSpores + 1);
                                    e.AcidSporeTicksLeft = StarCraftSpecs.AcidSporeDurationTicks;
                                }
                            }
                        }
                    }
                    else if (tgt != null && tgt.Hp > 0 && IsEnemy(p.OwnerId, tgt.OwnerId))
                    {
                        byte surf = GetHitSurface(tgt);
                        ApplyStarCraftDamage(tgt, p.Damage, p.DmgType);
                        byte fxStyle = p.Kind == ProjectileKind.Yamato ? (byte)3 : (byte)0;
                        _recentEffects.Add(new AttackEffect
                        {
                            FromXmm = p.Xmm, FromYmm = p.Ymm, ToXmm = p.Xmm, ToYmm = p.Ymm,
                            OwnerId = p.OwnerId, SpawnTick = tick, EffectStyle = fxStyle,
                            RadiusMm = p.Kind == ProjectileKind.Yamato ? 3_600 : 0,
                            FromAir = p.AirOnly, ToAir = tgt.IsFlying,
                            HitSurface = surf, DmgType = p.DmgType,
                        });
                    }

                    // 뮤탈리스크 쓰리쿠션 튕김 (9 → 3 → 1)!
                    if (p.Kind == ProjectileKind.BounceGlaive && p.BouncesLeft > 0)
                    {
                        if (p.HitId1 < 0) p.HitId1 = p.TargetUnitId;
                        else if (p.HitId2 < 0) p.HitId2 = p.TargetUnitId;

                        var nextTgt = FindNextBounceTarget(p, 6_000);
                        if (nextTgt != null)
                        {
                            p.BouncesLeft--;
                            p.Damage = Math.Max(1, p.Damage / 3);
                            p.TargetUnitId = nextTgt.Id;
                            p.TargetXmm = nextTgt.Xmm;
                            p.TargetYmm = nextTgt.Ymm;
                            p.LifeTicks = 30;
                            continue;
                        }
                    }

                    _projectiles.RemoveAt(i);
                }
                else
                {
                    int d = IntSqrt(d2);
                    p.Xmm += (int)(dx * spd / d);
                    p.Ymm += (int)(dy * spd / d);
                }
            }
        }

        private UnitState FindNextBounceTarget(ProjectileState p, int bounceRangeMm)
        {
            long bestD2 = (long)bounceRangeMm * bounceRangeMm;
            UnitState best = null;
            for (int i = 0; i < _units.Count; i++)
            {
                var u = _units[i];
                if (u.Hp <= 0 || !IsEnemy(p.OwnerId, u.OwnerId)) continue;
                if (u.Id == p.TargetUnitId || u.Id == p.HitId1 || u.Id == p.HitId2) continue;
                long dx = u.Xmm - p.Xmm, dy = u.Ymm - p.Ymm;
                long d2 = dx * dx + dy * dy;
                if (d2 < bestD2 || (d2 == bestD2 && best != null && u.Id < best.Id)) { bestD2 = d2; best = u; }
            }
            return best;
        }

        private void UpdateSpellZones(int tick)
        {
            for (int i = _spellZones.Count - 1; i >= 0; i--)
            {
                var sz = _spellZones[i];
                sz.TicksLeft--;
                if (sz.TicksLeft <= 0)
                {
                    if (sz.Kind == SpellZoneKind.NuclearStrike)
                    {
#if DEBUG
                        SetDebugDamageContext(sz.OwnerId, UnitKind.Ghost);
#endif
                        ApplyRadialSplashDamage(sz.OwnerId, sz.Xmm, sz.Ymm, sz.RadiusMm, sz.DamagePerPulse, DamageType.Explosive,
                            groundOnly: false, airOnly: false, tick, effectStyle: 3);
                    }
                    _spellZones.RemoveAt(i);
                    continue;
                }

                if (sz.Kind == SpellZoneKind.PsionicStorm)
                {
                    if (sz.PulseCooldown > 0) { sz.PulseCooldown--; continue; }
                    sz.PulseCooldown = StarCraftSpecs.StormPulseInterval;
#if DEBUG
                    SetDebugDamageContext(sz.OwnerId, UnitKind.HighTemplar);
#endif
                    long r2 = (long)sz.RadiusMm * sz.RadiusMm;
                    for (int uIdx = 0; uIdx < _units.Count; uIdx++)
                    {
                        var u = _units[uIdx];
                        if (u.Hp <= 0 || IsBuilding(u.Kind)) continue;
                        long dx = u.Xmm - sz.Xmm, dy = u.Ymm - sz.Ymm;
                        if (dx * dx + dy * dy <= r2)
                            ApplyStarCraftDamage(u, sz.DamagePerPulse, DamageType.Spell);
                    }
                }
            }
        }

        #endregion
    }
}
