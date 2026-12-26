using System;
using System.Collections.Generic;
using LockstepKit.Core;

namespace LockstepKit.Playtest
{
    public enum MapKind : byte
    {
        Hunters8P = 0,     // 더 헌터 (8인 해안 군도)
        CanyonOutpost = 1, // 캠페인 협곡 전초기지 (신규 시퀀스/대전 맵)
        CrossArena4P = 2,  // 십자 고지 전장 (4인 대칭)
    }

    public enum TileTerrain : byte
    {
        Ground = 0,
        ShallowWater = 1, // 이동 가능 · 이속 55% 감속
        DeepWater = 2,    // 통행 불가
        Obstacle = 3,     // 바위/절벽 산봉우리 · 통행 불가
        Ramp = 4,         // 고지대 ↔ 평지 연결 경사로 (통행 가능)
    }

    /// <summary>
    /// 256x256 (65,536타일) 고도(Elevation)·절벽·경사로·다중 공격 채널·멀티 확장 지형맵 + 이진 최소 힙 A*.
    /// - 높이 레벨: 0(수면/분지), 1(기본 평지 0m), 2(고지대 언덕 +2.15m), 3(절벽/암벽 산봉우리)
    /// - 높이 차이가 나는 인접 타일은 경사로(Ramp)가 연결된 경우에만 통과할 수 있습니다 (절벽 우회 강제).
    /// - 북/남/서/동 외곽 우회 채널 + 대각선 중앙 돌파 채널 + 4앞마당/4외곽멀티/중앙 왕좌 고지 구조.
    /// </summary>
    public sealed class TerrainMap
    {
        public const int Width = 256;
        public const int Height = 256;
        public const int VertexWidth = Width + 1;
        public const int VertexHeight = Height + 1;
        public const int TileSizeMm = 1000;
        public const int TotalTiles = Width * Height;

        public const int ShallowWaterSpeedPercent = 55;
        public const int UphillSpeedPercent = 80;
        public const int DownhillSpeedPercent = 115;

        public const float Level1HeightM = 0.0f;
        public const float Level2HeightM = 2.15f;
        public const float WaterSurfaceY = -0.16f;
        public const float ShallowWaterY = -0.42f;
        public const float DeepWaterY = -1.45f;

        private readonly TileTerrain[] _tiles = new TileTerrain[TotalTiles];
        private readonly byte[] _heights = new byte[TotalTiles]; // 0=물, 1=평지, 2=고지대, 3=암벽산
        private readonly byte[] _buildingBlocked = new byte[TotalTiles]; // 건물 점유 참조 카운트 (A*·직선 우회용)
        private readonly float[] _rampVisualY = new float[TotalTiles]; // 렌더링 전용 경사로 보간 고도(m)
        private readonly float[] _vertexHeights = new float[VertexWidth * VertexHeight]; // 렌더링 전용 129x129 연속 정점 높이맵(m)

        // A* 재사용 버퍼 + 정수 이진 최소 힙
        private readonly int[] _gScore = new int[TotalTiles];
        private readonly int[] _fScore = new int[TotalTiles];
        private readonly int[] _cameFrom = new int[TotalTiles];
        private readonly int[] _visitStamp = new int[TotalTiles];
        private readonly int[] _closedStamp = new int[TotalTiles];
        private readonly int[] _heap = new int[TotalTiles * 2];
        private int _heapCount;
        private int _currentStamp;

        private static int _globalRevisionSeq;
        public int Revision { get; private set; }
        public MapKind CurrentMap { get; private set; } = MapKind.Hunters8P;
        /// <summary>지형 또는 건물 점유가 바뀔 때마다 증가하는 길찾기/플로우필드 무효화 버전.</summary>
        public int NavRevision { get; private set; }
        /// <summary>진단 전용: A* 탐색 호출 횟수 (시뮬레이션 로직에 사용 금지).</summary>
        public int AStarCallCount { get; private set; }

        internal static readonly int[] DirX = { 1, -1, 0, 0, 1, 1, -1, -1 };
        internal static readonly int[] DirY = { 0, 0, 1, -1, 1, -1, 1, -1 };
        // 역방향 인덱스: v = u + Dir[d] 일 때 v → u 방향은 Dir[OppDir[d]]
        internal static readonly byte[] OppDir = { 1, 0, 3, 2, 7, 6, 5, 4 };

        internal TileTerrain[] RawTiles => _tiles;
        internal byte[] RawHeights => _heights;
        internal byte[] RawBuildingBlocked => _buildingBlocked;

        /// <summary>스타크래프트 '더 헌터(The Hunters)' 8인 방사형 본진·앞마당 좌표 (타일 단위).</summary>
        public readonly struct HuntersBaseLayout
        {
            public readonly int MainX, MainY;
            public readonly int NatX, NatY;
            public readonly int RampFromX, RampFromY, RampToX, RampToY;
            public readonly int OutDirX, OutDirY; // 본진 중심 → 외곽(미네랄 배치 방향)

            public HuntersBaseLayout(int mx, int my, int nx, int ny, int rfx, int rfy, int rtx, int rty, int odx, int ody)
            {
                MainX = mx; MainY = my;
                NatX = nx; NatY = ny;
                RampFromX = rfx; RampFromY = rfy;
                RampToX = rtx; RampToY = rty;
                OutDirX = odx; OutDirY = ody;
            }
        }

        public static readonly HuntersBaseLayout[] HuntersBases =
        {
            // P1: 12시
            new HuntersBaseLayout(128, 30,  128, 72,  128, 48, 128, 57,   0, -1),
            // P2: 1시 (북동)
            new HuntersBaseLayout(204, 52,  176, 80,  191, 65, 184, 72,   1, -1),
            // P3: 3시
            new HuntersBaseLayout(226, 128, 184, 128, 208, 128, 199, 128, 1,  0),
            // P4: 5시 (남동)
            new HuntersBaseLayout(204, 204, 176, 176, 191, 191, 184, 184, 1,  1),
            // P5: 6시
            new HuntersBaseLayout(128, 226, 128, 184, 128, 208, 128, 199, 0,  1),
            // P6: 7시 (남서)
            new HuntersBaseLayout(52, 204,  80, 176,  65, 191, 72, 184,  -1,  1),
            // P7: 9시
            new HuntersBaseLayout(30, 128,  72, 128,  48, 128, 57, 128,  -1,  0),
            // P8: 11시 (북서)
            new HuntersBaseLayout(52, 52,   80, 80,   65, 65,  72, 72,   -1, -1),
        };

        public TerrainMap()
        {
            BuildHuntersMap();
        }

        public TileTerrain GetTile(int tx, int ty)
        {
            if (tx < 0 || tx >= Width || ty < 0 || ty >= Height) return TileTerrain.Obstacle;
            return _tiles[ty * Width + tx];
        }

        public int GetHeight(int tx, int ty)
        {
            if (tx < 0 || tx >= Width || ty < 0 || ty >= Height) return 3;
            return _heights[ty * Width + tx];
        }

        public int GetHeightAtMm(int xMm, int yMm)
        {
            int tx = Clamp(xMm / TileSizeMm, 0, Width - 1);
            int ty = Clamp(yMm / TileSizeMm, 0, Height - 1);
            return _heights[ty * Width + tx];
        }

        public TileTerrain GetTerrainAtMm(int xMm, int yMm)
        {
            int tx = Clamp(xMm / TileSizeMm, 0, Width - 1);
            int ty = Clamp(yMm / TileSizeMm, 0, Height - 1);
            return _tiles[ty * Width + tx];
        }

        public float GetVertexHeightM(int vx, int vz)
        {
            vx = Clamp(vx, 0, Width);
            vz = Clamp(vz, 0, Height);
            return _vertexHeights[vz * VertexWidth + vx];
        }

        /// <summary>
        /// 렌더링 전용 연속 4-삼각형 보간 지면 높이(m). OpenGL 삼각형 메시와 100% 일치합니다.
        /// (시뮬레이션 계산에는 절대 사용하지 않으며 정수 GetHeight만 사용합니다.)
        /// </summary>
        public float GetVisualHeightM(float wx, float wz)
        {
            if (wx < 0f) wx = 0f;
            else if (wx > Width - 0.0001f) wx = Width - 0.0001f;
            if (wz < 0f) wz = 0f;
            else if (wz > Height - 0.0001f) wz = Height - 0.0001f;

            int tx = (int)wx;
            int ty = (int)wz;
            float fx = wx - tx;
            float fz = wz - ty;

            int row0 = ty * VertexWidth + tx;
            int row1 = (ty + 1) * VertexWidth + tx;
            float h00 = _vertexHeights[row0];
            float h10 = _vertexHeights[row0 + 1];
            float h01 = _vertexHeights[row1];
            float h11 = _vertexHeights[row1 + 1];
            float hC = (h00 + h10 + h01 + h11) * 0.25f;

            // 중앙 정점(0.5, 0.5) 기준 대칭 4-삼각형 정확 선형 보간
            if (fz <= fx && fz <= 1f - fx)
            {
                // 북쪽 삼각형 (00, 10, C)
                float u = fx - fz;
                float v = 2f * fz;
                return (1f - u - v) * h00 + u * h10 + v * hC;
            }
            if (fz >= fx && fz >= 1f - fx)
            {
                // 남쪽 삼각형 (01, 11, C)
                float dfz = 1f - fz;
                float u = fx - dfz;
                float v = 2f * dfz;
                return (1f - u - v) * h01 + u * h11 + v * hC;
            }
            if (fx > fz)
            {
                // 동쪽 삼각형 (10, 11, C)
                float dfx = 1f - fx;
                float u = fz - dfx;
                float v = 2f * dfx;
                return (1f - u - v) * h10 + u * h11 + v * hC;
            }
            else
            {
                // 서쪽 삼각형 (00, 01, C)
                float u = fz - fx;
                float v = 2f * fx;
                return (1f - u - v) * h00 + u * h01 + v * hC;
            }
        }

        public float GetRampVisualHeightM(int tx, int ty)
        {
            if (tx < 0 || tx >= Width || ty < 0 || ty >= Height) return Level2HeightM * 0.5f;
            return _rampVisualY[ty * Width + tx];
        }

        public void ClearBuildingBlocks()
        {
            Array.Clear(_buildingBlocked, 0, _buildingBlocked.Length);
            NavRevision++;
        }

        public void ResetDiagnostics()
        {
            AStarCallCount = 0;
        }

        /// <summary>건물 점유 타일을 A* 및 직선 경로에서 우회하도록 참조 카운트로 등록/해제합니다.</summary>
        public void SetBuildingBlocked(int centerXmm, int centerYmm, int radiusMm, bool blocked)
        {
            int effR = Math.Max(600, radiusMm + 550);
            long effR2 = (long)effR * effR;
            int minTx = Clamp((centerXmm - effR) / TileSizeMm, 0, Width - 1);
            int maxTx = Clamp((centerXmm + effR) / TileSizeMm, 0, Width - 1);
            int minTy = Clamp((centerYmm - effR) / TileSizeMm, 0, Height - 1);
            int maxTy = Clamp((centerYmm + effR) / TileSizeMm, 0, Height - 1);

            bool changed = false;
            for (int ty = minTy; ty <= maxTy; ty++)
            {
                long cy = ty * TileSizeMm + 500;
                long dy = cy - centerYmm;
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    long cx = tx * TileSizeMm + 500;
                    long dx = cx - centerXmm;
                    if (dx * dx + dy * dy > effR2) continue;

                    int idx = ty * Width + tx;
                    if (blocked)
                    {
                        if (_buildingBlocked[idx] == 0) changed = true;
                        if (_buildingBlocked[idx] < 255) _buildingBlocked[idx]++;
                    }
                    else
                    {
                        if (_buildingBlocked[idx] == 1) changed = true;
                        if (_buildingBlocked[idx] > 0) _buildingBlocked[idx]--;
                    }
                }
            }
            if (changed) NavRevision++;
        }

        public bool IsBuildingBlocked(int tx, int ty)
        {
            if (tx < 0 || tx >= Width || ty < 0 || ty >= Height) return false;
            return _buildingBlocked[ty * Width + tx] > 0;
        }

        public bool IsTerrainPassable(int tx, int ty)
        {
            var t = GetTile(tx, ty);
            return t == TileTerrain.Ground || t == TileTerrain.ShallowWater || t == TileTerrain.Ramp;
        }

        public bool IsPassable(int tx, int ty)
        {
            if (!IsTerrainPassable(tx, ty)) return false;
            return _buildingBlocked[ty * Width + tx] == 0;
        }

        public bool IsPassableAtMm(int xMm, int yMm)
        {
            if (xMm < 500 || xMm > Width * TileSizeMm - 500 || yMm < 500 || yMm > Height * TileSizeMm - 500)
                return false;
            return IsPassable(xMm / TileSizeMm, yMm / TileSizeMm);
        }

        /// <summary>
        /// 두 인접 칸 사이를 지형(고도·절벽·경사로) 기준으로 이동할 수 있는지 검사합니다 (건물 점유 제외).
        /// </summary>
        public bool CanStepTerrainBetween(int ax, int ay, int bx, int by)
        {
            if (!IsTerrainPassable(bx, by)) return false;
            int ha = GetHeight(ax, ay);
            int hb = GetHeight(bx, by);
            if (ha == hb) return true;

            // 평지(1) ↔ 얕은 물(0)은 경사로 없이 자연 진입
            if (ha <= 1 && hb <= 1) return true;

            // 고지대(2) 경계는 반드시 경사로(Ramp)를 통해서만 오르내릴 수 있음
            if (Math.Abs(ha - hb) == 1)
                return GetTile(ax, ay) == TileTerrain.Ramp || GetTile(bx, by) == TileTerrain.Ramp;

            return false;
        }

        /// <summary>
        /// 두 인접 칸 사이를 이동할 수 있는가 (절벽 + 건물 점유 차단 규칙):
        /// 평지(1)↔얕은물(0)은 자유 통과, 평지(1)↔고지대(2)는 둘 중 하나가 경사로(Ramp)일 때만 통과!
        /// </summary>
        public bool CanStepBetween(int ax, int ay, int bx, int by)
        {
            if (!IsPassable(bx, by)) return false;
            return CanStepTerrainBetween(ax, ay, bx, by);
        }

        /// <summary>8방향 이동(대각선 코너 끼임 방지 포함) 가능 여부.</summary>
        public bool CanStep8(int ax, int ay, int bx, int by)
        {
            if (!CanStepBetween(ax, ay, bx, by)) return false;
            if (ax != bx && ay != by)
            {
                if (!CanStepBetween(ax, ay, bx, ay) || !CanStepBetween(bx, ay, bx, by) ||
                    !CanStepBetween(ax, ay, ax, by) || !CanStepBetween(ax, by, bx, by))
                    return false;
            }
            return true;
        }

        /// <summary>밀리미터 좌표 기준 이동 가능 여부 (절벽·건물 차단 + 이미 겹친 유닛의 탈출 허용).</summary>
        public bool CanStepBetweenMm(int fromXmm, int fromYmm, int toXmm, int toYmm)
        {
            if (toXmm < 500 || toXmm > Width * TileSizeMm - 500 || toYmm < 500 || toYmm > Height * TileSizeMm - 500)
                return false;
            int ax = Clamp(fromXmm / TileSizeMm, 0, Width - 1);
            int ay = Clamp(fromYmm / TileSizeMm, 0, Height - 1);
            int bx = Clamp(toXmm / TileSizeMm, 0, Width - 1);
            int by = Clamp(toYmm / TileSizeMm, 0, Height - 1);
            if (!IsTerrainPassable(bx, by)) return false;

            bool fromBlocked = IsBuildingBlocked(ax, ay);
            if (!fromBlocked && IsBuildingBlocked(bx, by)) return false;
            if (ax == bx && ay == by) return true;
            if (!CanStepTerrainBetween(ax, ay, bx, by)) return false;
            if (ax != bx && ay != by)
            {
                if (!CanStepTerrainBetween(ax, ay, bx, ay) || !CanStepTerrainBetween(bx, ay, bx, by) ||
                    !CanStepTerrainBetween(ax, ay, ax, by) || !CanStepTerrainBetween(ax, by, bx, by))
                    return false;
                if (!fromBlocked && (IsBuildingBlocked(bx, ay) || IsBuildingBlocked(ax, by)))
                    return false;
            }
            return true;
        }

        public int GetSpeedMultiplierPercentAtMm(int xMm, int yMm)
        {
            return GetTerrainAtMm(xMm, yMm) == TileTerrain.ShallowWater ? ShallowWaterSpeedPercent : 100;
        }

        /// <summary>지형 + 경사로 오르막(80%)/내리막(115%) 속도 배율 (100% 정수 결정론).</summary>
        public int GetDirectionalSpeedPercent(int xMm, int yMm, long dx, long dy)
        {
            int tx = Clamp(xMm / TileSizeMm, 0, Width - 1);
            int ty = Clamp(yMm / TileSizeMm, 0, Height - 1);
            var t = _tiles[ty * Width + tx];
            if (t == TileTerrain.ShallowWater) return ShallowWaterSpeedPercent;
            if (t != TileTerrain.Ramp) return 100;

            int sx = dx > 200 ? 1 : (dx < -200 ? -1 : 0);
            int sy = dy > 200 ? 1 : (dy < -200 ? -1 : 0);
            if (sx == 0 && sy == 0) return 100;

            for (int step = 1; step <= 4; step++)
            {
                int nx = Clamp(tx + sx * step, 0, Width - 1);
                int ny = Clamp(ty + sy * step, 0, Height - 1);
                var nt = _tiles[ny * Width + nx];
                if (nt == TileTerrain.Ramp || nt == TileTerrain.Obstacle) continue;
                return _heights[ny * Width + nx] >= 2 ? UphillSpeedPercent : DownhillSpeedPercent;
            }
            return 100;
        }

        /// <summary>
        /// 256x256 다중 공격 채널 + 13개 본진/멀티 거점 입체 RTS 아레나:
        /// - 4개 모서리 본영(Level 2 고지대 44x44) + 각 3개 광폭 경사로 (중앙 대각선 / 가로 외곽 채널 / 세로 외곽 채널)
        /// - 4개 앞마당 멀티 평지 (본진 외곽 채널 바로 옆)
        /// - 4개 외곽 방면(북·남·서·동) 전략 멀티 고지대 (각 3방향 경사로, 외곽 우회 공격로의 핵심 거점)
        /// - 정중앙 (128,128): 얕은 물 분지 한가운데 솟아오른 Level 2 "왕좌의 고지"(반경 22) + 4방향 광폭 경사로
        /// - 산맥 능선(Obstacle) + 깊은 물 호수로 중앙과 외곽 4방 채널을 자연 분리
        /// </summary>
        /// <summary>
        /// 스타크래프트 '더 헌터(The Hunters)' 스타일 8인 FFA 해안 군도 입체 지형맵 (256x256):
        /// - 외곽 전역 깊은 바다(DeepWater) + 8개 본진 사이로 파고드는 해안 만(Bay) & 얕은 바다 해변(ShallowWater)
        /// - 12·1·3·5·6·7·9·11시 8개 고지대(Level 2) 반도 본진 요새 + 좁은 언덕 초크 경사로(Ramp)
        /// - 8개 앞마당(Natural) 평지 + 정중앙 얕은 바다 분지·4방 깊은 바다 석호·중앙 전략 고지대
        /// - 지상 유닛은 해안·초크·여울목을 따라 기동, 공중 유닛은 깊은 바다를 가로질러 직선 침투 가능!
        /// </summary>
        public static string GetMapKoreanName(MapKind kind)
        {
            switch (kind)
            {
                case MapKind.CanyonOutpost: return "협곡 전초기지 (신규)";
                case MapKind.CrossArena4P: return "십자 고지 전장";
                default: return "더 헌터 (8인 FFA)";
            }
        }

        public void BuildMap(MapKind kind)
        {
            CurrentMap = kind;
            switch (kind)
            {
                case MapKind.CanyonOutpost:
                    BuildCampaignCanyonMap();
                    break;
                case MapKind.CrossArena4P:
                    BuildCrossArenaMap();
                    break;
                default:
                    BuildHuntersMap();
                    break;
            }
        }

        /// <summary>
        /// 십자 고지 전장 (4P/8P 대칭 아레나): 4코너 요새 + 중앙 십자 고지 + 4개 호수 분지
        /// </summary>
        private void BuildCrossArenaMap()
        {
            Array.Clear(_buildingBlocked, 0, _buildingBlocked.Length);
            CurrentMap = MapKind.CrossArena4P;

            for (int i = 0; i < TotalTiles; i++)
            {
                _tiles[i] = TileTerrain.Ground;
                _heights[i] = 1;
            }

            // 외곽 암벽 테두리
            for (int z = 0; z < Height; z++)
                for (int x = 0; x < Width; x++)
                    if (x < 8 || x >= Width - 8 || z < 8 || z >= Height - 8)
                    {
                        _tiles[z * Width + x] = TileTerrain.Obstacle;
                        _heights[z * Width + x] = 3;
                    }

            // 4방 호수 분지
            FillCircle(74, 74, 20, TileTerrain.ShallowWater, 0);
            FillCircle(74, 74, 13, TileTerrain.DeepWater, 0);
            FillCircle(182, 74, 20, TileTerrain.ShallowWater, 0);
            FillCircle(182, 74, 13, TileTerrain.DeepWater, 0);
            FillCircle(74, 182, 20, TileTerrain.ShallowWater, 0);
            FillCircle(74, 182, 13, TileTerrain.DeepWater, 0);
            FillCircle(182, 182, 20, TileTerrain.ShallowWater, 0);
            FillCircle(182, 182, 13, TileTerrain.DeepWater, 0);

            // 중앙 십자 고지대 + 4방향 경사로
            FillCircle(128, 128, 24, TileTerrain.Ground, 2);
            FillCapsule(128, 102, 128, 94, 5, TileTerrain.Ramp, 1);
            FillCapsule(128, 154, 128, 162, 5, TileTerrain.Ramp, 1);
            FillCapsule(102, 128, 94, 128, 5, TileTerrain.Ramp, 1);
            FillCapsule(154, 128, 162, 128, 5, TileTerrain.Ramp, 1);

            // 4코너 본진 고지대
            int[,] corners = { { 42, 42 }, { 214, 42 }, { 214, 214 }, { 42, 214 } };
            for (int c = 0; c < 4; c++)
            {
                int cx = corners[c, 0], cy = corners[c, 1];
                FillCircle(cx, cy, 24, TileTerrain.Ground, 2);
                int rx = cx < 128 ? cx + 22 : cx - 22;
                int ry = cy < 128 ? cy + 22 : cy - 22;
                FillCapsule(cx + (cx < 128 ? 14 : -14), cy + (cy < 128 ? 14 : -14), rx, ry, 5, TileTerrain.Ramp, 1);
            }

            ComputeRampVisualHeights();
            BuildSmoothVertexHeights();
            Revision = System.Threading.Interlocked.Increment(ref _globalRevisionSeq);
            NavRevision++;
        }

        /// <summary>
        /// 신규 캠페인·대전 전용 맵: '협곡 전초기지 (Canyon Outpost)'
        /// - 북쪽 고지대 테란 요새(128, 52) + 쌍둥이 경사로
        /// - 중앙 협곡 교전 분지(128, 128) + 동/서 거대 암벽 산맥 + 양측 호수
        /// - 남서(76, 200) · 남동(180, 200) 양대 침공 고지대 및 경사로
        /// </summary>
        public void BuildCampaignCanyonMap()
        {
            Array.Clear(_buildingBlocked, 0, _buildingBlocked.Length);
            CurrentMap = MapKind.CanyonOutpost;

            // 1) 전체 기본 평지(Ground, Lv1) + 외곽 산맥/해안 마감
            for (int i = 0; i < TotalTiles; i++)
            {
                _tiles[i] = TileTerrain.Ground;
                _heights[i] = 1;
            }
            for (int z = 0; z < Height; z++)
                for (int x = 0; x < Width; x++)
                    if (x < 10 || x >= Width - 10 || z < 10 || z >= Height - 10)
                    {
                        _tiles[z * Width + x] = TileTerrain.Obstacle;
                        _heights[z * Width + x] = 3;
                    }

            // 2) 동·서 거대 협곡 암벽 능선 + 협곡 좌우 호수 (중앙 교전로 형성)
            FillCapsule(28, 96, 74, 128, 18, TileTerrain.Obstacle, 3);
            FillCapsule(228, 96, 182, 128, 18, TileTerrain.Obstacle, 3);
            FillCircle(66, 152, 17, TileTerrain.ShallowWater, 0);
            FillCircle(64, 154, 11, TileTerrain.DeepWater, 0);
            FillCircle(190, 152, 17, TileTerrain.ShallowWater, 0);
            FillCircle(192, 154, 11, TileTerrain.DeepWater, 0);

            // 3) 북쪽 고지대 테란 전초기지 (Level 2) + 쌍둥이 경사로
            FillCircle(128, 54, 38, TileTerrain.Ground, 2);
            FillRect(102, 86, 114, 98, TileTerrain.Ramp, 1);
            FillRect(142, 86, 154, 98, TileTerrain.Ramp, 1);

            // 4) 남서 / 남동 침공 고지대 (Level 2) + 협곡 진입 경사로
            FillCircle(74, 204, 32, TileTerrain.Ground, 2);
            FillCapsule(96, 182, 108, 170, 7, TileTerrain.Ramp, 1);

            FillCircle(182, 204, 32, TileTerrain.Ground, 2);
            FillCapsule(160, 182, 148, 170, 7, TileTerrain.Ramp, 1);

            // 5) 중앙 소형 전략 둔덕 (Level 2) + 남북 완만 경사로
            FillCircle(128, 132, 15, TileTerrain.Ground, 2);
            FillRect(122, 114, 134, 122, TileTerrain.Ramp, 1);
            FillRect(122, 142, 134, 150, TileTerrain.Ramp, 1);

            ComputeRampVisualHeights();
            BuildSmoothVertexHeights();
            Revision = System.Threading.Interlocked.Increment(ref _globalRevisionSeq);
            NavRevision++;
        }

        public void BuildHuntersMap()
        {
            Array.Clear(_buildingBlocked, 0, _buildingBlocked.Length);

            // 1) 맵 전체를 깊은 바다(DeepWater)로 초기화 — 외곽 4코너와 해안선이 자연스러운 대양으로 펼쳐짐
            for (int i = 0; i < TotalTiles; i++)
            {
                _tiles[i] = TileTerrain.DeepWater;
                _heights[i] = 0;
            }

            // 2) 중앙 대륙 & 8개 본진 반도 육지 생성 (얕은 바다 해변 테두리 → 평지 육지)
            FillCircle(128, 128, 108, TileTerrain.ShallowWater, 0);
            FillCircle(128, 128, 101, TileTerrain.Ground, 1);

            for (int i = 0; i < HuntersBases.Length; i++)
            {
                var hb = HuntersBases[i];
                // 각 본진 외곽 얕은 해변 + 육지 반도 연결
                FillCircle(hb.MainX, hb.MainY, 29, TileTerrain.ShallowWater, 0);
                FillCircle(hb.MainX, hb.MainY, 26, TileTerrain.Ground, 1);
                FillCapsule(hb.MainX, hb.MainY, 128, 128, 17, TileTerrain.Ground, 1);
            }

            // 3) 8개 진영(본진 + 앞마당) 완전 분리:
            //    외곽 깊은 바다 만(r=126 → r=76) + 내곽 암벽 능선(r=76 → r=47)으로
            //    인접 진영의 본진과 앞마당 사이 측면 직통로를 완전히 차단 → 중앙 광장을 통해서만 러쉬 가능 (정통 헌터 러쉬거리!)
            //    8개 섹터 경계 각도: -67.5° + k * 45° (cos/sin x1000 정수 테이블)
            int[,] sectorDir =
            {
                {  383, -924 }, // 12시-1시 사이
                {  924, -383 }, // 1시-3시 사이
                {  924,  383 }, // 3시-5시 사이
                {  383,  924 }, // 5시-6시 사이
                { -383,  924 }, // 6시-7시 사이
                { -924,  383 }, // 7시-9시 사이
                { -924, -383 }, // 9시-11시 사이
                { -383, -924 }, // 11시-12시 사이
            };
            for (int i = 0; i < 8; i++)
            {
                int dx = sectorDir[i, 0];
                int dy = sectorDir[i, 1];

                // 외곽 바다 만 (r = 126 → r = 74): 본진 반도 사이를 깊은 바다와 얕은 해변으로 분리
                int seaStartX = Clamp(128 + dx * 126 / 1000, 2, Width - 3);
                int seaStartY = Clamp(128 + dy * 126 / 1000, 2, Height - 3);
                int seaEndX = 128 + dx * 74 / 1000;
                int seaEndY = 128 + dy * 74 / 1000;
                FillCapsule(seaStartX, seaStartY, seaEndX, seaEndY, 10, TileTerrain.ShallowWater, 0);
                FillCapsule(seaStartX, seaStartY, seaEndX, seaEndY, 7, TileTerrain.DeepWater, 0);

                // 앞마당 분리 암벽 능선 (r = 76 → r = 47): 인접 앞마당 간 측면 이동 완전 차단 + 앞마당 입구 초크 형성!
                int cliffStartX = 128 + dx * 76 / 1000;
                int cliffStartY = 128 + dy * 76 / 1000;
                int cliffEndX = 128 + dx * 47 / 1000;
                int cliffEndY = 128 + dy * 47 / 1000;
                FillCapsule(cliffStartX, cliffStartY, cliffEndX, cliffEndY, 5, TileTerrain.Obstacle, 3);
                // 앞마당 입구 끝단 바위 곶 (선명한 초크 포인트)
                FillCircle(cliffEndX, cliffEndY, 6, TileTerrain.Obstacle, 3);
            }

            // 5) 정중앙 해협 분지 (얕은 바다 반경 30 + 4대각선 깊은 바다 석호) + 중앙 왕좌 고지대(반경 18) + 4방 경사로
            FillCircle(128, 128, 30, TileTerrain.ShallowWater, 0);
            FillCircle(105, 105, 6, TileTerrain.DeepWater, 0);
            FillCircle(151, 105, 6, TileTerrain.DeepWater, 0);
            FillCircle(105, 151, 6, TileTerrain.DeepWater, 0);
            FillCircle(151, 151, 6, TileTerrain.DeepWater, 0);

            FillCircle(128, 128, 18, TileTerrain.Ground, 2);
            FillCapsule(128, 111, 128, 105, 4, TileTerrain.Ramp, 1); // 북
            FillCapsule(128, 145, 128, 151, 4, TileTerrain.Ramp, 1); // 남
            FillCapsule(111, 128, 105, 128, 4, TileTerrain.Ramp, 1); // 서
            FillCapsule(145, 128, 151, 128, 4, TileTerrain.Ramp, 1); // 동
            // 4방향 경사로 앞 착지 여울목 평지
            FillCircle(128, 101, 5, TileTerrain.Ground, 1);
            FillCircle(128, 155, 5, TileTerrain.Ground, 1);
            FillCircle(101, 128, 5, TileTerrain.Ground, 1);
            FillCircle(155, 128, 5, TileTerrain.Ground, 1);
            FillCircle(128, 128, 11, TileTerrain.Ground, 2);

            // 6) 8개 방사형 고지대 본진 (Level 2, 반경 23) + 중앙 방향 초크 경사로(Ramp) + 앞마당 평지 보장
            for (int i = 0; i < HuntersBases.Length; i++)
            {
                var hb = HuntersBases[i];
                FillCircle(hb.MainX, hb.MainY, 23, TileTerrain.Ground, 2);
                FillCapsule(hb.RampFromX, hb.RampFromY, hb.RampToX, hb.RampToY, 4, TileTerrain.Ramp, 1);
                FillCircle(hb.MainX, hb.MainY, 15, TileTerrain.Ground, 2);
                FillCircle(hb.NatX, hb.NatY, 11, TileTerrain.Ground, 1);
            }

            // 7) 최외곽 2타일은 깊은 바다로 마감 (지도 경계 자연 처리)
            FillRect(0, 0, Width - 1, 1, TileTerrain.DeepWater, 0);
            FillRect(0, Height - 2, Width - 1, Height - 1, TileTerrain.DeepWater, 0);
            FillRect(0, 0, 1, Height - 1, TileTerrain.DeepWater, 0);
            FillRect(Width - 2, 0, Width - 1, Height - 1, TileTerrain.DeepWater, 0);

            ComputeRampVisualHeights();
            BuildSmoothVertexHeights();
            Revision = System.Threading.Interlocked.Increment(ref _globalRevisionSeq);
            NavRevision++;
        }

        public void BuildDefault2v2RiverMap()
        {
            Array.Clear(_buildingBlocked, 0, _buildingBlocked.Length);
            for (int i = 0; i < TotalTiles; i++)
            {
                _tiles[i] = TileTerrain.Ground;
                _heights[i] = 1;
            }

            // 1) 중앙 대규모 얕은 물 분지 (반경 38, 높이 0, 이속 55%) + 4방 깊은 물 호수 포인트
            FillCircle(128, 128, 38, TileTerrain.ShallowWater, 0);
            FillCircle(128, 94, 5, TileTerrain.DeepWater, 0);
            FillCircle(128, 162, 5, TileTerrain.DeepWater, 0);
            FillCircle(94, 128, 5, TileTerrain.DeepWater, 0);
            FillCircle(162, 128, 5, TileTerrain.DeepWater, 0);

            // 2) ★ 정중앙 "왕좌의 고지" (반경 22, Level 2 고지대 — 중앙 멀티 및 대규모 고지대 난전 거점)
            FillCircle(128, 128, 22, TileTerrain.Ground, 2);
            // 4방향 대각선 광폭 경사로 (폭 ~12타일) + 바깥 착지 평지(Level 1)
            FillRampBand(104, 104, 115, 115); // 북서
            FillRampBand(140, 104, 151, 115); // 북동
            FillRampBand(104, 140, 115, 151); // 남서
            FillRampBand(140, 140, 151, 151); // 남동
            FillRect(99, 99, 105, 105, TileTerrain.Ground, 1);
            FillRect(150, 99, 156, 105, TileTerrain.Ground, 1);
            FillRect(99, 150, 105, 156, TileTerrain.Ground, 1);
            FillRect(150, 150, 156, 156, TileTerrain.Ground, 1);

            // 3) ★ 4개 모서리 본영 고지대 요새 (44x44 Level 2 + 중앙/가로채널/세로채널 3방향 광폭 출구!)
            // 북서 P1 요새 (Base: 24,24)
            FillRect(6, 6, 49, 49, TileTerrain.Ground, 2);
            FillRect(41, 41, 52, 52, TileTerrain.Ramp, 1);   // 중앙 대각선 출구
            FillRect(50, 50, 56, 56, TileTerrain.Ground, 1);
            FillRect(47, 22, 52, 34, TileTerrain.Ramp, 1);   // 동쪽 출구 → 앞마당 & 북부 공격 채널
            FillRect(22, 47, 34, 52, TileTerrain.Ramp, 1);   // 남쪽 출구 → 서부 공격 채널 & 서부 멀티

            // 북동 P2 요새 (Base: 232,24)
            FillRect(206, 6, 249, 49, TileTerrain.Ground, 2);
            FillRect(203, 41, 214, 52, TileTerrain.Ramp, 1);
            FillRect(199, 50, 205, 56, TileTerrain.Ground, 1);
            FillRect(203, 22, 208, 34, TileTerrain.Ramp, 1); // 서쪽 출구 → 앞마당 & 북부 공격 채널
            FillRect(221, 47, 233, 52, TileTerrain.Ramp, 1); // 남쪽 출구 → 동부 공격 채널 & 동부 멀티

            // 남서 P3 요새 (Base: 24,232)
            FillRect(6, 206, 49, 249, TileTerrain.Ground, 2);
            FillRect(41, 203, 52, 214, TileTerrain.Ramp, 1);
            FillRect(50, 199, 56, 205, TileTerrain.Ground, 1);
            FillRect(47, 221, 52, 233, TileTerrain.Ramp, 1); // 동쪽 출구 → 앞마당 & 남부 공격 채널
            FillRect(22, 203, 34, 208, TileTerrain.Ramp, 1); // 북쪽 출구 → 서부 공격 채널 & 서부 멀티

            // 남동 P4 요새 (Base: 232,232)
            FillRect(206, 206, 249, 249, TileTerrain.Ground, 2);
            FillRect(203, 203, 214, 214, TileTerrain.Ramp, 1);
            FillRect(199, 199, 205, 205, TileTerrain.Ground, 1);
            FillRect(203, 221, 208, 233, TileTerrain.Ramp, 1); // 서쪽 출구 → 앞마당 & 남부 공격 채널
            FillRect(221, 203, 233, 208, TileTerrain.Ramp, 1); // 북쪽 출구 → 동부 공격 채널 & 동부 멀티

            // 4) ★ 외곽 4방 전략 멀티 고지대 (북/남/서/동 외곽 공격 채널의 요충지, 각 3방향 광폭 경사로!)
            // 북부 중앙 멀티 (128, 26)
            FillRect(114, 11, 141, 38, TileTerrain.Ground, 2);
            FillRect(111, 20, 116, 32, TileTerrain.Ramp, 1); // 서쪽 (P1 앞마당 방향)
            FillRect(139, 20, 144, 32, TileTerrain.Ramp, 1); // 동쪽 (P2 앞마당 방향)
            FillRect(122, 36, 133, 41, TileTerrain.Ramp, 1); // 남쪽 (중앙 방향)

            // 남부 중앙 멀티 (128, 230)
            FillRect(114, 217, 141, 244, TileTerrain.Ground, 2);
            FillRect(111, 223, 116, 235, TileTerrain.Ramp, 1);
            FillRect(139, 223, 144, 235, TileTerrain.Ramp, 1);
            FillRect(122, 214, 133, 219, TileTerrain.Ramp, 1);

            // 서부 중앙 멀티 (26, 128)
            FillRect(11, 114, 38, 141, TileTerrain.Ground, 2);
            FillRect(20, 111, 32, 116, TileTerrain.Ramp, 1); // 북쪽 (P1 서부 채널)
            FillRect(20, 139, 32, 144, TileTerrain.Ramp, 1); // 남쪽 (P3 서부 채널)
            FillRect(36, 122, 41, 133, TileTerrain.Ramp, 1); // 동쪽 (중앙 방향)

            // 동부 중앙 멀티 (230, 128)
            FillRect(217, 114, 244, 141, TileTerrain.Ground, 2);
            FillRect(223, 111, 235, 116, TileTerrain.Ramp, 1);
            FillRect(223, 139, 235, 144, TileTerrain.Ramp, 1);
            FillRect(214, 122, 219, 133, TileTerrain.Ramp, 1);

            // 5) 외곽 채널 ↔ 중앙 분리용 자연 산맥 능선(Level 3) + 호수 (외곽 우회로와 중앙 돌파로를 입체적으로 구분)
            // 북서 사분면
            FillRect(82, 54, 102, 65, TileTerrain.Obstacle, 3);
            FillCircle(106, 70, 6, TileTerrain.DeepWater, 0);
            FillRect(54, 82, 65, 102, TileTerrain.Obstacle, 3);
            FillCircle(70, 106, 6, TileTerrain.DeepWater, 0);

            // 북동 사분면
            FillRect(153, 54, 173, 65, TileTerrain.Obstacle, 3);
            FillCircle(149, 70, 6, TileTerrain.DeepWater, 0);
            FillRect(190, 82, 201, 102, TileTerrain.Obstacle, 3);
            FillCircle(185, 106, 6, TileTerrain.DeepWater, 0);

            // 남서 사분면
            FillRect(82, 190, 102, 201, TileTerrain.Obstacle, 3);
            FillCircle(106, 185, 6, TileTerrain.DeepWater, 0);
            FillRect(54, 153, 65, 173, TileTerrain.Obstacle, 3);
            FillCircle(70, 149, 6, TileTerrain.DeepWater, 0);

            // 남동 사분면
            FillRect(153, 190, 173, 201, TileTerrain.Obstacle, 3);
            FillCircle(149, 185, 6, TileTerrain.DeepWater, 0);
            FillRect(190, 153, 201, 173, TileTerrain.Obstacle, 3);
            FillCircle(185, 149, 6, TileTerrain.DeepWater, 0);

            ComputeRampVisualHeights();
            BuildSmoothVertexHeights();
            Revision++;
            NavRevision++;
        }

        private float GetRawTileVisualHeight(int tx, int ty)
        {
            tx = Clamp(tx, 0, Width - 1);
            ty = Clamp(ty, 0, Height - 1);
            int idx = ty * Width + tx;
            var t = _tiles[idx];
            if (t == TileTerrain.DeepWater) return DeepWaterY;
            if (t == TileTerrain.ShallowWater) return ShallowWaterY;
            if (t == TileTerrain.Ramp) return _rampVisualY[idx];
            if (t == TileTerrain.Obstacle)
            {
                float crag = ((tx * 7 + ty * 13) % 5) * 0.34f;
                return 4.55f + crag;
            }
            return _heights[idx] >= 2 ? Level2HeightM : Level1HeightM;
        }

        /// <summary>렌더링 전용: 129x129 정점 높이맵을 코너 평균 + 2패스 스무딩으로 생성해 자연스러운 곡면 지형을 만듭니다.</summary>
        private void BuildSmoothVertexHeights()
        {
            var temp = new float[VertexWidth * VertexHeight];

            // 1) 각 정점(vx, vz)에 접한 최대 4개 타일의 원시 고도 평균
            for (int vz = 0; vz < VertexHeight; vz++)
            {
                for (int vx = 0; vx < VertexWidth; vx++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int dy = -1; dy <= 0; dy++)
                    {
                        int ty = vz + dy;
                        if (ty < 0 || ty >= Height) continue;
                        for (int dx = -1; dx <= 0; dx++)
                        {
                            int tx = vx + dx;
                            if (tx < 0 || tx >= Width) continue;
                            sum += GetRawTileVisualHeight(tx, ty);
                            cnt++;
                        }
                    }
                    _vertexHeights[vz * VertexWidth + vx] = cnt > 0 ? sum / cnt : 0f;
                }
            }

            // 2) 선택적 스무딩 (경사로 1패스 + 물가/해안선 2패스 부드러운 곡선 스무딩, 평지·고지대·절벽 경계는 선명하게 유지)
            for (int pass = 0; pass < 2; pass++)
            {
                for (int vz = 0; vz < VertexHeight; vz++)
                {
                    for (int vx = 0; vx < VertexWidth; vx++)
                    {
                        int vIdx = vz * VertexWidth + vx;
                        float center = _vertexHeights[vIdx];

                        bool touchesRamp = false;
                        bool touchesWater = false;
                        int minH = 99, maxH = -99;
                        for (int dy = -1; dy <= 0; dy++)
                        {
                            int ty = Clamp(vz + dy, 0, Height - 1);
                            for (int dx = -1; dx <= 0; dx++)
                            {
                                int tx = Clamp(vx + dx, 0, Width - 1);
                                var t = _tiles[ty * Width + tx];
                                int h = _heights[ty * Width + tx];
                                if (h < minH) minH = h;
                                if (h > maxH) maxH = h;
                                if (t == TileTerrain.Ramp) touchesRamp = true;
                                else if (t == TileTerrain.ShallowWater || t == TileTerrain.DeepWater) touchesWater = true;
                            }
                        }
                        bool touchesCliff = (maxH - minH) >= 1 && !touchesWater;

                        float blend = pass == 0
                            ? (touchesRamp ? 0.55f : (touchesWater ? 0.60f : (touchesCliff ? 0.48f : 0f)))
                            : (touchesWater ? 0.55f : (touchesCliff ? 0.32f : 0f));
                        if (blend <= 0f)
                        {
                            temp[vIdx] = center;
                            continue;
                        }

                        float wSum = 0f;
                        float hSum = 0f;
                        for (int oz = -1; oz <= 1; oz++)
                        {
                            int nz = Clamp(vz + oz, 0, Height);
                            for (int ox = -1; ox <= 1; ox++)
                            {
                                int nx = Clamp(vx + ox, 0, Width);
                                float w = (ox == 0 && oz == 0) ? 4f : ((ox == 0 || oz == 0) ? 2f : 1f);
                                hSum += _vertexHeights[nz * VertexWidth + nx] * w;
                                wSum += w;
                            }
                        }
                        float blurred = hSum / wSum;
                        temp[vIdx] = center + (blurred - center) * blend;
                    }
                }
                Array.Copy(temp, _vertexHeights, _vertexHeights.Length);
            }

            // 3) 이동 가능 평지/고지대 내부 정점에 미세한 유기적 굴곡(±0.14m) 추가 (렌더링 전용 · 시뮬레이션 무영향)
            for (int vz = 1; vz < VertexHeight - 1; vz++)
            {
                for (int vx = 1; vx < VertexWidth - 1; vx++)
                {
                    int hRef = _heights[vz * Width + vx];
                    if (hRef < 1 || hRef > 2) continue;
                    bool allSameGround = true;
                    for (int dy = -1; dy <= 0 && allSameGround; dy++)
                    {
                        for (int dx = -1; dx <= 0; dx++)
                        {
                            int tIdx = (vz + dy) * Width + (vx + dx);
                            if (_tiles[tIdx] != TileTerrain.Ground || _heights[tIdx] != hRef)
                            {
                                allSameGround = false;
                                break;
                            }
                        }
                    }
                    if (!allSameGround) continue;
                    float undul = (float)(
                        Math.Sin(vx * 0.23 + vz * 0.17) * 0.085 +
                        Math.Cos(vx * 0.13 - vz * 0.27) * 0.060 +
                        Math.Sin((vx + vz) * 0.41) * 0.028);
                    _vertexHeights[vz * VertexWidth + vx] += undul;
                }
            }
        }

        /// <summary>렌더링 전용: 각 경사로 타일이 평지(0m)에서 고지대(+1.9m)까지 부드럽게 계단식 상승하도록 고도 캐시 계산.</summary>
        private void ComputeRampVisualHeights()
        {
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    int idx = y * Width + x;
                    if (_tiles[idx] != TileTerrain.Ramp)
                    {
                        _rampVisualY[idx] = _heights[idx] >= 2 ? Level2HeightM : Level1HeightM;
                        continue;
                    }

                    int minHighD2 = 9999;
                    int minLowD2 = 9999;
                    for (int dy = -6; dy <= 6; dy++)
                    {
                        int ny = y + dy;
                        if (ny < 0 || ny >= Height) continue;
                        for (int dx = -6; dx <= 6; dx++)
                        {
                            int nx = x + dx;
                            if (nx < 0 || nx >= Width) continue;
                            int nIdx = ny * Width + nx;
                            var nt = _tiles[nIdx];
                            if (nt == TileTerrain.Ramp || nt == TileTerrain.Obstacle) continue;
                            int d2 = dx * dx + dy * dy;
                            if (_heights[nIdx] >= 2)
                            {
                                if (d2 < minHighD2) minHighD2 = d2;
                            }
                            else
                            {
                                if (d2 < minLowD2) minLowD2 = d2;
                            }
                        }
                    }

                    float dHigh = (float)Math.Sqrt(minHighD2);
                    float dLow = (float)Math.Sqrt(minLowD2);
                    float frac = (dLow + dHigh) > 0.01f ? (dLow / (dLow + dHigh)) : 0.5f;
                    // 0.15 ~ 0.88 범위로 클램프해 양끝 경계와 자연스럽게 연결
                    if (frac < 0.15f) frac = 0.15f;
                    if (frac > 0.88f) frac = 0.88f;
                    _rampVisualY[idx] = frac * Level2HeightM;
                }
            }
        }

        private void FillRampBand(int x0, int y0, int x1, int y1)
        {
            FillRect(x0, y0, x1, y1, TileTerrain.Ramp, 1);
        }

        private void FillRect(int x0, int y0, int x1, int y1, TileTerrain terrain, byte height)
        {
            for (int y = Math.Max(0, y0); y <= Math.Min(Height - 1, y1); y++)
            {
                for (int x = Math.Max(0, x0); x <= Math.Min(Width - 1, x1); x++)
                {
                    int idx = y * Width + x;
                    _tiles[idx] = terrain;
                    _heights[idx] = height;
                }
            }
        }

        private void FillCircle(int cx, int cy, int radius, TileTerrain terrain, byte height)
        {
            int r2 = radius * radius;
            for (int y = Math.Max(0, cy - radius); y <= Math.Min(Height - 1, cy + radius); y++)
            {
                int dy = y - cy;
                for (int x = Math.Max(0, cx - radius); x <= Math.Min(Width - 1, cx + radius); x++)
                {
                    int dx = x - cx;
                    if (dx * dx + dy * dy <= r2)
                    {
                        int idx = y * Width + x;
                        _tiles[idx] = terrain;
                        _heights[idx] = height;
                    }
                }
            }
        }

        private void FillCapsule(int x0, int y0, int x1, int y1, int radius, TileTerrain terrain, byte height)
        {
            int steps = Math.Max(1, Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)) * 2);
            for (int i = 0; i <= steps; i++)
            {
                int cx = x0 + (x1 - x0) * i / steps;
                int cy = y0 + (y1 - y0) * i / steps;
                FillCircle(cx, cy, radius, terrain, height);
            }
        }

        public Int2 FindNearestPassableTile(int tx, int ty, int preferredHeight = -1, int biasX = -1, int biasY = -1)
        {
            tx = Clamp(tx, 0, Width - 1);
            ty = Clamp(ty, 0, Height - 1);
            if (IsPassable(tx, ty)) return new Int2(tx, ty);

            bool foundAny = false;
            Int2 bestAny = new Int2(tx, ty);
            int bestAnyBiasD2 = int.MaxValue;

            for (int r = 1; r <= 24; r++)
            {
                bool foundPref = false;
                Int2 bestPref = default;
                int bestPrefBiasD2 = int.MaxValue;

                for (int dy = -r; dy <= r; dy++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                        int nx = tx + dx, ny = ty + dy;
                        if (!IsPassable(nx, ny)) continue;

                        int bd2 = biasX >= 0
                            ? (nx - biasX) * (nx - biasX) + (ny - biasY) * (ny - biasY)
                            : dx * dx + dy * dy;

                        if (preferredHeight >= 0 && GetHeight(nx, ny) == preferredHeight)
                        {
                            if (!foundPref || bd2 < bestPrefBiasD2 || (bd2 == bestPrefBiasD2 && (ny < bestPref.Y || (ny == bestPref.Y && nx < bestPref.X))))
                            {
                                foundPref = true;
                                bestPref = new Int2(nx, ny);
                                bestPrefBiasD2 = bd2;
                            }
                        }

                        if (!foundAny || bd2 < bestAnyBiasD2 || (bd2 == bestAnyBiasD2 && (ny < bestAny.Y || (ny == bestAny.Y && nx < bestAny.X))))
                        {
                            foundAny = true;
                            bestAny = new Int2(nx, ny);
                            bestAnyBiasD2 = bd2;
                        }
                    }
                }

                if (foundPref) return bestPref;
                if (preferredHeight < 0 && foundAny) return bestAny;
            }
            return foundAny ? bestAny : new Int2(tx, ty);
        }

        /// <summary>
        /// 고도·절벽·경사로·건물 점유를 준수하는 이진 최소 힙 기반 결정론적 8방향 A* 길찾기.
        /// 수직 절벽과 건물은 우회하고 경사로(Ramp)를 통해서만 고지대로 오르내립니다.
        /// </summary>
        public bool FindPath(int startXmm, int startYmm, int goalXmm, int goalYmm, List<Int2> outWaypoints)
        {
            AStarCallCount++;
            outWaypoints.Clear();

            int rawSx = Clamp(startXmm / TileSizeMm, 0, Width - 1);
            int rawSy = Clamp(startYmm / TileSizeMm, 0, Height - 1);
            int rawGx = Clamp(goalXmm / TileSizeMm, 0, Width - 1);
            int rawGy = Clamp(goalYmm / TileSizeMm, 0, Height - 1);

            var start = FindNearestPassableTile(rawSx, rawSy, GetHeight(rawSx, rawSy), rawGx, rawGy);
            var goal = FindNearestPassableTile(rawGx, rawGy, GetHeight(rawGx, rawGy), start.X, start.Y);

            if (start == goal)
            {
                outWaypoints.Add(goal);
                return true;
            }

            _currentStamp++;
            if (_currentStamp == int.MaxValue)
            {
                Array.Clear(_visitStamp, 0, _visitStamp.Length);
                Array.Clear(_closedStamp, 0, _closedStamp.Length);
                _currentStamp = 1;
            }
            int stamp = _currentStamp;

            int startIdx = start.Y * Width + start.X;
            int goalIdx = goal.Y * Width + goal.X;

            _heapCount = 0;
            _visitStamp[startIdx] = stamp;
            _gScore[startIdx] = 0;
            _fScore[startIdx] = Heuristic(start.X, start.Y, goal.X, goal.Y);
            _cameFrom[startIdx] = -1;
            HeapPush(startIdx);

            int bestIdx = startIdx;
            int bestH = _fScore[startIdx];
            int iterations = 0;

            while (_heapCount > 0 && iterations++ < TotalTiles)
            {
                int cur = HeapPop();
                if (_closedStamp[cur] == stamp) continue;
                _closedStamp[cur] = stamp;

                if (cur == goalIdx)
                {
                    ReconstructPath(goalIdx, outWaypoints);
                    return true;
                }

                int cx = cur % Width;
                int cy = cur / Width;
                int curG = _gScore[cur];

                for (int d = 0; d < 8; d++)
                {
                    int nx = cx + DirX[d];
                    int ny = cy + DirY[d];
                    if (!CanStepBetween(cx, cy, nx, ny)) continue;

                    bool diag = d >= 4;
                    if (diag && (!CanStepBetween(cx, cy, nx, cy) || !CanStepBetween(nx, cy, nx, ny) ||
                                 !CanStepBetween(cx, cy, cx, ny) || !CanStepBetween(cx, ny, nx, ny)))
                        continue;

                    int nIdx = ny * Width + nx;
                    if (_closedStamp[nIdx] == stamp) continue;

                    bool shallow = _tiles[nIdx] == TileTerrain.ShallowWater;
                    int stepCost = diag ? (shallow ? 26 : 14) : (shallow ? 18 : 10);
                    int tentativeG = curG + stepCost;

                    if (_visitStamp[nIdx] != stamp || tentativeG < _gScore[nIdx])
                    {
                        _cameFrom[nIdx] = cur;
                        _gScore[nIdx] = tentativeG;
                        int h = Heuristic(nx, ny, goal.X, goal.Y);
                        _fScore[nIdx] = tentativeG + h;
                        _visitStamp[nIdx] = stamp;
                        HeapPush(nIdx);

                        if (h < bestH)
                        {
                            bestH = h;
                            bestIdx = nIdx;
                        }
                    }
                }
            }

            if (bestIdx != startIdx)
            {
                ReconstructPath(bestIdx, outWaypoints);
                return true;
            }
            return false;
        }

        private bool IsBetter(int idxA, int idxB)
        {
            int fa = _fScore[idxA];
            int fb = _fScore[idxB];
            return fa < fb || (fa == fb && idxA < idxB);
        }

        private void HeapPush(int tileIdx)
        {
            if (_heapCount >= _heap.Length) return;
            int i = _heapCount++;
            _heap[i] = tileIdx;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (IsBetter(_heap[i], _heap[parent]))
                {
                    int tmp = _heap[i]; _heap[i] = _heap[parent]; _heap[parent] = tmp;
                    i = parent;
                }
                else break;
            }
        }

        private int HeapPop()
        {
            int top = _heap[0];
            int last = _heap[--_heapCount];
            if (_heapCount == 0) return top;
            _heap[0] = last;
            int i = 0;
            while (true)
            {
                int l = (i << 1) + 1;
                int r = l + 1;
                int smallest = i;
                if (l < _heapCount && IsBetter(_heap[l], _heap[smallest])) smallest = l;
                if (r < _heapCount && IsBetter(_heap[r], _heap[smallest])) smallest = r;
                if (smallest == i) break;
                int tmp = _heap[i]; _heap[i] = _heap[smallest]; _heap[smallest] = tmp;
                i = smallest;
            }
            return top;
        }

        private void ReconstructPath(int endIdx, List<Int2> outWaypoints)
        {
            int cur = endIdx;
            while (cur >= 0 && _cameFrom[cur] >= 0)
            {
                outWaypoints.Add(new Int2(cur % Width, cur / Width));
                cur = _cameFrom[cur];
            }
            outWaypoints.Reverse();
        }

        private static int Heuristic(int ax, int ay, int bx, int by)
        {
            int dx = Math.Abs(ax - bx);
            int dy = Math.Abs(ay - by);
            int min = dx < dy ? dx : dy;
            int max = dx > dy ? dx : dy;
            return min * 14 + (max - min) * 10;
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);
    }
}
