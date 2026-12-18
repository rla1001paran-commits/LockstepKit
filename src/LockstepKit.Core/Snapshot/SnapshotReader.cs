using System;
using System.Collections.Generic;
using System.Text;

namespace LockstepKit.Core.Snapshot
{
    /// <summary>
    /// 결정론 리플레이 스냅샷 읽기 버퍼 (<see cref="SnapshotWriter"/>와 1:1 대칭).
    /// </summary>
    public sealed class SnapshotReader
    {
        private readonly byte[] _buf;
        private readonly int _end;
        private int _pos;

        private readonly List<object> _lists = new List<object>(256);
        private readonly HashSet<object> _registered = new HashSet<object>();

        public SnapshotReader(byte[] buf, int length)
        {
            _buf = buf;
            _end = length;
            _pos = 0;
        }

        public int Position => _pos;
        public bool AtEnd => _pos >= _end;

        private object Register(object list)
        {
            _lists.Add(list);
            _registered.Add(list);
            return list;
        }

        public void Skip(int n)
        {
            if (n < 0 || _pos + n > _end)
                throw new InvalidOperationException($"스냅샷 건너뛰기가 끝을 넘음 ({_pos} + {n} / {_end})");
            _pos += n;
        }

        #region 기본 값

        public int Int()
        {
            if (_pos + 4 > _end)
                throw new InvalidOperationException($"스냅샷 끝을 넘어 읽음 (위치 {_pos})");
            int v = _buf[_pos] | (_buf[_pos + 1] << 8) | (_buf[_pos + 2] << 16) | (_buf[_pos + 3] << 24);
            _pos += 4;
            return v;
        }

        public long Long()
        {
            uint lo = (uint)Int();
            long hi = Int();
            return (hi << 32) | lo;
        }

        public bool Bool()
        {
            if (_pos + 1 > _end)
                throw new InvalidOperationException($"스냅샷 끝을 넘어 읽음 (위치 {_pos})");
            return _buf[_pos++] != 0;
        }

        public float Float() => BitConverter.Int32BitsToSingle(Int());
        public Int2 Vec2I() { int x = Int(); int y = Int(); return new Int2(x, y); }
        public Int3 Vec3I() { int x = Int(); int y = Int(); int z = Int(); return new Int3(x, y, z); }
        public Vec3 Vec3() { float x = Float(); float y = Float(); float z = Float(); return new Vec3(x, y, z); }
        public Quat Quat() { float x = Float(); float y = Float(); float z = Float(); float w = Float(); return new Quat(x, y, z, w); }

        public string Str()
        {
            int n = Int();
            if (n < 0) return null;
            if (_pos + n > _end)
                throw new InvalidOperationException($"스냅샷 끝을 넘어 읽음 (문자열, 위치 {_pos})");
            string s = Encoding.UTF8.GetString(_buf, _pos, n);
            _pos += n;
            return s;
        }

        #endregion

        #region 컬렉션

        public List<Int2> ListVec2I(List<Int2> existing)
        {
            int head = Int();
            if (head == -1) return null;
            if (head >= 0) return (List<Int2>)_lists[head];
            int n = Int();
            var list = existing != null && !_registered.Contains(existing) ? existing : new List<Int2>(n);
            list.Clear();
            for (int i = 0; i < n; i++) list.Add(Vec2I());
            Register(list);
            return list;
        }

        public void ListVec2IInto(List<Int2> target)
        {
            int head = Int();
            if (head == -1) { target.Clear(); return; }
            if (head >= 0)
            {
                var src = (List<Int2>)_lists[head];
                if (!ReferenceEquals(src, target)) { target.Clear(); target.AddRange(src); }
                return;
            }
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) target.Add(Vec2I());
            Register(target);
        }

        public List<int> ListInt(List<int> existing)
        {
            int head = Int();
            if (head == -1) return null;
            if (head >= 0) return (List<int>)_lists[head];
            int n = Int();
            var list = existing != null && !_registered.Contains(existing) ? existing : new List<int>(n);
            list.Clear();
            for (int i = 0; i < n; i++) list.Add(Int());
            Register(list);
            return list;
        }

        public void ListIntInto(List<int> target)
        {
            int head = Int();
            if (head == -1) { target.Clear(); return; }
            if (head >= 0)
            {
                var src = (List<int>)_lists[head];
                if (!ReferenceEquals(src, target)) { target.Clear(); target.AddRange(src); }
                return;
            }
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) target.Add(Int());
            Register(target);
        }

        public void ListPoolInto(Stack<List<Int2>> pool)
        {
            int n = Int();
            pool.Clear();
            if (n <= 0) return;
            var items = new List<Int2>[n];
            for (int i = 0; i < n; i++) items[i] = ListVec2I(null) ?? new List<Int2>();
            for (int i = n - 1; i >= 0; i--) pool.Push(items[i]);
        }

        public int[] IntArray(int[] existing)
        {
            int n = Int();
            if (n < 0) return null;
            var arr = existing != null && existing.Length == n ? existing : new int[n];
            for (int i = 0; i < n; i++) arr[i] = Int();
            return arr;
        }

        public Int2[] Vec2IArray(Int2[] existing)
        {
            int n = Int();
            if (n < 0) return null;
            var arr = existing != null && existing.Length == n ? existing : new Int2[n];
            for (int i = 0; i < n; i++) arr[i] = Vec2I();
            return arr;
        }

        public byte[] ByteArray(byte[] existing)
        {
            int n = Int();
            if (n < 0) return null;
            var arr = existing != null && existing.Length == n ? existing : new byte[n];
            if (_pos + n > _end)
                throw new InvalidOperationException($"스냅샷 끝을 넘어 읽음 (바이트 배열, 위치 {_pos})");
            System.Buffer.BlockCopy(_buf, _pos, arr, 0, n);
            _pos += n;
            return arr;
        }

        public bool[] BoolArray(bool[] existing)
        {
            int n = Int();
            if (n < 0) return null;
            var arr = existing != null && existing.Length == n ? existing : new bool[n];
            for (int i = 0; i < n; i++) arr[i] = Bool();
            return arr;
        }

        public float[] FloatArray(float[] existing)
        {
            int n = Int();
            if (n < 0) return null;
            var arr = existing != null && existing.Length == n ? existing : new float[n];
            for (int i = 0; i < n; i++) arr[i] = Float();
            return arr;
        }

        public int[,] IntGrid(int[,] existing)
        {
            int w = Int();
            if (w < 0) return null;
            int h = Int();
            var grid = existing != null && existing.GetLength(0) == w && existing.GetLength(1) == h ? existing : new int[w, h];
            int bytes = w * h * 4;
            if (_pos + bytes > _end)
                throw new InvalidOperationException($"스냅샷 끝을 넘어 읽음 (격자, 위치 {_pos})");
            System.Buffer.BlockCopy(_buf, _pos, grid, 0, bytes);
            _pos += bytes;
            return grid;
        }

        public void DictVec2IIntInto(Dictionary<Int2, int> target)
        {
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) { Int2 k = Vec2I(); target[k] = Int(); }
        }

        public void DictIntVec2IInto(Dictionary<int, Int2> target)
        {
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) { int k = Int(); target[k] = Vec2I(); }
        }

        public void DictIntIntInto(Dictionary<int, int> target)
        {
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) { int k = Int(); target[k] = Int(); }
        }

        public void IntSetInto(HashSet<int> target)
        {
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) target.Add(Int());
        }

        public void StrSetInto(HashSet<string> target)
        {
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) target.Add(Str());
        }

        public void DictStrIntInto(Dictionary<string, int> target)
        {
            int n = Int();
            target.Clear();
            for (int i = 0; i < n; i++) { string k = Str(); target[k] = Int(); }
        }

        #endregion
    }
}
