using System.Numerics;

namespace MysticMotors.Server.Network;

// ═══════════════════════════════════════════════════════════════════════════
// MESSAGE IDS — shared between client and server
// ═══════════════════════════════════════════════════════════════════════════

/// <summary>
/// Messages sent from CLIENT → SERVER.
/// </summary>
public enum ClientMessageType : byte
{
    // ── Connection ──
    Handshake           = 1,   // Client sends identity on connect
    Heartbeat           = 2,   // Keep-alive

    // ── Position Sync (Unreliable, 30Hz) ──
    PositionUpdate      = 10,  // Car position, rotation, speed, velocity

    // ── Game Events (Reliable) ──
    CheckpointCrossed   = 20,  // Client reports crossing a checkpoint
    RaceFinished        = 21,  // Client reports crossing finish line on final lap
    ReadyForRace        = 22,  // Client has loaded the track scene

    // ── Spells (Reliable) ──
    SpellCastRequest    = 30,  // Client wants to cast a spell
    SpellTargetHit      = 31,  // Client reports a spell projectile hit

    // ── Chat / Emotes ──
    EmoteTriggered      = 40,
}

/// <summary>
/// Messages sent from SERVER → CLIENT.
/// </summary>
public enum ServerMessageType : byte
{
    // ── Connection ──
    HandshakeAck        = 1,   // Server confirms handshake, assigns player slot
    PlayerJoined        = 2,   // A new player joined the race
    PlayerLeft          = 3,   // A player disconnected
    Heartbeat           = 4,

    // ── Position Sync (Unreliable, 30Hz) ──
    WorldSnapshot       = 10,  // All car positions in a single packet

    // ── Race State (Reliable) ──
    RaceConfig          = 20,  // Track data, player list, bot list
    CountdownStart      = 21,  // Race countdown begins
    RaceStart           = 22,  // GO! Physics enabled
    LapCompleted        = 23,  // A specific car completed a lap
    PositionUpdate      = 24,  // Authoritative race standings (1st, 2nd, 3rd...)
    PlayerFinished      = 25,  // A specific player crossed the finish line
    RaceComplete        = 26,  // Race is over, results attached
    PlayerEliminated    = 27,  // Elimination mode: a player was eliminated

    // ── Spells (Reliable) ──
    SpellCastConfirmed  = 30,  // Server approved a spell cast
    SpellCastDenied     = 31,  // Server rejected a spell cast (cooldown, debuff, etc.)
    SpellEffectApplied  = 32,  // A spell effect was applied to a target

    // ── Anti-Cheat ──
    SpeedWarning        = 50,  // Server detected suspicious speed
    PositionCorrection  = 51,  // Server is overriding client position

    // ── Chat / Emotes ──
    EmoteBroadcast      = 60,
}

// ═══════════════════════════════════════════════════════════════════════════
// MESSAGE STRUCTS — binary-serializable data payloads
// ═══════════════════════════════════════════════════════════════════════════

/// <summary>
/// Compact 3D vector for network serialization (12 bytes).
/// Uses System.Numerics.Vector3 on server, maps to UnityEngine.Vector3 on client.
/// </summary>
public struct NetVector3
{
    public float X, Y, Z;

    public NetVector3(float x, float y, float z) { X = x; Y = y; Z = z; }

    public void Write(BinaryWriter w) { w.Write(X); w.Write(Y); w.Write(Z); }
    public static NetVector3 Read(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    public float SqrDistanceTo(NetVector3 other)
    {
        float dx = X - other.X, dy = Y - other.Y, dz = Z - other.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    public override string ToString() => $"({X:F2}, {Y:F2}, {Z:F2})";
}

/// <summary>
/// Compact quaternion for network serialization (16 bytes).
/// </summary>
public struct NetQuaternion
{
    public float X, Y, Z, W;

    public NetQuaternion(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }

    public void Write(BinaryWriter w) { w.Write(X); w.Write(Y); w.Write(Z); w.Write(W); }
    public static NetQuaternion Read(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
}

// ─── Client → Server Messages ─────────────────────────────────────────────

public struct HandshakeMsg
{
    public string Uid;          // Firebase Auth UID
    public string Username;
    public string CarId;
    public string SkinId;
    public string WheelsSkuId;
    public string SpoilerSkuId;
    public string BoostSkuId;
    public string UnderglowSkuId;
    public int Trophies;
    public int CarRating;
    public int AvatarId;
    public string[] SpellDeck;  // Equipped spell IDs
    public string RaceId;       // Firestore Race document ID

    public void Write(BinaryWriter w)
    {
        w.Write(Uid ?? "");
        w.Write(Username ?? "");
        w.Write(CarId ?? "");
        w.Write(SkinId ?? "");
        w.Write(WheelsSkuId ?? "");
        w.Write(SpoilerSkuId ?? "");
        w.Write(BoostSkuId ?? "");
        w.Write(UnderglowSkuId ?? "");
        w.Write(Trophies);
        w.Write(CarRating);
        w.Write(AvatarId);
        w.Write((byte)(SpellDeck?.Length ?? 0));
        if (SpellDeck != null)
            foreach (var s in SpellDeck) w.Write(s ?? "");
        w.Write(RaceId ?? "");
    }

    public static HandshakeMsg Read(BinaryReader r)
    {
        var msg = new HandshakeMsg
        {
            Uid = r.ReadString(),
            Username = r.ReadString(),
            CarId = r.ReadString(),
            SkinId = r.ReadString(),
            WheelsSkuId = r.ReadString(),
            SpoilerSkuId = r.ReadString(),
            BoostSkuId = r.ReadString(),
            UnderglowSkuId = r.ReadString(),
            Trophies = r.ReadInt32(),
            CarRating = r.ReadInt32(),
            AvatarId = r.ReadInt32(),
        };
        int spellCount = r.ReadByte();
        msg.SpellDeck = new string[spellCount];
        for (int i = 0; i < spellCount; i++)
            msg.SpellDeck[i] = r.ReadString();
        msg.RaceId = r.ReadString();
        return msg;
    }
}

/// <summary>
/// High-frequency car state update (sent unreliable at 30Hz).
/// Compact: ~64 bytes per packet.
/// </summary>
public struct CarPositionMsg
{
    public NetVector3 BrainPosition;
    public NetQuaternion BrainRotation;
    public NetVector3 BodyLocalOffset;   // Body position relative to brain
    public NetQuaternion BodyLocalRotation;
    public NetVector3 Velocity;
    public float Speed;                  // m/s
    public byte Flags;                   // Bitfield: IsDrifting(0), IsBoosting(1), IsPhantom(2), IsArcanist(3)

    public bool IsDrifting  => (Flags & 0x01) != 0;
    public bool IsBoosting  => (Flags & 0x02) != 0;
    public bool IsPhantom   => (Flags & 0x04) != 0;
    public bool IsArcanist  => (Flags & 0x08) != 0;

    public static byte PackFlags(bool drift, bool boost, bool phantom, bool arcanist)
    {
        byte f = 0;
        if (drift)    f |= 0x01;
        if (boost)    f |= 0x02;
        if (phantom)  f |= 0x04;
        if (arcanist) f |= 0x08;
        return f;
    }

    public void Write(BinaryWriter w)
    {
        BrainPosition.Write(w);
        BrainRotation.Write(w);
        BodyLocalOffset.Write(w);
        BodyLocalRotation.Write(w);
        Velocity.Write(w);
        w.Write(Speed);
        w.Write(Flags);
    }

    public static CarPositionMsg Read(BinaryReader r) => new()
    {
        BrainPosition = NetVector3.Read(r),
        BrainRotation = NetQuaternion.Read(r),
        BodyLocalOffset = NetVector3.Read(r),
        BodyLocalRotation = NetQuaternion.Read(r),
        Velocity = NetVector3.Read(r),
        Speed = r.ReadSingle(),
        Flags = r.ReadByte(),
    };
}

public struct CheckpointCrossedMsg
{
    public int CheckpointIndex;
    public int CurrentLap;
    public NetVector3 Position;   // Client's position at crossing (for validation)
    public float RaceTime;        // Client's local race elapsed time

    public void Write(BinaryWriter w)
    {
        w.Write(CheckpointIndex);
        w.Write(CurrentLap);
        Position.Write(w);
        w.Write(RaceTime);
    }

    public static CheckpointCrossedMsg Read(BinaryReader r) => new()
    {
        CheckpointIndex = r.ReadInt32(),
        CurrentLap = r.ReadInt32(),
        Position = NetVector3.Read(r),
        RaceTime = r.ReadSingle(),
    };
}

public struct SpellCastRequestMsg
{
    public string SpellId;
    public NetVector3 CastDirection;
    public byte TargetSlot;  // 0xFF = no target (AoE/self)

    public void Write(BinaryWriter w)
    {
        w.Write(SpellId ?? "");
        CastDirection.Write(w);
        w.Write(TargetSlot);
    }

    public static SpellCastRequestMsg Read(BinaryReader r) => new()
    {
        SpellId = r.ReadString(),
        CastDirection = NetVector3.Read(r),
        TargetSlot = r.ReadByte(),
    };
}

// ─── Server → Client Messages ─────────────────────────────────────────────

public struct HandshakeAckMsg
{
    public byte AssignedSlot;     // Player slot index (0-7)
    public bool Success;
    public string ErrorMessage;

    public void Write(BinaryWriter w)
    {
        w.Write(AssignedSlot);
        w.Write(Success);
        w.Write(ErrorMessage ?? "");
    }

    public static HandshakeAckMsg Read(BinaryReader r) => new()
    {
        AssignedSlot = r.ReadByte(),
        Success = r.ReadBoolean(),
        ErrorMessage = r.ReadString(),
    };
}

public struct PlayerJoinedMsg
{
    public byte Slot;
    public string Username;
    public string CarId;
    public string SkinId;
    public string WheelsSkuId;
    public string SpoilerSkuId;
    public string BoostSkuId;
    public string UnderglowSkuId;
    public int Trophies;
    public int CarRating;
    public int AvatarId;

    public void Write(BinaryWriter w)
    {
        w.Write(Slot);
        w.Write(Username ?? "");
        w.Write(CarId ?? "");
        w.Write(SkinId ?? "");
        w.Write(WheelsSkuId ?? "");
        w.Write(SpoilerSkuId ?? "");
        w.Write(BoostSkuId ?? "");
        w.Write(UnderglowSkuId ?? "");
        w.Write(Trophies);
        w.Write(CarRating);
        w.Write(AvatarId);
    }

    public static PlayerJoinedMsg Read(BinaryReader r) => new()
    {
        Slot = r.ReadByte(),
        Username = r.ReadString(),
        CarId = r.ReadString(),
        SkinId = r.ReadString(),
        WheelsSkuId = r.ReadString(),
        SpoilerSkuId = r.ReadString(),
        BoostSkuId = r.ReadString(),
        UnderglowSkuId = r.ReadString(),
        Trophies = r.ReadInt32(),
        CarRating = r.ReadInt32(),
        AvatarId = r.ReadInt32(),
    };
}

/// <summary>
/// A complete snapshot of all car states in the race.
/// Sent unreliable at tick rate (30Hz). This is the primary sync packet.
/// Format: [CarCount][CarState0][CarState1]...[CarStateN]
/// </summary>
public struct WorldSnapshotMsg
{
    public float ServerTime;      // Authoritative server race elapsed time
    public CarSnapshot[] Cars;

    public struct CarSnapshot
    {
        public byte Slot;             // Player/bot slot index
        public NetVector3 Position;
        public NetQuaternion Rotation;
        public NetVector3 BodyOffset;
        public NetQuaternion BodyRotation;
        public NetVector3 Velocity;
        public float Speed;
        public byte Flags;            // Drift/Boost/Phantom/Arcanist

        public void Write(BinaryWriter w)
        {
            w.Write(Slot);
            Position.Write(w);
            Rotation.Write(w);
            BodyOffset.Write(w);
            BodyRotation.Write(w);
            Velocity.Write(w);
            w.Write(Speed);
            w.Write(Flags);
        }

        public static CarSnapshot Read(BinaryReader r) => new()
        {
            Slot = r.ReadByte(),
            Position = NetVector3.Read(r),
            Rotation = NetQuaternion.Read(r),
            BodyOffset = NetVector3.Read(r),
            BodyRotation = NetQuaternion.Read(r),
            Velocity = NetVector3.Read(r),
            Speed = r.ReadSingle(),
            Flags = r.ReadByte(),
        };
    }

    public void Write(BinaryWriter w)
    {
        w.Write(ServerTime);
        w.Write((byte)(Cars?.Length ?? 0));
        if (Cars != null)
            foreach (var car in Cars) car.Write(w);
    }

    public static WorldSnapshotMsg Read(BinaryReader r)
    {
        var msg = new WorldSnapshotMsg { ServerTime = r.ReadSingle() };
        int count = r.ReadByte();
        msg.Cars = new CarSnapshot[count];
        for (int i = 0; i < count; i++)
            msg.Cars[i] = CarSnapshot.Read(r);
        return msg;
    }
}

public struct RaceConfigMsg
{
    public string TrackId;
    public string GameMode;
    public int TotalLaps;
    public int TotalCheckpoints;
    public PlayerSlotInfo[] Players;
    public BotSlotInfo[] Bots;

    public struct PlayerSlotInfo
    {
        public byte Slot;
        public string Username;
        public string CarId;
        public int Trophies;
        public int CarRating;
        public int AvatarId;

        public void Write(BinaryWriter w)
        {
            w.Write(Slot);
            w.Write(Username ?? "");
            w.Write(CarId ?? "");
            w.Write(Trophies);
            w.Write(CarRating);
            w.Write(AvatarId);
        }

        public static PlayerSlotInfo Read(BinaryReader r) => new()
        {
            Slot = r.ReadByte(),
            Username = r.ReadString(),
            CarId = r.ReadString(),
            Trophies = r.ReadInt32(),
            CarRating = r.ReadInt32(),
            AvatarId = r.ReadInt32(),
        };
    }

    public struct BotSlotInfo
    {
        public byte Slot;
        public string DisplayName;
        public string CarId;
        public int Trophies;
        public int Rating;

        public void Write(BinaryWriter w)
        {
            w.Write(Slot);
            w.Write(DisplayName ?? "");
            w.Write(CarId ?? "");
            w.Write(Trophies);
            w.Write(Rating);
        }

        public static BotSlotInfo Read(BinaryReader r) => new()
        {
            Slot = r.ReadByte(),
            DisplayName = r.ReadString(),
            CarId = r.ReadString(),
            Trophies = r.ReadInt32(),
            Rating = r.ReadInt32(),
        };
    }

    public void Write(BinaryWriter w)
    {
        w.Write(TrackId ?? "");
        w.Write(GameMode ?? "");
        w.Write(TotalLaps);
        w.Write(TotalCheckpoints);
        w.Write((byte)(Players?.Length ?? 0));
        if (Players != null) foreach (var p in Players) p.Write(w);
        w.Write((byte)(Bots?.Length ?? 0));
        if (Bots != null) foreach (var b in Bots) b.Write(w);
    }

    public static RaceConfigMsg Read(BinaryReader r)
    {
        var msg = new RaceConfigMsg
        {
            TrackId = r.ReadString(),
            GameMode = r.ReadString(),
            TotalLaps = r.ReadInt32(),
            TotalCheckpoints = r.ReadInt32(),
        };
        int pCount = r.ReadByte();
        msg.Players = new PlayerSlotInfo[pCount];
        for (int i = 0; i < pCount; i++) msg.Players[i] = PlayerSlotInfo.Read(r);
        int bCount = r.ReadByte();
        msg.Bots = new BotSlotInfo[bCount];
        for (int i = 0; i < bCount; i++) msg.Bots[i] = BotSlotInfo.Read(r);
        return msg;
    }
}

public struct LapCompletedMsg
{
    public byte Slot;
    public int LapNumber;
    public float LapTime;

    public void Write(BinaryWriter w) { w.Write(Slot); w.Write(LapNumber); w.Write(LapTime); }
    public static LapCompletedMsg Read(BinaryReader r) => new()
    { Slot = r.ReadByte(), LapNumber = r.ReadInt32(), LapTime = r.ReadSingle() };
}

public struct RacePositionUpdateMsg
{
    public RaceStanding[] Standings;

    public struct RaceStanding
    {
        public byte Slot;
        public byte Position;   // 1st, 2nd, 3rd...
        public int CurrentLap;
        public int LastCheckpoint;

        public void Write(BinaryWriter w) { w.Write(Slot); w.Write(Position); w.Write(CurrentLap); w.Write(LastCheckpoint); }
        public static RaceStanding Read(BinaryReader r) => new()
        { Slot = r.ReadByte(), Position = r.ReadByte(), CurrentLap = r.ReadInt32(), LastCheckpoint = r.ReadInt32() };
    }

    public void Write(BinaryWriter w)
    {
        w.Write((byte)(Standings?.Length ?? 0));
        if (Standings != null) foreach (var s in Standings) s.Write(w);
    }

    public static RacePositionUpdateMsg Read(BinaryReader r)
    {
        int count = r.ReadByte();
        var msg = new RacePositionUpdateMsg { Standings = new RaceStanding[count] };
        for (int i = 0; i < count; i++) msg.Standings[i] = RaceStanding.Read(r);
        return msg;
    }
}

public struct PlayerFinishedMsg
{
    public byte Slot;
    public byte FinishPosition;
    public float TotalRaceTime;

    public void Write(BinaryWriter w) { w.Write(Slot); w.Write(FinishPosition); w.Write(TotalRaceTime); }
    public static PlayerFinishedMsg Read(BinaryReader r) => new()
    { Slot = r.ReadByte(), FinishPosition = r.ReadByte(), TotalRaceTime = r.ReadSingle() };
}

public struct RaceCompleteMsg
{
    public string RaceResultJson;  // The full EndRaceResponse from Firebase, forwarded to client

    public void Write(BinaryWriter w) { w.Write(RaceResultJson ?? ""); }
    public static RaceCompleteMsg Read(BinaryReader r) => new() { RaceResultJson = r.ReadString() };
}

public struct SpellCastConfirmedMsg
{
    public byte CasterSlot;
    public string SpellId;
    public NetVector3 CastDirection;
    public byte TargetSlot;
    public float CooldownSeconds;

    public void Write(BinaryWriter w)
    {
        w.Write(CasterSlot);
        w.Write(SpellId ?? "");
        CastDirection.Write(w);
        w.Write(TargetSlot);
        w.Write(CooldownSeconds);
    }

    public static SpellCastConfirmedMsg Read(BinaryReader r) => new()
    {
        CasterSlot = r.ReadByte(),
        SpellId = r.ReadString(),
        CastDirection = NetVector3.Read(r),
        TargetSlot = r.ReadByte(),
        CooldownSeconds = r.ReadSingle(),
    };
}

public struct SpellCastDeniedMsg
{
    public string Reason;
    public void Write(BinaryWriter w) { w.Write(Reason ?? ""); }
    public static SpellCastDeniedMsg Read(BinaryReader r) => new() { Reason = r.ReadString() };
}

public struct SpellEffectAppliedMsg
{
    public byte TargetSlot;
    public string SpellId;
    public float Duration;
    public byte CasterSlot;

    public void Write(BinaryWriter w) { w.Write(TargetSlot); w.Write(SpellId ?? ""); w.Write(Duration); w.Write(CasterSlot); }
    public static SpellEffectAppliedMsg Read(BinaryReader r) => new()
    { TargetSlot = r.ReadByte(), SpellId = r.ReadString(), Duration = r.ReadSingle(), CasterSlot = r.ReadByte() };
}

// ═══════════════════════════════════════════════════════════════════════════
// PACKET HELPERS
// ═══════════════════════════════════════════════════════════════════════════

/// <summary>
/// Utility to serialize/deserialize packets with a 1-byte message type header.
/// </summary>
public static class PacketWriter
{
    /// <summary>
    /// Creates a packet with the message type header pre-written.
    /// Use the returned BinaryWriter to write payload, then call Finish().
    /// </summary>
    public static (MemoryStream Stream, BinaryWriter Writer) Begin(byte messageType)
    {
        var stream = new MemoryStream(128);
        var writer = new BinaryWriter(stream);
        writer.Write(messageType);
        return (stream, writer);
    }

    /// <summary>
    /// Gets the final packet bytes from the stream.
    /// </summary>
    public static byte[] Finish(MemoryStream stream)
    {
        return stream.ToArray();
    }

    /// <summary>
    /// Convenience: write a complete server message in one call.
    /// </summary>
    public static byte[] WriteServerMessage(ServerMessageType type, Action<BinaryWriter> writePayload)
    {
        var (stream, writer) = Begin((byte)type);
        writePayload(writer);
        return Finish(stream);
    }

    /// <summary>
    /// Convenience: write a complete client message in one call.
    /// </summary>
    public static byte[] WriteClientMessage(ClientMessageType type, Action<BinaryWriter> writePayload)
    {
        var (stream, writer) = Begin((byte)type);
        writePayload(writer);
        return Finish(stream);
    }
}
