using System;
using System.IO;
using System.IO.Compression;
using LiteNetLib.Utils;
using LockstepKit.Core.Serialization;

namespace LockstepKit.Protocol.Messages
{
    /// <summary>
    /// 메시지 직렬화/역직렬화 유틸리티 (외부 의존성 없는 경량 바이너리 + Deflate + LiteNetLib).
    /// 제네릭 타입별 정적 슬롯 디스패치로 박싱·리플렉션 없이 AOT/IL2CPP 안전하게 동작합니다.
    /// </summary>
    public static class MessageSerializer
    {
        private static class CodecSlot<T>
        {
            public static Action<BinaryWriter, T> Write;
            public static Func<BinaryReader, T> Read;
        }

        private static void Register<T>(Action<BinaryWriter, T> write, Func<BinaryReader, T> read)
        {
            CodecSlot<T>.Write = write;
            CodecSlot<T>.Read = read;
        }

        static MessageSerializer()
        {
            Register<JoinRequestMessage>(WriteJoinRequest, ReadJoinRequest);
            Register<JoinResponseMessage>(WriteJoinResponse, ReadJoinResponse);
            Register<PlayerInfo>(WritePlayerInfo, ReadPlayerInfo);
            Register<PlayerListMessage>(WritePlayerList, ReadPlayerList);
            Register<RoomSettingsRequestMessage>(WriteRoomSettingsRequest, ReadRoomSettingsRequest);
            Register<LobbySlotEditRequestMessage>(WriteLobbySlotEditRequest, ReadLobbySlotEditRequest);
            Register<AISlotRequestMessage>(WriteAISlotRequest, ReadAISlotRequest);
            Register<PlayerLeftMessage>(WritePlayerLeft, ReadPlayerLeft);
            Register<PlayerReadyMessage>(WritePlayerReady, ReadPlayerReady);
            Register<PlayerUpdateMessage>(WritePlayerUpdate, ReadPlayerUpdate);
            Register<ChatMessage>(WriteChat, ReadChat);
            Register<GameStartMessage>(WriteGameStartMessage, ReadGameStartMessage);
            Register<StartGameRequestMessage>(WriteStartGameRequest, ReadStartGameRequest);
            Register<SceneReadyMessage>(WriteSceneReady, ReadSceneReady);
            Register<GameSettingsMessage>(WriteGameSettings, ReadGameSettings);
            Register<TickInputMessage>(WriteTickInput, ReadTickInput);
            Register<TickInputAckMessage>(WriteTickInputAck, ReadTickInputAck);
            Register<TickSyncMessage>(WriteTickSync, ReadTickSync);
            Register<StateHashMessage>(WriteStateHash, ReadStateHash);
            Register<DesyncDetectedMessage>(WriteDesyncDetected, ReadDesyncDetected);
            Register<DesyncStateReportMessage>(WriteDesyncStateReport, ReadDesyncStateReport);
            Register<PingMessage>(WritePing, ReadPing);
            Register<PongMessage>(WritePong, ReadPong);
            Register<SnapshotRequestMessage>(WriteSnapshotRequest, ReadSnapshotRequest);
            Register<SnapshotChunkMessage>(WriteSnapshotChunk, ReadSnapshotChunk);
            Register<SnapshotAckMessage>(WriteSnapshotAck, ReadSnapshotAck);
        }

        public static void WriteMessage<T>(NetDataWriter writer, MessageType type, T data)
        {
            writer.Put((byte)type);
            byte[] serialized = Serialize(data);
            writer.PutBytesWithLength(serialized);
        }

        public static void WriteMessageType(NetDataWriter writer, MessageType type)
        {
            writer.Put((byte)type);
        }

        public static byte[] Serialize<T>(T data)
        {
            var write = CodecSlot<T>.Write;
            if (write == null)
                throw new NotSupportedException($"Unsupported network message type: {typeof(T).FullName}");

            return BinaryCodec.Pack(bw => write(bw, data), CompressionLevel.Fastest, 128);
        }

        public static MessageType ReadMessageType(NetDataReader reader)
        {
            return (MessageType)reader.GetByte();
        }

        public static T ReadData<T>(NetDataReader reader)
        {
            byte[] data = reader.GetBytesWithLength();
            return Deserialize<T>(data);
        }

        public static T Deserialize<T>(byte[] data)
        {
            var read = CodecSlot<T>.Read;
            if (read == null)
                throw new NotSupportedException($"Unsupported network message type: {typeof(T).FullName}");

            return BinaryCodec.Unpack(data, read);
        }

        public static (MessageType type, T data) ReadMessage<T>(NetDataReader reader)
        {
            var type = ReadMessageType(reader);
            var data = ReadData<T>(reader);
            return (type, data);
        }

        public static void PutIntArray(this NetDataWriter writer, int[] array)
        {
            if (array == null)
            {
                writer.Put(0);
                return;
            }
            writer.Put(array.Length);
            foreach (int value in array) writer.Put(value);
        }

        public static int[] GetIntArray(this NetDataReader reader)
        {
            int length = reader.GetInt();
            if (length == 0) return Array.Empty<int>();
            int[] array = new int[length];
            for (int i = 0; i < length; i++) array[i] = reader.GetInt();
            return array;
        }

        #region 메시지별 바이너리 코덱

        private static void WriteJoinRequest(BinaryWriter bw, JoinRequestMessage m)
        {
            BinaryCodec.WriteString(bw, m.PlayerName);
            BinaryCodec.WriteString(bw, m.Version);
            BinaryCodec.WriteString(bw, m.Password);
            bw.Write(m.ProtocolVersion);
            BinaryCodec.WriteString(bw, m.JoinToken);
        }

        private static JoinRequestMessage ReadJoinRequest(BinaryReader br) => new JoinRequestMessage
        {
            PlayerName = BinaryCodec.ReadString(br),
            Version = BinaryCodec.ReadString(br),
            Password = BinaryCodec.ReadString(br),
            ProtocolVersion = br.ReadInt32(),
            JoinToken = BinaryCodec.ReadString(br),
        };

        private static void WriteJoinResponse(BinaryWriter bw, JoinResponseMessage m)
        {
            bw.Write(m.Accepted);
            bw.Write(m.PlayerId);
            BinaryCodec.WriteString(bw, m.RejectReason);
            bw.Write(m.RejectCode);
            bw.Write(m.IsDedicatedServer);
        }

        private static JoinResponseMessage ReadJoinResponse(BinaryReader br) => new JoinResponseMessage
        {
            Accepted = br.ReadBoolean(),
            PlayerId = br.ReadInt32(),
            RejectReason = BinaryCodec.ReadString(br),
            RejectCode = br.ReadInt32(),
            IsDedicatedServer = br.ReadBoolean(),
        };

        private static void WritePlayerInfo(BinaryWriter bw, PlayerInfo m)
        {
            bw.Write(m.PlayerId);
            BinaryCodec.WriteString(bw, m.PlayerName);
            bw.Write(m.IsReady);
            bw.Write(m.IsHost);
            bw.Write(m.TeamId);
            bw.Write(m.Faction);
            bw.Write(m.IsObserver);
            bw.Write(m.IsNonPlayer);
            bw.Write(m.AiDifficulty);
            bw.Write(m.ColorIndex);
            bw.Write(m.SeatSlot);
            bw.Write(m.SpawnPick);
        }

        private static PlayerInfo ReadPlayerInfo(BinaryReader br) => new PlayerInfo
        {
            PlayerId = br.ReadInt32(),
            PlayerName = BinaryCodec.ReadString(br),
            IsReady = br.ReadBoolean(),
            IsHost = br.ReadBoolean(),
            TeamId = br.ReadInt32(),
            Faction = br.ReadInt32(),
            IsObserver = br.ReadBoolean(),
            IsNonPlayer = br.ReadBoolean(),
            AiDifficulty = br.ReadInt32(),
            ColorIndex = br.ReadInt32(),
            SeatSlot = br.ReadInt32(),
            SpawnPick = br.ReadInt32(),
        };

        private static void WritePlayerList(BinaryWriter bw, PlayerListMessage m)
        {
            if (m.Players == null)
            {
                bw.Write(-1);
            }
            else
            {
                bw.Write(m.Players.Length);
                for (int i = 0; i < m.Players.Length; i++)
                    WritePlayerInfo(bw, m.Players[i]);
            }
            bw.Write(m.GameSpeed);
            BinaryCodec.WriteString(bw, m.StageId);
        }

        private static PlayerListMessage ReadPlayerList(BinaryReader br)
        {
            int len = BinaryCodec.ReadArrayLength(br, 36);
            PlayerInfo[] players = null;
            if (len == 0)
            {
                players = Array.Empty<PlayerInfo>();
            }
            else if (len > 0)
            {
                players = new PlayerInfo[len];
                for (int i = 0; i < len; i++)
                    players[i] = ReadPlayerInfo(br);
            }
            return new PlayerListMessage
            {
                Players = players,
                GameSpeed = br.ReadInt32(),
                StageId = BinaryCodec.ReadString(br),
            };
        }

        private static void WriteRoomSettingsRequest(BinaryWriter bw, RoomSettingsRequestMessage m)
        {
            BinaryCodec.WriteString(bw, m.StageId);
            bw.Write(m.GameSpeed);
            bw.Write(m.MapSlotCount);
            bw.Write(m.ColorCount);
            BinaryCodec.WriteIntArray(bw, m.SeatControls);
            BinaryCodec.WriteIntArray(bw, m.SeatTeams);
        }

        private static RoomSettingsRequestMessage ReadRoomSettingsRequest(BinaryReader br) => new RoomSettingsRequestMessage
        {
            StageId = BinaryCodec.ReadString(br),
            GameSpeed = br.ReadInt32(),
            MapSlotCount = br.ReadInt32(),
            ColorCount = br.ReadInt32(),
            SeatControls = BinaryCodec.ReadIntArray(br),
            SeatTeams = BinaryCodec.ReadIntArray(br),
        };

        private static void WriteLobbySlotEditRequest(BinaryWriter bw, LobbySlotEditRequestMessage m)
        {
            bw.Write(m.Op);
            bw.Write(m.TargetPlayerId);
            bw.Write(m.Value);
            BinaryCodec.WriteString(bw, m.Name);
        }

        private static LobbySlotEditRequestMessage ReadLobbySlotEditRequest(BinaryReader br) => new LobbySlotEditRequestMessage
        {
            Op = br.ReadInt32(),
            TargetPlayerId = br.ReadInt32(),
            Value = br.ReadInt32(),
            Name = BinaryCodec.ReadString(br),
        };

        private static void WriteAISlotRequest(BinaryWriter bw, AISlotRequestMessage m)
        {
            bw.Write(m.Faction);
            bw.Write(m.TeamId);
            bw.Write(m.Difficulty);
            BinaryCodec.WriteString(bw, m.PlayerName);
            bw.Write(m.SeatSlot);
        }

        private static AISlotRequestMessage ReadAISlotRequest(BinaryReader br) => new AISlotRequestMessage
        {
            Faction = br.ReadInt32(),
            TeamId = br.ReadInt32(),
            Difficulty = br.ReadInt32(),
            PlayerName = BinaryCodec.ReadString(br),
            SeatSlot = br.ReadInt32(),
        };

        private static void WritePlayerLeft(BinaryWriter bw, PlayerLeftMessage m)
        {
            bw.Write(m.PlayerId);
            bw.Write(m.WasObserver);
        }

        private static PlayerLeftMessage ReadPlayerLeft(BinaryReader br) => new PlayerLeftMessage
        {
            PlayerId = br.ReadInt32(),
            WasObserver = br.ReadBoolean(),
        };

        private static void WritePlayerReady(BinaryWriter bw, PlayerReadyMessage m)
        {
            bw.Write(m.PlayerId);
            bw.Write(m.IsReady);
        }

        private static PlayerReadyMessage ReadPlayerReady(BinaryReader br) => new PlayerReadyMessage
        {
            PlayerId = br.ReadInt32(),
            IsReady = br.ReadBoolean(),
        };

        private static void WritePlayerUpdate(BinaryWriter bw, PlayerUpdateMessage m)
        {
            WritePlayerInfo(bw, m.Player);
        }

        private static PlayerUpdateMessage ReadPlayerUpdate(BinaryReader br) => new PlayerUpdateMessage
        {
            Player = ReadPlayerInfo(br),
        };

        private static void WriteChat(BinaryWriter bw, ChatMessage m)
        {
            bw.Write(m.PlayerId);
            BinaryCodec.WriteString(bw, m.Message);
            bw.Write(m.Scope);
            bw.Write(m.TargetPlayerId);
        }

        private static ChatMessage ReadChat(BinaryReader br) => new ChatMessage
        {
            PlayerId = br.ReadInt32(),
            Message = BinaryCodec.ReadString(br),
            Scope = br.ReadByte(),
            TargetPlayerId = br.ReadInt32(),
        };

        public static void WriteGameStartMessage(BinaryWriter bw, GameStartMessage m)
        {
            bw.Write(m.RandomSeed);
            bw.Write(m.StartTick);
            bw.Write(m.TickRate);
            bw.Write(m.InputDelay);
            BinaryCodec.WriteString(bw, m.MapName);
            bw.Write(m.SpeedMultiplier);
            BinaryCodec.WriteBytes(bw, m.GameSettingsData);
            BinaryCodec.WriteIntArray(bw, m.RosterPlayerIds);
            BinaryCodec.WriteIntArray(bw, m.RosterFactions);
            BinaryCodec.WriteIntArray(bw, m.RosterIsAI);
            BinaryCodec.WriteIntArray(bw, m.RosterAiDifficulty);
            BinaryCodec.WriteIntArray(bw, m.RosterTeamIds);
            BinaryCodec.WriteIntArray(bw, m.RosterSlotIndex);
            BinaryCodec.WriteIntArray(bw, m.RosterColorIndices);
            BinaryCodec.WriteIntArray(bw, m.RosterSeatIndex);
        }

        public static GameStartMessage ReadGameStartMessage(BinaryReader br) => new GameStartMessage
        {
            RandomSeed = br.ReadUInt32(),
            StartTick = br.ReadInt32(),
            TickRate = br.ReadInt32(),
            InputDelay = br.ReadInt32(),
            MapName = BinaryCodec.ReadString(br),
            SpeedMultiplier = br.ReadInt32(),
            GameSettingsData = BinaryCodec.ReadBytes(br),
            RosterPlayerIds = BinaryCodec.ReadIntArray(br),
            RosterFactions = BinaryCodec.ReadIntArray(br),
            RosterIsAI = BinaryCodec.ReadIntArray(br),
            RosterAiDifficulty = BinaryCodec.ReadIntArray(br),
            RosterTeamIds = BinaryCodec.ReadIntArray(br),
            RosterSlotIndex = BinaryCodec.ReadIntArray(br),
            RosterColorIndices = BinaryCodec.ReadIntArray(br),
            RosterSeatIndex = BinaryCodec.ReadIntArray(br),
        };

        private static void WriteStartGameRequest(BinaryWriter bw, StartGameRequestMessage m)
        {
            WriteGameStartMessage(bw, m.Start);
        }

        private static StartGameRequestMessage ReadStartGameRequest(BinaryReader br) => new StartGameRequestMessage
        {
            Start = ReadGameStartMessage(br),
        };

        private static void WriteSceneReady(BinaryWriter bw, SceneReadyMessage m)
        {
            bw.Write(m.PlayerId);
        }

        private static SceneReadyMessage ReadSceneReady(BinaryReader br) => new SceneReadyMessage
        {
            PlayerId = br.ReadInt32(),
        };

        private static void WriteGameSettings(BinaryWriter bw, GameSettingsMessage m)
        {
            BinaryCodec.WriteString(bw, m.MapName);
            bw.Write(m.MaxPlayers);
            bw.Write(m.GameSpeed);
        }

        private static GameSettingsMessage ReadGameSettings(BinaryReader br) => new GameSettingsMessage
        {
            MapName = BinaryCodec.ReadString(br),
            MaxPlayers = br.ReadInt32(),
            GameSpeed = br.ReadInt32(),
        };

        private static void WriteTickInput(BinaryWriter bw, TickInputMessage m)
        {
            bw.Write(m.Tick);
            bw.Write(m.PlayerId);
            BinaryCodec.WriteBytes(bw, m.CommandData);
        }

        private static TickInputMessage ReadTickInput(BinaryReader br) => new TickInputMessage
        {
            Tick = br.ReadInt32(),
            PlayerId = br.ReadInt32(),
            CommandData = BinaryCodec.ReadBytes(br),
        };

        private static void WriteTickInputAck(BinaryWriter bw, TickInputAckMessage m)
        {
            bw.Write(m.Tick);
            bw.Write(m.PlayerId);
        }

        private static TickInputAckMessage ReadTickInputAck(BinaryReader br) => new TickInputAckMessage
        {
            Tick = br.ReadInt32(),
            PlayerId = br.ReadInt32(),
        };

        private static void WriteTickSync(BinaryWriter bw, TickSyncMessage m)
        {
            bw.Write(m.CurrentTick);
            bw.Write(m.ServerTime);
        }

        private static TickSyncMessage ReadTickSync(BinaryReader br) => new TickSyncMessage
        {
            CurrentTick = br.ReadInt32(),
            ServerTime = br.ReadInt64(),
        };

        private static void WriteStateHash(BinaryWriter bw, StateHashMessage m)
        {
            bw.Write(m.Tick);
            bw.Write(m.PlayerId);
            bw.Write(m.Hash);
        }

        private static StateHashMessage ReadStateHash(BinaryReader br) => new StateHashMessage
        {
            Tick = br.ReadInt32(),
            PlayerId = br.ReadInt32(),
            Hash = br.ReadUInt32(),
        };

        private static void WriteDesyncDetected(BinaryWriter bw, DesyncDetectedMessage m)
        {
            bw.Write(m.Tick);
            BinaryCodec.WriteIntArray(bw, m.MismatchedPlayers);
        }

        private static DesyncDetectedMessage ReadDesyncDetected(BinaryReader br) => new DesyncDetectedMessage
        {
            Tick = br.ReadInt32(),
            MismatchedPlayers = BinaryCodec.ReadIntArray(br),
        };

        private static void WriteDesyncStateReport(BinaryWriter bw, DesyncStateReportMessage m)
        {
            bw.Write(m.Tick);
            bw.Write(m.PlayerId);
            bw.Write(m.FinalHash);
            BinaryCodec.WriteString(bw, m.DetailedState);
        }

        private static DesyncStateReportMessage ReadDesyncStateReport(BinaryReader br) => new DesyncStateReportMessage
        {
            Tick = br.ReadInt32(),
            PlayerId = br.ReadInt32(),
            FinalHash = br.ReadUInt32(),
            DetailedState = BinaryCodec.ReadString(br),
        };

        private static void WritePing(BinaryWriter bw, PingMessage m)
        {
            bw.Write(m.Timestamp);
        }

        private static PingMessage ReadPing(BinaryReader br) => new PingMessage
        {
            Timestamp = br.ReadInt64(),
        };

        private static void WritePong(BinaryWriter bw, PongMessage m)
        {
            bw.Write(m.OriginalTimestamp);
            bw.Write(m.ServerTimestamp);
        }

        private static PongMessage ReadPong(BinaryReader br) => new PongMessage
        {
            OriginalTimestamp = br.ReadInt64(),
            ServerTimestamp = br.ReadInt64(),
        };

        private static void WriteSnapshotRequest(BinaryWriter bw, SnapshotRequestMessage m)
        {
            bw.Write(m.TargetPlayerId);
            bw.Write(m.Reason);
            bw.Write(m.RequestedTick);
        }

        private static SnapshotRequestMessage ReadSnapshotRequest(BinaryReader br) => new SnapshotRequestMessage
        {
            TargetPlayerId = br.ReadInt32(),
            Reason = br.ReadByte(),
            RequestedTick = br.ReadInt32(),
        };

        private static void WriteSnapshotChunk(BinaryWriter bw, SnapshotChunkMessage m)
        {
            bw.Write(m.TransferId);
            bw.Write(m.TargetPlayerId);
            bw.Write(m.SnapshotTick);
            bw.Write(m.ChunkIndex);
            bw.Write(m.TotalChunks);
            bw.Write(m.TotalBytes);
            bw.Write(m.IsCompressed);
            BinaryCodec.WriteBytes(bw, m.Data);
        }

        private static SnapshotChunkMessage ReadSnapshotChunk(BinaryReader br) => new SnapshotChunkMessage
        {
            TransferId = br.ReadInt32(),
            TargetPlayerId = br.ReadInt32(),
            SnapshotTick = br.ReadInt32(),
            ChunkIndex = br.ReadInt32(),
            TotalChunks = br.ReadInt32(),
            TotalBytes = br.ReadInt32(),
            IsCompressed = br.ReadBoolean(),
            Data = BinaryCodec.ReadBytes(br),
        };

        private static void WriteSnapshotAck(BinaryWriter bw, SnapshotAckMessage m)
        {
            bw.Write(m.TransferId);
            bw.Write(m.TargetPlayerId);
            bw.Write(m.RestoredTick);
            bw.Write(m.Success);
        }

        private static SnapshotAckMessage ReadSnapshotAck(BinaryReader br) => new SnapshotAckMessage
        {
            TransferId = br.ReadInt32(),
            TargetPlayerId = br.ReadInt32(),
            RestoredTick = br.ReadInt32(),
            Success = br.ReadBoolean(),
        };

        #endregion
    }
}
