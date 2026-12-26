using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using LockstepKit.Protocol.Messages;

namespace LockstepKit.Protocol.Server
{
    /// <summary>
    /// 재접속 · 중도 관전 · 단계적 Desync 복구에서 공용으로 사용하는
    /// 스냅샷 압축·청크 분할/재조립 유틸리티 (외부 DLL 0개, <see cref="DeflateStream"/> 내장 압축).
    /// </summary>
    public static class SnapshotChunkTransfer
    {
        public const int DefaultChunkBytes = 800; // UDP 단편화 회피

        /// <summary>원본 스냅샷 바이트를 압축 후 UDP 전송용 청크 배열로 분할합니다.</summary>
        public static SnapshotChunkMessage[] Split(
            int transferId,
            int targetPlayerId,
            int snapshotTick,
            byte[] rawSnapshot,
            int rawLength,
            bool compress = true,
            int chunkBytes = DefaultChunkBytes)
        {
            if (rawSnapshot == null || rawLength <= 0) return Array.Empty<SnapshotChunkMessage>();
            if (chunkBytes < 64) chunkBytes = DefaultChunkBytes;

            byte[] payload;
            bool isCompressed = false;
            if (compress)
            {
                using (var ms = new MemoryStream(Math.Max(256, rawLength / 2)))
                {
                    using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, true))
                        ds.Write(rawSnapshot, 0, rawLength);
                    if (ms.Length < rawLength)
                    {
                        payload = ms.ToArray();
                        isCompressed = true;
                    }
                    else
                    {
                        payload = new byte[rawLength];
                        Buffer.BlockCopy(rawSnapshot, 0, payload, 0, rawLength);
                    }
                }
            }
            else
            {
                payload = new byte[rawLength];
                Buffer.BlockCopy(rawSnapshot, 0, payload, 0, rawLength);
            }

            int totalChunks = (payload.Length + chunkBytes - 1) / chunkBytes;
            var chunks = new SnapshotChunkMessage[totalChunks];
            for (int i = 0; i < totalChunks; i++)
            {
                int off = i * chunkBytes;
                int len = Math.Min(chunkBytes, payload.Length - off);
                var slice = new byte[len];
                Buffer.BlockCopy(payload, off, slice, 0, len);
                chunks[i] = new SnapshotChunkMessage
                {
                    TransferId = transferId,
                    TargetPlayerId = targetPlayerId,
                    SnapshotTick = snapshotTick,
                    ChunkIndex = i,
                    TotalChunks = totalChunks,
                    TotalBytes = payload.Length,
                    IsCompressed = isCompressed,
                    Data = slice,
                };
            }
            return chunks;
        }
    }

    /// <summary>수신 측 스냅샷 청크 재조립기 (순서 무관 수신 · 중복 방어 · Deflate 해제).</summary>
    public sealed class SnapshotChunkReassembler
    {
        private int _activeTransferId = -1;
        private int _snapshotTick;
        private int _totalChunks;
        private int _totalBytes;
        private bool _isCompressed;
        private byte[][] _chunks;
        private int _receivedCount;

        public int ActiveTransferId => _activeTransferId;
        public float Progress => _totalChunks > 0 ? (float)_receivedCount / _totalChunks : 0f;

        /// <summary>청크를 추가합니다. 모든 청크가 모이면 <c>true</c>와 복원된 원본 스냅샷을 반환합니다.</summary>
        public bool AddChunk(in SnapshotChunkMessage msg, out int snapshotTick, out byte[] rawSnapshot)
        {
            snapshotTick = 0;
            rawSnapshot = null;

            if (msg.TotalChunks <= 0 || msg.ChunkIndex < 0 || msg.ChunkIndex >= msg.TotalChunks || msg.Data == null)
                return false;

            if (msg.TransferId != _activeTransferId)
            {
                _activeTransferId = msg.TransferId;
                _snapshotTick = msg.SnapshotTick;
                _totalChunks = msg.TotalChunks;
                _totalBytes = msg.TotalBytes;
                _isCompressed = msg.IsCompressed;
                _chunks = new byte[msg.TotalChunks][];
                _receivedCount = 0;
            }

            if (_chunks[msg.ChunkIndex] == null)
            {
                _chunks[msg.ChunkIndex] = msg.Data;
                _receivedCount++;
            }

            if (_receivedCount < _totalChunks) return false;

            byte[] joined = new byte[_totalBytes];
            int pos = 0;
            for (int i = 0; i < _totalChunks; i++)
            {
                byte[] part = _chunks[i];
                if (part == null || pos + part.Length > joined.Length)
                {
                    Reset();
                    return false;
                }
                Buffer.BlockCopy(part, 0, joined, pos, part.Length);
                pos += part.Length;
            }

            snapshotTick = _snapshotTick;
            bool compressed = _isCompressed;
            Reset();

            if (!compressed)
            {
                rawSnapshot = joined;
                return true;
            }

            using (var input = new MemoryStream(joined))
            using (var ds = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream(joined.Length * 2))
            {
                ds.CopyTo(output);
                rawSnapshot = output.ToArray();
                return true;
            }
        }

        public void Reset()
        {
            _activeTransferId = -1;
            _totalChunks = 0;
            _receivedCount = 0;
            _chunks = null;
        }
    }

    /// <summary>
    /// 단계적 Desync 복구 사다리(Graded Recovery Ladder).
    /// <para>
    /// 1단계: 해시 불일치 감지 → Desync 리포트 로깅 + 권위 스냅샷 복구 요청.<br/>
    /// 2단계: 쿨다운 내 중복 요청 억제.<br/>
    /// 3단계: 최대 복구 횟수 초과 시 영구 Desync(<see cref="Decision.EscalateTerminal"/>) 판정.
    /// </para>
    /// </summary>
    public sealed class DesyncRecoveryLadder
    {
        public enum Decision
        {
            CooldownSkip = 0,
            RequestSnapshotRecovery = 1,
            EscalateTerminal = 2,
        }

        private struct PlayerState
        {
            public int Attempts;
            public int LastRequestTick;
        }

        private readonly Dictionary<int, PlayerState> _state = new Dictionary<int, PlayerState>();
        public int MaxRecoveryAttempts { get; set; } = 2;
        public int CooldownTicks { get; set; } = 200; // 10초 @ 20Hz

        public Decision Evaluate(int playerId, int tick)
        {
            if (!_state.TryGetValue(playerId, out var st))
                st = new PlayerState { Attempts = 0, LastRequestTick = -CooldownTicks - 1 };

            if (tick - st.LastRequestTick < CooldownTicks)
                return Decision.CooldownSkip;

            if (st.Attempts >= MaxRecoveryAttempts)
                return Decision.EscalateTerminal;

            st.Attempts++;
            st.LastRequestTick = tick;
            _state[playerId] = st;
            return Decision.RequestSnapshotRecovery;
        }

        public void Clear() => _state.Clear();
    }
}
