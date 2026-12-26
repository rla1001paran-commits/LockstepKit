using System;
using System.Collections.Generic;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>
    /// 이미지·텍스처 0바이트 — 순수 OpenGL 3D 폴리곤 타격·폭발·기믹 파티클 시스템 (클라이언트 표현 계층 전용, Zero-GC 링 풀).
    /// - 공격 타입(일반/화염/폭발/러커가시/스톰/힐) × 피격 표면(생체/저그유기체/기계/프로토스쉴드/건물)에 따라
    ///   서로 다른 3D 폴리곤 도형(삼각침 스파크, 정사면체 체액, 육각 쉴드 파동, 팔면체 화구, 회전 파편 큐브, 가시 피라미드, 십자 힐)을 생성합니다.
    /// </summary>
    internal sealed class PolygonParticleSystem
    {
        private enum PolyShape : byte
        {
            Spark = 0,     // 속도 방향 3D 삼각 침 스파크 (금속/레이저/번개)
            Tetra = 1,     // 회전하는 3D 정사면체 (생체 적색/저그 녹보라 체액)
            Diamond = 2,   // 팔면체/다이아몬드 (화염·쉴드 결정·폭발 화구·채굴 스파크)
            Cube = 3,      // 회전하며 지면에 튀는 3D 큐브 (폭발 파편·건물 잔해·플레이그 포자)
            HexRing = 4,   // 확장되는 육각형 쉴드 파동 링 (프로토스 쉴드 피격)
            Spike = 5,     // 지면에서 솟구치는 삼각뿔 (러커 가시 파편)
            Cross = 6,     // 위로 떠오르는 십자(+) 폴리곤 (메딕 힐)
            ShockRing = 7, // 빠르게 퍼지는 12각 충격파 링 (시즈/리버/마인/건물폭발/스톰)
        }

        private struct Particle
        {
            public bool Active;
            public PolyShape Shape;
            public float X, Y, Z;
            public float Vx, Vy, Vz;
            public float Gravity;
            public float Drag;
            public float Size;
            public float EndSize;
            public float Age;
            public float Life;
            public float RotDeg;
            public float RotSpeed;
            public float R, G, B, A;
            public float EndR, EndG, EndB;
            public bool Bounce;
        }

        private struct TrackedUnit
        {
            public UnitKind Kind;
            public RaceKind Race;
            public bool IsFlying;
            public bool HadShield;
            public bool WasUnderConstruction;
            public int Xmm;
            public int Ymm;
        }

        private struct ScorchMark
        {
            public bool Active;
            public float X, Y, Z;
            public int Xmm, Ymm;
            public float Radius;
            public float Age;
            public float Life;
            public float Intensity;
            public float Seed;
        }

        private const int MaxParticles = 896;
        private const int MaxScorches = 48;
        private readonly Particle[] _pool = new Particle[MaxParticles];
        private readonly ScorchMark[] _scorches = new ScorchMark[MaxScorches];
        private int _cursor;
        private int _scorchCursor;
        private uint _rng = 0x51A7C3E9u;

        // 누적 타격감 피드백 (OpenGlViewport가 프레임당 소비 · 쿨다운으로 연속 지진 방지)
        private float _pendingShake;
        private float _pendingFlash;
        private float _shakeCooldown;
        private GlMat4 _viewProj;
        private bool _hasViewProj;

        private int _lastTick = -1;
        private float _spellEmitAccum;
        private float _projEmitAccum;
        private readonly Dictionary<int, TrackedUnit> _prevUnits = new Dictionary<int, TrackedUnit>(256);
        private readonly HashSet<int> _aliveScratch = new HashSet<int>();
        private readonly List<int> _deadScratch = new List<int>(16);

        public struct PendingShockwave
        {
            public float Wx, Wy, Wz;
            public float MaxUvRadius, Strength, Duration;
        }
        private readonly PendingShockwave[] _pendingWaves = new PendingShockwave[6];
        private int _pendingWaveCount;

        public int ConsumeShockwaves(PendingShockwave[] dest)
        {
            int n = Math.Min(_pendingWaveCount, dest.Length);
            for (int i = 0; i < n; i++) dest[i] = _pendingWaves[i];
            _pendingWaveCount = 0;
            return n;
        }

        private void EmitShockwave(float wx, float wy, float wz, float maxUvRadius, float strength, float duration)
        {
            if (_pendingWaveCount >= _pendingWaves.Length) return;
            _pendingWaves[_pendingWaveCount++] = new PendingShockwave
            {
                Wx = wx, Wy = wy, Wz = wz,
                MaxUvRadius = maxUvRadius,
                Strength = strength,
                Duration = duration,
            };
        }

        public bool ConsumeJuice(out float shake, out float flash)
        {
            shake = _pendingShake;
            flash = _pendingFlash;
            _pendingShake = 0f;
            _pendingFlash = 0f;
            return shake > 0f || flash > 0f;
        }

        public void Clear()
        {
            for (int i = 0; i < MaxParticles; i++) _pool[i].Active = false;
            for (int i = 0; i < MaxScorches; i++) _scorches[i].Active = false;
            _cursor = 0;
            _scorchCursor = 0;
            _pendingShake = 0f;
            _pendingFlash = 0f;
            _lastTick = -1;
            _prevUnits.Clear();
        }

        public void UpdateAndRender(
            PlaytestRtsSystem rts, float dt, int currentTick,
            float camX, float camZ, float camDist,
            in GlMat4 viewProj, bool hasViewProj,
            bool fogActive = false, int viewerId = 1)
        {
            if (rts == null) return;
            if (currentTick < _lastTick) Clear();
            if (_shakeCooldown > 0f) _shakeCooldown = Math.Max(0f, _shakeCooldown - dt);
            _viewProj = viewProj;
            _hasViewProj = hasViewProj;

            float maxVisDist = Math.Max(78f, camDist * 1.25f);
            float maxVisDist2 = maxVisDist * maxVisDist;
            var terrain = rts.Terrain;

            // 1) 신규 틱의 타격·작업 이펙트 및 사망 폭발 스폰
            if (currentTick > _lastTick)
            {
                SpawnFromAttackEffects(rts, terrain, camX, camZ, maxVisDist2, fogActive, viewerId);
                SpawnFromWorkEffects(rts, terrain, camX, camZ, maxVisDist2, fogActive, viewerId);
                SpawnFromUnitDeaths(rts, terrain, camX, camZ, maxVisDist2, fogActive, viewerId);
                _lastTick = currentTick;
            }

            // 2) 진행 중인 스톰/플레이그 장판 내 연속 폴리곤 파티클
            _spellEmitAccum += dt;
            if (_spellEmitAccum >= 0.08f && rts.SpellZones.Count > 0)
            {
                _spellEmitAccum = 0f;
                SpawnFromSpellZones(rts, terrain, camX, camZ, maxVisDist2, fogActive, viewerId);
            }

            // 2.5) 비행 중인 투사체(미사일/발키리 연기 · 야마토 불티 · 스캐럽 잔광 · 드라군 플라즈마 · 산성 방울) 연속 꼬리 파티클!
            _projEmitAccum += dt;
            if (_projEmitAccum >= 0.038f && rts.Projectiles.Count > 0)
            {
                _projEmitAccum = 0f;
                SpawnFromProjectiles(rts, terrain, camX, camZ, maxVisDist2, fogActive, viewerId);
            }

            // 3) 물리 적분 + 지면 그을림 자국(Scorch) + 순수 3D 폴리곤 일괄 렌더링
            StepScorches(dt);
            RenderScorches(rts, fogActive, viewerId);
            StepParticles(dt, terrain);
            RenderParticles();
        }

        private void SpawnFromAttackEffects(PlaytestRtsSystem rts, TerrainMap terrain, float camX, float camZ, float maxDist2, bool fogActive, int viewerId)
        {
            var effects = rts.RecentEffects;
            for (int i = 0; i < effects.Count; i++)
            {
                var fx = effects[i];
                if (fx.SpawnTick <= _lastTick) continue;
                if (fogActive && fx.OwnerId != viewerId && !rts.FogOfWar.IsVisibleAtMm(viewerId, fx.ToXmm, fx.ToYmm)) continue;

                float tx = fx.ToXmm / 1000f;
                float tz = fx.ToYmm / 1000f;
                float cdx = tx - camX, cdz = tz - camZ;
                if (cdx * cdx + cdz * cdz > maxDist2) continue;

                float groundY = terrain != null ? terrain.GetVisualHeightM(tx, tz) : 0f;
                float ty = groundY + (fx.ToAir ? 4.45f : 1.05f);
                var attackerRace = rts.GetPlayerRace(fx.OwnerId);

                // (A-0) 발사체/총구/탄피 파티클 (유닛별 실제 총구/포구 스폰 포인트 기준!)
                if (fx.FromXmm != fx.ToXmm || fx.FromYmm != fx.ToYmm)
                {
                    UnitMuzzlePoints.GetMuzzleWorldPos(
                        rts, terrain, fx.AttackerId, fx.AttackerKind,
                        fx.FromXmm, fx.FromYmm, fx.ToXmm, fx.ToYmm,
                        fx.FromAir, fx.ToAir, 1f, fx.SpawnTick * 0.05f,
                        (fx.SpawnTick + i) & 1, false,
                        out float mx, out float my, out float mz);
                    SpawnWeaponMuzzleParticles(fx.AttackerKind, mx, my, mz, tx, ty, tz, fx.EffectStyle);
                }

                // (A) 공격 스타일별 특화 폴리곤
                switch (fx.EffectStyle)
                {
                    case 2: // 메딕 힐링 십자(+) 상승
                        SpawnHealCrosses(tx, ty + 0.35f, tz);
                        continue;

                    case 1: // 파이어뱃 화염 / 아콘·커세어 플라즈마 스플래시
                        if (attackerRace == RaceKind.Protoss)
                            SpawnProtossPlasmaBurst(tx, ty, tz, fx.RadiusMm > 0 ? fx.RadiusMm / 1000f : 2.2f);
                        else
                            SpawnFlameLine(fx.FromXmm / 1000f, fx.FromYmm / 1000f, tx, tz, terrain);
                        break;

                    case 3: // 핵폭발 · 시즈탱크 · 리버 · 마인 · 감염테란 · 스커지 · 야마토 폭발!
                    {
                        float rad = fx.RadiusMm > 0 ? Math.Max(1.6f, fx.RadiusMm / 1000f) : 2.4f;
                        if (rad >= 9.0f)
                        {
                            // 핵 미사일 대폭발: 버섯구름 + 이중 충격파 + 분화구 + 초대형 공간 왜곡!
                            SpawnNuclearExplosion(tx, groundY, tz, rad);
                            AddScorch(tx, groundY, tz, fx.ToXmm, fx.ToYmm, Math.Min(9.5f, rad * 0.85f), 42f, 1.0f);
                            EmitShockwave(tx, groundY + 1.0f, tz, 0.62f, 0.048f, 0.85f);
                            if (IsPointInCameraView(tx, groundY + 1.0f, tz, marginNdc: 1.12f, out float centerWeight))
                                TriggerJuice(1.35f * centerWeight, 0.55f * centerWeight, bypassCooldown: true);
                        }
                        else
                        {
                            SpawnExplosion(tx, ty, tz, rad, big: rad >= 3.2f);
                            if (rad >= 2.6f)
                                EmitShockwave(tx, ty, tz, Math.Min(0.32f, 0.14f + rad * 0.032f), rad >= 4.2f ? 0.028f : 0.020f, rad >= 4.2f ? 0.46f : 0.34f);
                            if (!fx.ToAir)
                                AddScorch(tx, groundY, tz, fx.ToXmm, fx.ToYmm, Math.Max(1.6f, rad * 0.72f), 22f, rad >= 4.0f ? 0.85f : 0.58f);
                            // 카메라 화면 안에 실제로 보이는 폭발에만 절제된 쉐이크! (일반 포격은 섬광 없음 + 쿨다운 적용)
                            if (IsPointInCameraView(tx, ty, tz, marginNdc: 0.94f, out float centerWeight))
                            {
                                if (rad >= 4.5f) TriggerJuice(0.48f * centerWeight, 0.08f * centerWeight, bypassCooldown: false);
                                else if (rad >= 3.0f) TriggerJuice(0.16f * centerWeight, 0f, bypassCooldown: false);
                            }
                        }
                        break;
                    }

                    case 4: // 러커 지면 관통 가시 삼각뿔
                        SpawnLurkerSpines(fx.FromXmm / 1000f, fx.FromYmm / 1000f, tx, tz, terrain);
                        break;

                    case 5: // 사이오닉 스톰 / 플레이그 시전 폭발
                        SpawnPsionicBurst(tx, ty, tz, fx.RadiusMm > 0 ? fx.RadiusMm / 1000f : 4.2f, attackerRace == RaceKind.Zerg);
                        break;

                    default: // 일반/진동/폭발 단일 타격 (프로토스 레이저/폭발형이면 보조 플래시)
                        if (fx.DmgType == DamageType.Explosive)
                            SpawnMiniExplosion(tx, ty, tz);
                        else if (attackerRace == RaceKind.Protoss || fx.FromAir)
                            SpawnLaserFlash(tx, ty, tz);
                        break;
                }

                // (B) 피격 유닛 표면 타입별 고유 폴리곤 파편!
                SpawnSurfaceHitParticles(tx, ty, tz, fx.HitSurface, fx.DmgType);
            }
        }

        /// <summary>원작 무기별 총구 화염 스파크 · 탄피 배출 · 포연 파티클.</summary>
        private void SpawnWeaponMuzzleParticles(UnitKind kind, float sx, float sy, float sz, float tx, float ty, float tz, byte effectStyle)
        {
            float dx = tx - sx, dz = tz - sz;
            float len = (float)Math.Sqrt(dx * dx + dz * dz);
            if (len < 0.05f) return;
            float nx = dx / len, nz = dz / len;
            float px = -nz, pz = nx;

            switch (kind)
            {
                case UnitKind.Marine:
                case UnitKind.Ghost:
                case UnitKind.Goliath:
                case UnitKind.Vulture:
                {
                    // 가우스 라이플 / 기관포: 옆으로 튀어나가는 황동 탄피(지면 바운스!) + 총구 불꽃 스파크
                    float side = (NextFloat() < 0.5f ? 1f : -1f);
                    Emit(new Particle
                    {
                        Shape = PolyShape.Cube,
                        X = sx + px * 0.25f * side, Y = sy, Z = sz + pz * 0.25f * side,
                        Vx = px * side * (1.8f + NextFloat() * 1.4f) - nx * 0.6f,
                        Vy = 2.4f + NextFloat() * 1.5f,
                        Vz = pz * side * (1.8f + NextFloat() * 1.4f) - nz * 0.6f,
                        Gravity = 16.0f, Drag = 0.6f, Bounce = true,
                        Size = 0.13f, EndSize = 0.10f,
                        Life = 0.36f + NextFloat() * 0.16f,
                        RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 900f,
                        R = 1.0f, G = 0.86f, B = 0.32f, A = 0.95f,
                        EndR = 0.72f, EndG = 0.56f, EndB = 0.18f,
                    });
                    for (int k = 0; k < 2; k++)
                    {
                        Emit(new Particle
                        {
                            Shape = PolyShape.Spark,
                            X = sx + nx * 0.55f, Y = sy, Z = sz + nz * 0.55f,
                            Vx = nx * (5.5f + NextFloat() * 4.0f) + (NextFloat() - 0.5f) * 2.2f,
                            Vy = (NextFloat() - 0.3f) * 2.0f,
                            Vz = nz * (5.5f + NextFloat() * 4.0f) + (NextFloat() - 0.5f) * 2.2f,
                            Drag = 4.0f,
                            Size = 0.32f, EndSize = 0.06f,
                            Life = 0.11f + NextFloat() * 0.06f,
                            R = 1.0f, G = 0.96f, B = 0.60f, A = 0.98f,
                            EndR = 1.0f, EndG = 0.52f, EndB = 0.12f,
                        });
                    }
                    break;
                }
                case UnitKind.SiegeTank:
                {
                    if (effectStyle != 3) break;
                    // 시즈 포격 포구 화염 + 회색 포연 구름 3개 + 착탄 검은 연기 기둥 2개
                    for (int k = 0; k < 3; k++)
                    {
                        Emit(new Particle
                        {
                            Shape = PolyShape.Diamond,
                            X = sx + nx * 1.0f + (NextFloat() - 0.5f) * 0.4f,
                            Y = sy + 0.25f,
                            Z = sz + nz * 1.0f + (NextFloat() - 0.5f) * 0.4f,
                            Vx = nx * (2.6f + NextFloat() * 2.2f) + px * (NextFloat() - 0.5f) * 2.4f,
                            Vy = 1.2f + NextFloat() * 1.4f,
                            Vz = nz * (2.6f + NextFloat() * 2.2f) + pz * (NextFloat() - 0.5f) * 2.4f,
                            Drag = 2.6f,
                            Size = 0.42f, EndSize = 1.05f,
                            Life = 0.34f + NextFloat() * 0.18f,
                            RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 220f,
                            R = 0.85f, G = 0.80f, B = 0.72f, A = 0.65f,
                            EndR = 0.30f, EndG = 0.30f, EndB = 0.34f,
                        });
                    }
                    for (int k = 0; k < 2; k++)
                    {
                        Emit(new Particle
                        {
                            Shape = PolyShape.Cube,
                            X = tx + (NextFloat() - 0.5f) * 1.1f, Y = ty + 0.5f, Z = tz + (NextFloat() - 0.5f) * 1.1f,
                            Vx = (NextFloat() - 0.5f) * 1.6f, Vy = 3.2f + NextFloat() * 2.2f, Vz = (NextFloat() - 0.5f) * 1.6f,
                            Drag = 1.5f,
                            Size = 0.55f, EndSize = 1.45f,
                            Life = 0.55f + NextFloat() * 0.25f,
                            RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 160f,
                            R = 0.36f, G = 0.32f, B = 0.30f, A = 0.72f,
                            EndR = 0.14f, EndG = 0.14f, EndB = 0.16f,
                        });
                    }
                    break;
                }
                case UnitKind.Hydralisk:
                {
                    // 히드라리스크 산성침 착탄 연두 방울 튀김
                    for (int k = 0; k < 3; k++)
                    {
                        RandomDir3D(out float rdx, out float rdy, out float rdz);
                        Emit(new Particle
                        {
                            Shape = PolyShape.Tetra,
                            X = tx, Y = ty, Z = tz,
                            Vx = rdx * 3.2f, Vy = Math.Abs(rdy) * 3.2f + 1.5f, Vz = rdz * 3.2f,
                            Gravity = 11.0f, Drag = 1.4f,
                            Size = 0.22f, EndSize = 0.06f,
                            Life = 0.24f + NextFloat() * 0.12f,
                            RotDeg = NextFloat() * 360f, RotSpeed = 420f,
                            R = 0.55f, G = 1.0f, B = 0.22f, A = 0.95f,
                            EndR = 0.18f, EndG = 0.55f, EndB = 0.08f,
                        });
                    }
                    break;
                }
                case UnitKind.Zealot:
                case UnitKind.DarkTemplar:
                {
                    // 질럿 사이오닉 검 / 다크템플러 차원검 베기 스파크
                    bool dt = kind == UnitKind.DarkTemplar;
                    for (int k = 0; k < 3; k++)
                    {
                        float sgn = (k == 0 ? 1f : (k == 1 ? -1f : 0f));
                        Emit(new Particle
                        {
                            Shape = PolyShape.Spark,
                            X = tx, Y = ty, Z = tz,
                            Vx = px * sgn * 4.5f + nx * 2.5f, Vy = 1.5f + NextFloat() * 2.2f, Vz = pz * sgn * 4.5f + nz * 2.5f,
                            Drag = 3.2f,
                            Size = 0.46f, EndSize = 0.08f,
                            Life = 0.18f + NextFloat() * 0.08f,
                            R = dt ? 0.95f : 0.42f, G = dt ? 0.45f : 0.96f, B = 1.0f, A = 0.98f,
                            EndR = dt ? 0.52f : 0.16f, EndG = dt ? 0.12f : 0.55f, EndB = 1.0f,
                        });
                    }
                    break;
                }
            }
        }

        /// <summary>비행 중인 투사체별 원작 꼬리 파티클 (미사일 연기 · 야마토 불티 · 스캐럽 잔광 · 드라군 플라즈마 · 산성 방울).</summary>
        private void SpawnFromProjectiles(PlaytestRtsSystem rts, TerrainMap terrain, float camX, float camZ, float maxDist2, bool fogActive, int viewerId)
        {
            var projs = rts.Projectiles;
            for (int i = 0; i < projs.Count; i++)
            {
                var p = projs[i];
                if (fogActive && p.OwnerId != viewerId && !rts.FogOfWar.IsVisibleAtMm(viewerId, p.Xmm, p.Ymm)) continue;
                float x = p.Xmm / 1000f, z = p.Ymm / 1000f;
                float cdx = x - camX, cdz = z - camZ;
                if (cdx * cdx + cdz * cdz > maxDist2) continue;
                float gy = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                float y = gy + (p.Kind == ProjectileKind.Scarab
                    ? 0.28f
                    : (p.AirOnly ? 4.4f : (p.Kind == ProjectileKind.Yamato || p.Kind == ProjectileKind.GuardianAcid || p.Kind == ProjectileKind.BounceGlaive ? 3.2f : 1.45f)));

                switch (p.Kind)
                {
                    case ProjectileKind.Missile:
                    case ProjectileKind.HaloRocket:
                        // 미사일 / 발키리 할로 로켓: 뒤로 피어오르는 흰 연기 구름 + 주황 불티
                        Emit(new Particle
                        {
                            Shape = PolyShape.Diamond,
                            X = x + (NextFloat() - 0.5f) * 0.25f, Y = y + (NextFloat() - 0.5f) * 0.2f, Z = z + (NextFloat() - 0.5f) * 0.25f,
                            Vx = (NextFloat() - 0.5f) * 0.9f, Vy = 0.6f + NextFloat() * 0.7f, Vz = (NextFloat() - 0.5f) * 0.9f,
                            Drag = 2.4f,
                            Size = 0.24f, EndSize = 0.72f,
                            Life = 0.28f + NextFloat() * 0.14f,
                            RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 240f,
                            R = 0.95f, G = 0.92f, B = 0.88f, A = 0.68f,
                            EndR = 0.55f, EndG = 0.58f, EndB = 0.64f,
                        });
                        break;

                    case ProjectileKind.Yamato:
                        // 야마토 포: 황금 태양 불티 + 화염 잔광
                        Emit(new Particle
                        {
                            Shape = PolyShape.Diamond,
                            X = x + (NextFloat() - 0.5f) * 0.45f, Y = y + (NextFloat() - 0.5f) * 0.45f, Z = z + (NextFloat() - 0.5f) * 0.45f,
                            Vx = (NextFloat() - 0.5f) * 2.2f, Vy = (NextFloat() - 0.5f) * 2.2f, Vz = (NextFloat() - 0.5f) * 2.2f,
                            Drag = 2.0f,
                            Size = 0.46f, EndSize = 0.10f,
                            Life = 0.24f + NextFloat() * 0.12f,
                            RotDeg = NextFloat() * 360f, RotSpeed = 380f,
                            R = 1.0f, G = 0.90f, B = 0.35f, A = 0.92f,
                            EndR = 1.0f, EndG = 0.32f, EndB = 0.06f,
                        });
                        break;

                    case ProjectileKind.Scarab:
                        // 리버 스캐럽: 지면 위 진한 황백색 잔광 비드
                        Emit(new Particle
                        {
                            Shape = PolyShape.Diamond,
                            X = x, Y = y + 0.05f, Z = z,
                            Vy = 0.45f, Drag = 3.0f,
                            Size = 0.38f, EndSize = 0.12f,
                            Life = 0.32f,
                            RotDeg = NextFloat() * 360f, RotSpeed = 200f,
                            R = 1.0f, G = 0.98f, B = 0.65f, A = 0.90f,
                            EndR = 1.0f, EndG = 0.68f, EndB = 0.18f,
                        });
                        break;

                    case ProjectileKind.GuardianAcid:
                    case ProjectileKind.AcidSpore:
                    {
                        bool sp = p.Kind == ProjectileKind.AcidSpore;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Tetra,
                            X = x + (NextFloat() - 0.5f) * 0.25f, Y = y, Z = z + (NextFloat() - 0.5f) * 0.25f,
                            Vx = (NextFloat() - 0.5f) * 1.0f, Vy = -0.8f, Vz = (NextFloat() - 0.5f) * 1.0f,
                            Gravity = 6.5f, Drag = 1.2f,
                            Size = 0.24f, EndSize = 0.08f,
                            Life = 0.28f,
                            RotDeg = NextFloat() * 360f, RotSpeed = 340f,
                            R = sp ? 0.78f : 0.45f, G = sp ? 0.28f : 1.0f, B = sp ? 1.0f : 0.22f, A = 0.88f,
                            EndR = sp ? 0.35f : 0.18f, EndG = sp ? 0.10f : 0.52f, EndB = sp ? 0.65f : 0.08f,
                        });
                        break;
                    }

                    default:
                    {
                        // 드라군 시안 플라즈마 / 뮤탈 보라 글레이브 잔광 가루
                        bool gl = p.Kind == ProjectileKind.BounceGlaive;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Spark,
                            X = x + (NextFloat() - 0.5f) * 0.2f, Y = y, Z = z + (NextFloat() - 0.5f) * 0.2f,
                            Vx = (NextFloat() - 0.5f) * 1.4f, Vy = (NextFloat() - 0.5f) * 1.2f, Vz = (NextFloat() - 0.5f) * 1.4f,
                            Drag = 3.0f,
                            Size = 0.28f, EndSize = 0.06f,
                            Life = 0.18f,
                            R = gl ? 0.94f : 0.45f, G = gl ? 0.45f : 0.94f, B = 1.0f, A = 0.86f,
                            EndR = gl ? 0.48f : 0.14f, EndG = gl ? 0.12f : 0.52f, EndB = 1.0f,
                        });
                        break;
                    }
                }
            }
        }

        private void SpawnSurfaceHitParticles(float x, float y, float z, byte hitSurface, DamageType dmgType)
        {
            int extra = dmgType == DamageType.Explosive ? 2 : 0;
            switch (hitSurface)
            {
                case 3: // 프로토스 쉴드: 시안 육각형 파동 링 + 반짝이는 결정 다이아몬드!
                {
                    Emit(new Particle
                    {
                        Shape = PolyShape.HexRing,
                        X = x, Y = y + 0.15f, Z = z,
                        Size = 0.55f, EndSize = 1.95f,
                        Life = 0.28f, RotDeg = NextFloat() * 60f, RotSpeed = 90f,
                        R = 0.30f, G = 0.94f, B = 1.0f, A = 0.95f,
                        EndR = 0.12f, EndG = 0.52f, EndB = 1.0f,
                    });
                    int cnt = 4 + extra;
                    for (int k = 0; k < cnt; k++)
                    {
                        RandomDir3D(out float dx, out float dy, out float dz);
                        float spd = 3.2f + NextFloat() * 3.8f;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Diamond,
                            X = x, Y = y, Z = z,
                            Vx = dx * spd, Vy = Math.Abs(dy) * spd * 0.7f + 1.4f, Vz = dz * spd,
                            Gravity = 5.5f, Drag = 2.2f,
                            Size = 0.26f + NextFloat() * 0.14f, EndSize = 0.05f,
                            Life = 0.24f + NextFloat() * 0.16f,
                            RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 520f,
                            R = 0.48f, G = 0.96f, B = 1.0f, A = 0.95f,
                            EndR = 0.16f, EndG = 0.48f, EndB = 0.98f,
                        });
                    }
                    break;
                }
                case 0: // 테란·프로토스 생체(체력): 적색 정사면체 방울
                {
                    int cnt = 4 + extra;
                    for (int k = 0; k < cnt; k++)
                    {
                        RandomDir3D(out float dx, out float dy, out float dz);
                        float spd = 2.4f + NextFloat() * 3.2f;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Tetra,
                            X = x, Y = y, Z = z,
                            Vx = dx * spd, Vy = Math.Abs(dy) * spd + 2.2f, Vz = dz * spd,
                            Gravity = 13.5f, Drag = 1.2f,
                            Size = 0.24f + NextFloat() * 0.14f, EndSize = 0.08f,
                            Life = 0.28f + NextFloat() * 0.20f,
                            RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 480f,
                            R = 0.96f, G = 0.16f, B = 0.14f, A = 0.94f,
                            EndR = 0.52f, EndG = 0.04f, EndB = 0.06f,
                        });
                    }
                    break;
                }
                case 1: // 저그 유기체: 선명한 연두/보라 체액 정사면체
                {
                    int cnt = 4 + extra;
                    for (int k = 0; k < cnt; k++)
                    {
                        RandomDir3D(out float dx, out float dy, out float dz);
                        float spd = 2.6f + NextFloat() * 3.4f;
                        bool green = (k & 1) == 0;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Tetra,
                            X = x, Y = y, Z = z,
                            Vx = dx * spd, Vy = Math.Abs(dy) * spd + 2.4f, Vz = dz * spd,
                            Gravity = 12.5f, Drag = 1.2f,
                            Size = 0.26f + NextFloat() * 0.14f, EndSize = 0.08f,
                            Life = 0.30f + NextFloat() * 0.20f,
                            RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 500f,
                            R = green ? 0.45f : 0.78f, G = green ? 0.98f : 0.24f, B = green ? 0.18f : 0.88f, A = 0.94f,
                            EndR = green ? 0.18f : 0.38f, EndG = green ? 0.52f : 0.08f, EndB = green ? 0.08f : 0.48f,
                        });
                    }
                    break;
                }
                case 4: // 건물 구조물: 황금 스파크 + 회전 콘크리트/장갑 큐브 파편
                {
                    int spCnt = 3 + extra;
                    for (int k = 0; k < spCnt; k++)
                    {
                        RandomDir3D(out float dx, out float dy, out float dz);
                        float spd = 4.2f + NextFloat() * 5.2f;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Spark,
                            X = x, Y = y + 0.3f, Z = z,
                            Vx = dx * spd, Vy = Math.Abs(dy) * spd + 2.4f, Vz = dz * spd,
                            Gravity = 14.0f, Drag = 1.4f,
                            Size = 0.48f + NextFloat() * 0.24f, EndSize = 0.10f,
                            Life = 0.22f + NextFloat() * 0.14f,
                            R = 1.0f, G = 0.92f, B = 0.46f, A = 0.98f,
                            EndR = 1.0f, EndG = 0.42f, EndB = 0.10f,
                        });
                    }
                    for (int k = 0; k < 2 + extra; k++)
                    {
                        RandomDir3D(out float dx, out float dy, out float dz);
                        float spd = 2.6f + NextFloat() * 3.5f;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Cube,
                            X = x, Y = y + 0.4f, Z = z,
                            Vx = dx * spd, Vy = Math.Abs(dy) * spd + 3.2f, Vz = dz * spd,
                            Gravity = 15.0f, Drag = 0.8f, Bounce = true,
                            Size = 0.28f + NextFloat() * 0.16f, EndSize = 0.16f,
                            Life = 0.42f + NextFloat() * 0.25f,
                            RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 580f,
                            R = 0.62f, G = 0.64f, B = 0.68f, A = 0.95f,
                            EndR = 0.28f, EndG = 0.28f, EndB = 0.32f,
                        });
                    }
                    break;
                }
                default: // 기계/장갑 유닛: 날카로운 금속 스파크 침
                {
                    int cnt = 4 + extra;
                    for (int k = 0; k < cnt; k++)
                    {
                        RandomDir3D(out float dx, out float dy, out float dz);
                        float spd = 4.6f + NextFloat() * 5.6f;
                        Emit(new Particle
                        {
                            Shape = PolyShape.Spark,
                            X = x, Y = y, Z = z,
                            Vx = dx * spd, Vy = Math.Abs(dy) * spd + 2.2f, Vz = dz * spd,
                            Gravity = 14.5f, Drag = 1.5f,
                            Size = 0.46f + NextFloat() * 0.22f, EndSize = 0.08f,
                            Life = 0.20f + NextFloat() * 0.14f,
                            R = 1.0f, G = 0.94f, B = 0.58f, A = 0.98f,
                            EndR = 1.0f, EndG = 0.46f, EndB = 0.12f,
                        });
                    }
                    break;
                }
            }
        }

        private void SpawnLaserFlash(float x, float y, float z)
        {
            for (int k = 0; k < 3; k++)
            {
                RandomDir3D(out float dx, out float dy, out float dz);
                float spd = 4.0f + NextFloat() * 4.0f;
                Emit(new Particle
                {
                    Shape = PolyShape.Spark,
                    X = x, Y = y, Z = z,
                    Vx = dx * spd, Vy = dy * spd + 1.2f, Vz = dz * spd,
                    Gravity = 4.0f, Drag = 2.5f,
                    Size = 0.42f, EndSize = 0.08f,
                    Life = 0.18f + NextFloat() * 0.10f,
                    R = 0.55f, G = 0.95f, B = 1.0f, A = 0.96f,
                    EndR = 0.25f, EndG = 0.55f, EndB = 1.0f,
                });
            }
        }

        private void SpawnMiniExplosion(float x, float y, float z)
        {
            Emit(new Particle
            {
                Shape = PolyShape.Diamond,
                X = x, Y = y, Z = z,
                Vy = 1.2f, Drag = 2.0f,
                Size = 0.45f, EndSize = 1.35f,
                Life = 0.24f, RotDeg = NextFloat() * 360f, RotSpeed = 240f,
                R = 1.0f, G = 0.85f, B = 0.28f, A = 0.90f,
                EndR = 0.95f, EndG = 0.24f, EndB = 0.06f,
            });
        }

        private void SpawnExplosion(float x, float y, float z, float radiusM, bool big)
        {
            // 1) 충격파 링
            Emit(new Particle
            {
                Shape = PolyShape.ShockRing,
                X = x, Y = y + 0.12f, Z = z,
                Size = 0.5f, EndSize = radiusM * 1.15f,
                Life = big ? 0.42f : 0.30f,
                R = 1.0f, G = 0.78f, B = 0.24f, A = 0.95f,
                EndR = 0.95f, EndG = 0.25f, EndB = 0.06f,
            });

            // 2) 중심 팽창 팔면체 화구
            int fireCount = big ? 5 : 3;
            for (int k = 0; k < fireCount; k++)
            {
                RandomDir3D(out float dx, out float dy, out float dz);
                float off = k == 0 ? 0f : radiusM * 0.25f;
                Emit(new Particle
                {
                    Shape = PolyShape.Diamond,
                    X = x + dx * off, Y = y + Math.Abs(dy) * off * 0.6f, Z = z + dz * off,
                    Vx = dx * 1.8f, Vy = 1.6f + NextFloat() * 2.2f, Vz = dz * 1.8f,
                    Drag = 2.2f,
                    Size = (big ? 0.95f : 0.62f) * (0.8f + NextFloat() * 0.4f),
                    EndSize = (big ? 2.15f : 1.45f),
                    Life = 0.30f + NextFloat() * 0.18f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 320f,
                    R = 1.0f, G = 0.92f, B = 0.42f, A = 0.92f,
                    EndR = 0.88f, EndG = 0.18f, EndB = 0.05f,
                });
            }

            // 3) 튀어 오르는 폭발 파편 큐브 + 불꽃 스파크
            int debCnt = big ? 10 : 5;
            for (int k = 0; k < debCnt; k++)
            {
                RandomDir3D(out float dx, out float dy, out float dz);
                float spd = (big ? 5.2f : 3.8f) + NextFloat() * 4.5f;
                Emit(new Particle
                {
                    Shape = (k & 1) == 0 ? PolyShape.Cube : PolyShape.Spark,
                    X = x, Y = y + 0.3f, Z = z,
                    Vx = dx * spd, Vy = Math.Abs(dy) * spd + (big ? 4.5f : 3.0f), Vz = dz * spd,
                    Gravity = 15.5f, Drag = 0.9f, Bounce = true,
                    Size = (k & 1) == 0 ? (0.28f + NextFloat() * 0.20f) : (0.58f + NextFloat() * 0.25f),
                    EndSize = 0.12f,
                    Life = 0.42f + NextFloat() * 0.32f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 640f,
                    R = 1.0f, G = (k & 1) == 0 ? 0.58f : 0.95f, B = (k & 1) == 0 ? 0.18f : 0.42f, A = 0.96f,
                    EndR = 0.24f, EndG = 0.22f, EndB = 0.24f,
                });
            }
        }

        private void SpawnFlameLine(float fx, float fz, float tx, float tz, TerrainMap terrain)
        {
            for (int s = 1; s <= 5; s++)
            {
                float t = s / 5f;
                float px = fx + (tx - fx) * t + (NextFloat() - 0.5f) * 0.8f;
                float pz = fz + (tz - fz) * t + (NextFloat() - 0.5f) * 0.8f;
                float py = (terrain != null ? terrain.GetVisualHeightM(px, pz) : 0f) + 0.75f;
                Emit(new Particle
                {
                    Shape = PolyShape.Diamond,
                    X = px, Y = py, Z = pz,
                    Vx = (tx - fx) * 0.45f + (NextFloat() - 0.5f) * 1.2f,
                    Vy = 2.4f + NextFloat() * 2.0f,
                    Vz = (tz - fz) * 0.45f + (NextFloat() - 0.5f) * 1.2f,
                    Drag = 1.8f,
                    Size = 0.36f + t * 0.22f, EndSize = 0.85f,
                    Life = 0.28f + NextFloat() * 0.16f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 360f,
                    R = 1.0f, G = 0.88f, B = 0.26f, A = 0.92f,
                    EndR = 0.92f, EndG = 0.16f, EndB = 0.04f,
                });
            }
        }

        private void SpawnProtossPlasmaBurst(float x, float y, float z, float rad)
        {
            Emit(new Particle
            {
                Shape = PolyShape.ShockRing,
                X = x, Y = y + 0.1f, Z = z,
                Size = 0.4f, EndSize = rad,
                Life = 0.26f,
                R = 0.45f, G = 0.95f, B = 1.0f, A = 0.94f,
                EndR = 0.24f, EndG = 0.52f, EndB = 1.0f,
            });
            for (int k = 0; k < 6; k++)
            {
                RandomDir3D(out float dx, out float dy, out float dz);
                float spd = 3.8f + NextFloat() * 4.0f;
                Emit(new Particle
                {
                    Shape = PolyShape.Spark,
                    X = x, Y = y, Z = z,
                    Vx = dx * spd, Vy = dy * spd + 1.0f, Vz = dz * spd,
                    Drag = 2.6f,
                    Size = 0.55f, EndSize = 0.12f,
                    Life = 0.22f + NextFloat() * 0.12f,
                    R = 0.72f, G = 0.98f, B = 1.0f, A = 0.98f,
                    EndR = 0.20f, EndG = 0.62f, EndB = 1.0f,
                });
            }
        }

        private void SpawnLurkerSpines(float fx, float fz, float tx, float tz, TerrainMap terrain)
        {
            for (int s = 1; s <= 5; s++)
            {
                float t = s / 5f;
                float px = fx + (tx - fx) * t + (NextFloat() - 0.5f) * 0.6f;
                float pz = fz + (tz - fz) * t + (NextFloat() - 0.5f) * 0.6f;
                float py = (terrain != null ? terrain.GetVisualHeightM(px, pz) : 0f) + 0.1f;
                Emit(new Particle
                {
                    Shape = PolyShape.Spike,
                    X = px, Y = py, Z = pz,
                    Vy = 5.4f + NextFloat() * 2.6f,
                    Gravity = 16.0f, Drag = 1.0f,
                    Size = 0.42f + NextFloat() * 0.24f, EndSize = 0.18f,
                    Life = 0.34f + NextFloat() * 0.14f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 180f,
                    R = 0.86f, G = 0.34f, B = 0.98f, A = 0.96f,
                    EndR = 0.46f, EndG = 0.26f, EndB = 0.22f,
                });
            }
        }

        private void SpawnPsionicBurst(float x, float y, float z, float rad, bool isPlague)
        {
            Emit(new Particle
            {
                Shape = PolyShape.ShockRing,
                X = x, Y = y + 0.15f, Z = z,
                Size = 0.6f, EndSize = rad,
                Life = 0.40f,
                R = isPlague ? 0.45f : 0.38f, G = isPlague ? 1.0f : 0.96f, B = isPlague ? 0.18f : 1.0f, A = 0.92f,
                EndR = isPlague ? 0.18f : 0.12f, EndG = isPlague ? 0.55f : 0.45f, EndB = isPlague ? 0.08f : 0.98f,
            });
            for (int k = 0; k < 8; k++)
            {
                float ang = NextFloat() * (float)(Math.PI * 2.0);
                float r = NextFloat() * rad * 0.85f;
                Emit(new Particle
                {
                    Shape = isPlague ? PolyShape.Cube : PolyShape.Spark,
                    X = x + (float)Math.Cos(ang) * r,
                    Y = y + (isPlague ? 0.4f : 2.6f + NextFloat() * 1.4f),
                    Z = z + (float)Math.Sin(ang) * r,
                    Vx = (NextFloat() - 0.5f) * 2.8f,
                    Vy = isPlague ? (1.8f + NextFloat() * 1.5f) : (-5.5f - NextFloat() * 3.5f),
                    Vz = (NextFloat() - 0.5f) * 2.8f,
                    Drag = 1.6f,
                    Size = isPlague ? 0.34f : 0.72f, EndSize = 0.10f,
                    Life = 0.30f + NextFloat() * 0.20f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 420f,
                    R = isPlague ? 0.50f : 0.72f, G = 1.0f, B = isPlague ? 0.20f : 1.0f, A = 0.96f,
                    EndR = isPlague ? 0.14f : 0.18f, EndG = isPlague ? 0.52f : 0.58f, EndB = isPlague ? 0.06f : 1.0f,
                });
            }
        }

        private void SpawnHealCrosses(float x, float y, float z)
        {
            for (int k = 0; k < 2; k++)
            {
                Emit(new Particle
                {
                    Shape = PolyShape.Cross,
                    X = x + (NextFloat() - 0.5f) * 0.9f,
                    Y = y + k * 0.35f,
                    Z = z + (NextFloat() - 0.5f) * 0.9f,
                    Vy = 2.0f + NextFloat() * 0.8f,
                    Drag = 1.2f,
                    Size = 0.36f, EndSize = 0.52f,
                    Life = 0.48f + NextFloat() * 0.18f,
                    R = 0.28f, G = 1.0f, B = 0.62f, A = 0.96f,
                    EndR = 0.75f, EndG = 1.0f, EndB = 0.88f,
                });
            }
        }

        private void SpawnFromWorkEffects(PlaytestRtsSystem rts, TerrainMap terrain, float camX, float camZ, float maxDist2, bool fogActive, int viewerId)
        {
            var works = rts.RecentWorkEffects;
            for (int i = 0; i < works.Count; i++)
            {
                var w = works[i];
                if (w.SpawnTick <= _lastTick) continue;
                if (fogActive && !rts.FogOfWar.IsVisibleAtMm(viewerId, w.ToXmm, w.ToYmm)) continue;
                float tx = w.ToXmm / 1000f, tz = w.ToYmm / 1000f;
                float cdx = tx - camX, cdz = tz - camZ;
                if (cdx * cdx + cdz * cdz > maxDist2) continue;

                float ty = (terrain != null ? terrain.GetVisualHeightM(tx, tz) : 0f) + (w.IsBuild ? 1.25f : 0.95f);
                if (w.IsBuild)
                {
                    if (w.Race == RaceKind.Protoss)
                    {
                        // 프로토스 소환: 위로 떠오르는 시안 에너지 결정 + 육각 워프 파동
                        RandomDir3D(out float dx, out float dy, out float dz);
                        Emit(new Particle
                        {
                            Shape = PolyShape.Diamond,
                            X = tx + dx * 0.9f, Y = ty - 0.5f, Z = tz + dz * 0.9f,
                            Vx = dx * 0.6f, Vy = 2.6f + NextFloat() * 1.8f, Vz = dz * 0.6f,
                            Gravity = -1.2f, Drag = 1.2f,
                            Size = 0.26f, EndSize = 0.06f,
                            Life = 0.36f + NextFloat() * 0.16f,
                            RotDeg = NextFloat() * 360f, RotSpeed = 260f,
                            R = 0.32f, G = 0.96f, B = 1.0f, A = 0.94f,
                            EndR = 0.96f, EndG = 0.92f, EndB = 0.45f,
                        });
                        if ((NextFloat()) < 0.25f)
                        {
                            Emit(new Particle
                            {
                                Shape = PolyShape.HexRing,
                                X = tx, Y = ty + 0.1f, Z = tz,
                                Vx = 0f, Vy = 1.8f, Vz = 0f,
                                Gravity = 0f, Drag = 0.8f,
                                Size = 0.8f, EndSize = 2.2f,
                                Life = 0.34f,
                                R = 0.30f, G = 0.95f, B = 1.0f, A = 0.72f,
                                EndR = 0.18f, EndG = 0.62f, EndB = 1.0f,
                            });
                        }
                    }
                    else if (w.Race == RaceKind.Zerg)
                    {
                        // 저그 변태: 튀어오르는 보라-연두 생체 점액 방울 & 포자
                        RandomDir3D(out float dx, out float dy, out float dz);
                        float spd = 1.6f + NextFloat() * 1.8f;
                        bool green = NextFloat() < 0.35f;
                        Emit(new Particle
                        {
                            Shape = green ? PolyShape.Cube : PolyShape.Tetra,
                            X = tx + dx * 0.7f, Y = ty - 0.2f, Z = tz + dz * 0.7f,
                            Vx = dx * spd, Vy = Math.Abs(dy) * spd + 1.6f, Vz = dz * spd,
                            Gravity = 9.5f, Drag = 1.4f,
                            Size = 0.25f, EndSize = 0.08f,
                            Life = 0.32f + NextFloat() * 0.16f,
                            RotDeg = NextFloat() * 360f, RotSpeed = 240f,
                            R = green ? 0.52f : 0.78f, G = green ? 0.96f : 0.24f, B = green ? 0.24f : 0.68f, A = 0.90f,
                            EndR = 0.36f, EndG = 0.14f, EndB = 0.32f,
                        });
                    }
                    else
                    {
                        // 테란 건설: 사방으로 튀는 뜨거운 주황-백열 용접 불꽃
                        for (int sp = 0; sp < 2; sp++)
                        {
                            RandomDir3D(out float dx, out float dy, out float dz);
                            float spd = 2.6f + NextFloat() * 2.8f;
                            Emit(new Particle
                            {
                                Shape = PolyShape.Spark,
                                X = tx, Y = ty, Z = tz,
                                Vx = dx * spd, Vy = Math.Abs(dy) * spd + 2.0f, Vz = dz * spd,
                                Gravity = 12.5f, Drag = 1.3f,
                                Size = 0.24f, EndSize = 0.05f,
                                Life = 0.22f + NextFloat() * 0.14f,
                                RotDeg = NextFloat() * 360f, RotSpeed = 360f,
                                R = 1.0f, G = 0.78f, B = 0.20f, A = 0.96f,
                                EndR = 1.0f, EndG = 0.98f, EndB = 0.80f,
                                Bounce = true,
                            });
                        }
                    }
                    continue;
                }

                // 진영별 채집 파티클 차별화: 테란(용접 스파크+광물파편) · 프로토스(부유 시안 워프결정+소형 육각링) · 저그(연두/보라 산성방울)
                RandomDir3D(out float rdx, out float rdy, out float rdz);
                float rspd = 2.2f + NextFloat() * 2.2f;
                if (w.Race == RaceKind.Protoss)
                {
                    Emit(new Particle
                    {
                        Shape = PolyShape.Diamond,
                        X = tx, Y = ty, Z = tz,
                        Vx = rdx * 0.9f, Vy = 2.0f + NextFloat() * 1.4f, Vz = rdz * 0.9f,
                        Gravity = -0.8f, Drag = 1.4f,
                        Size = 0.22f, EndSize = 0.05f,
                        Life = 0.30f + NextFloat() * 0.14f,
                        RotDeg = NextFloat() * 360f, RotSpeed = 280f,
                        R = 0.34f, G = 0.96f, B = 1.0f, A = 0.94f,
                        EndR = 0.98f, EndG = 0.90f, EndB = 0.42f,
                    });
                    if (NextFloat() < 0.22f)
                    {
                        Emit(new Particle
                        {
                            Shape = PolyShape.HexRing,
                            X = tx, Y = ty, Z = tz,
                            Gravity = 0f, Drag = 0.9f,
                            Size = 0.42f, EndSize = 1.05f,
                            Life = 0.26f,
                            R = 0.32f, G = 0.95f, B = 1.0f, A = 0.65f,
                            EndR = 0.20f, EndG = 0.65f, EndB = 1.0f,
                        });
                    }
                }
                else if (w.Race == RaceKind.Zerg)
                {
                    bool acid = NextFloat() < 0.55f;
                    Emit(new Particle
                    {
                        Shape = PolyShape.Tetra,
                        X = tx, Y = ty, Z = tz,
                        Vx = rdx * rspd * 0.85f, Vy = Math.Abs(rdy) * rspd + 1.5f, Vz = rdz * rspd * 0.85f,
                        Gravity = 10.0f, Drag = 1.4f,
                        Size = 0.22f, EndSize = 0.06f,
                        Life = 0.26f + NextFloat() * 0.14f,
                        RotDeg = NextFloat() * 360f, RotSpeed = 260f,
                        R = acid ? 0.52f : 0.78f, G = acid ? 0.98f : 0.26f, B = acid ? 0.24f : 0.70f, A = 0.92f,
                        EndR = 0.34f, EndG = 0.16f, EndB = 0.32f,
                    });
                }
                else
                {
                    // 테란 SCV: 뜨거운 주황 절단 불꽃 스파크
                    Emit(new Particle
                    {
                        Shape = PolyShape.Spark,
                        X = tx, Y = ty, Z = tz,
                        Vx = rdx * rspd, Vy = Math.Abs(rdy) * rspd + 1.8f, Vz = rdz * rspd,
                        Gravity = 12.0f, Drag = 1.4f,
                        Size = 0.22f, EndSize = 0.05f,
                        Life = 0.20f + NextFloat() * 0.12f,
                        RotDeg = NextFloat() * 360f, RotSpeed = 340f,
                        R = 1.0f, G = 0.76f, B = 0.20f, A = 0.96f,
                        EndR = 1.0f, EndG = 0.96f, EndB = 0.75f,
                    });
                }
            }
        }

        private void SpawnFromSpellZones(PlaytestRtsSystem rts, TerrainMap terrain, float camX, float camZ, float maxDist2, bool fogActive, int viewerId)
        {
            for (int i = 0; i < rts.SpellZones.Count; i++)
            {
                var sz = rts.SpellZones[i];
                if (fogActive && sz.OwnerId != viewerId && !rts.FogOfWar.IsVisibleAtMm(viewerId, sz.Xmm, sz.Ymm)) continue;
                float cx = sz.Xmm / 1000f, cz = sz.Ymm / 1000f;
                float cdx = cx - camX, cdz = cz - camZ;
                if (cdx * cdx + cdz * cdz > maxDist2) continue;

                float rad = sz.RadiusMm / 1000f;
                bool isStorm = sz.Kind == SpellZoneKind.PsionicStorm;
                bool isNuke = sz.Kind == SpellZoneKind.NuclearStrike;
                for (int k = 0; k < 2; k++)
                {
                    float ang = NextFloat() * (float)(Math.PI * 2.0);
                    float r = NextFloat() * rad * (isNuke ? 0.35f : 0.9f);
                    float px = cx + (float)Math.Cos(ang) * r;
                    float pz = cz + (float)Math.Sin(ang) * r;
                    float gy = terrain != null ? terrain.GetVisualHeightM(px, pz) : 0f;
                    Emit(new Particle
                    {
                        Shape = (isStorm || isNuke) ? PolyShape.Spark : PolyShape.Cube,
                        X = px, Y = gy + (isStorm || isNuke ? 2.8f + NextFloat() * 1.4f : 0.4f), Z = pz,
                        Vx = (NextFloat() - 0.5f) * 1.8f,
                        Vy = isNuke ? 4.5f : (isStorm ? -6.5f : 1.8f),
                        Vz = (NextFloat() - 0.5f) * 1.8f,
                        Size = (isStorm || isNuke) ? 0.68f : 0.28f, EndSize = 0.10f,
                        Life = 0.28f + NextFloat() * 0.12f,
                        RotDeg = NextFloat() * 360f, RotSpeed = 360f,
                        R = isNuke ? 1.0f : (isStorm ? 0.65f : 0.45f), G = isNuke ? 0.24f : 1.0f, B = isNuke ? 0.16f : (isStorm ? 1.0f : 0.20f), A = 0.94f,
                        EndR = isNuke ? 1.0f : (isStorm ? 0.20f : 0.15f), EndG = isNuke ? 0.78f : (isStorm ? 0.55f : 0.48f), EndB = isNuke ? 0.20f : (isStorm ? 1.0f : 0.08f),
                    });
                }
            }
        }

        private void SpawnConstructionCompleteBurst(RaceKind race, float x, float y, float z, float radius)
        {
            if (race == RaceKind.Protoss)
            {
                // 프로토스 소환 완료: 시안-황금 워프 플래시 링 + 상승 에너지 결정
                Emit(new Particle
                {
                    Shape = PolyShape.HexRing,
                    X = x, Y = y, Z = z,
                    Gravity = 0f, Drag = 0.6f,
                    Size = radius * 0.9f, EndSize = radius * 2.5f,
                    Life = 0.45f,
                    R = 0.42f, G = 0.98f, B = 1.0f, A = 0.95f,
                    EndR = 0.98f, EndG = 0.88f, EndB = 0.38f,
                });
                for (int i = 0; i < 10; i++)
                {
                    RandomDir3D(out float dx, out float dy, out float dz);
                    Emit(new Particle
                    {
                        Shape = PolyShape.Diamond,
                        X = x + dx * radius * 0.6f, Y = y - 0.4f, Z = z + dz * radius * 0.6f,
                        Vx = dx * 2.4f, Vy = 3.2f + NextFloat() * 2.6f, Vz = dz * 2.4f,
                        Gravity = -1.0f, Drag = 1.4f,
                        Size = 0.34f, EndSize = 0.06f,
                        Life = 0.45f + NextFloat() * 0.2f,
                        RotDeg = NextFloat() * 360f, RotSpeed = 300f,
                        R = 0.36f, G = 0.96f, B = 1.0f, A = 0.96f,
                        EndR = 1.0f, EndG = 0.92f, EndB = 0.45f,
                    });
                }
            }
            else if (race == RaceKind.Zerg)
            {
                // 저그 변태 부화 완료: 고치 파열 체액 + 유기체 충격 링
                Emit(new Particle
                {
                    Shape = PolyShape.ShockRing,
                    X = x, Y = y - 0.6f, Z = z,
                    Gravity = 0f, Drag = 0.8f,
                    Size = radius * 0.8f, EndSize = radius * 2.2f,
                    Life = 0.40f,
                    R = 0.86f, G = 0.28f, B = 0.72f, A = 0.88f,
                    EndR = 0.45f, EndG = 0.95f, EndB = 0.28f,
                });
                for (int i = 0; i < 12; i++)
                {
                    RandomDir3D(out float dx, out float dy, out float dz);
                    float spd = 2.8f + NextFloat() * 3.0f;
                    bool green = (i % 3) == 0;
                    Emit(new Particle
                    {
                        Shape = PolyShape.Tetra,
                        X = x + dx * radius * 0.4f, Y = y, Z = z + dz * radius * 0.4f,
                        Vx = dx * spd, Vy = Math.Abs(dy) * spd + 2.4f, Vz = dz * spd,
                        Gravity = 11.5f, Drag = 1.2f,
                        Size = 0.36f, EndSize = 0.12f,
                        Life = 0.45f + NextFloat() * 0.22f,
                        RotDeg = NextFloat() * 360f, RotSpeed = 320f,
                        R = green ? 0.50f : 0.80f, G = green ? 0.96f : 0.24f, B = green ? 0.26f : 0.66f, A = 0.94f,
                        EndR = 0.38f, EndG = 0.14f, EndB = 0.30f,
                        Bounce = true,
                    });
                }
            }
            else
            {
                // 테란 완공: 스팀 배출 + 완공 불꽃
                for (int i = 0; i < 8; i++)
                {
                    RandomDir3D(out float dx, out float dy, out float dz);
                    Emit(new Particle
                    {
                        Shape = i < 4 ? PolyShape.Spark : PolyShape.Cube,
                        X = x + dx * radius * 0.6f, Y = y, Z = z + dz * radius * 0.6f,
                        Vx = dx * 2.6f, Vy = 2.2f + NextFloat() * 2.0f, Vz = dz * 2.6f,
                        Gravity = i < 4 ? 10.0f : -0.8f, Drag = 1.6f,
                        Size = i < 4 ? 0.26f : 0.42f, EndSize = i < 4 ? 0.06f : 0.72f,
                        Life = 0.38f + NextFloat() * 0.18f,
                        RotDeg = NextFloat() * 360f, RotSpeed = 240f,
                        R = i < 4 ? 1.0f : 0.82f, G = i < 4 ? 0.80f : 0.85f, B = i < 4 ? 0.24f : 0.88f, A = i < 4 ? 0.95f : 0.58f,
                        EndR = 0.92f, EndG = 0.94f, EndB = 0.96f,
                    });
                }
            }
        }

        private void SpawnFromUnitDeaths(PlaytestRtsSystem rts, TerrainMap terrain, float camX, float camZ, float maxDist2, bool fogActive, int viewerId)
        {
            _aliveScratch.Clear();
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                _aliveScratch.Add(u.Id);
                var race = rts.GetPlayerRace(u.OwnerId);
                if (_lastTick >= 0 && _prevUnits.TryGetValue(u.Id, out var prev) && prev.WasUnderConstruction && !u.IsUnderConstruction && PlaytestRtsSystem.IsBuilding(u.Kind))
                {
                    if (!fogActive || rts.FogOfWar.IsVisibleAtMm(viewerId, u.Xmm, u.Ymm))
                    {
                        float bx = u.Xmm / 1000f, bz = u.Ymm / 1000f;
                        float cdx = bx - camX, cdz = bz - camZ;
                        if (cdx * cdx + cdz * cdz <= maxDist2)
                        {
                            float gy = terrain != null ? terrain.GetVisualHeightM(bx, bz) : 0f;
                            SpawnConstructionCompleteBurst(race, bx, gy + 1.1f, bz, u.RadiusMm / 1000f);
                        }
                    }
                }
                _prevUnits[u.Id] = new TrackedUnit
                {
                    Kind = u.Kind,
                    Race = race,
                    IsFlying = u.IsFlying,
                    HadShield = u.MaxShield > 0,
                    WasUnderConstruction = u.IsUnderConstruction,
                    Xmm = u.Xmm,
                    Ymm = u.Ymm,
                };
            }

            if (_lastTick < 0) return;

            _deadScratch.Clear();
            foreach (var kv in _prevUnits)
            {
                if (_aliveScratch.Contains(kv.Key)) continue;
                _deadScratch.Add(kv.Key);
                var info = kv.Value;
                if (StarCraftSpecs.IsSubEntity(info.Kind)) continue;
                if (fogActive && !rts.FogOfWar.IsVisibleAtMm(viewerId, info.Xmm, info.Ymm)) continue;

                float x = info.Xmm / 1000f, z = info.Ymm / 1000f;
                float cdx = x - camX, cdz = z - camZ;
                if (cdx * cdx + cdz * cdz > maxDist2) continue;

                float gy = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                float y = gy + (info.IsFlying ? 4.45f : 1.05f);

                if (PlaytestRtsSystem.IsBuilding(info.Kind))
                {
                    if (info.Race == RaceKind.Zerg)
                    {
                        // 저그 건물: 기계 폭발 대신 유기체 대량 파열 (녹·보라 체액 + 링)
                        SpawnZergOrganicBurst(x, y + 0.4f, z, big: true);
                        AddScorch(x, gy, z, info.Xmm, info.Ymm, info.Kind == UnitKind.Base ? 4.8f : 3.2f, 26f, 0.72f);
                    }
                    else if (info.Race == RaceKind.Protoss)
                    {
                        // 프로토스 건물: 시안-황금 워프 붕괴 + 충격파 링
                        SpawnProtossMechDeath(x, y + 0.5f, z, 4.4f, big: true);
                        AddScorch(x, gy, z, info.Xmm, info.Ymm, info.Kind == UnitKind.Base ? 5.0f : 3.4f, 28f, 0.80f);
                    }
                    else
                    {
                        SpawnExplosion(x, y + 0.5f, z, 4.5f, big: true);
                        AddScorch(x, gy, z, info.Xmm, info.Ymm, info.Kind == UnitKind.Base ? 5.2f : 3.6f, 30f, 0.88f);
                    }
                    EmitShockwave(x, y + 0.5f, z, info.Kind == UnitKind.Base ? 0.46f : 0.30f, info.Kind == UnitKind.Base ? 0.036f : 0.025f, info.Kind == UnitKind.Base ? 0.66f : 0.48f);
                    if (IsPointInCameraView(x, y, z, marginNdc: 0.94f, out float centerWeight))
                        TriggerJuice((info.Kind == UnitKind.Base ? 0.55f : 0.30f) * centerWeight,
                                     (info.Kind == UnitKind.Base ? 0.12f : 0f) * centerWeight,
                                     bypassCooldown: info.Kind == UnitKind.Base);
                }
                else if (info.Race == RaceKind.Zerg)
                {
                    // 저그 생체: 기계 파편 없이 유기체 체액 파열 (울트라리스크/오버로드/가디언은 대형!)
                    bool bigZerg = info.Kind == UnitKind.Ultralisk || info.Kind == UnitKind.Guardian ||
                                   info.Kind == UnitKind.Devourer || info.Kind == UnitKind.Overlord;
                    SpawnZergOrganicBurst(x, y, z, big: bigZerg);
                }
                else if (UnitDeathAnimator.IsMechanicalUnit(info.Kind, info.Race))
                {
                    // 기계 유닛: 3D 부품 분해에 맞춰 테란은 화염+검은연기, 프로토스는 시안-황금 플라즈마 폭발!
                    bool bigMech = info.Kind == UnitKind.Battlecruiser || info.Kind == UnitKind.Carrier || info.Kind == UnitKind.SiegeTank;
                    if (info.Race == RaceKind.Protoss)
                    {
                        SpawnProtossMechDeath(x, y, z, bigMech ? 3.4f : 2.2f, big: bigMech);
                    }
                    else
                    {
                        SpawnExplosion(x, y, z, bigMech ? 3.5f : 2.3f, big: bigMech);
                        if (!info.IsFlying)
                            AddScorch(x, gy, z, info.Xmm, info.Ymm, bigMech ? 2.4f : 1.5f, 18f, 0.62f);
                    }
                    if (bigMech)
                        EmitShockwave(x, y, z, 0.28f, 0.024f, 0.44f);
                }
                else if (info.Race == RaceKind.Protoss)
                {
                    // 프로토스 생체(질럿/하템/다템/아콘): 피 대신 시안/보라 워프아웃 빛기둥!
                    bool dark = info.Kind == UnitKind.DarkTemplar || info.Kind == UnitKind.DarkArchon;
                    bool archon = info.Kind == UnitKind.Archon || info.Kind == UnitKind.DarkArchon;
                    SpawnProtossWarpOut(x, y, z, dark, archon);
                }
                else
                {
                    // 테란 생체(마린/파이어뱃/메딕/고스트): 절제된 생체 피격 + 파이어뱃은 연료통 화염 점화!
                    SpawnSurfaceHitParticles(x, y, z, hitSurface: 0, dmgType: DamageType.Normal);
                    if (info.Kind == UnitKind.Firebat)
                        SpawnMiniExplosion(x, y + 0.25f, z);
                }
            }
            for (int i = 0; i < _deadScratch.Count; i++)
                _prevUnits.Remove(_deadScratch[i]);
        }

        private void SpawnProtossWarpOut(float x, float y, float z, bool dark, bool archon)
        {
            float cr = dark ? 0.92f : 0.35f, cg = dark ? 0.32f : 0.94f, cb = 1.0f;
            Emit(new Particle
            {
                Shape = PolyShape.HexRing,
                X = x, Y = y + 0.12f, Z = z,
                Size = 0.45f, EndSize = archon ? 3.2f : 1.85f,
                Life = archon ? 0.48f : 0.38f,
                RotDeg = NextFloat() * 60f, RotSpeed = 140f,
                R = cr, G = cg, B = cb, A = 0.96f,
                EndR = 0.14f, EndG = 0.45f, EndB = 1.0f,
            });
            int cnt = archon ? 10 : 6;
            for (int k = 0; k < cnt; k++)
            {
                float ang = (k / (float)cnt) * 6.283f;
                float rad = archon ? 0.7f : 0.38f;
                Emit(new Particle
                {
                    Shape = PolyShape.Spark,
                    X = x + (float)Math.Cos(ang) * rad, Y = y, Z = z + (float)Math.Sin(ang) * rad,
                    Vx = (float)Math.Cos(ang) * (archon ? 3.8f : 0.8f),
                    Vy = 3.8f + NextFloat() * 3.5f,
                    Vz = (float)Math.Sin(ang) * (archon ? 3.8f : 0.8f),
                    Drag = 1.8f,
                    Size = archon ? 0.56f : 0.40f, EndSize = 0.08f,
                    Life = 0.42f + NextFloat() * 0.22f,
                    R = cr, G = cg, B = cb, A = 0.98f,
                    EndR = 0.85f, EndG = 0.98f, EndB = 1.0f,
                });
            }
        }

        private void SpawnProtossMechDeath(float x, float y, float z, float rad, bool big)
        {
            Emit(new Particle
            {
                Shape = PolyShape.HexRing,
                X = x, Y = y + 0.12f, Z = z,
                Size = 0.5f, EndSize = rad * 1.15f,
                Life = big ? 0.46f : 0.34f,
                RotDeg = NextFloat() * 60f, RotSpeed = 120f,
                R = 0.32f, G = 0.94f, B = 1.0f, A = 0.96f,
                EndR = 1.0f, EndG = 0.82f, EndB = 0.26f,
            });
            int cnt = big ? 10 : 6;
            for (int k = 0; k < cnt; k++)
            {
                RandomDir3D(out float dx, out float dy, out float dz);
                float spd = (big ? 5.0f : 3.6f) + NextFloat() * 3.5f;
                bool gold = (k & 1) == 0;
                Emit(new Particle
                {
                    Shape = gold ? PolyShape.Diamond : PolyShape.Spark,
                    X = x, Y = y + 0.25f, Z = z,
                    Vx = dx * spd, Vy = Math.Abs(dy) * spd + 2.4f, Vz = dz * spd,
                    Gravity = 11.0f, Drag = 1.4f, Bounce = gold,
                    Size = gold ? 0.46f : 0.55f, EndSize = 0.10f,
                    Life = 0.36f + NextFloat() * 0.22f,
                    RotDeg = NextFloat() * 360f, RotSpeed = 420f,
                    R = gold ? 1.0f : 0.38f, G = gold ? 0.88f : 0.95f, B = gold ? 0.32f : 1.0f, A = 0.96f,
                    EndR = 0.18f, EndG = 0.52f, EndB = 1.0f,
                });
            }
        }

        private void SpawnZergOrganicBurst(float x, float y, float z, bool big)
        {
            Emit(new Particle
            {
                Shape = PolyShape.ShockRing,
                X = x, Y = y + 0.10f, Z = z,
                Size = 0.35f, EndSize = big ? 3.2f : 1.65f,
                Life = big ? 0.40f : 0.28f,
                R = 0.48f, G = 0.98f, B = 0.20f, A = 0.82f,
                EndR = 0.52f, EndG = 0.16f, EndB = 0.68f,
            });
            int cnt = big ? 12 : 6;
            for (int k = 0; k < cnt; k++)
            {
                RandomDir3D(out float dx, out float dy, out float dz);
                float spd = (big ? 4.2f : 2.8f) + NextFloat() * 3.2f;
                bool green = (k & 1) == 0;
                Emit(new Particle
                {
                    Shape = PolyShape.Tetra,
                    X = x, Y = y, Z = z,
                    Vx = dx * spd, Vy = Math.Abs(dy) * spd + (big ? 3.4f : 2.2f), Vz = dz * spd,
                    Gravity = 13.0f, Drag = 1.1f,
                    Size = (big ? 0.38f : 0.26f) + NextFloat() * 0.14f, EndSize = 0.08f,
                    Life = 0.34f + NextFloat() * 0.24f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 520f,
                    R = green ? 0.46f : 0.80f, G = green ? 0.98f : 0.24f, B = green ? 0.18f : 0.90f, A = 0.95f,
                    EndR = green ? 0.16f : 0.34f, EndG = green ? 0.48f : 0.08f, EndB = green ? 0.06f : 0.42f,
                });
            }
        }

        private void StepParticles(float dt, TerrainMap terrain)
        {
            if (dt <= 0f) return;
            for (int i = 0; i < MaxParticles; i++)
            {
                if (!_pool[i].Active) continue;
                ref var p = ref _pool[i];
                p.Age += dt;
                if (p.Age >= p.Life) { p.Active = false; continue; }

                if (p.Drag > 0f)
                {
                    float damp = Math.Max(0f, 1f - p.Drag * dt);
                    p.Vx *= damp;
                    p.Vz *= damp;
                }
                p.Vy -= p.Gravity * dt;
                p.X += p.Vx * dt;
                p.Y += p.Vy * dt;
                p.Z += p.Vz * dt;
                p.RotDeg += p.RotSpeed * dt;

                if (p.Bounce && terrain != null)
                {
                    float gy = terrain.GetVisualHeightM(p.X, p.Z) + 0.12f;
                    if (p.Y < gy)
                    {
                        p.Y = gy;
                        p.Vy = Math.Abs(p.Vy) * 0.42f;
                        p.Vx *= 0.65f;
                        p.Vz *= 0.65f;
                    }
                }
            }
        }

        private void RenderParticles()
        {
            GlNative.glDepthMask(false);
            for (int i = 0; i < MaxParticles; i++)
            {
                if (!_pool[i].Active) continue;
                ref readonly var p = ref _pool[i];
                float t = p.Age / Math.Max(0.001f, p.Life);
                float inv = 1f - t;
                float size = p.Size + (p.EndSize - p.Size) * t;
                float r = p.R + (p.EndR - p.R) * t;
                float g = p.G + (p.EndG - p.G) * t;
                float b = p.B + (p.EndB - p.B) * t;
                float a = p.A * inv;
                if (a <= 0.02f || size <= 0.02f) continue;

                switch (p.Shape)
                {
                    case PolyShape.Spark:
                        DrawSparkTriangle(p, size, r, g, b, a);
                        break;
                    case PolyShape.Tetra:
                        DrawTetrahedron(p, size, r, g, b, a);
                        break;
                    case PolyShape.Diamond:
                        DrawDiamondOcta(p, size, r, g, b, a);
                        break;
                    case PolyShape.Cube:
                        DrawTumblingCube(p, size, r, g, b, a);
                        break;
                    case PolyShape.HexRing:
                        DrawPolygonRing(p.X, p.Y, p.Z, size, 6, p.RotDeg, 2.4f, r, g, b, a);
                        break;
                    case PolyShape.ShockRing:
                        DrawPolygonRing(p.X, p.Y, p.Z, size, 12, p.RotDeg, 2.8f, r, g, b, a);
                        break;
                    case PolyShape.Spike:
                        DrawSpikePyramid(p, size, r, g, b, a);
                        break;
                    case PolyShape.Cross:
                        DrawHealCross(p, size, r, g, b, a);
                        break;
                }
            }
            GlNative.glDepthMask(true);
        }

        private static void DrawSparkTriangle(in Particle p, float size, float r, float g, float b, float a)
        {
            float spd = (float)Math.Sqrt(p.Vx * p.Vx + p.Vy * p.Vy + p.Vz * p.Vz);
            float dx = spd > 0.05f ? p.Vx / spd : 0f;
            float dy = spd > 0.05f ? p.Vy / spd : 1f;
            float dz = spd > 0.05f ? p.Vz / spd : 0f;

            // 수직 사이드 벡터
            float sx = -dz, sz = dx;
            float sl = (float)Math.Sqrt(sx * sx + sz * sz);
            if (sl < 0.05f) { sx = 1f; sz = 0f; }
            else { sx /= sl; sz /= sl; }

            float tipX = p.X + dx * size * 1.45f;
            float tipY = p.Y + dy * size * 1.45f;
            float tipZ = p.Z + dz * size * 1.45f;
            float tailX = p.X - dx * size * 0.7f;
            float tailY = p.Y - dy * size * 0.7f;
            float tailZ = p.Z - dz * size * 0.7f;
            float w = size * 0.24f;

            GlNative.glBegin(GlNative.GL_TRIANGLES);
            GlNative.glColor4f(Math.Min(1f, r + 0.25f), Math.Min(1f, g + 0.25f), Math.Min(1f, b + 0.25f), a);
            GlNative.glVertex3f(tipX, tipY, tipZ);
            GlNative.glColor4f(r, g, b, a * 0.45f);
            GlNative.glVertex3f(tailX + sx * w, tailY, tailZ + sz * w);
            GlNative.glVertex3f(tailX - sx * w, tailY, tailZ - sz * w);
            GlNative.glEnd();
        }

        private static void DrawTetrahedron(in Particle p, float s, float r, float g, float b, float a)
        {
            GlNative.glPushMatrix();
            GlNative.glTranslatef(p.X, p.Y, p.Z);
            GlNative.glRotatef(p.RotDeg, 0.7f, 1f, 0.4f);
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glVertex3f(0f, s, 0f); GlNative.glVertex3f(-s, -s * 0.6f, s); GlNative.glVertex3f(s, -s * 0.6f, s);
            GlNative.glColor4f(r * 0.85f, g * 0.85f, b * 0.85f, a);
            GlNative.glVertex3f(0f, s, 0f); GlNative.glVertex3f(s, -s * 0.6f, s); GlNative.glVertex3f(0f, -s * 0.6f, -s);
            GlNative.glColor4f(r * 0.70f, g * 0.70f, b * 0.70f, a);
            GlNative.glVertex3f(0f, s, 0f); GlNative.glVertex3f(0f, -s * 0.6f, -s); GlNative.glVertex3f(-s, -s * 0.6f, s);
            GlNative.glEnd();
            GlNative.glPopMatrix();
        }

        private static void DrawDiamondOcta(in Particle p, float s, float r, float g, float b, float a)
        {
            GlNative.glPushMatrix();
            GlNative.glTranslatef(p.X, p.Y, p.Z);
            GlNative.glRotatef(p.RotDeg, 0.4f, 1f, 0.3f);
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            GlNative.glColor4f(Math.Min(1f, r + 0.15f), Math.Min(1f, g + 0.15f), Math.Min(1f, b + 0.15f), a);
            GlNative.glVertex3f(0f, s, 0f); GlNative.glVertex3f(s, 0f, 0f); GlNative.glVertex3f(0f, 0f, s);
            GlNative.glVertex3f(0f, s, 0f); GlNative.glVertex3f(0f, 0f, s); GlNative.glVertex3f(-s, 0f, 0f);
            GlNative.glVertex3f(0f, s, 0f); GlNative.glVertex3f(-s, 0f, 0f); GlNative.glVertex3f(0f, 0f, -s);
            GlNative.glVertex3f(0f, s, 0f); GlNative.glVertex3f(0f, 0f, -s); GlNative.glVertex3f(s, 0f, 0f);
            GlNative.glColor4f(r * 0.78f, g * 0.78f, b * 0.78f, a);
            GlNative.glVertex3f(0f, -s, 0f); GlNative.glVertex3f(0f, 0f, s); GlNative.glVertex3f(s, 0f, 0f);
            GlNative.glVertex3f(0f, -s, 0f); GlNative.glVertex3f(-s, 0f, 0f); GlNative.glVertex3f(0f, 0f, s);
            GlNative.glVertex3f(0f, -s, 0f); GlNative.glVertex3f(0f, 0f, -s); GlNative.glVertex3f(-s, 0f, 0f);
            GlNative.glVertex3f(0f, -s, 0f); GlNative.glVertex3f(s, 0f, 0f); GlNative.glVertex3f(0f, 0f, -s);
            GlNative.glEnd();
            GlNative.glPopMatrix();
        }

        private static void DrawTumblingCube(in Particle p, float s, float r, float g, float b, float a)
        {
            float h = s * 0.65f;
            GlNative.glPushMatrix();
            GlNative.glTranslatef(p.X, p.Y, p.Z);
            GlNative.glRotatef(p.RotDeg, 1f, 0.8f, 0.5f);
            GlNative.glBegin(GlNative.GL_QUADS);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glVertex3f(-h, h, -h); GlNative.glVertex3f(h, h, -h); GlNative.glVertex3f(h, h, h); GlNative.glVertex3f(-h, h, h);
            GlNative.glColor4f(r * 0.82f, g * 0.82f, b * 0.82f, a);
            GlNative.glVertex3f(-h, -h, h); GlNative.glVertex3f(h, -h, h); GlNative.glVertex3f(h, h, h); GlNative.glVertex3f(-h, h, h);
            GlNative.glVertex3f(h, -h, -h); GlNative.glVertex3f(-h, -h, -h); GlNative.glVertex3f(-h, h, -h); GlNative.glVertex3f(h, h, -h);
            GlNative.glColor4f(r * 0.68f, g * 0.68f, b * 0.68f, a);
            GlNative.glVertex3f(-h, -h, -h); GlNative.glVertex3f(-h, -h, h); GlNative.glVertex3f(-h, h, h); GlNative.glVertex3f(-h, h, -h);
            GlNative.glVertex3f(h, -h, h); GlNative.glVertex3f(h, -h, -h); GlNative.glVertex3f(h, h, -h); GlNative.glVertex3f(h, h, h);
            GlNative.glEnd();
            GlNative.glPopMatrix();
        }

        private static void DrawSpikePyramid(in Particle p, float s, float r, float g, float b, float a)
        {
            float bw = s * 0.45f;
            float h = s * 2.1f;
            GlNative.glPushMatrix();
            GlNative.glTranslatef(p.X, p.Y, p.Z);
            GlNative.glRotatef(p.RotDeg, 0f, 1f, 0f);
            GlNative.glBegin(GlNative.GL_TRIANGLES);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glVertex3f(0f, h, 0f); GlNative.glVertex3f(-bw, 0f, bw); GlNative.glVertex3f(bw, 0f, bw);
            GlNative.glColor4f(r * 0.8f, g * 0.8f, b * 0.8f, a);
            GlNative.glVertex3f(0f, h, 0f); GlNative.glVertex3f(bw, 0f, bw); GlNative.glVertex3f(bw, 0f, -bw);
            GlNative.glVertex3f(0f, h, 0f); GlNative.glVertex3f(bw, 0f, -bw); GlNative.glVertex3f(-bw, 0f, -bw);
            GlNative.glVertex3f(0f, h, 0f); GlNative.glVertex3f(-bw, 0f, -bw); GlNative.glVertex3f(-bw, 0f, bw);
            GlNative.glEnd();
            GlNative.glPopMatrix();
        }

        private static void DrawHealCross(in Particle p, float s, float r, float g, float b, float a)
        {
            float arm = s;
            float thick = s * 0.30f;
            GlNative.glPushMatrix();
            GlNative.glTranslatef(p.X, p.Y, p.Z);
            GlNative.glColor4f(r, g, b, a);
            GlNative.glBegin(GlNative.GL_QUADS);
            // 수직 바 (XY 평면 + ZY 교차로 어느 카메라 각도에서도 선명!)
            GlNative.glVertex3f(-thick, -arm, 0f); GlNative.glVertex3f(thick, -arm, 0f); GlNative.glVertex3f(thick, arm, 0f); GlNative.glVertex3f(-thick, arm, 0f);
            GlNative.glVertex3f(-arm, -thick, 0f); GlNative.glVertex3f(arm, -thick, 0f); GlNative.glVertex3f(arm, thick, 0f); GlNative.glVertex3f(-arm, thick, 0f);
            GlNative.glVertex3f(0f, -arm, -thick); GlNative.glVertex3f(0f, -arm, thick); GlNative.glVertex3f(0f, arm, thick); GlNative.glVertex3f(0f, arm, -thick);
            GlNative.glVertex3f(0f, -thick, -arm); GlNative.glVertex3f(0f, -thick, arm); GlNative.glVertex3f(0f, thick, arm); GlNative.glVertex3f(0f, thick, -arm);
            GlNative.glEnd();
            GlNative.glPopMatrix();
        }

        private static void DrawPolygonRing(float cx, float cy, float cz, float radius, int sides, float rotDeg, float lineW, float r, float g, float b, float a)
        {
            GlNative.glLineWidth(lineW);
            GlNative.glColor4f(r, g, b, a);
            float baseRad = rotDeg * (float)(Math.PI / 180.0);
            GlNative.glBegin(GlNative.GL_LINE_LOOP);
            for (int i = 0; i < sides; i++)
            {
                float ang = baseRad + i * (float)(Math.PI * 2.0 / sides);
                GlNative.glVertex3f(cx + (float)Math.Cos(ang) * radius, cy, cz + (float)Math.Sin(ang) * radius);
            }
            GlNative.glEnd();

            // 내부 반투명 폴리곤 플래시 (쉴드/충격파 느낌 강화)
            if (sides == 6)
            {
                GlNative.glColor4f(r, g, b, a * 0.24f);
                GlNative.glBegin(GlNative.GL_TRIANGLE_FAN);
                GlNative.glVertex3f(cx, cy, cz);
                for (int i = 0; i <= sides; i++)
                {
                    float ang = baseRad + (i % sides) * (float)(Math.PI * 2.0 / sides);
                    GlNative.glVertex3f(cx + (float)Math.Cos(ang) * radius, cy, cz + (float)Math.Sin(ang) * radius);
                }
                GlNative.glEnd();
            }
        }

        private bool IsPointInCameraView(float wx, float wy, float wz, float marginNdc, out float centerWeight)
        {
            centerWeight = 0f;
            if (!_hasViewProj || _viewProj.M == null) return false;
            _viewProj.Transform4(wx, wy, wz, 1f, out float cx, out float cy, out _, out float cw);
            if (cw <= 0.1f) return false;
            float nx = Math.Abs(cx / cw);
            float ny = Math.Abs(cy / cw);
            if (nx > marginNdc || ny > marginNdc) return false;
            // 화면 중앙에 가까울수록 강하게(1.0), 가장자리일수록 부드럽게(0.45) 감쇠!
            float edge = Math.Max(nx, ny) / Math.Max(0.01f, marginNdc);
            centerWeight = 1.0f - edge * 0.55f;
            return true;
        }

        private void TriggerJuice(float shake, float flash, bool bypassCooldown)
        {
            if (!bypassCooldown && _shakeCooldown > 0f) return;
            if (shake > _pendingShake) _pendingShake = shake;
            if (flash > _pendingFlash) _pendingFlash = flash;
            if (!bypassCooldown && shake > 0.05f) _shakeCooldown = 0.35f;
        }

        private void AddScorch(float x, float groundY, float z, int xMm, int yMm, float radius, float life, float intensity)
        {
            _scorches[_scorchCursor] = new ScorchMark
            {
                Active = true, X = x, Y = groundY + 0.035f, Z = z,
                Xmm = xMm, Ymm = yMm, Radius = radius, Age = 0f, Life = life,
                Intensity = intensity, Seed = NextFloat() * 6.283f,
            };
            _scorchCursor = (_scorchCursor + 1) % MaxScorches;
        }

        private void StepScorches(float dt)
        {
            for (int i = 0; i < MaxScorches; i++)
            {
                if (!_scorches[i].Active) continue;
                _scorches[i].Age += dt;
                if (_scorches[i].Age >= _scorches[i].Life) _scorches[i].Active = false;
            }
        }

        private void RenderScorches(PlaytestRtsSystem rts, bool fogActive, int viewerId)
        {
            GlNative.glDepthMask(false);
            GlNative.glEnable(GlNative.GL_POLYGON_OFFSET_FILL);
            GlNative.glPolygonOffset(-1.6f, -3.2f);
            for (int i = 0; i < MaxScorches; i++)
            {
                ref var s = ref _scorches[i];
                if (!s.Active) continue;
                if (fogActive && !rts.FogOfWar.IsExploredAtMm(viewerId, s.Xmm, s.Ymm)) continue;

                float fade = 1f - (s.Age / s.Life);
                float a = Math.Min(1f, fade * 2.2f) * 0.58f * s.Intensity;
                float ember = Math.Max(0f, 1f - s.Age * 0.55f) * 0.72f * s.Intensity;

                // 외곽 불규칙 탄화 분화구 폴리곤 (10각)
                GlNative.glBegin(GlNative.GL_TRIANGLE_FAN);
                GlNative.glColor4f(0.04f + ember * 0.65f, 0.03f + ember * 0.22f, 0.03f, a);
                GlNative.glVertex3f(s.X, s.Y, s.Z);
                GlNative.glColor4f(0.05f, 0.04f, 0.04f, 0f);
                for (int k = 0; k <= 10; k++)
                {
                    float ang = s.Seed + k * (float)(Math.PI * 2.0 / 10.0);
                    float jag = 0.80f + 0.24f * (float)Math.Sin(k * 2.7f + s.Seed);
                    float rr = s.Radius * jag;
                    GlNative.glVertex3f(s.X + (float)Math.Cos(ang) * rr, s.Y, s.Z + (float)Math.Sin(ang) * rr);
                }
                GlNative.glEnd();
            }
            GlNative.glDisable(GlNative.GL_POLYGON_OFFSET_FILL);
            GlNative.glDepthMask(true);
        }

        /// <summary>핵 미사일(Nuclear Strike) 전용 다단 3D 폴리곤 버섯구름 + 이중 지상 충격파 + 파편 폭풍!</summary>
        private void SpawnNuclearExplosion(float x, float groundY, float z, float rad)
        {
            // 1) 이중 고속 지상 충격파 링 (백금 내핵 파동 + 화염 외곽 파동)
            Emit(new Particle
            {
                Shape = PolyShape.ShockRing,
                X = x, Y = groundY + 0.35f, Z = z,
                Size = 1.4f, EndSize = rad * 1.35f,
                Life = 0.75f, RotDeg = 0f, RotSpeed = 28f,
                R = 1.0f, G = 0.98f, B = 0.88f, A = 0.98f,
                EndR = 1.0f, EndG = 0.45f, EndB = 0.12f,
            });
            Emit(new Particle
            {
                Shape = PolyShape.ShockRing,
                X = x, Y = groundY + 0.65f, Z = z,
                Size = 2.0f, EndSize = rad * 1.10f,
                Life = 1.15f, RotDeg = 18f, RotSpeed = -18f,
                R = 1.0f, G = 0.58f, B = 0.16f, A = 0.92f,
                EndR = 0.42f, EndG = 0.16f, EndB = 0.10f,
            });

            // 2) 상승하는 화염 버섯 기둥(Stem) — 16개 회전 화구
            for (int k = 0; k < 16; k++)
            {
                float ang = k * 0.78f;
                float rOff = 0.4f + NextFloat() * 1.3f;
                float lift = 4.2f + (k / 16f) * 9.5f;
                Emit(new Particle
                {
                    Shape = (k & 1) == 0 ? PolyShape.Diamond : PolyShape.Cube,
                    X = x + (float)Math.Cos(ang) * rOff, Y = groundY + 0.6f + NextFloat() * 1.6f, Z = z + (float)Math.Sin(ang) * rOff,
                    Vx = (float)Math.Cos(ang) * 0.8f, Vy = lift, Vz = (float)Math.Sin(ang) * 0.8f,
                    Gravity = 0.6f, Drag = 0.65f,
                    Size = 1.35f + NextFloat() * 0.85f, EndSize = 2.65f,
                    Life = 1.45f + NextFloat() * 0.65f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 180f,
                    R = 1.0f, G = 0.84f, B = 0.32f, A = 0.95f,
                    EndR = 0.28f, EndG = 0.14f, EndB = 0.12f,
                });
            }

            // 3) 거대 버섯 갓(Mushroom Cap) — 상공 10~15m에서 방사형으로 팽창하는 화염/연기 돔!
            for (int k = 0; k < 28; k++)
            {
                float ang = k * (float)(Math.PI * 2.0 / 28.0) + NextFloat() * 0.25f;
                float outSpd = 3.2f + NextFloat() * 4.8f;
                float upSpd = 9.5f + NextFloat() * 5.0f;
                bool hotCore = k < 12;
                Emit(new Particle
                {
                    Shape = hotCore ? PolyShape.Diamond : PolyShape.Cube,
                    X = x + (float)Math.Cos(ang) * 1.2f, Y = groundY + 2.2f + NextFloat() * 2.0f, Z = z + (float)Math.Sin(ang) * 1.2f,
                    Vx = (float)Math.Cos(ang) * outSpd, Vy = upSpd, Vz = (float)Math.Sin(ang) * outSpd,
                    Gravity = 4.2f, Drag = 0.85f,
                    Size = 1.65f + NextFloat() * 1.25f, EndSize = 3.60f,
                    Life = 1.85f + NextFloat() * 0.85f,
                    RotDeg = NextFloat() * 360f, RotSpeed = (NextFloat() - 0.5f) * 140f,
                    R = 1.0f, G = hotCore ? 0.95f : 0.56f, B = hotCore ? 0.60f : 0.16f, A = 0.96f,
                    EndR = 0.22f, EndG = 0.14f, EndB = 0.14f,
                });
            }

            // 4) 지면에 튀는 불타는 파편 폭풍
            for (int k = 0; k < 20; k++)
            {
                float ang = NextFloat() * (float)(Math.PI * 2.0);
                float spd = 6.5f + NextFloat() * 9.5f;
                Emit(new Particle
                {
                    Shape = PolyShape.Spark,
                    X = x, Y = groundY + 1.2f, Z = z,
                    Vx = (float)Math.Cos(ang) * spd, Vy = 6.0f + NextFloat() * 8.0f, Vz = (float)Math.Sin(ang) * spd,
                    Gravity = 16.5f, Drag = 0.55f,
                    Size = 0.72f + NextFloat() * 0.45f, EndSize = 0.12f,
                    Life = 0.85f + NextFloat() * 0.55f,
                    RotDeg = NextFloat() * 360f, RotSpeed = 380f,
                    R = 1.0f, G = 0.88f, B = 0.38f, A = 0.98f,
                    EndR = 0.95f, EndG = 0.24f, EndB = 0.08f, Bounce = true,
                });
            }
        }

        private void Emit(in Particle p)
        {
            var copy = p;
            copy.Active = true;
            _pool[_cursor] = copy;
            _cursor = (_cursor + 1) % MaxParticles;
        }

        private float NextFloat()
        {
            uint x = _rng;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _rng = x;
            return (x & 0xFFFF) * (1f / 65535f);
        }

        private void RandomDir3D(out float dx, out float dy, out float dz)
        {
            float ang = NextFloat() * (float)(Math.PI * 2.0);
            dy = NextFloat() * 2f - 1f;
            float rad = (float)Math.Sqrt(Math.Max(0f, 1f - dy * dy));
            dx = (float)Math.Cos(ang) * rad;
            dz = (float)Math.Sin(ang) * rad;
        }
    }
}
