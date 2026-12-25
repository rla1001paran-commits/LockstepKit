using System;
using System.Collections.Generic;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>
    /// 제로 에셋 3D 사망 연출 시스템 (클라이언트 시각 전용 · Zero-GC 링 풀 · 결정론 무관):
    /// - 생체 유닛: 분해 없이 통째로 유닛별 특징 사망 모션 (테란: 쓰러짐+파이어뱃 연료화염 / 프로토스: 시안 워프아웃 / 저그: 유기체 융해·추락)
    /// - 기계 유닛·건물: 실제 팀 컬러·강철·황금 3D 부품(포탑·포신·날개·다리·차체)이 물리 분해되어 3D 회전·지면 바운스!
    /// </summary>
    internal sealed class UnitDeathAnimator
    {
        public enum BioDeathStyle : byte
        {
            TerranFall = 0,     // 마린/메딕/고스트: 뒤로 통째로 쓰러짐
            FirebatFlare = 1,   // 파이어뱃: 연료통 화염 점화 후 쓰러짐
            ProtossWarp = 2,    // 질럿/하템/다템: 직립 상태에서 시안 워프아웃 증발
            ArchonImplode = 3,  // 아콘/다크아콘: 에너지 수축 후 빛으로 흩어짐
            ZergMelt = 4,       // 저그 지상: 유기체로 납작하게 융해
            ZergAirFall = 5,    // 저그 공중: 나선 회전하며 추락
        }

        public struct BioCorpse
        {
            public bool Active;
            public UnitKind Kind;
            public int OwnerId;
            public int RadiusMm;
            public bool IsFlying;
            public bool IsSieged;
            public bool IsBurrowed;
            public float X, Y, Z;
            public float GroundY;
            public float FacingDeg;
            public float FallDir; // +1 or -1
            public BioDeathStyle Style;
            public float Age;
            public float Life;
        }

        private struct MechPart
        {
            public bool Active;
            public float X, Y, Z;
            public float Vx, Vy, Vz;
            public float Sx, Sy, Sz;
            public float Rx, Ry, Rz;
            public float Vrx, Vry, Vrz;
            public float R, G, B;
            public float Age;
            public float Life;
            public bool IsOcta;
        }

        private struct PrevSnap
        {
            public UnitKind Kind;
            public int OwnerId;
            public RaceKind Race;
            public int Xmm, Ymm;
            public int RadiusMm;
            public float FacingDeg;
            public bool IsFlying;
            public bool IsSieged;
            public bool IsBurrowed;
        }

        private const int MaxBioCorpses = 48;
        private const int MaxMechParts = 192;
        private readonly BioCorpse[] _corpses = new BioCorpse[MaxBioCorpses];
        private readonly MechPart[] _parts = new MechPart[MaxMechParts];
        private int _corpseCursor;
        private int _partCursor;
        private uint _rng = 0x7E31A9C5u;
        private int _lastTick = -1;

        private readonly Dictionary<int, PrevSnap> _prev = new Dictionary<int, PrevSnap>(256);
        private readonly HashSet<int> _alive = new HashSet<int>();
        private readonly List<int> _dead = new List<int>(16);

        public BioCorpse[] Corpses => _corpses;

        public void Clear()
        {
            for (int i = 0; i < MaxBioCorpses; i++) _corpses[i].Active = false;
            for (int i = 0; i < MaxMechParts; i++) _parts[i].Active = false;
            _corpseCursor = 0;
            _partCursor = 0;
            _lastTick = -1;
            _prev.Clear();
        }

        public static bool IsMechanicalUnit(UnitKind kind, RaceKind race)
        {
            if (PlaytestRtsSystem.IsBuilding(kind)) return race != RaceKind.Zerg;
            if (kind == UnitKind.Worker) return race != RaceKind.Zerg; // SCV, 프로브 = 기계 / 드론 = 생체
            switch (kind)
            {
                case UnitKind.Vulture:
                case UnitKind.SiegeTank:
                case UnitKind.Goliath:
                case UnitKind.Wraith:
                case UnitKind.Valkyrie:
                case UnitKind.ScienceVessel:
                case UnitKind.Battlecruiser:
                case UnitKind.Dragoon:
                case UnitKind.Reaver:
                case UnitKind.Observer:
                case UnitKind.Corsair:
                case UnitKind.Scout:
                case UnitKind.Carrier:
                case UnitKind.Arbiter:
                    return true;
                default:
                    return false;
            }
        }

        public void Update(PlaytestRtsSystem rts, float dt, int currentTick, float camX, float camZ, float camDist, bool fogActive, int viewerId)
        {
            if (rts == null) return;
            if (currentTick < _lastTick) Clear();

            var terrain = rts.Terrain;
            float maxVis = Math.Max(78f, camDist * 1.25f);
            float maxVis2 = maxVis * maxVis;

            if (currentTick > _lastTick)
            {
                DetectDeaths(rts, terrain, camX, camZ, maxVis2, fogActive, viewerId);
                _lastTick = currentTick;
            }

            if (dt <= 0f) return;

            for (int i = 0; i < MaxBioCorpses; i++)
            {
                if (!_corpses[i].Active) continue;
                _corpses[i].Age += dt;
                if (_corpses[i].Age >= _corpses[i].Life) _corpses[i].Active = false;
            }

            for (int i = 0; i < MaxMechParts; i++)
            {
                if (!_parts[i].Active) continue;
                ref var p = ref _parts[i];
                p.Age += dt;
                if (p.Age >= p.Life) { p.Active = false; continue; }

                p.Vy -= 15.5f * dt;
                p.X += p.Vx * dt;
                p.Y += p.Vy * dt;
                p.Z += p.Vz * dt;
                p.Rx += p.Vrx * dt;
                p.Ry += p.Vry * dt;
                p.Rz += p.Vrz * dt;

                if (terrain != null)
                {
                    float gy = terrain.GetVisualHeightM(p.X, p.Z) + p.Sy * 0.45f;
                    if (p.Y < gy)
                    {
                        p.Y = gy;
                        if (Math.Abs(p.Vy) > 0.8f)
                        {
                            p.Vy = Math.Abs(p.Vy) * 0.36f;
                            p.Vx *= 0.62f;
                            p.Vz *= 0.62f;
                            p.Vrx *= 0.55f;
                            p.Vry *= 0.55f;
                            p.Vrz *= 0.55f;
                        }
                        else
                        {
                            p.Vy = 0f;
                            p.Vx *= Math.Max(0f, 1f - 5f * dt);
                            p.Vz *= Math.Max(0f, 1f - 5f * dt);
                            p.Vrx *= Math.Max(0f, 1f - 6f * dt);
                            p.Vry *= Math.Max(0f, 1f - 6f * dt);
                            p.Vrz *= Math.Max(0f, 1f - 6f * dt);
                        }
                    }
                }
            }
        }

        /// <summary>기계 분해 3D 파츠 렌더링 (월드 베벨 셰이더 활성 상태에서 호출되어 토이 블록 광택 공유!).</summary>
        public void RenderMechParts(Action<float, float, float, float, float, float, float, float, float> drawBox, Action<float, float, float, float> drawOcta, Action<float> setAlpha)
        {
            for (int i = 0; i < MaxMechParts; i++)
            {
                if (!_parts[i].Active) continue;
                ref readonly var p = ref _parts[i];
                float t = p.Age / Math.Max(0.01f, p.Life);
                float alpha = t > 0.68f ? (1f - (t - 0.68f) / 0.32f) : 1f;
                if (alpha <= 0.03f) continue;

                // 그을림: 시간이 지날수록 살짝 검게 탐
                float charDark = 1f - t * 0.38f;
                setAlpha(alpha);
                GlNative.glPushMatrix();
                GlNative.glTranslatef(p.X, p.Y, p.Z);
                GlNative.glRotatef(p.Ry, 0f, 1f, 0f);
                GlNative.glRotatef(p.Rx, 1f, 0f, 0f);
                GlNative.glRotatef(p.Rz, 0f, 0f, 1f);
                if (p.IsOcta)
                    drawOcta(p.Sx * (1f - t * 0.25f), p.R * charDark, p.G * charDark, p.B * charDark);
                else
                    drawBox(0f, 0f, 0f, p.Sx, p.Sy, p.Sz, p.R * charDark, p.G * charDark, p.B * charDark);
                GlNative.glPopMatrix();
            }
            setAlpha(1f);
        }

        private void DetectDeaths(PlaytestRtsSystem rts, TerrainMap terrain, float camX, float camZ, float maxVis2, bool fogActive, int viewerId)
        {
            _alive.Clear();
            for (int i = 0; i < rts.Units.Count; i++)
            {
                var u = rts.Units[i];
                if (u.Hp <= 0) continue;
                _alive.Add(u.Id);
                _prev[u.Id] = new PrevSnap
                {
                    Kind = u.Kind,
                    OwnerId = u.OwnerId,
                    Race = rts.GetPlayerRace(u.OwnerId),
                    Xmm = u.Xmm,
                    Ymm = u.Ymm,
                    RadiusMm = u.RadiusMm,
                    FacingDeg = u.FacingDeg,
                    IsFlying = u.IsFlying,
                    IsSieged = u.IsSieged,
                    IsBurrowed = u.IsBurrowed,
                };
            }

            if (_lastTick < 0) return;

            _dead.Clear();
            foreach (var kv in _prev)
            {
                if (_alive.Contains(kv.Key)) continue;
                _dead.Add(kv.Key);
                var s = kv.Value;
                if (StarCraftSpecs.IsSubEntity(s.Kind)) continue;
                if (fogActive && !rts.FogOfWar.IsVisibleAtMm(viewerId, s.Xmm, s.Ymm)) continue;

                float x = s.Xmm / 1000f, z = s.Ymm / 1000f;
                float cdx = x - camX, cdz = z - camZ;
                if (cdx * cdx + cdz * cdz > maxVis2) continue;

                float gy = terrain != null ? terrain.GetVisualHeightM(x, z) : 0f;
                float y = gy + (s.IsFlying ? 4.4f : 0f);
                float r = s.RadiusMm / 1000f;

                if (IsMechanicalUnit(s.Kind, s.Race))
                    SpawnMechDisassembly(s, x, y, z, r);
                else
                    SpawnBioCorpse(s, x, y, z, gy);
            }

            for (int i = 0; i < _dead.Count; i++)
                _prev.Remove(_dead[i]);
        }

        private void SpawnBioCorpse(in PrevSnap s, float x, float y, float z, float gy)
        {
            if (PlaytestRtsSystem.IsBuilding(s.Kind)) return; // 저그 건물은 파티클 유기체 파열로 처리

            BioDeathStyle style;
            float life;
            if (s.Race == RaceKind.Zerg)
            {
                style = s.IsFlying ? BioDeathStyle.ZergAirFall : BioDeathStyle.ZergMelt;
                life = s.IsFlying ? 0.85f : 1.05f;
            }
            else if (s.Race == RaceKind.Protoss)
            {
                bool archon = s.Kind == UnitKind.Archon || s.Kind == UnitKind.DarkArchon;
                style = archon ? BioDeathStyle.ArchonImplode : BioDeathStyle.ProtossWarp;
                life = archon ? 0.65f : 0.78f;
            }
            else
            {
                style = s.Kind == UnitKind.Firebat ? BioDeathStyle.FirebatFlare : BioDeathStyle.TerranFall;
                life = 1.25f;
            }

            ref var c = ref _corpses[_corpseCursor];
            _corpseCursor = (_corpseCursor + 1) % MaxBioCorpses;
            c = new BioCorpse
            {
                Active = true,
                Kind = s.Kind,
                OwnerId = s.OwnerId,
                RadiusMm = s.RadiusMm,
                IsFlying = s.IsFlying,
                IsSieged = s.IsSieged,
                IsBurrowed = s.IsBurrowed,
                X = x, Y = y, Z = z,
                GroundY = gy,
                FacingDeg = s.FacingDeg,
                FallDir = NextFloat() < 0.5f ? 1f : -1f,
                Style = style,
                Age = 0f,
                Life = life,
            };
        }

        /// <summary>유닛 종류별 실제 구조 부품(포탑·포신·날개·다리·장갑판)으로 물리 분해!</summary>
        private void SpawnMechDisassembly(in PrevSnap s, float x, float y, float z, float r)
        {
            OpenGlViewport.GetPlayerRgb(s.OwnerId, out float cr, out float cg, out float cb);
            bool proto = s.Race == RaceKind.Protoss;
            float hr = proto ? 0.88f : 0.34f;
            float hg = proto ? 0.74f : 0.38f;
            float hb = proto ? 0.26f : 0.44f;
            double rad = s.FacingDeg * (Math.PI / 180.0);
            float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);

            if (PlaytestRtsSystem.IsBuilding(s.Kind))
            {
                // 건물: 지붕 + 4면 벽체 슬랩 + 코어가 사방으로 붕괴 분해!
                int slabs = s.Kind == UnitKind.Base ? 8 : 6;
                for (int k = 0; k < slabs; k++)
                {
                    float ang = (k / (float)slabs) * 6.283f + NextFloat() * 0.4f;
                    float spd = 3.2f + NextFloat() * 3.8f;
                    bool teamCol = (k & 1) == 0;
                    EmitPart(x + (float)Math.Cos(ang) * r * 0.4f, y + 0.8f + NextFloat() * 1.4f, z + (float)Math.Sin(ang) * r * 0.4f,
                        (float)Math.Cos(ang) * spd, 4.8f + NextFloat() * 4.2f, (float)Math.Sin(ang) * spd,
                        r * (0.45f + NextFloat() * 0.35f), 0.35f + NextFloat() * 0.35f, r * (0.45f + NextFloat() * 0.35f),
                        teamCol ? cr : hr, teamCol ? cg : hg, teamCol ? cb : hb, 1.5f + NextFloat() * 0.5f, isOcta: false);
                }
                return;
            }

            switch (s.Kind)
            {
                case UnitKind.SiegeTank:
                    // 시즈 탱크: 포탑 위로 솟구침 + 장포신 회전 비산 + 좌우 궤도 & 차체 4분해!
                    EmitPart(x, y + 1.25f, z, (NextFloat() - 0.5f) * 2.4f, 7.6f + NextFloat() * 2.2f, (NextFloat() - 0.5f) * 2.4f,
                        r * 1.05f, 0.55f, r * 1.05f, cr, cg, cb, 1.75f, false); // 포탑
                    EmitPart(x + sin * r * 0.8f, y + 1.45f, z + cos * r * 0.8f, sin * 5.2f, 6.2f, cos * 5.2f,
                        0.26f, 0.26f, r * 1.75f, 0.82f, 0.85f, 0.90f, 1.60f, false); // 장포신
                    EmitPart(x - cos * r * 0.7f, y + 0.45f, z + sin * r * 0.7f, -cos * 4.2f, 3.8f, sin * 4.2f,
                        0.45f, 0.48f, r * 1.55f, 0.28f, 0.30f, 0.34f, 1.55f, false); // 좌 궤도
                    EmitPart(x + cos * r * 0.7f, y + 0.45f, z - sin * r * 0.7f, cos * 4.2f, 3.8f, -sin * 4.2f,
                        0.45f, 0.48f, r * 1.55f, 0.28f, 0.30f, 0.34f, 1.55f, false); // 우 궤도
                    EmitPart(x, y + 0.55f, z, (NextFloat() - 0.5f) * 3.0f, 4.2f, (NextFloat() - 0.5f) * 3.0f,
                        r * 1.25f, 0.50f, r * 1.35f, hr, hg, hb, 1.65f, false); // 하부 차체
                    break;

                case UnitKind.Goliath:
                    // 골리앗: 상체 콕핏 + 좌우 미사일 포드 + 좌우 이족 다리 분해!
                    EmitPart(x, y + 1.45f, z, (NextFloat() - 0.5f) * 2.8f, 6.8f, (NextFloat() - 0.5f) * 2.8f,
                        r * 1.15f, 0.85f, r * 0.95f, cr, cg, cb, 1.55f, false);
                    for (int side = -1; side <= 1; side += 2)
                    {
                        EmitPart(x + cos * side * r * 0.6f, y + 1.85f, z - sin * side * r * 0.6f, cos * side * 4.6f, 5.4f, -sin * side * 4.6f,
                            0.42f, 0.45f, 0.68f, 0.96f, 0.52f, 0.18f, 1.40f, false); // 어깨 미사일 포드
                        EmitPart(x + cos * side * r * 0.45f, y + 0.55f, z - sin * side * r * 0.45f, cos * side * 3.2f, 3.2f, -sin * side * 3.2f,
                            0.36f, 1.05f, 0.42f, 0.32f, 0.36f, 0.42f, 1.45f, false); // 다리
                    }
                    break;

                case UnitKind.Dragoon:
                    // 드라군: 4개 황금 다리가 사방으로 튕겨나감 + 중앙 시안 코어 파열!
                    for (int k = 0; k < 4; k++)
                    {
                        float ang = k * 1.57f + 0.78f;
                        float lx = (float)Math.Cos(ang), lz = (float)Math.Sin(ang);
                        EmitPart(x + lx * r * 0.7f, y + 0.55f, z + lz * r * 0.7f, lx * 4.5f, 4.2f + NextFloat() * 1.5f, lz * 4.5f,
                            0.32f, 0.82f, 0.32f, hr, hg, hb, 1.45f, false);
                    }
                    EmitPart(x, y + 1.15f, z, (NextFloat() - 0.5f) * 1.6f, 5.2f, (NextFloat() - 0.5f) * 1.6f,
                        r * 0.55f, r * 0.55f, r * 0.55f, 0.32f, 0.92f, 1.0f, 0.95f, isOcta: true);
                    break;

                case UnitKind.Battlecruiser:
                case UnitKind.Carrier:
                    // 거대 기함: 함수 해머헤드/선체 3~4분할 + 좌우 장갑판 낙하!
                    EmitPart(x + sin * r * 1.0f, y + 0.4f, z + cos * r * 1.0f, sin * 4.2f, 3.2f, cos * 4.2f,
                        r * 1.85f, 0.75f, r * 0.85f, cr, cg, cb, 1.95f, false);
                    EmitPart(x - sin * r * 0.6f, y + 0.3f, z - cos * r * 0.6f, -sin * 3.5f, 2.6f, -cos * 3.5f,
                        r * 1.25f, 0.85f, r * 1.65f, hr, hg, hb, 1.95f, false);
                    for (int side = -1; side <= 1; side += 2)
                    {
                        EmitPart(x + cos * side * r * 0.8f, y + 0.2f, z - sin * side * r * 0.8f, cos * side * 4.8f, 3.8f, -sin * side * 4.8f,
                            r * 0.75f, 0.42f, r * 1.20f, cr * 0.85f, cg * 0.85f, cb * 0.85f, 1.85f, false);
                    }
                    break;

                case UnitKind.Wraith:
                case UnitKind.Valkyrie:
                case UnitKind.Corsair:
                case UnitKind.Scout:
                case UnitKind.Arbiter:
                case UnitKind.ScienceVessel:
                    // 전투기/공중기계: 좌/우 날개가 양옆으로 찢어져 나가고 동체가 회전 추락!
                    EmitPart(x, y + 0.2f, z, sin * 3.2f, 1.8f, cos * 3.2f,
                        r * 0.85f, 0.45f, r * 1.85f, cr, cg, cb, 1.55f, false);
                    for (int side = -1; side <= 1; side += 2)
                    {
                        EmitPart(x + cos * side * r * 0.9f, y + 0.2f, z - sin * side * r * 0.9f, cos * side * 5.0f, 3.2f, -sin * side * 5.0f,
                            r * 1.10f, 0.20f, r * 0.85f, hr, hg, hb, 1.45f, false);
                    }
                    break;

                default:
                    // 벌처/리버/SCV/프로브/옵저버: 3~4개 차체+코어 부품 분해!
                    for (int k = 0; k < 4; k++)
                    {
                        float ang = k * 1.57f + NextFloat() * 0.6f;
                        float spd = 2.8f + NextFloat() * 3.2f;
                        bool tc = (k & 1) == 0;
                        EmitPart(x, y + 0.55f, z, (float)Math.Cos(ang) * spd, 4.2f + NextFloat() * 2.8f, (float)Math.Sin(ang) * spd,
                            r * (0.55f + NextFloat() * 0.35f), 0.32f + NextFloat() * 0.25f, r * (0.55f + NextFloat() * 0.45f),
                            tc ? cr : hr, tc ? cg : hg, tc ? cb : hb, 1.35f + NextFloat() * 0.35f, false);
                    }
                    break;
            }
        }

        private void EmitPart(float x, float y, float z, float vx, float vy, float vz, float sx, float sy, float sz, float r, float g, float b, float life, bool isOcta)
        {
            ref var p = ref _parts[_partCursor];
            _partCursor = (_partCursor + 1) % MaxMechParts;
            p = new MechPart
            {
                Active = true,
                X = x, Y = y, Z = z,
                Vx = vx, Vy = vy, Vz = vz,
                Sx = sx, Sy = sy, Sz = sz,
                Rx = NextFloat() * 360f, Ry = NextFloat() * 360f, Rz = NextFloat() * 360f,
                Vrx = (NextFloat() - 0.5f) * 520f,
                Vry = (NextFloat() - 0.5f) * 520f,
                Vrz = (NextFloat() - 0.5f) * 440f,
                R = r, G = g, B = b,
                Age = 0f, Life = life,
                IsOcta = isOcta,
            };
        }

        private float NextFloat()
        {
            uint x = _rng;
            x ^= x << 13; x ^= x >> 17; x ^= x << 5;
            _rng = x;
            return (x & 0x00FFFFFFu) / 16777216f;
        }
    }
}
