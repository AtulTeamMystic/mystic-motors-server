using MysticMotors.Server.Network;

namespace MysticMotors.Server.Race;

/// <summary>
/// Calculates real-time race positions based on lap count, checkpoint progress,
/// and distance to next checkpoint.
/// </summary>
public class PositionSorter
{
    private readonly int _totalCheckpoints;

    // Per-slot progress data
    private readonly Dictionary<byte, CarProgress> _progress = new();

    private struct CarProgress
    {
        public byte Slot;
        public int Lap;
        public int LastCheckpoint;
        public bool HasFinished;
        public byte FinishPosition;
        public bool IsEliminated;
    }

    public PositionSorter(int totalCheckpoints)
    {
        _totalCheckpoints = totalCheckpoints;
    }

    public void RegisterSlot(byte slot)
    {
        _progress[slot] = new CarProgress
        {
            Slot = slot,
            Lap = 0,
            LastCheckpoint = -1,
        };
    }

    public void UpdateProgress(byte slot, int lap, int lastCheckpoint)
    {
        if (!_progress.ContainsKey(slot)) RegisterSlot(slot);

        var p = _progress[slot];
        p.Lap = lap;
        p.LastCheckpoint = lastCheckpoint;
        _progress[slot] = p;
    }

    public void MarkFinished(byte slot, byte position)
    {
        if (!_progress.ContainsKey(slot)) return;
        var p = _progress[slot];
        p.HasFinished = true;
        p.FinishPosition = position;
        _progress[slot] = p;
    }

    public void MarkEliminated(byte slot)
    {
        if (!_progress.ContainsKey(slot)) return;
        var p = _progress[slot];
        p.IsEliminated = true;
        _progress[slot] = p;
    }

    /// <summary>
    /// Get current race standings sorted by position.
    /// Finished players keep their finish position.
    /// Active players are sorted by lap progress then checkpoint progress.
    /// </summary>
    public RacePositionUpdateMsg.RaceStanding[] GetCurrentStandings()
    {
        var allSlots = _progress.Values.ToList();

        // Separate finished and active
        var finished = allSlots.Where(p => p.HasFinished)
            .OrderBy(p => p.FinishPosition)
            .ToList();

        var active = allSlots.Where(p => !p.HasFinished && !p.IsEliminated)
            .OrderByDescending(p => p.Lap)
            .ThenByDescending(p => p.LastCheckpoint)
            .ToList();

        var eliminated = allSlots.Where(p => p.IsEliminated && !p.HasFinished).ToList();

        var standings = new List<RacePositionUpdateMsg.RaceStanding>();
        byte position = 1;

        // Finished players first
        foreach (var p in finished)
        {
            standings.Add(new RacePositionUpdateMsg.RaceStanding
            {
                Slot = p.Slot,
                Position = p.FinishPosition,
                CurrentLap = p.Lap,
                LastCheckpoint = p.LastCheckpoint,
            });
            position++;
        }

        // Active players
        foreach (var p in active)
        {
            standings.Add(new RacePositionUpdateMsg.RaceStanding
            {
                Slot = p.Slot,
                Position = position++,
                CurrentLap = p.Lap,
                LastCheckpoint = p.LastCheckpoint,
            });
        }

        // Eliminated players at the back
        foreach (var p in eliminated)
        {
            standings.Add(new RacePositionUpdateMsg.RaceStanding
            {
                Slot = p.Slot,
                Position = position++,
                CurrentLap = p.Lap,
                LastCheckpoint = p.LastCheckpoint,
            });
        }

        return standings.ToArray();
    }
}
