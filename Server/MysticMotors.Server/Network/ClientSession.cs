using LiteNetLib;
using MysticMotors.Server.Config;

namespace MysticMotors.Server.Network;

/// <summary>
/// Represents a single connected client/player's state on the server.
/// Tracks networking, identity, and the latest car physics state for relay.
/// </summary>
public class ClientSession
{
    // ── Identity ──
    public NetPeer Peer { get; }
    public int PeerId => Peer.Id;
    public byte Slot { get; }           // Assigned player slot (0-based)
    public string Uid { get; private set; } = "";
    public string Username { get; private set; } = "";
    public string CarId { get; private set; } = "";
    public string SkinId { get; private set; } = "";
    public string WheelsSkuId { get; private set; } = "";
    public string SpoilerSkuId { get; private set; } = "";
    public string BoostSkuId { get; private set; } = "";
    public string UnderglowSkuId { get; private set; } = "";
    public int Trophies { get; private set; }
    public int CarRating { get; private set; }
    public int AvatarId { get; private set; }
    public string[] SpellDeck { get; private set; } = Array.Empty<string>();

    // ── Connection State ──
    public bool IsHandshakeComplete { get; private set; }
    public bool IsReadyForRace { get; set; }
    public DateTime ConnectedAt { get; } = DateTime.UtcNow;
    public DateTime LastHeartbeat { get; set; } = DateTime.UtcNow;
    public DateTime LastPositionUpdate { get; set; } = DateTime.UtcNow;

    // ── Latest Car State (for WorldSnapshot relay) ──
    public CarPositionMsg LatestCarState { get; set; }
    public bool HasValidPosition { get; set; }

    // ── Race Progress (server-authoritative) ──
    public int CurrentLap { get; set; } = 1;
    public int LastValidCheckpoint { get; set; } = -1;
    public float FinishTime { get; set; } = -1f;       // -1 = not finished
    public byte FinishPosition { get; set; }
    public bool HasFinished => FinishTime >= 0;
    public bool IsEliminated { get; set; }
    public bool IsDisconnected { get; set; }

    // ── Anti-Cheat ──
    public int SpeedWarnings { get; set; }
    public int PositionWarnings { get; set; }

    public ClientSession(NetPeer peer, byte slot)
    {
        Peer = peer;
        Slot = slot;
    }

    /// <summary>
    /// Apply handshake data from the client.
    /// </summary>
    public void ApplyHandshake(HandshakeMsg handshake)
    {
        Uid = handshake.Uid;
        Username = handshake.Username;
        CarId = handshake.CarId;
        SkinId = handshake.SkinId;
        WheelsSkuId = handshake.WheelsSkuId;
        SpoilerSkuId = handshake.SpoilerSkuId;
        BoostSkuId = handshake.BoostSkuId;
        UnderglowSkuId = handshake.UnderglowSkuId;
        Trophies = handshake.Trophies;
        CarRating = handshake.CarRating;
        AvatarId = handshake.AvatarId;
        SpellDeck = handshake.SpellDeck ?? Array.Empty<string>();
        IsHandshakeComplete = true;
    }

    /// <summary>
    /// Check if this session has timed out (no heartbeat or position).
    /// </summary>
    public bool IsTimedOut(float timeoutSeconds)
    {
        var elapsed = (DateTime.UtcNow - LastHeartbeat).TotalSeconds;
        return elapsed > timeoutSeconds;
    }

    /// <summary>
    /// Send a reliable packet to this client.
    /// </summary>
    public void SendReliable(byte[] data)
    {
        if (Peer.ConnectionState == ConnectionState.Connected)
            Peer.Send(data, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// Send an unreliable packet to this client.
    /// </summary>
    public void SendUnreliable(byte[] data)
    {
        if (Peer.ConnectionState == ConnectionState.Connected)
            Peer.Send(data, DeliveryMethod.Unreliable);
    }

    public override string ToString()
        => $"[Slot {Slot}] {Username} ({Uid}) Car={CarId} Trophies={Trophies}";
}
