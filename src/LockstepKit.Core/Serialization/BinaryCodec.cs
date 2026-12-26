using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace LockstepKit.Core.Serialization
{
    /// <summary>
    /// 외부 라이브러리 의존성이 없는 경량 결정론 바이너리 직렬화 유틸리티 (netstandard2.1 / AOT 안전).
    /// - 모든 길이 필드는 잔여 스트림 크기를 검증해 손상·악성 패킷의 과도한 할당(OOM)을 차단합니다.
    /// - 64B 이상 페이로드는 .NET 내장 DeflateStream으로 자동 압축하며, 압축 이득이 없으면 원본 그대로 기록합니다.
    /// </summary>
    public static class BinaryCodec
    {
        private const byte FlagRaw = 0;
        private const byte FlagDeflate = 1;
        private const int CompressThresholdBytes = 64;
        private const int MaxUncompressedBytes = 128 * 1024 * 1024;

        public static byte[] Pack(Action<BinaryWriter> writeAction, CompressionLevel compressionLevel = CompressionLevel.Fastest, int initialCapacity = 128)
        {
            using (var rawMs = new MemoryStream(initialCapacity))
            {
                using (var bw = new BinaryWriter(rawMs, Encoding.UTF8, leaveOpen: true))
                {
                    writeAction(bw);
                }

                byte[] rawBuf = rawMs.GetBuffer();
                int rawLen = (int)rawMs.Length;
                return CompressEnvelope(rawBuf, rawLen, compressionLevel);
            }
        }

        public static byte[] CompressEnvelope(byte[] rawBuf, int rawLen, CompressionLevel compressionLevel = CompressionLevel.Fastest)
        {
            if (rawLen >= CompressThresholdBytes)
            {
                using (var compMs = new MemoryStream(rawLen))
                {
                    compMs.WriteByte(FlagDeflate);
                    compMs.WriteByte((byte)(rawLen & 0xFF));
                    compMs.WriteByte((byte)((rawLen >> 8) & 0xFF));
                    compMs.WriteByte((byte)((rawLen >> 16) & 0xFF));
                    compMs.WriteByte((byte)((rawLen >> 24) & 0xFF));

                    using (var ds = new DeflateStream(compMs, compressionLevel, leaveOpen: true))
                    {
                        ds.Write(rawBuf, 0, rawLen);
                    }

                    if (compMs.Length < rawLen + 1)
                        return compMs.ToArray();
                }
            }

            var outBytes = new byte[rawLen + 1];
            outBytes[0] = FlagRaw;
            if (rawLen > 0)
                Buffer.BlockCopy(rawBuf, 0, outBytes, 1, rawLen);
            return outBytes;
        }

        public static T Unpack<T>(byte[] data, int offset, int count, Func<BinaryReader, T> readFunc)
        {
            if (data == null || offset < 0 || count < 1 || offset + count > data.Length)
                throw new InvalidDataException("Empty or out-of-range binary payload.");

            byte flag = data[offset];
            if (flag == FlagRaw)
            {
                using (var ms = new MemoryStream(data, offset + 1, count - 1, writable: false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true))
                {
                    return readFunc(br);
                }
            }

            if (flag == FlagDeflate)
            {
                if (count < 5)
                    throw new InvalidDataException("Truncated deflate header.");

                int rawLen = data[offset + 1]
                           | (data[offset + 2] << 8)
                           | (data[offset + 3] << 16)
                           | (data[offset + 4] << 24);

                if (rawLen < 0 || rawLen > MaxUncompressedBytes)
                    throw new InvalidDataException($"Invalid uncompressed length: {rawLen}");

                var raw = new byte[rawLen];
                using (var srcMs = new MemoryStream(data, offset + 5, count - 5, writable: false))
                using (var ds = new DeflateStream(srcMs, CompressionMode.Decompress))
                {
                    int got = 0;
                    while (got < rawLen)
                    {
                        int n = ds.Read(raw, got, rawLen - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got != rawLen)
                        throw new InvalidDataException($"Truncated deflate stream: {got}/{rawLen}");
                }

                using (var ms = new MemoryStream(raw, 0, rawLen, writable: false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true))
                {
                    return readFunc(br);
                }
            }

            throw new InvalidDataException($"Unknown binary codec flag: {flag}");
        }

        public static T Unpack<T>(byte[] data, Func<BinaryReader, T> readFunc)
        {
            if (data == null || data.Length == 0)
                throw new InvalidDataException("Empty binary payload.");
            return Unpack(data, 0, data.Length, readFunc);
        }

        private static int ReadCheckedCount(BinaryReader br, int minBytesPerItem)
        {
            int len = br.ReadInt32();
            if (len == -1) return -1;
            if (len < 0)
                throw new InvalidDataException($"Negative length: {len}");
            long rem = br.BaseStream.Length - br.BaseStream.Position;
            if ((long)len * minBytesPerItem > rem)
                throw new InvalidDataException($"Length {len} exceeds remaining stream ({rem}B).");
            return len;
        }

        public static void WriteString(BinaryWriter bw, string value)
        {
            if (value == null)
            {
                bw.Write(-1);
                return;
            }
            if (value.Length == 0)
            {
                bw.Write(0);
                return;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            bw.Write(utf8.Length);
            bw.Write(utf8);
        }

        public static string ReadString(BinaryReader br)
        {
            int len = ReadCheckedCount(br, 1);
            if (len < 0) return null;
            if (len == 0) return string.Empty;
            byte[] utf8 = br.ReadBytes(len);
            if (utf8.Length != len)
                throw new EndOfStreamException("Truncated string payload.");
            return Encoding.UTF8.GetString(utf8);
        }

        public static void WriteBytes(BinaryWriter bw, byte[] value)
        {
            if (value == null)
            {
                bw.Write(-1);
                return;
            }
            bw.Write(value.Length);
            if (value.Length > 0)
                bw.Write(value);
        }

        public static byte[] ReadBytes(BinaryReader br)
        {
            int len = ReadCheckedCount(br, 1);
            if (len < 0) return null;
            if (len == 0) return Array.Empty<byte>();
            byte[] buf = br.ReadBytes(len);
            if (buf.Length != len)
                throw new EndOfStreamException("Truncated byte array.");
            return buf;
        }

        public static void WriteIntArray(BinaryWriter bw, int[] arr)
        {
            if (arr == null)
            {
                bw.Write(-1);
                return;
            }
            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
                bw.Write(arr[i]);
        }

        public static int[] ReadIntArray(BinaryReader br)
        {
            int len = ReadCheckedCount(br, 4);
            if (len < 0) return null;
            if (len == 0) return Array.Empty<int>();
            var arr = new int[len];
            for (int i = 0; i < len; i++)
                arr[i] = br.ReadInt32();
            return arr;
        }

        public static void WriteUIntArray(BinaryWriter bw, uint[] arr)
        {
            if (arr == null)
            {
                bw.Write(-1);
                return;
            }
            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
                bw.Write(arr[i]);
        }

        public static uint[] ReadUIntArray(BinaryReader br)
        {
            int len = ReadCheckedCount(br, 4);
            if (len < 0) return null;
            if (len == 0) return Array.Empty<uint>();
            var arr = new uint[len];
            for (int i = 0; i < len; i++)
                arr[i] = br.ReadUInt32();
            return arr;
        }

        public static void WriteStringArray(BinaryWriter bw, string[] arr)
        {
            if (arr == null)
            {
                bw.Write(-1);
                return;
            }
            bw.Write(arr.Length);
            for (int i = 0; i < arr.Length; i++)
                WriteString(bw, arr[i]);
        }

        public static string[] ReadStringArray(BinaryReader br)
        {
            int len = ReadCheckedCount(br, 4);
            if (len < 0) return null;
            if (len == 0) return Array.Empty<string>();
            var arr = new string[len];
            for (int i = 0; i < len; i++)
                arr[i] = ReadString(br);
            return arr;
        }

        public static int ReadArrayLength(BinaryReader br, int minBytesPerItem)
        {
            return ReadCheckedCount(br, minBytesPerItem);
        }
    }
}
