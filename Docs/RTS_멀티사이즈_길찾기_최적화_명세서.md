# RTS 멀티 사이즈(1×1 ~ 3×3) 길찾기 최적화 명세서
> **대상 규모**: `360×360` 타일 (129,600타일) · 유닛 크기 `1×1`, `2×2`, `3×3` · `4:4` (800~1,200유닛) · `20Hz` 결정론 락스텝  
> **연계 문서**: `RTS_연산량_최적화_구현명세서.md` (세대 스탬프 · 정수 이진 최소 힙 · 공간 해시 그리드)

---

## 1. 핵심 문제 진단 (1×1 ~ 3×3 길찾기의 5대 병목)

| # | 기존 흔한 패턴 (병목/비효율) | 개선 전략 | 기대 효과 |
| :-: | :--- | :--- | :--- |
| **1** | A* 이웃 확장마다 `for (dy) for (dx)` 4~9칸 반복 검사 | **`byte[] _clearance` 사전 계산** (2D DP + 국소 갱신) | 3×3 길찾기 **5~10배 즉시 가속** (`O(size²) → O(1)`) |
| **2** | 대각선 코너 체크 시 인접 2칸도 각각 9칸씩 중복 검사 | `_clearance[hIdx] >= size && _clearance[vIdx] >= size` | 대각선 판정 타일 조회 **27회 → 3회** |
| **3** | 3×3 유닛이 1~2칸 좁은 틈 목적지 클릭 시 129,600칸 풀스캔 | **탐색 전 목표 스냅** + `MaxIterations` + 선택적 구역 ID | 도달 불가 최악 스파이크(30~80ms) **원천 차단** |
| **4** | 이동 중인 유닛 점유를 매 틱 A* 그리드에 쓰기/지우기 | **A*는 정적 지형+건물 전용**, 유닛 회피는 공간 그리드 분리 | 불필요한 재탐색 폭주·경로 떨림 제거 |
| **5** | `1×1·3×3`(중심) vs `2×2`(좌상단) 앵커 분기 중복 | **전 크기 좌상단(Top-Left) 앵커 통일** | `if (size == 2)` 분기 제거 · 코너 끼임 방지 |

---

## 2. 명세 1 — `byte[] _clearance` 클리어런스 맵 (핵심)

### 2.1 정의
각 타일 `(x, y)`에 **해당 타일을 좌상단(Top-Left)으로 했을 때 장애물·건물 없이 배치 가능한 최대 정사각형 크기**를 `byte` (`0, 1, 2, 3`)로 저장합니다.

- `0`: 통행 불가 (물·바위·건물 점유)
- `1`: `1×1` 유닛만 통과 가능
- `2`: `1×1`, `2×2` 유닛 통과 가능
- `3`: `1×1`, `2×2`, `3×3` 유닛 모두 통과 가능

> **메모리 비용**: `360 × 360 × 1 byte` = **129.6 KB** (캐시 적중률 극대화, 런타임 GC **0 bytes**)

### 2.2 전체 맵 초기 계산 (2D DP · `O(W×H)` ≈ 0.2ms)
우하단 `(Width-1, Height-1)`에서 좌상단 `(0, 0)` 방향으로 1회 순회합니다.

```csharp
public const int MaxUnitSize = 3;
private readonly byte[] _clearance = new byte[TotalTiles];

/// <summary>맵 로드 시 1회 전체 클리어런스 계산 (평지 + 고도/절벽 겸용).</summary>
public void RebuildAllClearance()
{
    UpdateClearanceRegion(0, 0, Width - 1, Height - 1);
}

/// <summary>
/// [minX..maxX, minY..maxY] 범위의 통행성이 바뀌었을 때 영향 구역만 국소 갱신.
/// 건물 건설/파괴 시 건물 영역만 넘기면 자동으로 좌·상단 (MaxUnitSize - 1)칸까지 확장 갱신합니다.
/// </summary>
public void UpdateClearanceRegion(int changedMinX, int changedMinY, int changedMaxX, int changedMaxY)
{
    int x0 = Math.Max(0, changedMinX - (MaxUnitSize - 1));
    int y0 = Math.Max(0, changedMinY - (MaxUnitSize - 1));
    int x1 = Math.Min(Width - 1, changedMaxX);
    int y1 = Math.Min(Height - 1, changedMaxY);

    // 반드시 우하단 → 좌상단 역순으로 갱신해야 DP 의존성이 정확히 맞음!
    for (int y = y1; y >= y0; y--)
    {
        int row = y * Width;
        for (int x = x1; x >= x0; x--)
        {
            int idx = row + x;
            if (!IsStaticPassable(x, y)) // 지형 통행 가능 && 정적 건물 미점유
            {
                _clearance[idx] = 0;
                continue;
            }

            if (x == Width - 1 || y == Height - 1)
            {
                _clearance[idx] = 1;
                continue;
            }

            // (고도/절벽 맵인 경우) 2×2 내부 4개 경계가 모두 절벽 없이 연결되어야 확장 가능
            if (!CanStepBetween(x, y, x + 1, y) ||
                !CanStepBetween(x, y, x, y + 1) ||
                !CanStepBetween(x + 1, y, x + 1, y + 1) ||
                !CanStepBetween(x, y + 1, x + 1, y + 1))
            {
                _clearance[idx] = 1;
                continue;
            }

            int r  = _clearance[idx + 1];
            int d  = _clearance[idx + Width];
            int rd = _clearance[idx + Width + 1];
            int m = r < d ? r : d;
            if (rd < m) m = rd;

            int val = m + 1;
            _clearance[idx] = (byte)(val > MaxUnitSize ? MaxUnitSize : val);
        }
    }
}
```

### 2.3 건물 건설/파괴 시 국소 갱신 비용
- 예: `3×3` 병영을 `(bx, by) ~ (bx+2, by+2)`에 건설 또는 파괴 시:
  - `UpdateClearanceRegion(bx, by, bx + 2, by + 2)` 호출
  - 실제 갱신 범위: `(bx-2 .. bx+2) × (by-2 .. by+2)` = **5×5 = 단 25타일 (< 0.0005ms)**!
- **스냅샷 규칙**: `_clearance`는 지형 + 건물 상태의 파생 캐시이므로 스냅샷에 저장하지 않고, **`ReadSnapshot()` 직후 `RebuildAllClearance()` 1회 호출**로 100% 동일하게 복원합니다.

---

## 3. 명세 2 — A* 내부 O(1) 확장 및 대각선 코너 체크

기존 `CanPass(nx, ny, unitSize)`의 `size × size` 이중 루프를 전부 제거하고 아래 단일 배열 조회로 교체합니다.

```csharp
for (int d = 0; d < 8; d++)
{
    int nx = cx + DirX[d];
    int ny = cy + DirY[d];
    if ((uint)nx >= (uint)Width || (uint)ny >= (uint)Height) continue;

    int nIdx = ny * Width + nx;
    if (_closedStamp[nIdx] == stamp) continue;

    // 1) 목적 타일 클리어런스 O(1) 판정 (1x1, 2x2, 3x3 공통!)
    if (_clearance[nIdx] < unitSize) continue;

    // 2) 대각선 코너 끼임 방지: 가로/세로 인접 2칸도 unitSize 클리어런스 확인 (총 배열 조회 3회)
    bool diag = d >= 4;
    if (diag)
    {
        int hIdx = cy * Width + nx;
        int vIdx = ny * Width + cx;
        if (_clearance[hIdx] < unitSize || _clearance[vIdx] < unitSize)
            continue;
    }

    // 3) (고도/절벽 맵일 때만) 발판 경계 절벽 통과 검사
    if (!CanStepMultiSize(cx, cy, nx, ny, unitSize)) continue;

    // 이후 gScore / fScore / 이진 힙 갱신은 명세서 1·2와 동일
}
```

> **지형 가중치(감속 지형) 처리 팁**: 3×3 유닛이 얕은 물/늪을 밟을 때 9칸 평균 코스트를 매번 계산할 필요 없이, **유닛 중심 타일 `(nx + unitSize / 2, ny + unitSize / 2)`의 지형 코스트 1칸**만 읽어도 실전 감각은 동일하면서 연산량이 1/9로 줄어듭니다.

---

## 4. 명세 3 — 3×3 도달 불가 목표 풀스캔 차단

### 4.1 탐색 전 목표 타일 스냅 (`FindNearestClearTile`)
`3×3` 유닛이 건물 사이나 1~2칸 좁은 틈을 목적지로 받았을 때, 그대로 A*를 돌리면 `129,600`칸 전체를 탐색하고 실패하는 최악의 스파이크가 발생합니다.

```csharp
public bool TrySnapGoalToClearTile(int gx, int gy, int unitSize, int maxSearchRadius, out int outX, out int outY)
{
    gx = Clamp(gx, 0, Width - unitSize);
    gy = Clamp(gy, 0, Height - unitSize);
    if (_clearance[gy * Width + gx] >= unitSize)
    {
        outX = gx; outY = gy;
        return true;
    }

    // 결정론적 나선형(맨해튼/체비쇼프 링) 탐색
    for (int r = 1; r <= maxSearchRadius; r++)
    {
        for (int dy = -r; dy <= r; dy++)
        {
            for (int dx = -r; dx <= r; dx++)
            {
                if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                int tx = gx + dx, ty = gy + dy;
                if ((uint)tx > (uint)(Width - unitSize) || (uint)ty > (uint)(Height - unitSize)) continue;
                if (_clearance[ty * Width + tx] >= unitSize)
                {
                    outX = tx; outY = ty;
                    return true;
                }
            }
        }
    }
    outX = gx; outY = gy;
    return false;
}
```

### 4.2 단절 구역(섬·봉쇄 입구) 방어
1. **필수 안전장치 (`MaxIterations`)**:
   - `360×360` 맵 기준 `MaxIterations = 35_000` (단거리 추격은 `4_000`)으로 제한하고, 초과 시 휴리스틱 `bestH`가 가장 작은 `bestIdx`까지 부분 경로를 반환해 유닛이 장애물 앞까지 자연스럽게 접근하도록 합니다.
2. **선택적 완전 차단 (Connected Region ID)**:
   - 강/섬/성문 봉쇄가 잦은 맵이라면 크기별 연결 구역 배열 `ushort[3][TotalTiles]` (`_regionId[size - 1][idx]`, 총 777 KB)을 BFS로 구해 두고, `start`와 `goal`의 구역 ID가 다르면 A* 탐색을 시작조차 하지 않고 즉시 근접 폴백/종료합니다 (`< 0.001ms`).

---

## 5. 명세 4 — 정적 점유 vs 동적 유닛 회피 역할 분리

### 5.1 피해야 할 안티패턴
- 매 틱 모든 이동 유닛의 `1×1~3×3` 점유를 A* 맵에 쓰기/지우기하면:
  1. 매 틱 수천 타일 쓰기 + `_clearance` 연쇄 재계산 비용 폭증
  2. 아군 보병 1기가 통로를 잠시 막았을 뿐인데 뒤따르던 `3×3` 전차가 맵 반 바퀴를 우회하는 경로 떨림(Path Thrashing) 발생

### 5.2 권장 아키텍처
| 레이어 | 반영 대상 | 담당 알고리즘 |
| :--- | :--- | :--- |
| **장거리 경로 (A* + `_clearance`)** | 정적 지형(물·절벽·바위) + **건물** + 파괴 가능 장애물 | `FindPath` + 국소 `UpdateClearanceRegion` |
| **근거리 유닛 회피 (Steering)** | 이동 중인 아군/적군 유닛 (`1×1~3×3`) | **공간 해시 그리드** 기반 `ApplySeparation` + 끼임 시 접선 슬라이딩 |
| **특수 예외 (선택)** | **완전히 정지한 대형 유닛**이 좁은 입구를 장시간 막을 때 | `StuckTicks >= N`인 유닛만 임시 우회(또는 아군 자동 비켜주기 Push) |

---

## 6. 명세 5 — `1×1 / 2×2 / 3×3` 좌표 앵커 통일 규약

홀수 크기(`1, 3`)는 중심 타일, 짝수 크기(`2`)는 좌상단 타일로 따로 다루면 `size == 2` 예외 분기가 전체 코드에 퍼져 버그와 코너 끼임을 유발합니다.

### 통일 공식 (좌상단 Top-Left 타일 기준, 100% 정수)
```csharp
// 1) 그리드 좌상단 타일 (tx, ty) → 유닛 실제 월드 중심 좌표 (mm)
public static void TileAnchorToWorldCenterMm(int tx, int ty, int unitSize, out int cxMm, out int cyMm)
{
    int halfSpanMm = (unitSize * TileSizeMm) >> 1; // 1x1: +500, 2x2: +1000, 3x3: +1500
    cxMm = tx * TileSizeMm + halfSpanMm;
    cyMm = ty * TileSizeMm + halfSpanMm;
}

// 2) 유닛 실제 월드 중심 좌표 (mm) → 가장 가까운 그리드 좌상단 앵커 타일 (tx, ty)
public static void WorldCenterMmToTileAnchor(int cxMm, int cyMm, int unitSize, out int tx, out int ty)
{
    int halfSpanMm = (unitSize * TileSizeMm) >> 1;
    // 반올림(round-to-nearest)으로 경계 흔들림 방지
    tx = Clamp((cxMm - halfSpanMm + (TileSizeMm >> 1)) / TileSizeMm, 0, Width - unitSize);
    ty = Clamp((cyMm - halfSpanMm + (TileSizeMm >> 1)) / TileSizeMm, 0, Height - unitSize);
}
```
- **장점**: `1×1`, `2×2`, `3×3` 모두 **단 하나의 `FindPath` 코드 경로**와 **단 하나의 `_clearance[idx] >= unitSize` 검사**로 통합됩니다.

---

## 7. 기존 프로젝트 이식 체크리스트

- [ ] **정적/동적 분리 점검**: 현재 A* 그리드에 이동 유닛을 매 틱 기록하고 있다면 정적 지형+건물 전용으로 분리
- [ ] **`byte[] _clearance` 추가**: 맵 로드 시 `RebuildAllClearance()`, 건물 생성/파괴 시 `UpdateClearanceRegion(bx0, by0, bx1, by1)` 연결
- [ ] **`ReadSnapshot` 훅 연결**: 스냅샷 복원 직후 `RebuildAllClearance()` 1회 호출 확인
- [ ] **A* 내부 `for (dy) for (dx)` 제거**: `_clearance[nIdx] < unitSize` 및 대각선 2칸 조회로 교체
- [ ] **목표 스냅 적용**: `FindPath` 시작 전 `TrySnapGoalToClearTile(..., unitSize)` 호출
- [ ] **좌표 앵커 일관성 검증**: `2×2` 유닛이 건물 모서리/경사로에서 한쪽으로 0.5타일 치우치거나 끼이지 않는지 확인
- [ ] **성능·결정론 검증**:
  - `3×3` 유닛 50기 장거리(250칸+) 동시 경로 탐색 시 평균 **2ms/건 이하**, **GC 0 bytes**
  - 건물 건설/파괴가 반복되는 4:4 장기전 3,000틱 이상 **Desync = 0** 및 리플레이 해시 **100% 일치**
