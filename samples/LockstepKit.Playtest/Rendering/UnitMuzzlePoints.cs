using System;

namespace LockstepKit.Playtest.Rendering
{
    /// <summary>
    /// 3D 유닛 메시별 정확한 무기 발사구(총구·포구·로켓포드·구강) 로컬 스폰 포인트 정의 및 월드 좌표 변환기.
    /// OpenGlViewport(빔·투사체)와 PolygonParticleSystem(총구 섬광·탄피·포연)이 공용 사용합니다.
    /// </summary>
    internal static class UnitMuzzlePoints
    {
        public static int GetBarrelCount(UnitKind kind, bool toAir, bool isYamato = false)
        {
            if (isYamato) return 1;
            switch (kind)
            {
                case UnitKind.Firebat:
                case UnitKind.Vulture:
                case UnitKind.Goliath:
                case UnitKind.Wraith:
                case UnitKind.Valkyrie:
                case UnitKind.Battlecruiser:
                case UnitKind.Scout:
                case UnitKind.Interceptor:
                case UnitKind.Archon:
                    return 2;
                case UnitKind.Turret:
                    return toAir ? 2 : 1;
                default:
                    return 1;
            }
        }

        public static void GetLocalOffset(UnitKind kind, float r, bool isSieged, bool toAir, bool isYamato, int barrelIdx, out float lx, out float ly, out float lz)
        {
            float side = (barrelIdx & 1) == 0 ? -1f : 1f;
            switch (kind)
            {
                case UnitKind.Marine:
                    lx = r * 0.55f; ly = 0.95f; lz = r * 1.20f; break;
                case UnitKind.Ghost:
                    lx = r * 0.42f; ly = 0.98f; lz = r * 1.82f; break;
                case UnitKind.Firebat:
                    lx = side * r * 0.55f; ly = 0.90f; lz = r * 1.24f; break;
                case UnitKind.Medic:
                    lx = r * 0.42f; ly = 1.05f; lz = r * 0.85f; break;
                case UnitKind.Vulture:
                    lx = side * r * 0.45f; ly = 0.62f; lz = r * 1.12f; break;
                case UnitKind.SiegeTank:
                    if (isSieged) { lx = 0f; ly = 1.88f; lz = r * 2.15f; }
                    else          { lx = 0f; ly = 1.38f; lz = r * 1.62f; }
                    break;
                case UnitKind.Goliath:
                    if (toAir) { lx = side * r * 0.65f; ly = 2.02f; lz = r * 0.40f; } // 어깨 미사일 포드
                    else       { lx = side * r * 0.72f; ly = 1.42f; lz = r * 1.08f; } // 쌍발 기관포
                    break;
                case UnitKind.Wraith:
                    lx = side * r * 0.95f; ly = 0.22f; lz = r * 0.52f; break;
                case UnitKind.Valkyrie:
                    lx = side * r * 0.95f; ly = 0.62f; lz = r * 0.80f; break; // 할로 로켓포드
                case UnitKind.Battlecruiser:
                    if (isYamato) { lx = 0f; ly = 0.55f; lz = r * 1.88f; }            // 야마토 포구
                    else          { lx = side * r * 0.78f; ly = 0.60f; lz = r * 1.56f; } // 해머헤드 쌍발 레이저
                    break;
                case UnitKind.Turret:
                    if (toAir) { lx = side * r * 0.42f; ly = 1.92f; lz = r * 0.92f; }
                    else       { lx = 0f; ly = 1.85f; lz = r * 0.55f; }
                    break;
                case UnitKind.Dragoon:
                    lx = 0f; ly = 1.25f; lz = r * 0.58f; break;
                case UnitKind.Archon:
                    lx = side * r * 0.48f; ly = 1.40f; lz = r * 0.68f; break;
                case UnitKind.Reaver:
                    lx = 0f; ly = 0.42f; lz = r * 1.18f; break;
                case UnitKind.Corsair:
                    lx = 0f; ly = 0.35f; lz = r * 0.98f; break;
                case UnitKind.Scout:
                    lx = side * r * 0.86f; ly = 0.26f; lz = r * 0.58f; break;
                case UnitKind.Interceptor:
                    lx = side * r * 0.36f; ly = 0.24f; lz = r * 0.86f; break;
                case UnitKind.Arbiter:
                    lx = 0f; ly = 0.45f; lz = r * 1.25f; break;
                case UnitKind.Hydralisk:
                    lx = 0f; ly = 1.42f; lz = r * 0.80f; break;
                case UnitKind.Lurker:
                    lx = 0f; ly = 0.12f; lz = r * 0.85f; break;
                case UnitKind.Mutalisk:
                    lx = 0f; ly = 0.32f; lz = r * 1.02f; break;
                case UnitKind.Guardian:
                    lx = 0f; ly = 0.45f; lz = r * 0.98f; break;
                case UnitKind.Devourer:
                    lx = 0f; ly = 0.48f; lz = r * 1.36f; break;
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

            GetLocalOffset(kind, r, isSieged, toAir, isYamato, barrelIdx, out float lx, out float ly, out float lz);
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
