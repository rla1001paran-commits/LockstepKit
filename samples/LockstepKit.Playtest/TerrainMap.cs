using System;
using System.Collections.Generic;
using LockstepKit.Core;

namespace LockstepKit.Playtest
{
    public enum TileTerrain : byte
    {
        Ground = 0,
        ShallowWater = 1, // 이동 가능 · 이속 55% 감속
        DeepWater = 2,    // 통행 불가
        Obstacle = 3,     // 바위/절벽 산봉우리 · 통행 불가
        Ramp = 4,         // 고지대 ↔ 평지 연결 경사로 (통행 가능)
    }

    /// <summary>
    /// 128x128 (16,384타일) 고도(Elevation)·절벽·경사로 지원 결정론적 RTS 지형맵 + 이진 최소 힙 A*.
    /// - 높이 레벨: 0(수면/분지), 1(기본 평지 0m), 2(고지대 언덕 +1.8m), 3(절벽/암벽 산봉우리)
    /// - 높이 차이가 나는 인접 타일은 경사로(Ramp)가 연결된 경우에만 통과할 수 있습니다 (절벽 우회 강제).
    /// </summary>
    public sealed class TerrainMap
    {
        public const int Width = 128;
        public const int Height = 128;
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

        public int Revision { get; private set; }

        private static readonly int[] DirX = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] DirY = { 0, 0, 1, -1, 1, -1, 1, -1 };

        public TerrainMap()
        {
            BuildDefault2v2RiverMap();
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
                        if (_buildingBlocked[idx] < 255) _buildingBlocked[idx]++;
                    }
                    else
                    {
                        if (_buildingBlocked[idx] > 0) _buildingBlocked[idx]--;
                    }
                }
            }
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
        /// 128x128 입체 고지대 중앙 난전 아레나:
        /// - 4개 모서리 본영: Level 2 고지대 요새(+1.9m) + 중앙 방향 넓은 경사로(Ramp)
        /// - 정중앙 (64,64): 얕은 물 분지(-0.15m) 한가운데 솟아오른 Level 2 "왕좌의 고지"(+1.9m) + 4방향 대각선 경사로!
        /// - 외곽 4방: 깊은 물 해자(-0.55m) + 측면 고지대 포대 언덕 + 3D 산악 절벽(Obstacle)
        /// </summary>
        public void BuildDefault2v2RiverMap()
        {
            Array.Clear(_buildingBlocked, 0, _buildingBlocked.Length);
            for (int i = 0; i < TotalTiles; i++)
            {
                _tiles[i] = TileTerrain.Ground;
                _heights[i] = 1;
            }

            // 1) 외곽 북·남·서·동 깊은 물 해자 (높이 0, 통행 불가)
            FillRect(46, 0, 81, 24, TileTerrain.DeepWater, 0);
            FillRect(46, 103, 81, 127, TileTerrain.DeepWater, 0);
            FillRect(0, 48, 21, 79, TileTerrain.DeepWater, 0);
            FillRect(106, 48, 127, 79, TileTerrain.DeepWater, 0);

            // 해자 끝단 얕은 물 모래톱 (높이 0, 이속 55%)
            FillRect(52, 25, 75, 29, TileTerrain.ShallowWater, 0);
            FillRect(52, 98, 75, 102, TileTerrain.ShallowWater, 0);
            FillRect(22, 54, 27, 73, TileTerrain.ShallowWater, 0);
            FillRect(100, 54, 105, 73, TileTerrain.ShallowWater, 0);

            // 2) 중앙 대규모 얕은 물 분지 (반경 25, 높이 0, 이속 55% 감속)
            FillCircle(64, 64, 25, TileTerrain.ShallowWater, 0);

            // 분지 내 4방 작은 깊은 물 웅덩이 (국지적 우회)
            FillCircle(64, 42, 4, TileTerrain.DeepWater, 0);
            FillCircle(64, 86, 4, TileTerrain.DeepWater, 0);
            FillCircle(42, 64, 4, TileTerrain.DeepWater, 0);
            FillCircle(86, 64, 4, TileTerrain.DeepWater, 0);

            // 3) ★ 정중앙 "왕좌의 고지" (반경 14, Level 2 고지대 +1.9m — 넓은 고지대 난전 아레나!)
            FillCircle(64, 64, 14, TileTerrain.Ground, 2);
            // 중앙 고지로 올라가는 4방향 대각선 광폭 경사로 (폭 ~9타일 — 병목 없이 대부대 진입!)
            FillRampBand(49, 49, 57, 57); // 북서 광폭 경사로 (P1 진입)
            FillRampBand(70, 49, 78, 57); // 북동 광폭 경사로 (P2 진입)
            FillRampBand(49, 70, 57, 78); // 남서 광폭 경사로 (P3 진입)
            FillRampBand(70, 70, 78, 78); // 남동 광폭 경사로 (P4 진입)
            // 경사로 바깥 착지 평지(Level 1) 확보
            FillRect(46, 46, 51, 51, TileTerrain.Ground, 1);
            FillRect(76, 46, 81, 51, TileTerrain.Ground, 1);
            FillRect(46, 76, 51, 81, TileTerrain.Ground, 1);
            FillRect(76, 76, 81, 81, TileTerrain.Ground, 1);

            // 4) ★ 4개 모서리 본영 고지대 요새 (Level 2 고지대 + 중앙 광폭 경사로 + 멀티 방향 보조 경사로 2출구!)
            // 북서 P1 요새
            FillRect(4, 4, 29, 29, TileTerrain.Ground, 2);
            FillRect(22, 22, 32, 32, TileTerrain.Ramp, 1);
            FillRect(29, 29, 36, 36, TileTerrain.Ground, 1);
            FillRect(12, 28, 20, 31, TileTerrain.Ramp, 1); // 남쪽 서부 멀티 직통 경사로
            // 북동 P2 요새
            FillRect(98, 4, 123, 29, TileTerrain.Ground, 2);
            FillRect(95, 22, 105, 32, TileTerrain.Ramp, 1);
            FillRect(91, 29, 98, 36, TileTerrain.Ground, 1);
            FillRect(107, 28, 115, 31, TileTerrain.Ramp, 1); // 남쪽 동부 멀티 직통 경사로
            // 남서 P3 요새
            FillRect(4, 98, 29, 123, TileTerrain.Ground, 2);
            FillRect(22, 95, 32, 105, TileTerrain.Ramp, 1);
            FillRect(29, 91, 36, 98, TileTerrain.Ground, 1);
            FillRect(12, 96, 20, 99, TileTerrain.Ramp, 1); // 북쪽 서부 멀티 직통 경사로
            // 남동 P4 요새
            FillRect(98, 98, 123, 123, TileTerrain.Ground, 2);
            FillRect(95, 95, 105, 105, TileTerrain.Ramp, 1);
            FillRect(91, 91, 98, 98, TileTerrain.Ground, 1);
            FillRect(107, 96, 115, 99, TileTerrain.Ramp, 1); // 북쪽 동부 멀티 직통 경사로

            // 5) 서·동 중부 전략 포대/멀티 언덕 (Level 2 고지대 + 북·남·중앙 3방향 넓은 경사로!)
            FillRect(29, 55, 37, 72, TileTerrain.Ground, 2);
            FillRect(36, 59, 39, 68, TileTerrain.Ramp, 1); // 중앙 방향
            FillRect(30, 53, 36, 56, TileTerrain.Ramp, 1); // 북쪽 P1 직통
            FillRect(30, 71, 36, 74, TileTerrain.Ramp, 1); // 남쪽 P3 직통

            FillRect(90, 55, 98, 72, TileTerrain.Ground, 2);
            FillRect(88, 59, 91, 68, TileTerrain.Ramp, 1); // 중앙 방향
            FillRect(91, 53, 97, 56, TileTerrain.Ramp, 1); // 북쪽 P2 직통
            FillRect(91, 71, 97, 74, TileTerrain.Ramp, 1); // 남쪽 P4 직통

            // 6) 외곽 산악 절벽 바위 (Level 3, 통행 불가 — 메인 진군로·멀티 통로를 막지 않는 3D 랜드마크 배치)
            FillRect(40, 14, 44, 21, TileTerrain.Obstacle, 3);
            FillRect(6, 40, 11, 44, TileTerrain.Obstacle, 3);
            FillRect(83, 14, 87, 21, TileTerrain.Obstacle, 3);
            FillRect(116, 40, 121, 44, TileTerrain.Obstacle, 3);
            FillRect(40, 106, 44, 113, TileTerrain.Obstacle, 3);
            FillRect(6, 83, 11, 87, TileTerrain.Obstacle, 3);
            FillRect(83, 106, 87, 113, TileTerrain.Obstacle, 3);
            FillRect(116, 83, 121, 87, TileTerrain.Obstacle, 3);

            ComputeRampVisualHeights();
            BuildSmoothVertexHeights();
            Revision++;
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

            // 2) 1패스 선택적 스무딩 (경사로와 물가 경사만 부드럽게 연결, 평지·고지대·절벽 경계는 선명하게 유지)
            for (int vz = 0; vz < VertexHeight; vz++)
            {
                for (int vx = 0; vx < VertexWidth; vx++)
                {
                    int vIdx = vz * VertexWidth + vx;
                    float center = _vertexHeights[vIdx];

                    bool touchesRamp = false;
                    bool touchesWater = false;
                    for (int dy = -1; dy <= 0; dy++)
                    {
                        int ty = Clamp(vz + dy, 0, Height - 1);
                        for (int dx = -1; dx <= 0; dx++)
                        {
                            int tx = Clamp(vx + dx, 0, Width - 1);
                            var t = _tiles[ty * Width + tx];
                            if (t == TileTerrain.Ramp) touchesRamp = true;
                            else if (t == TileTerrain.ShallowWater || t == TileTerrain.DeepWater) touchesWater = true;
                        }
                    }

                    float blend = touchesRamp ? 0.55f : (touchesWater ? 0.25f : 0f);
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
