using LiteNetLib;
using LiteNetLib.Utils;
using MysticMotors.Server.Config;

namespace MysticMotors.Server.Network;

/// <summary>
/// Core game server: manages client connections, message routing, and the
/// high-frequency position relay loop. Built on LiteNetLib for cross-platform
/// reliable+unreliable UDP networking.
/// </summary>
public class GameServer : INetEventListener, IDisposable
{
    private readonly ServerConfig _config;
    private readonly NetManager _netManager;
    private readonly Dictionary<int, ClientSession> _sessionsByPeerId = new();
    private readonly ClientSession?[] _slots;       // Fixed-size array indexed by slot
    private readonly object _lock = new();
    private bool _isRunning;
    private float _serverTime;                       // Accumulated server time in seconds
    private int _posLogCounter;                       // Throttle position logging

    // ── Events for subsystems to subscribe to ──
    public event Action<ClientSession, HandshakeMsg>? OnHandshakeReceived;
    public event Action<ClientSession, CarPositionMsg>? OnPositionReceived;
    public event Action<ClientSession, CheckpointCrossedMsg>? OnCheckpointCrossed;
    public event Action<ClientSession>? OnRaceFinishedReceived;
    public event Action<ClientSession>? OnReadyForRaceReceived;
    public event Action<ClientSession, SpellCastRequestMsg>? OnSpellCastRequested;
    public event Action<ClientSession>? OnClientDisconnected;
    public event Action<ClientSession>? OnClientConnected;

    public IReadOnlyDictionary<int, ClientSession> Sessions => _sessionsByPeerId;
    public int ConnectedPlayerCount => _sessionsByPeerId.Count;
    public float ServerTime => _serverTime;
    public bool IsRunning => _isRunning;

    public GameServer(ServerConfig config)
    {
        _config = config;
        _slots = new ClientSession[config.MaxPlayers];
        _netManager = new NetManager(this)
        {
            AutoRecycle = true,
            UpdateTime = 1000 / config.TickRateHz,  // Poll interval in ms
            DisconnectTimeout = 10000,               // 10s timeout
            EnableStatistics = true,
            ReuseAddress = true,
        };
    }

    // ═══════════════════════════════════════════════════════════════════
    // LIFECYCLE
    // ═══════════════════════════════════════════════════════════════════

    public void Start()
    {
        _netManager.Start(_config.Port);
        _isRunning = true;
        Log($"Game server started on port {_config.Port} (tick rate: {_config.TickRateHz}Hz, max players: {_config.MaxPlayers})");
    }

    /// <summary>
    /// Must be called in the main loop at the server's tick rate.
    /// Polls for network events and processes all queued messages.
    /// </summary>
    public void Tick(float deltaTime)
    {
        if (!_isRunning) return;

        _serverTime += deltaTime;
        _netManager.PollEvents();
    }

    public void Stop()
    {
        _isRunning = false;
        _netManager.Stop();
        Log("Game server stopped.");
    }

    public void Dispose()
    {
        Stop();
        _netManager.Stop(true);
    }

    // ═══════════════════════════════════════════════════════════════════
    // BROADCASTING
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Build and broadcast the WorldSnapshot to all connected clients (unreliable).
    /// This is the primary sync mechanism — all car positions in one packet.
    /// </summary>
    public void BroadcastWorldSnapshot()
    {
        var cars = new List<WorldSnapshotMsg.CarSnapshot>();

        lock (_lock)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                var session = _slots[i];
                if (session == null || !session.HasValidPosition || session.IsDisconnected) continue;

                var state = session.LatestCarState;
                cars.Add(new WorldSnapshotMsg.CarSnapshot
                {
                    Slot = session.Slot,
                    Position = state.BrainPosition,
                    Rotation = state.BrainRotation,
                    BodyOffset = state.BodyLocalOffset,
                    BodyRotation = state.BodyLocalRotation,
                    Velocity = state.Velocity,
                    Speed = state.Speed,
                    Flags = state.Flags,
                });
            }
        }

        if (cars.Count == 0) return;

        var snapshot = new WorldSnapshotMsg
        {
            ServerTime = _serverTime,
            Cars = cars.ToArray(),
        };

        var packet = PacketWriter.WriteServerMessage(ServerMessageType.WorldSnapshot, w => snapshot.Write(w));
        BroadcastUnreliable(packet);
    }

    /// <summary>
    /// Send a reliable packet to ALL connected clients.
    /// </summary>
    public void BroadcastReliable(byte[] data)
    {
        lock (_lock)
        {
            foreach (var session in _sessionsByPeerId.Values)
                session.SendReliable(data);
        }
    }

    /// <summary>
    /// Send an unreliable packet to ALL connected clients.
    /// </summary>
    public void BroadcastUnreliable(byte[] data)
    {
        lock (_lock)
        {
            foreach (var session in _sessionsByPeerId.Values)
                session.SendUnreliable(data);
        }
    }

    /// <summary>
    /// Send a reliable packet to all clients EXCEPT the specified one.
    /// </summary>
    public void BroadcastReliableExcept(byte[] data, byte exceptSlot)
    {
        lock (_lock)
        {
            foreach (var session in _sessionsByPeerId.Values)
            {
                if (session.Slot != exceptSlot)
                    session.SendReliable(data);
            }
        }
    }

    /// <summary>
    /// Get the session for a specific slot, or null.
    /// </summary>
    public ClientSession? GetSession(byte slot)
    {
        if (slot >= _slots.Length) return null;
        return _slots[slot];
    }

    /// <summary>
    /// Get all active (non-null, non-disconnected) sessions.
    /// </summary>
    public List<ClientSession> GetActiveSessions()
    {
        lock (_lock)
        {
            return _sessionsByPeerId.Values
                .Where(s => !s.IsDisconnected)
                .ToList();
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // INetEventListener — LiteNetLib callbacks
    // ═══════════════════════════════════════════════════════════════════

    public void OnPeerConnected(NetPeer peer)
    {
        lock (_lock)
        {
            // Find next available slot
            byte slot = 255;
            for (byte i = 0; i < _slots.Length; i++)
            {
                if (_slots[i] == null)
                {
                    slot = i;
                    break;
                }
            }

            if (slot == 255)
            {
                Log($"Rejecting connection from {peer.Address} — server full ({_config.MaxPlayers} players).");
                peer.Disconnect();
                return;
            }

            var session = new ClientSession(peer, slot);
            _slots[slot] = session;
            _sessionsByPeerId[peer.Id] = session;

            Log($"Client connected: Peer={peer.Id}, assigned Slot={slot} ({ConnectedPlayerCount}/{_config.MaxPlayers})");
            OnClientConnected?.Invoke(session);
        }
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        lock (_lock)
        {
            if (_sessionsByPeerId.TryGetValue(peer.Id, out var session))
            {
                session.IsDisconnected = true;
                _sessionsByPeerId.Remove(peer.Id);
                _slots[session.Slot] = null;

                Log($"Client disconnected: {session} (reason: {disconnectInfo.Reason})");
                OnClientDisconnected?.Invoke(session);
            }
        }
    }

    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
    {
        ClientSession? session;
        lock (_lock)
        {
            if (!_sessionsByPeerId.TryGetValue(peer.Id, out session)) return;
        }

        if (reader.AvailableBytes < 1) return;

        // First byte is always the message type
        var data = reader.GetRemainingBytes();
        using var stream = new MemoryStream(data);
        using var br = new BinaryReader(stream);
        var msgType = (ClientMessageType)br.ReadByte();

        try
        {
            switch (msgType)
            {
                case ClientMessageType.Handshake:
                    var handshake = HandshakeMsg.Read(br);
                    session.ApplyHandshake(handshake);
                    session.LastHeartbeat = DateTime.UtcNow;
                    Log($"📩 HANDSHAKE from Slot={session.Slot}: uid={handshake.Uid}, name={handshake.Username}, car={handshake.CarId}, spells={handshake.SpellDeck?.Length ?? 0}");
                    OnHandshakeReceived?.Invoke(session, handshake);
                    break;

                case ClientMessageType.Heartbeat:
                    session.LastHeartbeat = DateTime.UtcNow;
                    break;

                case ClientMessageType.PositionUpdate:
                    var posMsg = CarPositionMsg.Read(br);
                    session.LatestCarState = posMsg;
                    session.HasValidPosition = true;
                    session.LastPositionUpdate = DateTime.UtcNow;
                    // Throttle position logs to every 5 seconds per player
                    if ((_posLogCounter++ % (5 * 30)) == 0)
                        Log($"📍 POS Slot={session.Slot}: ({posMsg.BrainPosition.X:F1},{posMsg.BrainPosition.Y:F1},{posMsg.BrainPosition.Z:F1}) speed={posMsg.Speed:F1}");
                    OnPositionReceived?.Invoke(session, posMsg);
                    break;

                case ClientMessageType.CheckpointCrossed:
                    var cpMsg = CheckpointCrossedMsg.Read(br);
                    OnCheckpointCrossed?.Invoke(session, cpMsg);
                    break;

                case ClientMessageType.RaceFinished:
                    Log($"🏆 RACE FINISHED from Slot={session.Slot} ({session.Username})");
                    OnRaceFinishedReceived?.Invoke(session);
                    break;

                case ClientMessageType.ReadyForRace:
                    session.IsReadyForRace = true;
                    Log($"✅ READY FOR RACE: Slot={session.Slot} ({session.Username})");
                    OnReadyForRaceReceived?.Invoke(session);
                    break;

                case ClientMessageType.SpellCastRequest:
                    var spellMsg = SpellCastRequestMsg.Read(br);
                    Log($"🔮 SPELL CAST from Slot={session.Slot}: spell={spellMsg.SpellId}, target={spellMsg.TargetSlot}");
                    OnSpellCastRequested?.Invoke(session, spellMsg);
                    break;

                default:
                    Log($"⚠️ Unknown message type {(int)msgType} from {session}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log($"❌ Error processing {msgType} from {session}: {ex.Message}\n{ex.StackTrace}");
        }
    }

    public void OnConnectionRequest(ConnectionRequest request)
    {
        Log($"🔌 CONNECTION REQUEST from {request.RemoteEndPoint} (players: {ConnectedPlayerCount}/{_config.MaxPlayers})");
        if (ConnectedPlayerCount < _config.MaxPlayers)
        {
            var peer = request.AcceptIfKey(_config.ConnectionKey);
            if (peer == null)
                Log($"❌ Connection rejected — wrong connection key from {request.RemoteEndPoint}");
        }
        else
        {
            Log($"❌ Connection rejected — server full ({_config.MaxPlayers}/{_config.MaxPlayers})");
            request.Reject();
        }
    }

    public void OnNetworkError(System.Net.IPEndPoint endPoint, System.Net.Sockets.SocketError socketError)
    {
        Log($"❌ NETWORK ERROR from {endPoint}: {socketError}");
    }

    public void OnNetworkReceiveUnconnected(System.Net.IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
    {
        // Not used — all communication is connection-based
    }

    private int _latencyLogCounter;
    public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
    {
        // Log latency every 10 updates per peer (~every 10s)
        if ((_latencyLogCounter++ % 10) == 0)
        {
            lock (_lock)
            {
                if (_sessionsByPeerId.TryGetValue(peer.Id, out var session))
                    Log($"📶 PING Slot={session.Slot} ({session.Username}): {latency}ms");
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // LOGGING
    // ═══════════════════════════════════════════════════════════════════

    private static void Log(string message)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [GameServer] {message}");
    }
}
