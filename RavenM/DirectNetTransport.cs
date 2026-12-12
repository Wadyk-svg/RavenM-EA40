using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using SimpleJSON;
using Steamworks;

namespace RavenM
{
    /// <summary>
    /// Lightweight TCP transport (NoDelay = true) for non-Steam Direct IP / LAN / VPN (Radmin/ZeroTier) play.
    /// Carries both lobby metadata (channel 1) and IngameNetManager packets (channel 2).
    /// </summary>
    public static class DirectNetTransport
    {
        public const byte CHANNEL_LOBBY = 1;
        public const byte CHANNEL_GAME = 2;

        public static bool IsDirectMode => !SteamManager.Initialized;

        public static bool IsHost { get; private set; }
        public static bool IsConnected { get; private set; }
        public static string LastError { get; private set; } = string.Empty;

        public static CSteamID LocalId { get; private set; } = new CSteamID(100001UL);
        public static CSteamID HostId { get; } = new CSteamID(100001UL);
        public static string LocalPlayerName { get; set; } = Environment.UserName;

        // Lobby state mirrored from host
        public static readonly Dictionary<string, string> LobbyData = new Dictionary<string, string>();
        public static readonly Dictionary<ulong, Dictionary<string, string>> MemberData = new Dictionary<ulong, Dictionary<string, string>>();
        public static readonly Dictionary<ulong, string> MemberNames = new Dictionary<ulong, string>();
        public static readonly List<CSteamID> Members = new List<CSteamID>();

        private static TcpListener _listener;
        private static Thread _acceptThread;
        private static volatile bool _running;

        private static readonly object _clientsLock = new object();
        private static readonly Dictionary<ulong, TcpClient> _hostClients = new Dictionary<ulong, TcpClient>();
        private static ulong _nextClientId = 100002UL;

        private static TcpClient _clientSocket;

        public struct IncomingFrame
        {
            public ulong SenderId;
            public byte Channel;
            public byte[] Payload;
        }

        public static readonly ConcurrentQueue<IncomingFrame> GameQueue = new ConcurrentQueue<IncomingFrame>();
        public static readonly ConcurrentQueue<IncomingFrame> LobbyQueue = new ConcurrentQueue<IncomingFrame>();

        public static void ResetLobbyState()
        {
            LobbyData.Clear();
            MemberData.Clear();
            MemberNames.Clear();
            Members.Clear();
            while (GameQueue.TryDequeue(out _)) { }
            while (LobbyQueue.TryDequeue(out _)) { }
            LastError = string.Empty;
        }

        public static bool StartHost(int port, string playerName)
        {
            Stop();
            ResetLobbyState();

            LocalPlayerName = string.IsNullOrWhiteSpace(playerName) ? Environment.UserName : playerName.Trim();
            LocalId = HostId;
            IsHost = true;
            IsConnected = true;

            Members.Add(HostId);
            MemberNames[HostId.m_SteamID] = LocalPlayerName;
            MemberData[HostId.m_SteamID] = new Dictionary<string, string>();

            try
            {
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
                _running = true;

                _acceptThread = new Thread(AcceptLoop) { IsBackground = true };
                _acceptThread.Start();

                Plugin.logger.LogInfo($"[DirectNet] Host listening on port {port} as {LocalPlayerName}");
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"Failed to host on port {port}: {ex.Message}";
                Plugin.logger.LogError($"[DirectNet] {LastError}");
                Stop();
                return false;
            }
        }

        public static bool ConnectClient(string hostIp, int port, string playerName)
        {
            Stop();
            ResetLobbyState();

            LocalPlayerName = string.IsNullOrWhiteSpace(playerName) ? Environment.UserName : playerName.Trim();
            IsHost = false;

            try
            {
                _clientSocket = new TcpClient();
                _clientSocket.NoDelay = true;
                var ar = _clientSocket.BeginConnect(hostIp.Trim(), port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                {
                    _clientSocket.Close();
                    LastError = $"Connection to {hostIp}:{port} timed out.";
                    return false;
                }
                _clientSocket.EndConnect(ar);

                _running = true;
                IsConnected = true;

                var t = new Thread(() => ReadLoop(_clientSocket, HostId.m_SteamID)) { IsBackground = true };
                t.Start();

                var hello = new JSONObject();
                hello["type"] = "hello";
                hello["name"] = LocalPlayerName;
                SendLobbyJsonToHost(hello.ToString());

                Plugin.logger.LogInfo($"[DirectNet] Connected to {hostIp}:{port} as {LocalPlayerName}");
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"Failed to connect to {hostIp}:{port}: {ex.Message}";
                Plugin.logger.LogError($"[DirectNet] {LastError}");
                Stop();
                return false;
            }
        }

        public static void Stop()
        {
            _running = false;
            IsConnected = false;
            IsHost = false;

            try { _listener?.Stop(); } catch { }
            _listener = null;

            try { _clientSocket?.Close(); } catch { }
            _clientSocket = null;

            lock (_clientsLock)
            {
                foreach (var kv in _hostClients)
                {
                    try { kv.Value.Close(); } catch { }
                }
                _hostClients.Clear();
            }
        }

        private static void AcceptLoop()
        {
            while (_running && _listener != null)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    ulong clientId;
                    lock (_clientsLock)
                    {
                        clientId = _nextClientId++;
                        _hostClients[clientId] = client;
                    }
                    Plugin.logger.LogInfo($"[DirectNet] Client {clientId} connected from {client.Client.RemoteEndPoint}");
                    var t = new Thread(() => ReadLoop(client, clientId)) { IsBackground = true };
                    t.Start();
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private static void ReadLoop(TcpClient client, ulong peerId)
        {
            try
            {
                var stream = client.GetStream();
                byte[] lenBuf = new byte[4];
                while (_running && client.Connected)
                {
                    if (!ReadExact(stream, lenBuf, 4))
                        break;
                    int totalLen = BitConverter.ToInt32(lenBuf, 0);
                    if (totalLen <= 0 || totalLen > 16 * 1024 * 1024)
                        break;

                    byte[] buf = new byte[totalLen];
                    if (!ReadExact(stream, buf, totalLen))
                        break;

                    byte channel = buf[0];
                    byte[] payload = new byte[totalLen - 1];
                    Buffer.BlockCopy(buf, 1, payload, 0, payload.Length);

                    var frame = new IncomingFrame
                    {
                        SenderId = peerId,
                        Channel = channel,
                        Payload = payload
                    };

                    if (channel == CHANNEL_GAME)
                    {
                        if (IsHost)
                        {
                            // Relay to all other clients immediately
                            BroadcastFrame(CHANNEL_GAME, payload, exceptClientId: peerId);
                        }
                        GameQueue.Enqueue(frame);
                    }
                    else if (channel == CHANNEL_LOBBY)
                    {
                        LobbyQueue.Enqueue(frame);
                    }
                }
            }
            catch { }
            finally
            {
                if (IsHost)
                {
                    lock (_clientsLock)
                    {
                        _hostClients.Remove(peerId);
                    }
                    var leave = new JSONObject();
                    leave["type"] = "disconnect";
                    leave["id"] = peerId.ToString();
                    LobbyQueue.Enqueue(new IncomingFrame { SenderId = peerId, Channel = CHANNEL_LOBBY, Payload = Encoding.UTF8.GetBytes(leave.ToString()) });
                }
                else
                {
                    IsConnected = false;
                }
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0)
                    return false;
                offset += read;
            }
            return true;
        }

        private static void WriteFrame(TcpClient client, byte channel, byte[] payload)
        {
            if (client == null || !client.Connected) return;
            try
            {
                int totalLen = 1 + payload.Length;
                byte[] packet = new byte[4 + totalLen];
                Buffer.BlockCopy(BitConverter.GetBytes(totalLen), 0, packet, 0, 4);
                packet[4] = channel;
                Buffer.BlockCopy(payload, 0, packet, 5, payload.Length);
                var stream = client.GetStream();
                lock (client)
                {
                    stream.Write(packet, 0, packet.Length);
                }
            }
            catch { }
        }

        public static void BroadcastFrame(byte channel, byte[] payload, ulong exceptClientId = 0)
        {
            lock (_clientsLock)
            {
                foreach (var kv in _hostClients)
                {
                    if (kv.Key == exceptClientId) continue;
                    WriteFrame(kv.Value, channel, payload);
                }
            }
        }

        public static void SendToClient(ulong clientId, byte channel, byte[] payload)
        {
            lock (_clientsLock)
            {
                if (_hostClients.TryGetValue(clientId, out var client))
                    WriteFrame(client, channel, payload);
            }
        }

        public static void SendGamePacketToServer(byte[] packetData)
        {
            if (IsHost)
            {
                // Host sends directly to all connected clients
                BroadcastFrame(CHANNEL_GAME, packetData);
            }
            else if (_clientSocket != null && _clientSocket.Connected)
            {
                WriteFrame(_clientSocket, CHANNEL_GAME, packetData);
            }
        }

        public static void SendLobbyJsonToHost(string json)
        {
            if (_clientSocket != null && _clientSocket.Connected)
                WriteFrame(_clientSocket, CHANNEL_LOBBY, Encoding.UTF8.GetBytes(json));
        }

        public static void BroadcastLobbyJson(string json, ulong exceptClientId = 0)
        {
            BroadcastFrame(CHANNEL_LOBBY, Encoding.UTF8.GetBytes(json), exceptClientId);
        }

        public static void SendLobbyJsonToClient(ulong clientId, string json)
        {
            SendToClient(clientId, CHANNEL_LOBBY, Encoding.UTF8.GetBytes(json));
        }

        public static string GetLobbyData(string key)
        {
            return LobbyData.TryGetValue(key, out string val) ? val : string.Empty;
        }

        public static string GetMemberData(CSteamID memberId, string key)
        {
            if (MemberData.TryGetValue(memberId.m_SteamID, out var dict) && dict.TryGetValue(key, out string val))
                return val;
            return string.Empty;
        }

        public static string GetMemberName(CSteamID memberId)
        {
            return MemberNames.TryGetValue(memberId.m_SteamID, out string name) ? name : $"Player {memberId.m_SteamID}";
        }
    }
}
