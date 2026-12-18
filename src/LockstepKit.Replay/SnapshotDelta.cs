using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LockstepKit.Replay
{
    /// <summary>
    /// 리플레이 구간 정보 — 스냅샷 변화분 코덱 (H3-REPLAY, 형식 확정 r83306).
    ///
    /// 스냅샷 한 장을 구간(유닛·건물·노드 = ID별, 매니저 = 이름별, 지형 = 통행 표·줄별 …)으로 나눠,
    /// 앞 장의 같은 키 구간과 비교해 구간마다 가장 작은 방식으로 쓴다.
    ///   Same   = 같음 (키만)
    ///   Runs   = 길이 같음 · 바뀐 바이트 구간만 ([시작, 길이, 바이트]…, 사이 같은 바이트 8개 미만이면 잇는다)
    ///   Splice = 길이 다름 · 앞뒤 같은 부분 빼고 가운데만
    ///   Full   = 통째 (앞 장에 없는 구간 · 위 방식이 더 클 때)
    /// 첫 장(기준본)은 앞 장이 없으니 전부 Full 이다 — 기준본과 변화분이 같은 형식이라 읽기가 하나다.
    ///
    /// 무손실 — 앞 장 + 변화분을 <see cref="Decode"/> 하면 이번 장과 바이트가 같다 (8P 25분 판 26/26 검증).
    /// 순수 C# — Unity·시뮬 상태를 만지지 않는다 (압축 스레드에서 안전).
    /// </summary>
    public sealed class SnapshotDelta
    {
        public struct Seg
        {
            public string Key;
            public int Start;
            public int Len;
        }

        public enum Mode : byte { Same = 0, Full = 1, Runs = 2, Splice = 3 }
        public const int ModeCount = 4;
        private const int RunMergeGap = 8;

        // 앞 장 (인코더·디코더 공용 — 한 방향으로만 쓴다)
        private byte[] _prev = Array.Empty<byte>();
        private int _prevLen;
        private Dictionary<string, Seg> _prevMap;
        private readonly List<int> _runs = new List<int>(256);
        private readonly MemoryStream _out = new MemoryStream(1 << 20);

        public bool HasPrev => _prevMap != null;
        public byte[] PrevBuffer => _prev;
        public int PrevLength => _prevLen;

        public void Clear()
        {
            _prevLen = 0;
            _prevMap = null;
        }

        /// <summary>이번 장을 다음 비교 기준으로 기억 (복사).</summary>
        public void SetPrev(byte[] cur, int curLen, List<Seg> segs)
        {
            if (_prev.Length < curLen) _prev = new byte[curLen + curLen / 4];
            Buffer.BlockCopy(cur, 0, _prev, 0, curLen);
            _prevLen = curLen;
            var map = new Dictionary<string, Seg>(segs.Count);
            for (int i = 0; i < segs.Count; i++) map[segs[i].Key] = segs[i];
            _prevMap = map;
        }

        /// <summary>
        /// 앞 장 대비 변화분을 만든다. 결과는 내부 버퍼 — 다음 호출 전까지 유효 (<paramref name="len"/> 바이트).
        /// <paramref name="modes"/>(방식별 구간 수) · <paramref name="segCost"/>(구간별 바이트, segs 와 같은 순서)는 측정용 — null 가능.
        /// </summary>
        public byte[] Encode(byte[] cur, List<Seg> segs, out int len, int[] modes = null, int[] segCost = null)
        {
            _out.SetLength(0);
            var bw = new BinaryWriter(_out, Encoding.UTF8, true);
            bw.Write(segs.Count);
            for (int i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                long before = _out.Position;
                bw.Write(s.Key);
                Seg p = default;
                bool hasPrev = _prevMap != null && _prevMap.TryGetValue(s.Key, out p);
                Mode mode = Mode.Full;
                int bestCost = s.Len + 4;
                int pre = 0, suf = 0;

                if (hasPrev && p.Len == s.Len)
                {
                    int runCost = FindRuns(cur, s.Start, _prev, p.Start, s.Len);
                    if (_runs.Count == 0) mode = Mode.Same;
                    else if (runCost < bestCost) mode = Mode.Runs;
                }
                else if (hasPrev)
                {
                    int n = Math.Min(s.Len, p.Len);
                    while (pre < n && cur[s.Start + pre] == _prev[p.Start + pre]) pre++;
                    while (suf < n - pre && cur[s.Start + s.Len - 1 - suf] == _prev[p.Start + p.Len - 1 - suf]) suf++;
                    if (12 + (s.Len - pre - suf) < bestCost) mode = Mode.Splice;
                }

                bw.Write((byte)mode);
                switch (mode)
                {
                    case Mode.Same:
                        break;
                    case Mode.Runs:
                        bw.Write(_runs.Count / 2);
                        for (int k = 0; k < _runs.Count; k += 2)
                        {
                            int off = _runs[k], rl = _runs[k + 1];
                            bw.Write(off); bw.Write(rl); bw.Write(cur, s.Start + off, rl);
                        }
                        break;
                    case Mode.Splice:
                        bw.Write(pre); bw.Write(suf); bw.Write(s.Len - pre - suf);
                        bw.Write(cur, s.Start + pre, s.Len - pre - suf);
                        break;
                    default:
                        bw.Write(s.Len); bw.Write(cur, s.Start, s.Len);
                        break;
                }
                bw.Flush();
                if (modes != null) modes[(int)mode]++;
                if (segCost != null) segCost[i] = (int)(_out.Position - before);
            }
            bw.Flush();
            len = (int)_out.Length;
            return _out.GetBuffer();
        }

        /// <summary>같은 길이 두 구간의 바뀐 바이트 구간 → _runs (시작, 길이 쌍). 반환 = Runs 방식 비용.</summary>
        private int FindRuns(byte[] a, int ao, byte[] b, int bo, int n)
        {
            _runs.Clear();
            int cost = 4, i = 0;
            while (i < n)
            {
                if (a[ao + i] == b[bo + i]) { i++; continue; }
                int start = i, end = i + 1, same = 0;
                for (i = end; i < n; i++)
                {
                    if (a[ao + i] != b[bo + i]) { end = i + 1; same = 0; }
                    else if (++same >= RunMergeGap) break;
                }
                _runs.Add(start); _runs.Add(end - start);
                cost += 8 + (end - start);
                i = end;
            }
            return cost;
        }

        /// <summary>
        /// 앞 장 + 변화분 → 이번 장 (<paramref name="outFull"/> 에 처음부터 쓴다, 구간 목록은 <paramref name="outSegs"/>).
        /// 성공하면 null, 실패하면 이유. 성공 뒤 앞 장을 이번 장으로 바꾸려면 <see cref="SetPrev"/> 를 부른다.
        /// </summary>
        public string Decode(byte[] delta, int deltaLen, MemoryStream outFull, List<Seg> outSegs)
        {
            outFull.SetLength(0);
            outSegs.Clear();
            var br = new BinaryReader(new MemoryStream(delta, 0, deltaLen, false), Encoding.UTF8);
            int count = br.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                string key = br.ReadString();
                var mode = (Mode)br.ReadByte();
                long segStart = outFull.Position;
                Seg p = default;
                if (mode != Mode.Full && (_prevMap == null || !_prevMap.TryGetValue(key, out p)))
                    return $"{key} — 앞 장에 없는 구간을 {mode} 로 씀";
                switch (mode)
                {
                    case Mode.Full:
                    {
                        int len = br.ReadInt32();
                        outFull.Write(br.ReadBytes(len), 0, len);
                        break;
                    }
                    case Mode.Same:
                        outFull.Write(_prev, p.Start, p.Len);
                        break;
                    case Mode.Runs:
                    {
                        outFull.Write(_prev, p.Start, p.Len);
                        long end = outFull.Position;
                        int nr = br.ReadInt32();
                        for (int k = 0; k < nr; k++)
                        {
                            int off = br.ReadInt32(), len = br.ReadInt32();
                            outFull.Position = segStart + off;
                            outFull.Write(br.ReadBytes(len), 0, len);
                        }
                        outFull.Position = end;
                        break;
                    }
                    case Mode.Splice:
                    {
                        int pre = br.ReadInt32(), suf = br.ReadInt32(), mid = br.ReadInt32();
                        outFull.Write(_prev, p.Start, pre);
                        outFull.Write(br.ReadBytes(mid), 0, mid);
                        outFull.Write(_prev, p.Start + p.Len - suf, suf);
                        break;
                    }
                    default:
                        return $"{key} — 모르는 방식 {(int)mode}";
                }
                outSegs.Add(new Seg { Key = key, Start = (int)segStart, Len = (int)(outFull.Position - segStart) });
            }
            return null;
        }
    }
}
