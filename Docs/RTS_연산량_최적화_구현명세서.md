# RTS 락스텝 연산량 최적화 구현 명세서
> **대상 규모**: `360×360` 타일 (129,600타일) · `4:4` (8인, 후반 총 `800~1,200`유닛) · `20Hz` 결정론 락스텝  
> **설계 원칙**: 기존 게임의 이동 감각·밸런스·스냅샷 포맷을 최대한 유지하면서 **GC 할당 0 · Desync 0 · 틱 시뮬레이션 5~10ms 이내** 달성

---

## 1. 개요 및 적용 우선순위

| 순서 | 최적화 항목 | 핵심 대상 | 기대 개선 (360×360 · 800유닛 기준) | 스냅샷/리플레이 영향 |
| :-: | :--- | :--- | :--- | :--- |
| **1** | **A* 세대 스탬프 (Generation Stamp)** | `FindPath` 배열 초기화 & GC | 초기화·GC 비용 **~99% 제거** (0 B/call) | **영향 없음** (경로 100% 동일) |
| **2** | **A* 정수 이진 최소 힙 (`DecreaseKey` 포함)** | `FindPath` 오픈셋 탐색 | 장거리 탐색 **20~50배** 가속 (`25~60ms → 0.8~2.5ms`) | 동점 타일 탐색 순서만 변경 (스냅샷 불변) |
| **3** | **고정 배열 공간 해시 그리드 (Spatial Grid)** | `FindNearestEnemy`, `ApplySeparation`, 범위 탐색 | `O(N²) → O(N)` **15~40배** 가속 (`15~35ms → 0.5~1.5ms`) | **스냅샷 불변** (매 틱 재구축, ID 타이브레이크로 결과 동일) |

---

## 2. 명세 1 — A* 세대 스탬프 (Zero-GC · O(1) 초기화)

### 2.1 목적
`360×360 = 129,600` 타일 맵에서 `FindPath()`를 호출할 때마다 `Array.Clear()`(호출당 약 1.5MB 메모리 초기화) 또는 `HashSet`/`Dictionary` 할당이 발생하면, 틱당 수십 회 호출 시 심각한 CPU 낭비와 GC 멈춤(Stutter)이 발생합니다.

### 2.2 자료구조 규격
길찾기 인스턴스 생성 시 **1회만 고정 할당**하여 재사용합니다.

```csharp
public const int TotalTiles = Width * Height; // 360 * 360 = 129,600

private readonly int[] _gScore      = new int[TotalTiles]; // 518 KB
private readonly int[] _fScore      = new int[TotalTiles]; // 518 KB
private readonly int[] _cameFrom    = new int[TotalTiles]; // 518 KB
private readonly int[] _visitStamp  = new int[TotalTiles]; // 518 KB (Open 진입 여부)
private readonly int[] _closedStamp = new int[TotalTiles]; // 518 KB (Closed 확정 여부)
private int _currentStamp = 0;
```
> 총 상주 메모리: 약 **2.6 MB** (이후 런타임 GC 할당 **0 bytes**)

### 2.3 동작 규칙
1. `FindPath` 진입 시 `_currentStamp++`만 수행하여 이전 탐색 결과를 논리적으로 무효화합니다.
2. **오버플로우 방어**: `_currentStamp == int.MaxValue`에 도달한 경우에만 `_visitStamp`, `_closedStamp`를 `Array.Clear`하고 `_currentStamp = 1`로 리셋합니다.
3. 방문 여부 판별:
   - 미방문: `_visitStamp[idx] != stamp`
   - 이미 확정(Closed): `_closedStamp[idx] == stamp`

```csharp
private int NextStamp()
{
    if (_currentStamp == int.MaxValue)
    {
        Array.Clear(_visitStamp, 0, _visitStamp.Length);
        Array.Clear(_closedStamp, 0, _closedStamp.Length);
        _currentStamp = 1;
    }
    else
    {
        _currentStamp++;
    }
    return _currentStamp;
}
```

### 2.4 주의사항 (제약 조건)
- **단일 시뮬레이션 스레드 전용**: 락스텝 시뮬레이션 스레드에서 순차 호출해야 합니다. 만약 멀티스레드 워커에서 사용한다면 스레드별 버퍼 인스턴스(또는 `ThreadLocal`)로 분리해야 합니다.
- **재진입(재귀 호출) 금지**: `FindPath` 실행 도중 내부 콜백에서 다시 `FindPath`를 호출하면 스탬프가 오염됩니다.
- **출력 버퍼 재사용**: `outWaypoints`는 호출 측(유닛)이 보유한 `List<Int2>`를 받아 `Clear()` 후 채워 GC를 없앱니다.

---

## 3. 명세 2 — A* 정수 이진 최소 힙 (`DecreaseKey` 지원 권장)

### 3.1 목적
오픈셋에서 최소 `fScore` 노드를 찾는 연산을 `O(N)` 선형 탐색에서 `O(log N)`으로 줄이고, 360×360 대형 맵에서도 힙 버퍼가 절대 넘치지 않도록 상한을 `TotalTiles`로 엄격히 보장합니다.

### 3.2 설계 선택: `DecreaseKey` 방식 권장 (`_heapPos[]`)
- 단순 중복 삽입(Lazy Deletion) 방식은 미로형 맵에서 같은 타일이 여러 번 push되어 `_heap` 크기를 `TotalTiles * 4` 이상 잡아야 합니다.
- **`_heapPos[TotalTiles]`** 배열(518 KB)을 하나 더 두면 각 타일이 힙에 최대 1회만 들어가므로:
  1. `_heap` 크기가 정확히 `TotalTiles`로 고정되어 **오버플로우 원천 불가**
  2. 힙 깊이가 더 얕아져 **360×360 장거리 탐색 시 더 빠름**

### 3.3 결정론적 비교 & 휴리스틱 규칙 (필수)
- **부동소수점(`float`/`double`) 전면 금지**: CPU/JIT별 반올림 차이로 인한 Desync 차단.
- **옥타일(8방향) 정수 휴리스틱**:
  ```csharp
  private static int Heuristic(int ax, int ay, int bx, int by)
  {
      int dx = ax > bx ? ax - bx : bx - ax;
      int dy = ay > by ? ay - by : by - ay;
      int min = dx < dy ? dx : dy;
      int max = dx > dy ? dx : dy;
      return min * 14 + (max - min) * 10; // 직선 10, 대각선 14
  }
  ```
- **결정론적 타이브레이크**: `fScore`가 같으면 **타일 인덱스(`idxA < idxB`)** 오름차순으로 고정합니다.
  ```csharp
  private bool IsBetter(int idxA, int idxB)
  {
      int fa = _fScore[idxA];
      int fb = _fScore[idxB];
      return fa < fb || (fa == fb && idxA < idxB);
  }
  ```

### 3.4 참조 구현 (C# · Zero-GC · `DecreaseKey` 포함)

```csharp
private readonly int[] _heap    = new int[TotalTiles];
private readonly int[] _heapPos = new int[TotalTiles]; // 타일 idx -> 힙 배열 내 위치
private int _heapCount;

private void HeapPushOrUpdate(int tileIdx, bool isNew)
{
    int i;
    if (isNew)
    {
        i = _heapCount++;
        _heap[i] = tileIdx;
        _heapPos[tileIdx] = i;
    }
    else
    {
        i = _heapPos[tileIdx];
    }

    // SiftUp (fScore가 줄어든 경우에만 호출되므로 위로만 정렬)
    while (i > 0)
    {
        int parent = (i - 1) >> 1;
        int parentTile = _heap[parent];
        if (IsBetter(tileIdx, parentTile))
        {
            _heap[i] = parentTile;
            _heapPos[parentTile] = i;
            _heap[parent] = tileIdx;
            _heapPos[tileIdx] = parent;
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
    _heapPos[last] = 0;

    int i = 0;
    while (true)
    {
        int l = (i << 1) + 1;
        int r = l + 1;
        int smallest = i;

        if (l < _heapCount && IsBetter(_heap[l], _heap[smallest])) smallest = l;
        if (r < _heapCount && IsBetter(_heap[r], _heap[smallest])) smallest = r;
        if (smallest == i) break;

        int curTile = _heap[i];
        int smTile = _heap[smallest];
        _heap[i] = smTile;
        _heapPos[smTile] = i;
        _heap[smallest] = curTile;
        _heapPos[curTile] = smallest;
        i = smallest;
    }
    return top;
}
```

### 3.5 `FindPath` 핵심 루프 통합 포인트
```csharp
bool isNew = _visitStamp[nIdx] != stamp;
if (isNew || tentativeG < _gScore[nIdx])
{
    _cameFrom[nIdx] = cur;
    _gScore[nIdx] = tentativeG;
    int h = Heuristic(nx, ny, goal.X, goal.Y);
    _fScore[nIdx] = tentativeG + h;
    _visitStamp[nIdx] = stamp;
    HeapPushOrUpdate(nIdx, isNew);

    if (h < bestH || (h == bestH && nIdx < bestIdx))
    {
        bestH = h;
        bestIdx = nIdx;
    }
}
```
- **안전 상한**: `while (_heapCount > 0 && iterations++ < MaxIterations)`
  - 360×360 기준 일반 탐색 상한을 `MaxIterations = 40_000` (또는 `TotalTiles`)으로 제한하고, 도달 불가 시 `bestIdx`까지 부분 경로 반환.
  - **`bestH == h` 타이브레이크**에도 `nIdx < bestIdx`를 넣어 도달 불가 경로도 100% 결정론 보장.

---

## 4. 명세 3 — 결정론적 공간 해시 그리드 (Zero-GC Fixed Spatial Grid)

### 4.1 목적
유닛 `N = 800~1,200`기 환경에서 매 틱 수행되는 아래 연산의 `O(N²)` 병목을 **`O(N)`**으로 축소합니다.
- `ApplySeparation()` (유닛 간 밀어내기/충돌 분리)
- `FindNearestEnemy()` (사거리/인지 범위 내 가장 가까운 적 탐색)
- 광역 스킬 / 스플래시 대미지 대상 수집

### 4.2 셀 크기 선정 (360×360 맵 기준)
- **권장 셀 크기**: `CellSizeMm = 8_000` (8m = 8타일)
  - 그리드 해상도: `ceil(360 / 8) = 45 × 45 = 2,025 셀`
  - 충돌 분리(`radius ~ 1~2m`): 중심 셀 + 인접 1칸(`3×3` = 24m×24m) 탐색으로 충분
  - 원거리 적 탐지(`scanRange ~ 12~16m`): `rangeCells = (maxRangeMm + CellSizeMm - 1) / CellSizeMm`로 반경 셀 수 자동 계산 (`3×3` 또는 `5×5`)
- **메모리 사용량**: `_cellHead[2,025]` (8 KB) + `_unitNext[MaxUnits]` (예: 4,096기 기준 16 KB) = **총 24 KB**, **GC 할당 0**!

### 4.3 왜 `List<int>[]`가 아니라 배열 연결 리스트인가?
- `List<int>[2025]` 방식은 매 틱 2,025개 리스트를 `Clear()`하고 동적 리사이징(GC) 위험이 있습니다.
- 반면 `int[] _cellHead` + `int[] _unitNext` 구조는:
  - 매 틱 `Array.Fill(_cellHead, -1)` 단 **8 KB 1회 초기화** (~0.002ms)
  - 유닛 삽입 `O(1)` (포인터 2줄 대입)
  - **스냅샷 저장 불필요** (매 틱 시작 시 & 스냅샷 로드 직후 `Rebuild()` 호출하면 항상 동일한 상태 복원)

### 4.4 참조 구현 (`DeterministicSpatialGrid.cs`)

```csharp
using System;
using System.Collections.Generic;

namespace LockstepKit.Simulation.Spatial
{
    /// <summary>
    /// Zero-GC · 100% 결정론적 고정 배열 공간 해시 그리드.
    /// 매 틱 시작 시(및 스냅샷 복원 직후) Rebuild()를 호출하여 사용합니다.
    /// 스냅샷 직렬화 대상이 아닙니다(파생 캐시).
    /// </summary>
    public sealed class DeterministicSpatialGrid
    {
        public readonly int MapWidthMm;
        public readonly int MapHeightMm;
        public readonly int CellSizeMm;
        public readonly int GridWidth;
        public readonly int GridHeight;

        private readonly int[] _cellHead; // [GridWidth * GridHeight], -1 = 비어있음
        private int[] _nextIdx;           // [unitCapacity], 다음 유닛의 리스트 인덱스 (-1 = 끝)

        public DeterministicSpatialGrid(int mapWidthMm, int mapHeightMm, int cellSizeMm = 8_000, int initialUnitCapacity = 2048)
        {
            MapWidthMm = mapWidthMm;
            MapHeightMm = mapHeightMm;
            CellSizeMm = cellSizeMm;
            GridWidth = (mapWidthMm + cellSizeMm - 1) / cellSizeMm;
            GridHeight = (mapHeightMm + cellSizeMm - 1) / cellSizeMm;

            _cellHead = new int[GridWidth * GridHeight];
            _nextIdx = new int[Math.Max(64, initialUnitCapacity)];
            Clear();
        }

        public void Clear()
        {
            for (int i = 0; i < _cellHead.Length; i++)
                _cellHead[i] = -1;
        }

        public void EnsureCapacity(int unitCount)
        {
            if (unitCount <= _nextIdx.Length) return;
            int cap = _nextIdx.Length;
            while (cap < unitCount) cap *= 2;
            _nextIdx = new int[cap];
        }

        public int GetCellX(int xMm)
        {
            int cx = xMm / CellSizeMm;
            return cx < 0 ? 0 : (cx >= GridWidth ? GridWidth - 1 : cx);
        }

        public int GetCellY(int yMm)
        {
            int cy = yMm / CellSizeMm;
            return cy < 0 ? 0 : (cy >= GridHeight ? GridHeight - 1 : cy);
        }

        /// <summary>유닛 리스트 인덱스(i)를 그리드에 등록 (O(1), GC 0).</summary>
        public void Insert(int unitListIndex, int xMm, int yMm)
        {
            int cellIdx = GetCellY(yMm) * GridWidth + GetCellX(xMm);
            _nextIdx[unitListIndex] = _cellHead[cellIdx];
            _cellHead[cellIdx] = unitListIndex;
        }

        /// <summary>
        /// 지정 반경과 겹치는 모든 셀의 유닛 리스트 인덱스를 순회합니다.
        /// (참고: 각 셀 내부 순서는 삽입 역순이므로, 호출 측에서 반드시 ID 기반 타이브레이크를 적용해야 합니다.)
        /// </summary>
        public void QueryBox(int centerXmm, int centerYmm, int radiusMm, Action<int> onUnitIndex)
        {
            int minCx = GetCellX(centerXmm - radiusMm);
            int maxCx = GetCellX(centerXmm + radiusMm);
            int minCy = GetCellY(centerYmm - radiusMm);
            int maxCy = GetCellY(centerYmm + radiusMm);

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                int rowOffset = cy * GridWidth;
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    int idx = _cellHead[rowOffset + cx];
                    while (idx >= 0)
                    {
                        onUnitIndex(idx);
                        idx = _nextIdx[idx];
                    }
                }
            }
        }

        /// <summary>클로저 할당 없이 직접 순회하기 위한 셀 헤드/넥스트 접근자.</summary>
        public int GetCellHead(int cx, int cy) => _cellHead[cy * GridWidth + cx];
        public int GetNextIndex(int unitListIndex) => _nextIdx[unitListIndex];
    }
}
```

### 4.5 락스텝 결정론 보장 패턴 (핵심!)

#### A. `FindNearestEnemy` (클로저 할당 없는 Zero-GC 패턴)
```csharp
private UnitState FindNearestEnemy(UnitState self, int maxRangeMm)
{
    long bestDistSq = (long)maxRangeMm * maxRangeMm;
    UnitState best = null;

    int minCx = _grid.GetCellX(self.Xmm - maxRangeMm);
    int maxCx = _grid.GetCellX(self.Xmm + maxRangeMm);
    int minCy = _grid.GetCellY(self.Ymm - maxRangeMm);
    int maxCy = _grid.GetCellY(self.Ymm + maxRangeMm);

    for (int cy = minCy; cy <= maxCy; cy++)
    {
        for (int cx = minCx; cx <= maxCx; cx++)
        {
            for (int idx = _grid.GetCellHead(cx, cy); idx >= 0; idx = _grid.GetNextIndex(idx))
            {
                var other = _units[idx];
                if (other.Hp <= 0 || !IsEnemy(self.OwnerId, other.OwnerId)) continue;
                long dx = other.Xmm - self.Xmm;
                long dy = other.Ymm - self.Ymm;
                long d2 = dx * dx + dy * dy;
                // ★ 핵심: 동일 거리 시 EntityId 오름차순 타이브레이크 → 셀 순서 무관 100% 결정론
                if (d2 < bestDistSq || (d2 == bestDistSq && best != null && other.Id < best.Id))
                {
                    bestDistSq = d2;
                    best = other;
                }
            }
        }
    }
    return best;
}
```

#### B. `ApplySeparation` (중복 쌍 방지 + 순서 독립적 누적)
- 기존 `O(N²)`와 마찬가지로 **`j > i`** 조건으로 각 쌍을 정확히 1회만 처리합니다.
- **더 깔끔한 결정론 팁**: 그리드 순회 순서(`idx`가 내림차순)가 기존 `j = i+1..n`과 다르므로, 각 유닛의 누적 밀어내기 벡터 `(_sepDx[i], _sepDy[i])`에 먼저 합산한 뒤 마지막 루프 `for (int i = 0; i < n; i++)`에서 한 번에 적용(Jacobi 방식)하면 **셀 순회 순서에 관계없이 100% 동일한 결과**가 나옵니다!

```csharp
// 1단계: 쌍별 밀어내기 벡터 누적 (j > i 로 중복 방지, 정수 덧셈은 교환법칙 성립 → 순회 순서 무관!)
for (int i = 0; i < n; i++)
{
    var a = _units[i];
    if (a.Hp <= 0) continue;
    int searchR = a.RadiusMm + MaxUnitRadiusMm;

    int minCx = _grid.GetCellX(a.Xmm - searchR);
    int maxCx = _grid.GetCellX(a.Xmm + searchR);
    int minCy = _grid.GetCellY(a.Ymm - searchR);
    int maxCy = _grid.GetCellY(a.Ymm + searchR);

    for (int cy = minCy; cy <= maxCy; cy++)
    for (int cx = minCx; cx <= maxCx; cx++)
    for (int j = _grid.GetCellHead(cx, cy); j >= 0; j = _grid.GetNextIndex(j))
    {
        if (j <= i) continue; // 쌍당 1회만 계산
        // 기존과 동일하게 (px, py) 계산 후 _sepDx[i] += px; _sepDy[i] += py; _sepDx[j] -= px; _sepDy[j] -= py;
    }
}

// 2단계: 누적된 변위를 클램프(예: ±240mm)하여 지형 통과 검사 후 1회 적용
```

> **주의**: `UpdateTick` 내에서 유닛이 이동한 뒤 `ApplySeparation`을 호출한다면, `Rebuild()`를 **(1) 틱 시작 시(타겟팅용)**와 **(2) 이동 직후 `ApplySeparation` 직전(충돌 분리용)** 총 2회 호출해도 비용이 `~0.04ms`에 불과해 정확도와 속도 모두 챙길 수 있습니다.

---

## 5. 360×360 · 4:4 추가 안전장치 (선택 · 10줄)

3가지를 모두 적용한 뒤 **"같은 틱에 50~100기가 동시에 맵 반대편 클릭"** 시 발생하는 단발성 A* 스파이크까지 없애고 싶다면 아래 경량 캐시를 `IssueMove` / `FindPath` 앞단에 추가합니다.

- **동일 틱 경로 공유 캐시**:
  - 캐시 키: `(startCellX / 2, startCellY / 2, goalTileX, goalTileY)` (같은 틱 동안만 유효, 틱 종료 시 `Clear` → 스냅샷 불필요!)
  - 같은 부대 20기가 인접한 위치에서 같은 목적지로 이동 명령을 받으면 **첫 유닛 1회만 A* 계산**하고, 나머지 19기는 계산된 웨이포인트 리스트를 복사해 마지막 목적지 타일만 개별 포메이션 오프셋으로 교체합니다.

---

## 6. 단계별 이식 & 검증 체크리스트

### Phase 1: A* 내부 교체 (명세 1 + 명세 2)
- [ ] 기존 길찾기 클래스의 `HashSet` / `List` 오픈셋 및 `Array.Clear`를 `_visitStamp`/`_closedStamp` + `_heap`/`_heapPos`로 교체
- [ ] 동점 비교(`idxA < idxB`) 및 `bestIdx` 타이브레이크 검증
- [ ] `FindPath` 1,000회 연속 호출 마이크로벤치마크:
  - **목표**: `GC.GetAllocatedBytesForCurrentThread()` 증가량 **0 bytes**
  - **목표**: 360×360 대각선 장거리 경로 1건 평균 **2.5ms 이하**
- [ ] 기존 테스트 / 리플레이 / 2클라 헤드리스 `Desync = 0` 확인

### Phase 2: 공간 해시 그리드 적용 (명세 3)
- [ ] `DeterministicSpatialGrid` 추가 (`CellSizeMm = 8_000`)
- [ ] `UpdateTick` 시작 시 & `ReadSnapshot` 직후 `Rebuild()` 연결
- [ ] `FindNearestEnemy` → 그리드 순회로 교체 (기존 전수 스캔 결과와 동일 유닛 반환하는지 단위 테스트로 1:1 대조!)
- [ ] `ApplySeparation` → 그리드 + 누적 변위 방식으로 교체
- [ ] 800~1,200유닛 스트레스 테스트:
  - **목표**: 틱당 시뮬레이션 총 소요 시간 평균 **5~10ms 이하**, 최대 **20ms 이하**
  - **목표**: 4:4 (또는 멀티 클라) 장기전 3,000틱 이상 **Desync = 0** 및 **리플레이 해시 100% 일치**
