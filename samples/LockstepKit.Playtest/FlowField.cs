using System;
using System.Collections.Generic;

namespace LockstepKit.Playtest
{
    /// <summary>
    /// 단일 목적지 타일에 대한 256x256 8방향 정수 Flow Field 슬롯 (64 KB).
    /// - 0..7: TerrainMap.DirX / DirY 인덱스
    /// - 254 (DirGoal): 목표 타일 도달
    /// - 255 (DirNone): 통행 불가 / 미도달
    /// </summary>
    public sealed class FlowFieldSlot
    {
        public const byte DirGoal = 254;
        public const byte DirNone = 255;

        // 8방향 정수 단위 벡터 (길이 1000 기준: 직선 ±1000, 대각선 ±707)
        private static readonly int[] VecX = { 1000, -1000, 0, 0, 707, 707, -707, -707 };
        private static readonly int[] VecY = { 0, 0, 1000, -1000, 707, -707, 707, -707 };

        public readonly byte[] Directions = new byte[TerrainMap.TotalTiles];
        public int GoalX;
        public int GoalY;
        public int GoalTileIdx;
        public int LastUsedTick;
        public bool Valid;

        public byte GetDirection(int tx, int ty)
        {
            if ((uint)tx >= (uint)TerrainMap.Width || (uint)ty >= (uint)TerrainMap.Height)
                return DirNone;
            return Directions[ty * TerrainMap.Width + tx];
        }

        /// <summary>
        /// 타일 중심 흡인(+500)을 없애고 주변 2x2 타일의 방향 벡터를 100% 정수 이중선형 보간합니다.
        /// 절벽 경계나 건물 점유 타일은 보간에서 제외해 안전한 연속 방향 벡터(길이 ~1000)를 반환합니다.
        /// </summary>
        public bool SampleBlendedVector(TerrainMap terrain, int xMm, int yMm, out int outVx, out int outVy)
        {
            const int W = TerrainMap.Width;
            const int H = TerrainMap.Height;

            int curTx = xMm / TerrainMap.TileSizeMm;
            int curTy = yMm / TerrainMap.TileSizeMm;
            if (curTx < 0) curTx = 0; else if (curTx >= W) curTx = W - 1;
            if (curTy < 0) curTy = 0; else if (curTy >= H) curTy = H - 1;

            byte curDir = Directions[curTy * W + curTx];
            if (curDir >= 8)
            {
                outVx = 0;
                outVy = 0;
                return false;
            }

            int cx = xMm - 500;
            int cy = yMm - 500;
            if (cx < 0) cx = 0;
            if (cy < 0) cy = 0;

            int tx0 = cx / TerrainMap.TileSizeMm;
            int ty0 = cy / TerrainMap.TileSizeMm;
            if (tx0 >= W - 1) tx0 = W - 2;
            if (ty0 >= H - 1) ty0 = H - 2;

            int fx = cx - tx0 * TerrainMap.TileSizeMm;
            int fy = cy - ty0 * TerrainMap.TileSizeMm;
            if (fx < 0) fx = 0; else if (fx > 1000) fx = 1000;
            if (fy < 0) fy = 0; else if (fy > 1000) fy = 1000;

            int w00 = (1000 - fx) * (1000 - fy) / 1000;
            int w10 = fx * (1000 - fy) / 1000;
            int w01 = (1000 - fx) * fy / 1000;
            int w11 = fx * fy / 1000;

            int curH = terrain.GetHeight(curTx, curTy);
            bool curRamp = terrain.GetTile(curTx, curTy) == TileTerrain.Ramp;

            long sumX = 0, sumY = 0, sumW = 0;
            AccumSample(terrain, tx0, ty0, w00, curH, curRamp, ref sumX, ref sumY, ref sumW);
            AccumSample(terrain, tx0 + 1, ty0, w10, curH, curRamp, ref sumX, ref sumY, ref sumW);
            AccumSample(terrain, tx0, ty0 + 1, w01, curH, curRamp, ref sumX, ref sumY, ref sumW);
            AccumSample(terrain, tx0 + 1, ty0 + 1, w11, curH, curRamp, ref sumX, ref sumY, ref sumW);

            if (sumW <= 0)
            {
                outVx = VecX[curDir];
                outVy = VecY[curDir];
                return true;
            }

            int vx = (int)(sumX / sumW);
            int vy = (int)(sumY / sumW);
            // 상쇄로 너무 작아졌으면 현재 타일 방향을 안전 폴백
            if (vx * vx + vy * vy < 90_000)
            {
                outVx = VecX[curDir];
                outVy = VecY[curDir];
                return true;
            }

            outVx = vx;
            outVy = vy;
            return true;
        }

        private void AccumSample(
            TerrainMap terrain, int tx, int ty, int weight,
            int curH, bool curRamp,
            ref long sumX, ref long sumY, ref long sumW)
        {
            if (weight <= 0) return;
            byte d = Directions[ty * TerrainMap.Width + tx];
            if (d >= 8) return;
            // 절벽 너머 타일은 보간 제외 (경사로나 동일 고도/수면-평지 경계만 블렌딩)
            int h = terrain.GetHeight(tx, ty);
            if (h != curH && !(h <= 1 && curH <= 1) && !curRamp && terrain.GetTile(tx, ty) != TileTerrain.Ramp)
                return;

            sumX += (long)VecX[d] * weight;
            sumY += (long)VecY[d] * weight;
            sumW += weight;
        }
    }

    /// <summary>
    /// 100% 정수 결정론 · Zero-GC 풀링 기반 Flow Field 캐시 (256x256).
    /// - 역방향 Dial's Bucket Queue Dijkstra (32-버킷 O(1) push/pop, 단일 패스 방향 확정):
    ///   지형(고도·절벽·경사로·얕은 물)과 정적 건물 점유를 반영한 정수 최단 거리 + 낮은 방향 인덱스 타이브레이크로
    ///   큐 팝 순서와 무관하게 100% 유일·결정론적인 8방향 방향장을 단일 패스로 고속 생성합니다.
    /// - UI/렌더링은 반드시 비생성 읽기 전용 <see cref="Peek"/> / <see cref="PeekMostRecent"/>만 호출합니다.
    /// </summary>
    public sealed class FlowFieldCache
    {
        public const int MaxSlots = 48;
        private const int BucketCount = 32; // > 최대 간선 비용(26), 2의 거듭제곱 비트마스크
        private const int BucketMask = BucketCount - 1;

        private readonly TerrainMap _terrain;
        private readonly FlowFieldSlot[] _slots = new FlowFieldSlot[MaxSlots];
        private readonly Dictionary<int, int> _goalToSlot = new Dictionary<int, int>(MaxSlots * 2);

        // 재사용 Dijkstra 통합 비용장 + 버킷 연결 리스트 버퍼 (Zero-GC)
        private readonly int[] _dist = new int[TerrainMap.TotalTiles];
        private readonly int[] _visitStamp = new int[TerrainMap.TotalTiles];
        private readonly int[] _bucketHead = new int[BucketCount];
        private readonly int[] _nextInBucket = new int[TerrainMap.TotalTiles];
        private readonly int[] _prevInBucket = new int[TerrainMap.TotalTiles];
        private readonly int[] _inBucketIdx = new int[TerrainMap.TotalTiles];
        private int _currentStamp;
        private int _cachedNavRevision = -1;
        private int _lastBuiltSlotIndex = -1;

        // 진단 전용 카운터 (시뮬레이션 분기·해시 사용 금지)
        public int BuildCount { get; private set; }
        public int CacheHits { get; private set; }
        public int ActiveSlotCount => _goalToSlot.Count;

        public FlowFieldCache(TerrainMap terrain)
        {
            _terrain = terrain;
            for (int i = 0; i < MaxSlots; i++)
                _slots[i] = new FlowFieldSlot();
        }

        public void Clear(bool resetStats = false)
        {
            _goalToSlot.Clear();
            for (int i = 0; i < MaxSlots; i++)
                _slots[i].Valid = false;
            _cachedNavRevision = _terrain.NavRevision;
            _lastBuiltSlotIndex = -1;
            if (resetStats)
            {
                BuildCount = 0;
                CacheHits = 0;
            }
        }

        private void SyncNavRevision()
        {
            if (_cachedNavRevision != _terrain.NavRevision)
                Clear(resetStats: false);
        }

        /// <summary>시뮬레이션 전용: 목적지 타일에 대한 Flow Field를 조회하거나 결정론적으로 생성합니다.</summary>
        public FlowFieldSlot GetOrBuild(int goalTx, int goalTy, int simTick)
        {
            SyncNavRevision();

            var snapped = _terrain.FindNearestPassableTile(goalTx, goalTy);
            int gx = snapped.X;
            int gy = snapped.Y;
            int goalIdx = gy * TerrainMap.Width + gx;

            if (_goalToSlot.TryGetValue(goalIdx, out int existingIdx))
            {
                var existing = _slots[existingIdx];
                if (existing.Valid)
                {
                    existing.LastUsedTick = simTick;
                    CacheHits++;
                    return existing;
                }
            }

            // 빈 슬롯 우선, 가득 찼으면 결정론적 LRU (가장 오래된 LastUsedTick, 동률 시 낮은 슬롯 인덱스)
            int slotIdx = -1;
            int oldestTick = int.MaxValue;
            for (int i = 0; i < MaxSlots; i++)
            {
                if (!_slots[i].Valid)
                {
                    slotIdx = i;
                    break;
                }
                if (_slots[i].LastUsedTick < oldestTick)
                {
                    oldestTick = _slots[i].LastUsedTick;
                    slotIdx = i;
                }
            }

            var slot = _slots[slotIdx];
            if (slot.Valid)
                _goalToSlot.Remove(slot.GoalTileIdx);

            BuildSlot(slot, gx, gy, goalIdx, simTick);
            _goalToSlot[goalIdx] = slotIdx;
            _lastBuiltSlotIndex = slotIdx;
            BuildCount++;
            return slot;
        }

        /// <summary>렌더링/UI 전용 비생성 읽기: 캐시를 절대 변경하지 않습니다 (Desync 방지).</summary>
        public FlowFieldSlot Peek(int goalTx, int goalTy)
        {
            if (_cachedNavRevision != _terrain.NavRevision) return null;
            if ((uint)goalTx >= (uint)TerrainMap.Width || (uint)goalTy >= (uint)TerrainMap.Height) return null;
            int goalIdx = goalTy * TerrainMap.Width + goalTx;
            if (_goalToSlot.TryGetValue(goalIdx, out int slotIdx) && _slots[slotIdx].Valid)
                return _slots[slotIdx];
            return null;
        }

        /// <summary>렌더링/UI 전용 비생성 읽기: 가장 최근 생성된 유효 Flow Field를 반환합니다.</summary>
        public FlowFieldSlot PeekMostRecent()
        {
            if (_cachedNavRevision != _terrain.NavRevision) return null;
            if (_lastBuiltSlotIndex >= 0 && _lastBuiltSlotIndex < MaxSlots && _slots[_lastBuiltSlotIndex].Valid)
                return _slots[_lastBuiltSlotIndex];
            for (int i = 0; i < MaxSlots; i++)
                if (_slots[i].Valid) return _slots[i];
            return null;
        }

        private static bool IsPassableRaw(TileTerrain[] tiles, byte[] blocked, int idx)
        {
            if (blocked[idx] != 0) return false;
            var t = tiles[idx];
            return t == TileTerrain.Ground || t == TileTerrain.ShallowWater || t == TileTerrain.Ramp;
        }

        private static bool CanStepTerrainRaw(TileTerrain[] tiles, byte[] heights, int aIdx, int bIdx)
        {
            int ha = heights[aIdx];
            int hb = heights[bIdx];
            if (ha == hb) return true;
            if (ha <= 1 && hb <= 1) return true;
            int diff = ha - hb;
            if (diff == 1 || diff == -1)
                return tiles[aIdx] == TileTerrain.Ramp || tiles[bIdx] == TileTerrain.Ramp;
            return false;
        }

        private void BuildSlot(FlowFieldSlot slot, int gx, int gy, int goalIdx, int simTick)
        {
            const int W = TerrainMap.Width;
            const int H = TerrainMap.Height;

            var tiles = _terrain.RawTiles;
            var heights = _terrain.RawHeights;
            var blocked = _terrain.RawBuildingBlocked;
            var dirX = TerrainMap.DirX;
            var dirY = TerrainMap.DirY;
            var oppDir = TerrainMap.OppDir;
            var dirs = slot.Directions;

            Array.Fill(dirs, FlowFieldSlot.DirNone);

            _currentStamp++;
            if (_currentStamp == int.MaxValue)
            {
                Array.Clear(_visitStamp, 0, _visitStamp.Length);
                _currentStamp = 1;
            }
            int stamp = _currentStamp;

            for (int b = 0; b < BucketCount; b++)
                _bucketHead[b] = -1;

            // 단일 패스 역방향 Dial's Bucket Queue Dijkstra:
            // 팝되는 u의 최단거리 du는 확정값이므로, 모든 이웃 v에 대해 (nd < _dist[v] || (nd == _dist[v] && stepDir < dirs[v]))
            // 조건으로 방향까지 즉시 확정 → 큐 팝 순서와 무관하게 수학적으로 유일·결정론적이며 Pass 2 생략으로 2배+ 고속!
            _visitStamp[goalIdx] = stamp;
            _dist[goalIdx] = 0;
            _inBucketIdx[goalIdx] = -1;
            dirs[goalIdx] = FlowFieldSlot.DirGoal;
            BucketPush(0, goalIdx);
            int remainingInBuckets = 1;
            int curDist = 0;

            while (remainingInBuckets > 0)
            {
                int bIdx = curDist & BucketMask;
                while (_bucketHead[bIdx] < 0)
                {
                    curDist++;
                    bIdx = curDist & BucketMask;
                }

                int uIdx = BucketPop(bIdx);
                remainingInBuckets--;

                int ux = uIdx % W;
                int uy = uIdx / W;
                int du = _dist[uIdx];
                bool uShallow = tiles[uIdx] == TileTerrain.ShallowWater;

                for (int d = 0; d < 8; d++)
                {
                    int vx = ux + dirX[d];
                    int vy = uy + dirY[d];
                    if ((uint)vx >= (uint)W || (uint)vy >= (uint)H) continue;

                    int vIdx = vy * W + vx;
                    if (!IsPassableRaw(tiles, blocked, vIdx)) continue;
                    if (!CanStepTerrainRaw(tiles, heights, vIdx, uIdx)) continue;

                    bool diag = d >= 4;
                    if (diag)
                    {
                        int hIdx = vy * W + ux; // (ux, vy)
                        int kIdx = uy * W + vx; // (vx, uy)
                        if (!IsPassableRaw(tiles, blocked, hIdx) || !IsPassableRaw(tiles, blocked, kIdx)) continue;
                        if (!CanStepTerrainRaw(tiles, heights, vIdx, hIdx) || !CanStepTerrainRaw(tiles, heights, hIdx, uIdx) ||
                            !CanStepTerrainRaw(tiles, heights, vIdx, kIdx) || !CanStepTerrainRaw(tiles, heights, kIdx, uIdx))
                            continue;
                    }

                    int stepCost = diag ? (uShallow ? 26 : 14) : (uShallow ? 18 : 10);
                    int nd = du + stepCost;
                    byte stepDir = oppDir[d]; // v → u 방향

                    if (_visitStamp[vIdx] != stamp)
                    {
                        _visitStamp[vIdx] = stamp;
                        _dist[vIdx] = nd;
                        dirs[vIdx] = stepDir;
                        _inBucketIdx[vIdx] = -1;
                        BucketPush(nd & BucketMask, vIdx);
                        remainingInBuckets++;
                    }
                    else
                    {
                        int oldD = _dist[vIdx];
                        if (nd < oldD)
                        {
                            int oldB = _inBucketIdx[vIdx];
                            if (oldB >= 0)
                            {
                                BucketRemove(oldB, vIdx);
                                remainingInBuckets--;
                            }
                            _dist[vIdx] = nd;
                            dirs[vIdx] = stepDir;
                            BucketPush(nd & BucketMask, vIdx);
                            remainingInBuckets++;
                        }
                        else if (nd == oldD && stepDir < dirs[vIdx])
                        {
                            // 동일 최단 비용 동률 시 낮은 방향 인덱스 우선 (큐 순서 독립 결정론 보장)
                            dirs[vIdx] = stepDir;
                        }
                    }
                }
            }

            slot.GoalX = gx;
            slot.GoalY = gy;
            slot.GoalTileIdx = goalIdx;
            slot.LastUsedTick = simTick;
            slot.Valid = true;
        }

        private void BucketPush(int bIdx, int nodeIdx)
        {
            int head = _bucketHead[bIdx];
            _prevInBucket[nodeIdx] = -1;
            _nextInBucket[nodeIdx] = head;
            if (head >= 0) _prevInBucket[head] = nodeIdx;
            _bucketHead[bIdx] = nodeIdx;
            _inBucketIdx[nodeIdx] = bIdx;
        }

        private int BucketPop(int bIdx)
        {
            int head = _bucketHead[bIdx];
            int next = _nextInBucket[head];
            _bucketHead[bIdx] = next;
            if (next >= 0) _prevInBucket[next] = -1;
            _nextInBucket[head] = -1;
            _prevInBucket[head] = -1;
            _inBucketIdx[head] = -1;
            return head;
        }

        private void BucketRemove(int bIdx, int nodeIdx)
        {
            int prev = _prevInBucket[nodeIdx];
            int next = _nextInBucket[nodeIdx];
            if (prev >= 0) _nextInBucket[prev] = next;
            else _bucketHead[bIdx] = next;
            if (next >= 0) _prevInBucket[next] = prev;
            _nextInBucket[nodeIdx] = -1;
            _prevInBucket[nodeIdx] = -1;
            _inBucketIdx[nodeIdx] = -1;
        }
    }
}
