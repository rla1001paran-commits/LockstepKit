using System;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>
    /// 3D 유닛 메시별 정확한 무기 발사구(총구·포구·로켓포드·구강) 로컬 스폰 포인트 정의 및 월드 좌표 변환기.
    /// OpenGlViewport(빔·투사체)와 PolygonParticleSystem(총구 섬광·탄피·포연)이 공용 사용합니다.
    /// </summary>
    internal static class UnitMuzzlePoints
    {
        public static int GetBarrelCount(UnitKind kind, bool toAir, bool isYamato = false, RaceKind race = RaceKind.Terran)
        {
            if (isYamato) return 1;
            switch (kind)
            {
                case UnitKind.Firebat:
                case UnitKind.Vulture:
                case UnitKind.Goliath:
                case UnitKind.Valkyrie:
                case UnitKind.Battlecruiser:
                case UnitKind.Scout:
                case UnitKind.Interceptor:
                case UnitKind.Archon:
                    return 2;
                case UnitKind.Wraith:
                    return toAir ? 2 : 1; // 대공: 양 날개 제미니 미사일 / 대지: 기수 중앙 레이저
                case UnitKind.Turret:
                    return race == RaceKind.Terran ? 2 : 1; // 테란 쌍포신 / 프로토스·저그 단일 핵
                default:
                    return 1;
            }
        }

        public static void GetLocalOffset(UnitKind kind, float r, bool isSieged, bool toAir, bool isYamato, int barrelIdx, out float lx, out float ly, out float lz, RaceKind race = RaceKind.Terran)
        {
            float side = (barrelIdx & 1) == 0 ? -1f : 1f;
            switch (kind)
            {
                case UnitKind.Worker:
                    if (race == RaceKind.Protoss)      { lx = 0f; ly = 0.68f; lz = r * 0.92f; }
                    else if (race == RaceKind.Zerg)    { lx = 0f; ly = 0.48f; lz = r * 1.02f; }
                    else                               { lx = side * r * 0.62f; ly = 0.58f; lz = r * 1.08f; }
                    break;
                case UnitKind.Marine:
                    lx = r * 0.55f; ly = 0.96f; lz = r * 1.26f; break;
                case UnitKind.Ghost:
                    lx = r * 0.42f; ly = 0.98f; lz = r * 1.825f; break;
                case UnitKind.Firebat:
                    lx = side * r * 0.55f; ly = 0.90f; lz = r * 1.28f; break;
                case UnitKind.Medic:
                    lx = r * 0.42f; ly = 1.05f; lz = r * 0.85f; break;
                case UnitKind.Vulture:
                    lx = side * r * 0.34f; ly = 0.50f; lz = r * 1.28f; break;
                case UnitKind.SiegeTank:
                    if (isSieged) { lx = 0f; ly = 1.77f; lz = r * 2.46f; }
                    else          { lx = 0f; ly = 1.40f; lz = r * 1.67f; }
                    break;
                case UnitKind.Goliath:
                    if (toAir) { lx = side * r * 0.72f; ly = 1.98f; lz = 0.34f; }       // 어깨 미사일 포드 앞면
                    else       { lx = side * r * 0.74f; ly = 1.40f; lz = r * 1.105f; }  // 쌍발 기관포 포구 끝
                    break;
                case UnitKind.Wraith:
                    if (toAir) { lx = side * r * 0.78f; ly = 0.18f; lz = r * 0.22f; }   // 양 날개 제미니 미사일
                    else       { lx = 0f; ly = 0.26f; lz = r * 1.22f; }                 // 기수 중앙 레이저
                    break;
                case UnitKind.Valkyrie:
                    lx = side * r * 0.95f; ly = 0.62f; lz = r * 0.35f + 0.39f; break;   // 할로 로켓포드 앞면
                case UnitKind.Battlecruiser:
                    if (isYamato) { lx = 0f; ly = 0.55f; lz = r * 1.66f + 0.225f; }     // 야마토 포구 끝
                    else          { lx = side * r * 0.78f; ly = 0.60f; lz = r * 1.59f; } // 해머헤드 쌍발 레이저
                    break;
                case UnitKind.Turret:
                    if (race == RaceKind.Protoss)      { lx = 0f; ly = 1.90f; lz = 0f; }             // 포톤캐논 회전 수정체
                    else if (race == RaceKind.Zerg)    { lx = 0f; ly = 2.38f; lz = 0f; }             // 저그 콜로니 상단 독샘
                    else                               { lx = side * 0.30f; ly = 2.02f; lz = r * 1.545f; } // 테란 터렛 쌍포신 끝!
                    break;
                case UnitKind.Dragoon:
                    lx = 0f; ly = 1.36f; lz = r * 0.30f; break;
                case UnitKind.Archon:
                    lx = side * r * 0.48f; ly = 1.40f; lz = r * 0.68f; break;
                case UnitKind.Reaver:
                    lx = 0f; ly = 0.42f; lz = 1.30f; break;
                case UnitKind.Corsair:
                    lx = 0f; ly = 0.35f; lz = r * 0.98f; break;
                case UnitKind.Scout:
                    if (toAir) { lx = side * r * 0.88f; ly = 0.24f; lz = r * 0.25f; }   // 양 날개 대공 미사일
                    else       { lx = side * r * 0.28f; ly = 0.28f; lz = r * 1.14f; }   // 기수 쌍발 광자포
                    break;
                case UnitKind.Interceptor:
                    lx = side * r * 0.36f; ly = 0.24f; lz = r * 0.86f; break;
                case UnitKind.Arbiter:
                    lx = 0f; ly = 0.45f; lz = r * 0.80f; break;
                case UnitKind.Hydralisk:
                    lx = 0f; ly = 1.55f; lz = r * 0.58f; break;
                case UnitKind.Lurker:
                    lx = 0f; ly = 0.12f; lz = r * 0.85f; break;
                case UnitKind.Mutalisk:
                    lx = 0f; ly = 0.32f; lz = r * 0.92f; break;
                case UnitKind.Guardian:
                    lx = 0f; ly = 0.42f; lz = r * 0.98f + 0.175f; break;
                case UnitKind.Devourer:
                    lx = 0f; ly = 0.48f; lz = r * 1.10f + 0.25f; break;
                default:
                    lx = 0f; ly = 1.15f; lz = r * 0.80f; break;
            }
        }

        /// <summary>유닛의 현재 위치와 회전각(FacingDeg)을 반영한 월드 공간 스폰 포인트 좌표를 계산합니다.</summary>
        public static void GetMuzzleWorldPos(
            PlaytestRtsSystem rts, TerrainMap terrain,
            int unitId, UnitKind kind,
            int fallbackFromXmm, int fallbackFromYmm,
            int toXmm, int toYmm,
            bool fromAir, bool toAir,
            float alpha, float animTime,
            int barrelIdx, bool isYamato,
            out float mx, out float my, out float mz)
        {
            PlaytestRtsSystem.UnitState u = (rts != null && unitId > 0) ? rts.FindUnit(unitId) : null;
            float ux, uz, uy, r, facingDeg;
            bool isSieged;
            RaceKind race = RaceKind.Terran;

            if (u != null)
            {
                ux = (u.PrevXmm + (u.Xmm - u.PrevXmm) * alpha) / 1000f;
                uz = (u.PrevYmm + (u.Ymm - u.PrevYmm) * alpha) / 1000f;
                float gy = terrain != null ? terrain.GetVisualHeightM(ux, uz) : 0f;
                float flyOff = u.IsFlying ? (4.4f + (float)Math.Sin(animTime * 2.8f + u.Id) * 0.22f) : 0f;
                uy = gy + flyOff;
                r = u.RadiusMm / 1000f;
                isSieged = u.IsSieged;
                kind = u.Kind;
                race = rts.GetPlayerRace(u.OwnerId);
                facingDeg = LerpAngleDeg(u.PrevFacingDeg, u.FacingDeg, alpha);
            }
            else
            {
                ux = fallbackFromXmm / 1000f;
                uz = fallbackFromYmm / 1000f;
                float gy = terrain != null ? terrain.GetVisualHeightM(ux, uz) : 0f;
                uy = gy + (fromAir ? 4.4f : 0f);
                r = PlaytestRtsSystem.GetUnitRadiusMm(kind) / 1000f;
                isSieged = (kind == UnitKind.SiegeTank);
                float dx = (toXmm - fallbackFromXmm) / 1000f;
                float dz = (toYmm - fallbackFromYmm) / 1000f;
                facingDeg = (dx * dx + dz * dz > 0.001f) ? (float)(Math.Atan2(dx, dz) * (180.0 / Math.PI)) : 0f;
            }

            GetLocalOffset(kind, r, isSieged, toAir, isYamato, barrelIdx, out float lx, out float ly, out float lz, race);
            double rad = facingDeg * (Math.PI / 180.0);
            float cos = (float)Math.Cos(rad);
            float sin = (float)Math.Sin(rad);
            // OpenGL glRotatef(deg, 0, 1, 0): x' = x*cos + z*sin, z' = -x*sin + z*cos
            mx = ux + lx * cos + lz * sin;
            my = uy + ly;
            mz = uz - lx * sin + lz * cos;
        }

        private static float LerpAngleDeg(float a, float b, float t)
        {
            float d = b - a;
            while (d > 180f) d -= 360f;
            while (d < -180f) d += 360f;
            return a + d * t;
        }
    }
}
