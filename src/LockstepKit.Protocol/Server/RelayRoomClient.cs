using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LockstepKit.Protocol.Messages;
using LockstepKit.Protocol.Transport;

namespace LockstepKit.Protocol.Server
{
    /// <summary>중계서버(또는 RoomAllocator) HTTP API로부터 발급받은 방 입장 정보.</summary>
    public sealed class RelayJoinTicket
    {
        public bool Ok;
        public int StatusCode;
        public string Error;
        public string RoomId;
        public string Host;
        public int Port;
        public string Token;
    }

    /// <summary>
    /// 클라이언트용 중계서버 연동 계층 (<c>netstandard2.1</c> 무의존성 — Unity/Godot/.NET 공용).
    /// <para>
    /// - <c>LockstepKit.RelayServer</c> 및 기존 <c>LockstepKit.RoomAllocator</c> HTTP API와 모두 호환됩니다.<br/>
    /// - 외부 JSON 패키지를 추가하지 않아 클라이언트 빌드 용량 증가가 거의 없습니다.
    /// </para>
    /// </summary>
    public sealed class RelayRoomClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly string _baseUrl;

        public RelayRoomClient(string baseUrl, HttpClient httpClient = null)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new ArgumentException("baseUrl은 비어 있을 수 없습니다.", nameof(baseUrl));
            _baseUrl = baseUrl.TrimEnd('/');
            _ownsHttp = httpClient == null;
            _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        }

        /// <summary>새 방을 생성하고 입장 토큰을 받아옵니다 (<c>POST /v1/rooms</c>).</summary>
        public async Task<RelayJoinTicket> CreateRoomAsync(
            string ticket,
            string gameVersion = "",
            string password = "",
            string roomName = "",
            bool isPublic = true,
            CancellationToken ct = default)
        {
            var sb = new StringBuilder(160);
            sb.Append("{\"ticket\":\"").Append(EscapeJson(ticket ?? "")).Append('"');
            sb.Append(",\"gameVersion\":\"").Append(EscapeJson(gameVersion ?? "")).Append('"');
            sb.Append(",\"password\":\"").Append(EscapeJson(password ?? "")).Append('"');
            sb.Append(",\"roomName\":\"").Append(EscapeJson(roomName ?? "")).Append('"');
            sb.Append(",\"isPublic\":").Append(isPublic ? "true" : "false").Append('}');

            return await PostTicketAsync("/v1/rooms", sb.ToString(), ct).ConfigureAwait(false);
        }

        /// <summary>기존 방 참가용 입장 토큰을 받아옵니다 (<c>POST /v1/rooms/{roomId}/join</c>).</summary>
        public async Task<RelayJoinTicket> JoinRoomAsync(
            string roomId,
            string ticket,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(roomId))
                return new RelayJoinTicket { Ok = false, StatusCode = 400, Error = "invalid_room_id" };

            string body = "{\"ticket\":\"" + EscapeJson(ticket ?? "") + "\"}";
            return await PostTicketAsync("/v1/rooms/" + Uri.EscapeDataString(roomId) + "/join", body, ct).ConfigureAwait(false);
        }

        /// <summary>공개 방 목록을 조회합니다 (<c>GET /v1/rooms/public</c>).</summary>
        public async Task<PublicRoomSummary[]> ListPublicRoomsAsync(bool includeInGame = false, CancellationToken ct = default)
        {
            string url = _baseUrl + "/v1/rooms/public" + (includeInGame ? "?inGame=1" : "");
            using (var resp = await _http.GetAsync(url, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode) return Array.Empty<PublicRoomSummary>();
                string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                return ParsePublicRooms(json);
            }
        }

        /// <summary>
        /// 발급받은 <see cref="RelayJoinTicket"/>으로 <see cref="ITransport"/>를 연결하고,
        /// 연결 직후 <see cref="MessageType.JoinRequest"/>를 자동 전송합니다.
        /// </summary>
        public static bool ConnectAndJoin(
            ITransport transport,
            RelayJoinTicket joinTicket,
            string playerName,
            string gameVersion = "",
            string password = "")
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            if (joinTicket == null || !joinTicket.Ok) return false;

            Action<int> onConnected = null;
            onConnected = peerId =>
            {
                transport.PeerConnected -= onConnected;
                var writer = transport.GetWriter();
                MessageSerializer.WriteMessage(writer, MessageType.JoinRequest, new JoinRequestMessage
                {
                    PlayerName = playerName ?? "Player",
                    Version = gameVersion ?? "",
                    Password = password ?? "",
                    ProtocolVersion = NetworkConst.ProtocolVersion,
                    JoinToken = joinTicket.Token ?? "",
                });
                transport.SendTo(peerId, writer, DeliveryMethod.ReliableOrdered);
            };

            transport.PeerConnected += onConnected;
            if (!transport.Connect(joinTicket.Host, joinTicket.Port))
            {
                transport.PeerConnected -= onConnected;
                return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_ownsHttp) _http.Dispose();
        }

        private async Task<RelayJoinTicket> PostTicketAsync(string path, string jsonBody, CancellationToken ct)
        {
            try
            {
                using (var content = new StringContent(jsonBody, Encoding.UTF8, "application/json"))
                using (var resp = await _http.PostAsync(_baseUrl + path, content, ct).ConfigureAwait(false))
                {
                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    int code = (int)resp.StatusCode;
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new RelayJoinTicket
                        {
                            Ok = false,
                            StatusCode = code,
                            Error = ExtractJsonString(body, "error") ?? $"http_{code}",
                        };
                    }

                    string roomId = ExtractJsonString(body, "roomId");
                    string host = ExtractJsonString(body, "host");
                    string token = ExtractJsonString(body, "token");
                    int port = ExtractJsonInt(body, "port");

                    if (string.IsNullOrEmpty(roomId) || string.IsNullOrEmpty(host) || port <= 0 || string.IsNullOrEmpty(token))
                    {
                        return new RelayJoinTicket
                        {
                            Ok = false,
                            StatusCode = 502,
                            Error = "malformed_response",
                        };
                    }

                    return new RelayJoinTicket
                    {
                        Ok = true,
                        StatusCode = code,
                        RoomId = roomId,
                        Host = host,
                        Port = port,
                        Token = token,
                    };
                }
            }
            catch (Exception ex)
            {
                return new RelayJoinTicket
                {
                    Ok = false,
                    StatusCode = 0,
                    Error = ex.Message,
                };
            }
        }

        // ── 경량 JSON 유틸 (netstandard2.1 외부 패키지 무의존) ──

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static PublicRoomSummary[] ParsePublicRooms(string json)
        {
            if (string.IsNullOrEmpty(json)) return Array.Empty<PublicRoomSummary>();
            int arrStart = json.IndexOf('[');
            int arrEnd = json.LastIndexOf(']');
            if (arrStart < 0 || arrEnd <= arrStart) return Array.Empty<PublicRoomSummary>();

            var list = new List<PublicRoomSummary>();
            int pos = arrStart + 1;
            while (pos < arrEnd)
            {
                int objStart = json.IndexOf('{', pos);
                if (objStart < 0 || objStart >= arrEnd) break;
                int objEnd = FindMatchingBrace(json, objStart, arrEnd);
                if (objEnd < 0) break;

                string obj = json.Substring(objStart, objEnd - objStart + 1);
                string roomId = ExtractJsonString(obj, "roomId");
                if (!string.IsNullOrEmpty(roomId))
                {
                    list.Add(new PublicRoomSummary
                    {
                        RoomId = roomId,
                        RoomName = ExtractJsonString(obj, "roomName") ?? roomId,
                        GameVersion = ExtractJsonString(obj, "gameVersion") ?? "",
                        HasPassword = ExtractJsonBool(obj, "hasPassword"),
                        InGame = ExtractJsonBool(obj, "inGame"),
                        ConnectedCount = ExtractJsonInt(obj, "connectedCount"),
                        MaxPlayers = ExtractJsonInt(obj, "maxPlayers"),
                        CreatedAtUnix = ExtractJsonLong(obj, "createdAtUnix"),
                    });
                }
                pos = objEnd + 1;
            }
            return list.ToArray();
        }

        private static int FindMatchingBrace(string s, int start, int limit)
        {
            int depth = 0;
            bool inStr = false;
            bool esc = false;
            for (int i = start; i <= limit; i++)
            {
                char c = s[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                }
                else
                {
                    if (c == '"') inStr = true;
                    else if (c == '{') depth++;
                    else if (c == '}' && --depth == 0) return i;
                }
            }
            return -1;
        }

        private static int FindFieldValueStart(string json, string fieldName)
        {
            string key = "\"" + fieldName + "\"";
            int idx = json.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return -1;
            int colon = json.IndexOf(':', idx + key.Length);
            if (colon < 0) return -1;
            int p = colon + 1;
            while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
            return p < json.Length ? p : -1;
        }

        private static string ExtractJsonString(string json, string fieldName)
        {
            int p = FindFieldValueStart(json, fieldName);
            if (p < 0 || json[p] != '"') return null;
            p++;
            var sb = new StringBuilder();
            while (p < json.Length)
            {
                char c = json[p++];
                if (c == '"') return sb.ToString();
                if (c == '\\' && p < json.Length)
                {
                    char n = json[p++];
                    switch (n)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (p + 4 <= json.Length && int.TryParse(json.Substring(p, 4), System.Globalization.NumberStyles.HexNumber, null, out int code))
                            {
                                sb.Append((char)code);
                                p += 4;
                            }
                            break;
                        default: sb.Append(n); break;
                    }
                }
                else sb.Append(c);
            }
            return null;
        }

        private static int ExtractJsonInt(string json, string fieldName)
        {
            return (int)ExtractJsonLong(json, fieldName);
        }

        private static long ExtractJsonLong(string json, string fieldName)
        {
            int p = FindFieldValueStart(json, fieldName);
            if (p < 0) return 0;
            int end = p;
            if (end < json.Length && json[end] == '-') end++;
            while (end < json.Length && char.IsDigit(json[end])) end++;
            return long.TryParse(json.Substring(p, end - p), out long v) ? v : 0;
        }

        private static bool ExtractJsonBool(string json, string fieldName)
        {
            int p = FindFieldValueStart(json, fieldName);
            if (p < 0) return false;
            return json.IndexOf("true", p, StringComparison.OrdinalIgnoreCase) == p;
        }
    }
}
