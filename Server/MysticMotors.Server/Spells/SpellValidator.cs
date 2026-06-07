using MysticMotors.Server.Network;

namespace MysticMotors.Server.Spells;

/// <summary>
/// Server-side spell validation: enforces cooldowns, debuff restrictions,
/// and broadcasts confirmed casts to all clients.
/// </summary>
public class SpellValidator
{
    private readonly GameServer _server;

    // Per-slot spell cooldown tracking (spellId → next available time)
    private readonly Dictionary<byte, Dictionary<string, float>> _cooldowns = new();

    // Per-slot active debuffs (spellId → expiry time)
    private readonly Dictionary<byte, Dictionary<string, float>> _activeDebuffs = new();

    // Spell definitions (loaded from config or hardcoded for now)
    private readonly Dictionary<string, SpellDef> _spellDefs = new();

    public struct SpellDef
    {
        public string SpellId;
        public float CooldownSeconds;
        public float Duration;         // 0 = instant
        public bool RequiresTarget;
        public bool BlockedByIceLock;
        public bool BlockedByPowerOut;
    }

    public SpellValidator(GameServer server)
    {
        _server = server;
        InitializeSpellDefinitions();
    }

    public void RegisterSlot(byte slot)
    {
        _cooldowns[slot] = new Dictionary<string, float>();
        _activeDebuffs[slot] = new Dictionary<string, float>();
    }

    /// <summary>
    /// Validate and process a spell cast request.
    /// Returns true if the cast is approved.
    /// </summary>
    public bool TryProcessCast(byte casterSlot, SpellCastRequestMsg request, float serverTime)
    {
        // 1. Check spell exists
        if (!_spellDefs.TryGetValue(request.SpellId, out var spellDef))
        {
            SendDenied(casterSlot, "Unknown spell");
            return false;
        }

        // 2. Check cooldown
        if (_cooldowns.TryGetValue(casterSlot, out var cd) &&
            cd.TryGetValue(request.SpellId, out var nextAvailable) &&
            serverTime < nextAvailable)
        {
            SendDenied(casterSlot, $"On cooldown ({nextAvailable - serverTime:F1}s remaining)");
            return false;
        }

        // 3. Check debuffs that block casting
        if (_activeDebuffs.TryGetValue(casterSlot, out var debuffs))
        {
            // Support both client Firebase IDs and legacy internal names
            bool hasIceLock = (debuffs.ContainsKey("spell_2382r2jk") && debuffs["spell_2382r2jk"] > serverTime) ||
                              (debuffs.ContainsKey("ice_lock") && debuffs["ice_lock"] > serverTime);
            if (spellDef.BlockedByIceLock && hasIceLock)
            {
                SendDenied(casterSlot, "Blocked by Ice Lock");
                return false;
            }

            bool hasPowerOut = (debuffs.ContainsKey("spell_0tk74qn8") && debuffs["spell_0tk74qn8"] > serverTime) ||
                               (debuffs.ContainsKey("power_out") && debuffs["power_out"] > serverTime);
            if (spellDef.BlockedByPowerOut && hasPowerOut)
            {
                SendDenied(casterSlot, "Blocked by Power Out");
                return false;
            }
        }

        // 4. Validate target exists (if required)
        if (spellDef.RequiresTarget && request.TargetSlot != 0xFF)
        {
            var target = _server.GetSession(request.TargetSlot);
            if (target == null || target.IsDisconnected || target.HasFinished || target.IsEliminated)
            {
                SendDenied(casterSlot, "Invalid target");
                return false;
            }
        }

        // 5. APPROVED — apply cooldown
        if (!_cooldowns.ContainsKey(casterSlot))
            _cooldowns[casterSlot] = new Dictionary<string, float>();
        _cooldowns[casterSlot][request.SpellId] = serverTime + spellDef.CooldownSeconds;

        // 6. Apply debuff to target (if applicable)
        if (spellDef.Duration > 0 && request.TargetSlot != 0xFF)
        {
            ApplyDebuff(request.TargetSlot, request.SpellId, serverTime + spellDef.Duration);

            // Notify target
            var effectPacket = PacketWriter.WriteServerMessage(ServerMessageType.SpellEffectApplied, w =>
            {
                new SpellEffectAppliedMsg
                {
                    TargetSlot = request.TargetSlot,
                    SpellId = request.SpellId,
                    Duration = spellDef.Duration,
                    CasterSlot = casterSlot,
                }.Write(w);
            });
            _server.BroadcastReliable(effectPacket);
        }

        // 7. Broadcast confirmed cast to all clients
        var confirmPacket = PacketWriter.WriteServerMessage(ServerMessageType.SpellCastConfirmed, w =>
        {
            new SpellCastConfirmedMsg
            {
                CasterSlot = casterSlot,
                SpellId = request.SpellId,
                CastDirection = request.CastDirection,
                TargetSlot = request.TargetSlot,
                CooldownSeconds = spellDef.CooldownSeconds,
            }.Write(w);
        });
        _server.BroadcastReliable(confirmPacket);

        Log($"Spell APPROVED: Slot {casterSlot} cast '{request.SpellId}' → target {request.TargetSlot}");
        return true;
    }

    /// <summary>
    /// Apply a debuff to a slot.
    /// </summary>
    public void ApplyDebuff(byte slot, string debuffId, float expiryTime)
    {
        if (!_activeDebuffs.ContainsKey(slot))
            _activeDebuffs[slot] = new Dictionary<string, float>();

        _activeDebuffs[slot][debuffId] = expiryTime;
    }

    /// <summary>
    /// Tick — clean up expired debuffs.
    /// </summary>
    public void Tick(float serverTime)
    {
        foreach (var (slot, debuffs) in _activeDebuffs)
        {
            var expired = debuffs.Where(kv => kv.Value <= serverTime).Select(kv => kv.Key).ToList();
            foreach (var key in expired) debuffs.Remove(key);
        }
    }

    private void SendDenied(byte slot, string reason)
    {
        var session = _server.GetSession(slot);
        if (session == null) return;

        var packet = PacketWriter.WriteServerMessage(ServerMessageType.SpellCastDenied, w =>
        {
            new SpellCastDeniedMsg { Reason = reason }.Write(w);
        });
        session.SendReliable(packet);

        Log($"Spell DENIED for slot {slot}: {reason}");
    }

    /// <summary>
    /// Initialize spell definitions. In production, load from Firebase config or JSON.
    /// These values should match the Unity-side spell data.
    /// </summary>
    private void InitializeSpellDefinitions()
    {
        // Core spells — cooldowns and properties, using Firebase IDs from client SpellIdRegistry
        RegisterSpell("spell_cd3res63", cooldown: 8f,  duration: 0,    requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Fireball
        RegisterSpell("spell_2382r2jk", cooldown: 12f, duration: 3f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Ice Lock
        RegisterSpell("spell_mmt7v0j0", cooldown: 10f, duration: 0,    requiresTarget: false, blockedByIce: true,  blockedByPowerOut: true);  // Shockwave
        RegisterSpell("spell_hg6ddry4", cooldown: 15f, duration: 0,    requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Meteor Wrath
        RegisterSpell("spell_1h69nt0e", cooldown: 20f, duration: 5f,   requiresTarget: false, blockedByIce: true,  blockedByPowerOut: false); // Storm Aura
        RegisterSpell("spell_3tgjmyqv", cooldown: 18f, duration: 3f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Supersonic
        RegisterSpell("spell_2dg5get6", cooldown: 18f, duration: 3f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Phase Shift
        RegisterSpell("spell_kdh7hy7r", cooldown: 10f, duration: 0,    requiresTarget: false, blockedByIce: false, blockedByPowerOut: false); // Phantom Veil
        RegisterSpell("spell_vcqct6hp", cooldown: 15f, duration: 4f,   requiresTarget: false, blockedByIce: true,  blockedByPowerOut: false); // Overdrive
        RegisterSpell("spell_pbvvrhw7", cooldown: 15f, duration: 5f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Tiny Terror
        RegisterSpell("spell_0tk74qn8", cooldown: 15f, duration: 4f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Power Out
        RegisterSpell("spell_cez3dcf4", cooldown: 14f, duration: 4f,   requiresTarget: false, blockedByIce: true,  blockedByPowerOut: true);  // Void Blades
        RegisterSpell("spell_zdgrp9zk", cooldown: 18f, duration: 3f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);  // Sky Reaper
        RegisterSpell("spell_11pe1m2e", cooldown: 0f,  duration: 0f,   requiresTarget: false, blockedByIce: false, blockedByPowerOut: false); // Demolition
        RegisterSpell("Demolition",     cooldown: 0f,  duration: 0f,   requiresTarget: false, blockedByIce: false, blockedByPowerOut: false); // Demolition fallback

        // Legacy / fallback mapping (backward compatibility with internal names)
        RegisterSpell("phantom",     cooldown: 10f, duration: 0,    requiresTarget: false, blockedByIce: false, blockedByPowerOut: false);
        RegisterSpell("ice_lock",    cooldown: 12f, duration: 3f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);
        RegisterSpell("power_out",   cooldown: 15f, duration: 4f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);
        RegisterSpell("arcanist",    cooldown: 20f, duration: 5f,   requiresTarget: false, blockedByIce: true,  blockedByPowerOut: false);
        RegisterSpell("tiny_terror", cooldown: 15f, duration: 5f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);
        RegisterSpell("time_warp",   cooldown: 18f, duration: 3f,   requiresTarget: true,  blockedByIce: true,  blockedByPowerOut: true);
    }

    private void RegisterSpell(string id, float cooldown, float duration, bool requiresTarget, bool blockedByIce, bool blockedByPowerOut)
    {
        _spellDefs[id] = new SpellDef
        {
            SpellId = id,
            CooldownSeconds = cooldown,
            Duration = duration,
            RequiresTarget = requiresTarget,
            BlockedByIceLock = blockedByIce,
            BlockedByPowerOut = blockedByPowerOut,
        };
    }

    private static void Log(string msg)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [SpellValidator] {msg}");
    }
}
