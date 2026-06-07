using MysticMotors.Server.Network;

namespace MysticMotors.Server.Race;

/// <summary>
/// Manages the race lifecycle as a state machine.
/// States: WaitingForPlayers → Countdown → Racing → Finished → Shutdown
/// </summary>
public class RaceStateMachine
{
    public enum RaceState
    {
        WaitingForPlayers,
        Countdown,
        Racing,
        Finished,
        Shutdown,
    }

    private readonly GameServer _server;
    private readonly CheckpointValidator _checkpointValidator;
    private readonly LapTracker _lapTracker;
    private readonly PositionSorter _positionSorter;
    private readonly int _requiredPlayers;
    private readonly int _countdownSeconds;
    private readonly int _maxRaceDurationSeconds;
    private readonly int _postRaceGraceSeconds;
    private readonly int _totalLaps;

    public RaceState State { get; private set; } = RaceState.WaitingForPlayers;
    public float RaceElapsedTime { get; private set; }
    public float CountdownTimeRemaining { get; private set; }
    public int FinishedCount { get; private set; }

    private float _stateTimer;
    private readonly List<FinishRecord> _finishOrder = new();
    private bool _raceResultSubmitted;

    public event Action? OnCountdownStarted;
    public event Action? OnRaceStarted;
    public event Action<byte, byte, float>? OnPlayerFinished;   // slot, position, time
    public event Action<List<FinishRecord>>? OnRaceComplete;
    public event Action? OnShutdownReady;

    public struct FinishRecord
    {
        public byte Slot;
        public byte Position;
        public float Time;
        public bool IsBot;
    }

    public RaceStateMachine(
        GameServer server,
        CheckpointValidator checkpointValidator,
        LapTracker lapTracker,
        PositionSorter positionSorter,
        int requiredPlayers,
        int countdownSeconds,
        int maxRaceDurationSeconds,
        int postRaceGraceSeconds,
        int totalLaps)
    {
        _server = server;
        _checkpointValidator = checkpointValidator;
        _lapTracker = lapTracker;
        _positionSorter = positionSorter;
        _requiredPlayers = requiredPlayers;
        _countdownSeconds = countdownSeconds;
        _maxRaceDurationSeconds = maxRaceDurationSeconds;
        _postRaceGraceSeconds = postRaceGraceSeconds;
        _totalLaps = totalLaps;
    }

    public void Tick(float deltaTime)
    {
        switch (State)
        {
            case RaceState.WaitingForPlayers:
                TickWaitingForPlayers();
                break;

            case RaceState.Countdown:
                TickCountdown(deltaTime);
                break;

            case RaceState.Racing:
                TickRacing(deltaTime);
                break;

            case RaceState.Finished:
                TickFinished(deltaTime);
                break;

            case RaceState.Shutdown:
                break;
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // STATE HANDLERS
    // ═══════════════════════════════════════════════════════════════════

    private void TickWaitingForPlayers()
    {
        var sessions = _server.GetActiveSessions();
        int readyCount = sessions.Count(s => s.IsReadyForRace);

        if (readyCount >= _requiredPlayers && sessions.All(s => s.IsReadyForRace))
        {
            TransitionTo(RaceState.Countdown);
            CountdownTimeRemaining = _countdownSeconds;
            OnCountdownStarted?.Invoke();

            // Send countdown start to all clients
            var packet = PacketWriter.WriteServerMessage(ServerMessageType.CountdownStart,
                w => w.Write(_countdownSeconds));
            _server.BroadcastReliable(packet);

            Log($"All {readyCount} players ready. Starting {_countdownSeconds}s countdown.");
        }
    }

    private void TickCountdown(float deltaTime)
    {
        CountdownTimeRemaining -= deltaTime;

        if (CountdownTimeRemaining <= 0)
        {
            TransitionTo(RaceState.Racing);
            RaceElapsedTime = 0;
            OnRaceStarted?.Invoke();

            // Send race start signal
            var packet = PacketWriter.WriteServerMessage(ServerMessageType.RaceStart, w => { });
            _server.BroadcastReliable(packet);

            Log("RACE STARTED!");
        }
    }

    private void TickRacing(float deltaTime)
    {
        RaceElapsedTime += deltaTime;

        // Broadcast updated race positions at 2Hz (every ~0.5s)
        _stateTimer += deltaTime;
        if (_stateTimer >= 0.5f)
        {
            _stateTimer = 0;
            BroadcastRacePositions();
        }

        // Check race timeout
        if (RaceElapsedTime >= _maxRaceDurationSeconds)
        {
            Log($"Race timeout after {_maxRaceDurationSeconds}s. Force-finishing remaining players.");
            ForceFinishRemaining();
            TransitionTo(RaceState.Finished);
            _stateTimer = 0;
        }

        // Check if all players/bots have finished
        var sessions = _server.GetActiveSessions();
        if (sessions.Count > 0 && sessions.All(s => s.HasFinished || s.IsEliminated || s.IsDisconnected))
        {
            Log("All players have finished.");
            TransitionTo(RaceState.Finished);
            _stateTimer = 0;
        }
    }

    private void TickFinished(float deltaTime)
    {
        _stateTimer += deltaTime;

        // Submit race result to Firebase on first tick
        if (!_raceResultSubmitted)
        {
            _raceResultSubmitted = true;
            OnRaceComplete?.Invoke(_finishOrder);

            // Send race complete to all clients
            // (The actual EndRaceResponse JSON will be sent by the Firebase subsystem
            //  once it receives the response from recordRaceResult)
        }

        // Grace period before shutdown (let clients view results)
        if (_stateTimer >= _postRaceGraceSeconds)
        {
            TransitionTo(RaceState.Shutdown);
            OnShutdownReady?.Invoke();
            Log("Post-race grace period ended. Server ready for shutdown.");
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // RACE EVENT HANDLERS (called by MessageHandler)
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Called when a client reports crossing a checkpoint.
    /// Returns true if the crossing is valid and accepted.
    /// </summary>
    public bool HandleCheckpointCrossed(ClientSession session, CheckpointCrossedMsg msg)
    {
        if (State != RaceState.Racing) return false;
        if (session.HasFinished || session.IsEliminated) return false;

        if (msg.CheckpointIndex == -1)
        {
            RecordFinish(session);
            return true;
        }

        bool isPlaceholder = _checkpointValidator.IsPlaceholder;
        bool isValid = true;

        if (isPlaceholder)
        {
            if (msg.CurrentLap > session.CurrentLap || msg.CheckpointIndex == -1)
            {
                bool isFinish = (msg.CurrentLap >= _totalLaps + 1 || msg.CheckpointIndex == -1);
                session.CurrentLap = msg.CurrentLap;
                float lapTime = RaceElapsedTime;

                var lapPacket = PacketWriter.WriteServerMessage(ServerMessageType.LapCompleted, w =>
                {
                    new LapCompletedMsg { Slot = session.Slot, LapNumber = session.CurrentLap, LapTime = lapTime }.Write(w);
                });
                _server.BroadcastReliable(lapPacket);

                Log($"[Placeholder] {session} completed lap to {session.CurrentLap}/{_totalLaps}");

                if (isFinish)
                {
                    RecordFinish(session);
                }
            }

            session.LastValidCheckpoint = msg.CheckpointIndex;
            _positionSorter.UpdateProgress(session.Slot, session.CurrentLap, session.LastValidCheckpoint);
            return true;
        }

        // Validate checkpoint sequence and position
        isValid = _checkpointValidator.ValidateCrossing(
            session.Slot,
            msg.CheckpointIndex,
            session.LastValidCheckpoint,
            msg.Position);

        if (!isValid)
        {
            Log($"REJECTED checkpoint {msg.CheckpointIndex} from {session} " +
                $"(expected after {session.LastValidCheckpoint})");
            return false;
        }

        // Update server-side state
        session.LastValidCheckpoint = msg.CheckpointIndex;

        // Check for lap completion
        bool isLapComplete = _lapTracker.RecordCheckpoint(
            session.Slot, msg.CheckpointIndex, session.CurrentLap);

        if (isLapComplete)
        {
            session.CurrentLap++;
            float lapTime = RaceElapsedTime; // Simplified — could track per-lap times

            var lapPacket = PacketWriter.WriteServerMessage(ServerMessageType.LapCompleted, w =>
            {
                new LapCompletedMsg { Slot = session.Slot, LapNumber = session.CurrentLap, LapTime = lapTime }.Write(w);
            });
            _server.BroadcastReliable(lapPacket);

            Log($"{session} completed lap {session.CurrentLap}/{_totalLaps}");

            // Check for race finish
            if (session.CurrentLap > _totalLaps)
            {
                RecordFinish(session);
            }
        }

        // Update position sorting
        _positionSorter.UpdateProgress(session.Slot, session.CurrentLap, session.LastValidCheckpoint);

        return true;
    }

    /// <summary>
    /// Record a player finishing the race.
    /// </summary>
    private void RecordFinish(ClientSession session)
    {
        if (session.HasFinished) return;

        FinishedCount++;
        byte position = (byte)FinishedCount;
        float time = RaceElapsedTime;

        session.FinishPosition = position;
        session.FinishTime = time;

        var record = new FinishRecord
        {
            Slot = session.Slot,
            Position = position,
            Time = time,
            IsBot = false,
        };
        _finishOrder.Add(record);

        OnPlayerFinished?.Invoke(session.Slot, position, time);

        // Broadcast to all clients
        var packet = PacketWriter.WriteServerMessage(ServerMessageType.PlayerFinished, w =>
        {
            new PlayerFinishedMsg { Slot = session.Slot, FinishPosition = position, TotalRaceTime = time }.Write(w);
        });
        _server.BroadcastReliable(packet);

        Log($"{session} FINISHED in position {position} at {time:F2}s");
    }

    /// <summary>
    /// Force-finish all remaining players (timeout scenario).
    /// </summary>
    private void ForceFinishRemaining()
    {
        var sessions = _server.GetActiveSessions();
        // Sort unfinished players by progress (most progress = better position)
        var unfinished = sessions
            .Where(s => !s.HasFinished && !s.IsEliminated && !s.IsDisconnected)
            .OrderByDescending(s => s.CurrentLap)
            .ThenByDescending(s => s.LastValidCheckpoint)
            .ToList();

        foreach (var session in unfinished)
        {
            RecordFinish(session);
        }
    }

    /// <summary>
    /// Handle player elimination (DeathMatch mode).
    /// </summary>
    public void EliminatePlayer(byte slot)
    {
        var session = _server.GetSession(slot);
        if (session == null) return;

        session.IsEliminated = true;

        var packet = PacketWriter.WriteServerMessage(ServerMessageType.PlayerEliminated, w =>
        {
            w.Write(slot);
        });
        _server.BroadcastReliable(packet);

        Log($"{session} ELIMINATED");
    }

    /// <summary>
    /// Send the finalized race results (from Firebase) to all clients.
    /// </summary>
    public void SendRaceResults(string raceResultJson)
    {
        var packet = PacketWriter.WriteServerMessage(ServerMessageType.RaceComplete, w =>
        {
            new RaceCompleteMsg { RaceResultJson = raceResultJson }.Write(w);
        });
        _server.BroadcastReliable(packet);

        Log("Race results sent to all clients.");
    }

    // ═══════════════════════════════════════════════════════════════════
    // HELPERS
    // ═══════════════════════════════════════════════════════════════════

    public int[] GetFinishOrderSlots()
    {
        return _finishOrder.Select(f => (int)f.Slot).ToArray();
    }

    private void BroadcastRacePositions()
    {
        var standings = _positionSorter.GetCurrentStandings();
        var msg = new RacePositionUpdateMsg { Standings = standings };
        var packet = PacketWriter.WriteServerMessage(ServerMessageType.PositionUpdate, w => msg.Write(w));
        _server.BroadcastReliable(packet);
    }

    private void TransitionTo(RaceState newState)
    {
        Log($"State: {State} → {newState}");
        State = newState;
    }

    public List<FinishRecord> GetFinishOrder() => _finishOrder;

    private static void Log(string msg)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [RaceStateMachine] {msg}");
    }
}
