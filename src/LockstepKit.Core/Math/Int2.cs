using System;

namespace LockstepKit.Core
{
    /// <summary>
    /// 2D 정수 격자 좌표 (결정론 시뮬레이션용).
    /// UnityEngine.Vector2Int 대체 순수 C# 값 타입.
    /// </summary>
    public struct Int2 : IEquatable<Int2>, IComparable<Int2>
    {
        public int X;
        public int Y;

        public static readonly Int2 Zero = new Int2(0, 0);
        public static readonly Int2 One = new Int2(1, 1);
        public static readonly Int2 Up = new Int2(0, 1);
        public static readonly Int2 Down = new Int2(0, -1);
        public static readonly Int2 Left = new Int2(-1, 0);
        public static readonly Int2 Right = new Int2(1, 0);

        public Int2(int x, int y)
        {
            X = x;
            Y = y;
        }

        public static Int2 operator +(Int2 a, Int2 b) => new Int2(a.X + b.X, a.Y + b.Y);
        public static Int2 operator -(Int2 a, Int2 b) => new Int2(a.X - b.X, a.Y - b.Y);
        public static Int2 operator -(Int2 a) => new Int2(-a.X, -a.Y);
        public static Int2 operator *(Int2 a, int s) => new Int2(a.X * s, a.Y * s);
        public static Int2 operator *(int s, Int2 a) => new Int2(a.X * s, a.Y * s);
        public static bool operator ==(Int2 a, Int2 b) => a.X == b.X && a.Y == b.Y;
        public static bool operator !=(Int2 a, Int2 b) => a.X != b.X || a.Y != b.Y;

        public bool Equals(Int2 other) => X == other.X && Y == other.Y;
        public override bool Equals(object obj) => obj is Int2 other && Equals(other);
        public override int GetHashCode() => unchecked((X * 397) ^ Y);

        public int CompareTo(Int2 other)
        {
            int c = X.CompareTo(other.X);
            return c != 0 ? c : Y.CompareTo(other.Y);
        }

        public override string ToString() => $"({X}, {Y})";
    }

    /// <summary>
    /// 3D 정수 좌표 (서브타일 밀리미터 단위 위치 등 결정론 시뮬레이션용).
    /// </summary>
    public struct Int3 : IEquatable<Int3>
    {
        public int X;
        public int Y;
        public int Z;

        public static readonly Int3 Zero = new Int3(0, 0, 0);

        public Int3(int x, int y, int z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Int3 operator +(Int3 a, Int3 b) => new Int3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Int3 operator -(Int3 a, Int3 b) => new Int3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static bool operator ==(Int3 a, Int3 b) => a.X == b.X && a.Y == b.Y && a.Z == b.Z;
        public static bool operator !=(Int3 a, Int3 b) => !(a == b);

        public bool Equals(Int3 other) => X == other.X && Y == other.Y && Z == other.Z;
        public override bool Equals(object obj) => obj is Int3 other && Equals(other);
        public override int GetHashCode() => unchecked((((X * 397) ^ Y) * 397) ^ Z);
        public override string ToString() => $"({X}, {Y}, {Z})";
    }

    /// <summary>
    /// 3D 부동소수점 벡터 (표시·스냅샷 보관용 — 시뮬레이션 권위 계산은 정수 사용 권장).
    /// </summary>
    public struct Vec3 : IEquatable<Vec3>
    {
        public float X;
        public float Y;
        public float Z;

        public static readonly Vec3 Zero = new Vec3(0f, 0f, 0f);

        public Vec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public bool Equals(Vec3 other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);
        public override bool Equals(object obj) => obj is Vec3 other && Equals(other);
        public override int GetHashCode() => unchecked((((X.GetHashCode() * 397) ^ Y.GetHashCode()) * 397) ^ Z.GetHashCode());
        public override string ToString() => $"({X:F3}, {Y:F3}, {Z:F3})";
    }

    /// <summary>
    /// 쿼터니언 회전값 (표시·스냅샷 보관용).
    /// </summary>
    public struct Quat : IEquatable<Quat>
    {
        public float X;
        public float Y;
        public float Z;
        public float W;

        public static readonly Quat Identity = new Quat(0f, 0f, 0f, 1f);

        public Quat(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public bool Equals(Quat other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z) && W.Equals(other.W);
        public override bool Equals(object obj) => obj is Quat other && Equals(other);
        public override int GetHashCode() => unchecked((((((X.GetHashCode() * 397) ^ Y.GetHashCode()) * 397) ^ Z.GetHashCode()) * 397) ^ W.GetHashCode());
        public override string ToString() => $"({X:F3}, {Y:F3}, {Z:F3}, {W:F3})";
    }
}
