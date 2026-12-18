using System;
using System.Collections.Generic;
using System.Text;

namespace LockstepKit.Core.Snapshot
{
    /// <summary>
    /// 결정론 리플레이 스냅샷 쓰기 버퍼 (리틀 엔디언 고정, 버퍼 재사용, 목록 공유 추적, 필드 누락/위치 진단).
    /// <see cref="SnapshotReader"/>와 1:1 대칭입니다.
    /// </summary>
    public sealed class SnapshotWriter
    {
        private byte[] _buf;
        private int _len;

        public Dictionary<Type, HashSet<string>> Audit;
        public List<TraceEntry> Trace;

        public struct TraceEntry
        {
            public int Offset;
            public Type Scope;
            public string Name;
        }

        private bool Tracking => Audit != null || Trace != null;

        private Type _scope;
        private readonly Stack<Type> _scopeStack = new Stack<Type>();
        private readonly List<KeyValuePair<Int2, int>> _dictScratch = new List<KeyValuePair<Int2, int>>(64);
        private readonly List<int> _intKeyScratch = new List<int>(32);
        private readonly List<string> _strKeyScratch = new List<string>(32);
        private readonly Dictionary<object, int> _listIds = new Dictionary<object, int>(256);

        private const int ListNull = -1;
        private const int ListNew = -2;

        public SnapshotWriter(int initialCapacity = 256 * 1024)
        {
            _buf = new byte[initialCapacity];
        }

        public int Length => _len;
        public byte[] Buffer => _buf;

        public Action<string, int> SegmentSink;
        public bool Segmenting => SegmentSink != null;
        public void Segment(string key) => SegmentSink?.Invoke(key, _len);

        public void Reset()
        {
            _len = 0;
            _scope = null;
            _scopeStack.Clear();
            _listIds.Clear();
        }

        private bool ListHead(string name, object list)
        {
            if (list == null) { Int(name, ListNull); return false; }
            if (_listIds.TryGetValue(list, out int id)) { Int(name, id); return false; }
            _listIds[list] = _listIds.Count;
            Int(name, ListNew);
            return true;
        }

        #region 검사 범위

        public void Begin(Type t)
        {
            if (!Tracking) return;
            _scopeStack.Push(_scope);
            _scope = t;
            if (Audit != null && !Audit.ContainsKey(t)) Audit[t] = new HashSet<string>();
        }

        public void End()
        {
            if (!Tracking) return;
            _scope = _scopeStack.Count > 0 ? _scopeStack.Pop() : null;
        }

        public void Covered(string name)
        {
            if (Audit != null && _scope != null) Audit[_scope].Add(name);
            if (Trace != null) Trace.Add(new TraceEntry { Offset = _len, Scope = _scope, Name = name });
        }

        public string FieldAt(int offset)
        {
            if (Trace == null || Trace.Count == 0) return "(위치 기록 없음)";
            int lo = 0, hi = Trace.Count - 1, best = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (Trace[mid].Offset <= offset) { best = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (best < 0) return "(첫 필드 앞)";
            var e = Trace[best];
            return (e.Scope != null ? e.Scope.Name : "?") + "." + e.Name;
        }

        #endregion

        #region 기본 값

        public void Int(string name, int v)
        {
            Covered(name);
            Ensure(4);
            WriteRaw(v);
        }

        public void Long(string name, long v)
        {
            Int(name, (int)v);
            Int(name, (int)(v >> 32));
        }

        public void Bool(string name, bool v)
        {
            Covered(name);
            Ensure(1);
            _buf[_len++] = v ? (byte)1 : (byte)0;
        }

        public void Float(string name, float v) => Int(name, BitConverter.SingleToInt32Bits(v));

        public void Vec2I(string name, Int2 v)
        {
            Int(name, v.X);
            Int(name, v.Y);
        }

        public void Vec3I(string name, Int3 v)
        {
            Int(name, v.X);
            Int(name, v.Y);
            Int(name, v.Z);
        }

        public void Vec3(string name, Vec3 v)
        {
            Float(name, v.X);
            Float(name, v.Y);
            Float(name, v.Z);
        }

        public void Quat(string name, Quat q)
        {
            Float(name, q.X);
            Float(name, q.Y);
            Float(name, q.Z);
            Float(name, q.W);
        }

        public void Str(string name, string v)
        {
            if (v == null) { Int(name, -1); return; }
            int n = Encoding.UTF8.GetByteCount(v);
            Int(name, n);
            Ensure(n);
            _len += Encoding.UTF8.GetBytes(v, 0, v.Length, _buf, _len);
        }

        #endregion

        #region 컬렉션

        public void ListVec2I(string name, List<Int2> list)
        {
            if (!ListHead(name, list)) return;
            int n = list.Count;
            Int(name, n);
            Ensure(n * 8);
            for (int i = 0; i < n; i++)
            {
                Int2 v = list[i];
                WriteRaw(v.X);
                WriteRaw(v.Y);
            }
        }

        public int ListPool(string name, Stack<List<Int2>> pool)
        {
            Int(name, pool != null ? pool.Count : -1);
            if (pool == null) return 0;
            int aliased = 0;
            foreach (var list in pool)
            {
                if (list != null && _listIds.ContainsKey(list)) aliased++;
                ListVec2I(name, list);
            }
            return aliased;
        }

        public void ListInt(string name, List<int> list)
        {
            if (!ListHead(name, list)) return;
            int n = list.Count;
            Int(name, n);
            Ensure(n * 4);
            for (int i = 0; i < n; i++) WriteRaw(list[i]);
        }

        public void Vec2IArray(string name, Int2[] arr)
        {
            if (arr == null) { Int(name, -1); return; }
            Int(name, arr.Length);
            Ensure(arr.Length * 8);
            for (int i = 0; i < arr.Length; i++) { WriteRaw(arr[i].X); WriteRaw(arr[i].Y); }
        }

        public void ByteArray(string name, byte[] arr)
        {
            if (arr == null) { Int(name, -1); return; }
            Int(name, arr.Length);
            Ensure(arr.Length);
            System.Buffer.BlockCopy(arr, 0, _buf, _len, arr.Length);
            _len += arr.Length;
        }

        public void BoolArray(string name, bool[] arr)
        {
            if (arr == null) { Int(name, -1); return; }
            Int(name, arr.Length);
            Ensure(arr.Length);
            for (int i = 0; i < arr.Length; i++) _buf[_len++] = arr[i] ? (byte)1 : (byte)0;
        }

        public void FloatArray(string name, float[] arr)
        {
            if (arr == null) { Int(name, -1); return; }
            Int(name, arr.Length);
            Ensure(arr.Length * 4);
            for (int i = 0; i < arr.Length; i++) WriteRaw(BitConverter.SingleToInt32Bits(arr[i]));
        }

        public void IntArray(string name, int[] arr)
        {
            if (arr == null) { Int(name, -1); return; }
            Int(name, arr.Length);
            Ensure(arr.Length * 4);
            for (int i = 0; i < arr.Length; i++) WriteRaw(arr[i]);
        }

        public void IntGrid(string name, int[,] grid)
        {
            if (grid == null) { Int(name, -1); return; }
            int w0 = grid.GetLength(0), h0 = grid.GetLength(1);
            Int(name, w0);
            Int(name, h0);
            int bytes = w0 * h0 * 4;
            Ensure(bytes);
            System.Buffer.BlockCopy(grid, 0, _buf, _len, bytes);
            _len += bytes;
        }

        public void DictIntVec2I(string name, Dictionary<int, Int2> dict)
        {
            if (dict == null) { Int(name, -1); return; }
            _intKeyScratch.Clear();
            foreach (var kv in dict) _intKeyScratch.Add(kv.Key);
            _intKeyScratch.Sort();
            Int(name, _intKeyScratch.Count);
            Ensure(_intKeyScratch.Count * 12);
            for (int i = 0; i < _intKeyScratch.Count; i++)
            {
                Int2 v = dict[_intKeyScratch[i]];
                WriteRaw(_intKeyScratch[i]);
                WriteRaw(v.X);
                WriteRaw(v.Y);
            }
        }

        public void DictIntInt(string name, Dictionary<int, int> dict)
        {
            if (dict == null) { Int(name, -1); return; }
            _intKeyScratch.Clear();
            foreach (var kv in dict) _intKeyScratch.Add(kv.Key);
            _intKeyScratch.Sort();
            Int(name, _intKeyScratch.Count);
            Ensure(_intKeyScratch.Count * 8);
            for (int i = 0; i < _intKeyScratch.Count; i++)
            {
                WriteRaw(_intKeyScratch[i]);
                WriteRaw(dict[_intKeyScratch[i]]);
            }
        }

        public void IntSet(string name, HashSet<int> set)
        {
            if (set == null) { Int(name, -1); return; }
            _intKeyScratch.Clear();
            foreach (int v in set) _intKeyScratch.Add(v);
            _intKeyScratch.Sort();
            Int(name, _intKeyScratch.Count);
            Ensure(_intKeyScratch.Count * 4);
            for (int i = 0; i < _intKeyScratch.Count; i++) WriteRaw(_intKeyScratch[i]);
        }

        public void StrSet(string name, HashSet<string> set)
        {
            if (set == null) { Int(name, -1); return; }
            _strKeyScratch.Clear();
            foreach (string v in set) _strKeyScratch.Add(v);
            _strKeyScratch.Sort(StringComparer.Ordinal);
            Int(name, _strKeyScratch.Count);
            for (int i = 0; i < _strKeyScratch.Count; i++) Str(name, _strKeyScratch[i]);
        }

        public void DictStrInt(string name, Dictionary<string, int> dict)
        {
            if (dict == null) { Int(name, -1); return; }
            _strKeyScratch.Clear();
            foreach (var kv in dict) _strKeyScratch.Add(kv.Key);
            _strKeyScratch.Sort(StringComparer.Ordinal);
            Int(name, _strKeyScratch.Count);
            for (int i = 0; i < _strKeyScratch.Count; i++)
            {
                Str(name, _strKeyScratch[i]);
                Int(name, dict[_strKeyScratch[i]]);
            }
        }

        public void DictVec2IInt(string name, Dictionary<Int2, int> dict)
        {
            if (dict == null) { Int(name, -1); return; }
            _dictScratch.Clear();
            foreach (var kv in dict) _dictScratch.Add(kv);
            _dictScratch.Sort(CompareKey);
            Int(name, _dictScratch.Count);
            Ensure(_dictScratch.Count * 12);
            for (int i = 0; i < _dictScratch.Count; i++)
            {
                WriteRaw(_dictScratch[i].Key.X);
                WriteRaw(_dictScratch[i].Key.Y);
                WriteRaw(_dictScratch[i].Value);
            }
        }

        private static readonly Comparison<KeyValuePair<Int2, int>> CompareKey = (a, b) => a.Key.CompareTo(b.Key);

        #endregion

        #region 내부

        public int ReserveInt(string name)
        {
            int pos = _len;
            Int(name, 0);
            return pos;
        }

        public void PatchInt(int pos, int v)
        {
            _buf[pos] = (byte)v;
            _buf[pos + 1] = (byte)(v >> 8);
            _buf[pos + 2] = (byte)(v >> 16);
            _buf[pos + 3] = (byte)(v >> 24);
        }

        private void WriteRaw(int v)
        {
            _buf[_len] = (byte)v;
            _buf[_len + 1] = (byte)(v >> 8);
            _buf[_len + 2] = (byte)(v >> 16);
            _buf[_len + 3] = (byte)(v >> 24);
            _len += 4;
        }

        private void Ensure(int extra)
        {
            int need = _len + extra;
            if (need <= _buf.Length) return;
            int cap = _buf.Length * 2;
            while (cap < need) cap *= 2;
            Array.Resize(ref _buf, cap);
        }

        #endregion
    }
}
