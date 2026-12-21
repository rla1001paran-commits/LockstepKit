using System;

namespace LockstepKit.Playtest
{
    public enum FogState : byte
    {
        Unexplored = 0, // 미탐험 (칠흑 안개: 지형·자원·적 모두 비공개)
        Explored = 1,   // 탐험 완료 (반투명 안개: 지형·자원·정찰된 적 건물만 어둡게 유지, 이동 유닛 은폐)
        Visible = 2,    // 현재 시야 (완전 밝음: 적 유닛·투사체·이펙트·파티클 모두 공개)
    }

    /// <summary>
    /// 256×256 헌터 맵용 128×128(2m 해상도) 100% 정수 결정론 3단계 전장의 안개(Fog of War) 시스템.
    /// - 8인 전 플레이어 개별 시야/탐험 버퍼 유지 (시점 전환 P1↔P2·리플레이 100% 동일 재현)
    /// - 스타크래프트 정통 고지대 시야 규칙 적용 (저지대 지상 유닛은 고지대 위를 볼 수 없고, 경사로/고지대/공중 유닛으로 시야 확보)
    /// </summary>
    public sealed class FogOfWarMap
    {
        public const int Width = 128;
        public const int Height = 128;
        public const int CellSizeMm = PlaytestRtsSystem.MapWidthMm / Width; // 2,000mm (2m)

        private readonly byte[][] _cells = new byte[PlaytestRtsSystem.MaxPlayers + 1][];
        private readonly byte[] _cellHeight = new byte[Width * Height];
        private int _cachedTerrainRev = -1;

        public int Revision { get; private set; }

        public FogOfWarMap()
        {
            for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
                _cells[p] = new byte[Width * Height];
        }

        public void Reset(TerrainMap terrain)
        {
            for (int p = 1; p <= PlaytestRtsSystem.MaxPlayers; p++)
                Array.Clear(_cells[p], 0, _cells[p].Length);
            SyncTerrainHeights(terrain);
            Revision++;
        }

        private void SyncTerrainHeights(TerrainMap terrain)
        {
            if (terrain == null || _cachedTerrainRev == terrain.Revision) return;
            _cachedTerrainRev = terrain.Revision;
            for (int cy = 0; cy < Height; cy++)
            {
                int ty0 = cy * 2;
                int ty1 = Math.Min(TerrainMap.Height - 1, ty0 + 1);
                int row = cy * Width;
                for (int cx = 0; cx < Width; cx++)
                {
                    int tx0 = cx * 2;
                    int tx1 = Math.Min(TerrainMap.Width - 1, tx0 + 1);
                    int h = terrain.GetHeight(tx0, ty0);
                    int h1 = terrain.GetHeight(tx1, ty0); if (h1 > h) h = h1;
                    int h2 = terrain.GetHeight(tx0, ty1); if (h2 > h) h = h2;
                    int h3 = terrain.GetHeight(tx1, ty1); if (h3 > h) h = h3;
                    _cellHeight[row + cx] = (byte)Math.Max(0, Math.Min(3, h));
                }
            }
        }

        public void UpdateAll(PlaytestRtsSystem rts)
        {
            if (rts == null) return;
            var terrain = rts.Terrain;
            SyncTerrainHeights(terrain);

            int players = Math.Max(2, Math.Min(PlaytestRtsSystem.MaxPlayers, rts.ActivePlayerCount));
            // 1) 기존 Visible(2) → Explored(1) 강등
            for (int p = 1; p <= players; p++)
            {
                var buf = _cells[p];
                for (int i = 0; i < buf.Length; i++)
                    if (buf[i] == (byte)FogState.Visible) buf[i] = (byte)FogState.Explored;
            }

            // 2) 살아있는 모든 유닛·건물의 시야 반경만큼 Visible(2) 마킹
            var units = rts.Units;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u.Hp <= 0 || u.OwnerId < 1 || u.OwnerId > players) continue;

                var buf = _cells[u.OwnerId];
                int cx = Clamp(u.Xmm / CellSizeMm, 0, Width - 1);
                int cy = Clamp(u.Ymm / CellSizeMm, 0, Height - 1);
                int rad = GetSightRadiusCells(u.Kind);
                if (u.IsUnderConstruction) rad = Math.Max(4, rad - 4);
                int r2 = rad * rad;

                // 스타 정통 고지대 시야: 공중 유닛=3(절벽 무시), 경사로/고지대=2, 평지=1
                int unitH = 3;
                if (!u.IsFlying && terrain != null)
                {
                    int tx = Clamp(u.Xmm / TerrainMap.TileSizeMm, 0, TerrainMap.Width - 1);
                    int ty = Clamp(u.Ymm / TerrainMap.TileSizeMm, 0, TerrainMap.Height - 1);
                    unitH = terrain.GetHeight(tx, ty);
                    if (terrain.GetTile(tx, ty) == TileTerrain.Ramp && unitH < 2)
                        unitH = 2; // 경사로 진입 시 고지대 시야 확보!
                }

                int minY = Math.Max(0, cy - rad);
                int maxY = Math.Min(Height - 1, cy + rad);
                int minX = Math.Max(0, cx - rad);
                int maxX = Math.Min(Width - 1, cx + rad);

                for (int y = minY; y <= maxY; y++)
                {
                    int dy = y - cy;
                    int dy2 = dy * dy;
                    int row = y * Width;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int dx = x - cx;
                        if (dx * dx + dy2 > r2) continue;
                        int idx = row + x;
                        if (!u.IsFlying && _cellHeight[idx] > unitH) continue;
                        buf[idx] = (byte)FogState.Visible;
                    }
                }
            }

            Revision++;
        }

        public static int GetSightRadiusCells(UnitKind kind)
        {
            switch (kind)
            {
                case UnitKind.Base: return 11;       // 22m
                case UnitKind.Turret: return 12;     // 24m
                case UnitKind.Barracks:
                case UnitKind.Factory:
                case UnitKind.Starport: return 9;    // 18m
                case UnitKind.Worker: return 8;      // 16m
                case UnitKind.SpiderMine: return 5;  // 10m
                case UnitKind.Broodling: return 6;   // 12m
                case UnitKind.Interceptor: return 7; // 14m
                case UnitKind.SiegeTank: return 11;  // 22m (시즈 사거리 24m → 시야 확보 전술!)
                case UnitKind.Ghost: return 11;      // 22m
                case UnitKind.ScienceVessel:
                case UnitKind.Observer:
                case UnitKind.Overlord: return 13;   // 26m (정찰·디텍터)
                case UnitKind.Wraith:
                case UnitKind.Valkyrie:
                case UnitKind.Battlecruiser:
                case UnitKind.Corsair:
                case UnitKind.Scout:
                case UnitKind.Arbiter:
                case UnitKind.Carrier:
                case UnitKind.Mutalisk:
                case UnitKind.Guardian:
                case UnitKind.Devourer:
                case UnitKind.Queen:
                case UnitKind.Scourge: return 12;    // 24m (공중 시야 + 절벽 무시)
                case UnitKind.Vulture:
                case UnitKind.Goliath:
                case UnitKind.Dragoon:
                case UnitKind.HighTemplar:
                case UnitKind.DarkArchon:
                case UnitKind.Archon:
                case UnitKind.Reaver:
                case UnitKind.Ultralisk:
                case UnitKind.Defiler: return 10;    // 20m
                default: return 9;                   // 18m (마린·질럿·저글링·히드라·감염테란 등)
            }
        }

        public FogState GetCell(int playerId, int cx, int cy)
        {
            if (playerId < 1 || playerId > PlaytestRtsSystem.MaxPlayers) return FogState.Visible;
            if (cx < 0 || cx >= Width || cy < 0 || cy >= Height) return FogState.Unexplored;
            return (FogState)_cells[playerId][cy * Width + cx];
        }

        public FogState GetStateAtMm(int playerId, int xMm, int yMm)
        {
            if (playerId < 1 || playerId > PlaytestRtsSystem.MaxPlayers) return FogState.Visible;
            int cx = Clamp(xMm / CellSizeMm, 0, Width - 1);
            int cy = Clamp(yMm / CellSizeMm, 0, Height - 1);
            return (FogState)_cells[playerId][cy * Width + cx];
        }

        public bool IsVisibleAtMm(int playerId, int xMm, int yMm)
            => GetStateAtMm(playerId, xMm, yMm) == FogState.Visible;

        public bool IsExploredAtMm(int playerId, int xMm, int yMm)
            => GetStateAtMm(playerId, xMm, yMm) != FogState.Unexplored;

        /// <summary>고지대/안개 속 적이 아군을 사격할 때 사격 지점을 1셀 반경(다음 갱신 틱까지) 잠시 노출합니다 (스타 정통 피격 반격 시야).</summary>
        public void RevealSpot(int viewerPlayerId, int xMm, int yMm)
        {
            if (viewerPlayerId < 1 || viewerPlayerId > PlaytestRtsSystem.MaxPlayers) return;
            var buf = _cells[viewerPlayerId];
            int cx = Clamp(xMm / CellSizeMm, 0, Width - 1);
            int cy = Clamp(yMm / CellSizeMm, 0, Height - 1);
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = cy + dy;
                if (ny < 0 || ny >= Height) continue;
                int row = ny * Width;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = cx + dx;
                    if (nx < 0 || nx >= Width) continue;
                    buf[row + nx] = (byte)FogState.Visible;
                }
            }
            Revision++;
        }

        /// <summary>특정 유닛/건물이 viewerPlayerId 화면에 표시되어야 하는지 판별합니다 (아군 항상 공개, 적 유닛은 Visible만, 적 건물은 Explored 이상).</summary>
        public bool IsUnitVisibleTo(int viewerPlayerId, PlaytestRtsSystem.UnitState u)
        {
            if (u == null || u.Hp <= 0) return false;
            if (u.OwnerId == viewerPlayerId) return true;
            var st = GetStateAtMm(viewerPlayerId, u.Xmm, u.Ymm);
            if (PlaytestRtsSystem.IsBuilding(u.Kind)) return st != FogState.Unexplored;
            return st == FogState.Visible;
        }

        /// <summary>1m 지형 정점 (tx, tz) ∈ [0..256] 위치의 128×128 워포그 이중선형 보간 알파(0=밝음, 0.54=탐험안개, 0.94=미탐험)를 반환합니다.</summary>
        public float SampleSmoothAlphaAtTileVertex(int playerId, int tx, int tz)
        {
            if (playerId < 1 || playerId > PlaytestRtsSystem.MaxPlayers) return 0f;
            var buf = _cells[playerId];
            float fx = (tx - 1) * 0.5f;
            float fz = (tz - 1) * 0.5f;
            int x0 = (int)Math.Floor(fx);
            int z0 = (int)Math.Floor(fz);
            float u = fx - x0;
            float v = fz - z0;
            int cx0 = Clamp(x0, 0, Width - 1);
            int cx1 = Clamp(x0 + 1, 0, Width - 1);
            int cz0 = Clamp(z0, 0, Height - 1);
            int cz1 = Clamp(z0 + 1, 0, Height - 1);

            float a00 = CellToAlpha(buf[cz0 * Width + cx0]);
            float a10 = CellToAlpha(buf[cz0 * Width + cx1]);
            float a01 = CellToAlpha(buf[cz1 * Width + cx0]);
            float a11 = CellToAlpha(buf[cz1 * Width + cx1]);

            float top = a00 + (a10 - a00) * u;
            float bot = a01 + (a11 - a01) * u;
            return top + (bot - top) * v;
        }

        private static float CellToAlpha(byte state)
            => state == 2 ? 0f : (state == 1 ? 0.54f : 0.94f);

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);
    }
}
