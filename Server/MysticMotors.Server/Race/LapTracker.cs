namespace MysticMotors.Server.Race;

/// <summary>
/// Tracks per-player checkpoint visits to determine lap completion.
/// A lap is complete when a player visits all checkpoints in order and returns to checkpoint 0.
/// </summary>
public class LapTracker
{
    private readonly int _totalCheckpoints;
    private readonly int _totalLaps;

    // Per-slot: set of checkpoint indices visited in current lap
    private readonly Dictionary<byte, HashSet<int>> _visitedCheckpoints = new();
    private readonly Dictionary<byte, int> _currentLap = new();

    public LapTracker(int totalCheckpoints, int totalLaps)
    {
        _totalCheckpoints = totalCheckpoints;
        _totalLaps = totalLaps;
    }

    /// <summary>
    /// Register a slot for tracking.
    /// </summary>
    public void RegisterSlot(byte slot)
    {
        _visitedCheckpoints[slot] = new HashSet<int>();
        _currentLap[slot] = 0;
    }

    /// <summary>
    /// Record a checkpoint visit for a player/bot.
    /// Returns true if this checkpoint completes a lap.
    /// </summary>
    public bool RecordCheckpoint(byte slot, int checkpointIndex, int currentLap)
    {
        if (!_visitedCheckpoints.ContainsKey(slot))
            RegisterSlot(slot);

        var visited = _visitedCheckpoints[slot];
        visited.Add(checkpointIndex);

        // A lap is complete when all checkpoints have been visited
        // AND the player has returned to checkpoint 0 (or crossed the finish line)
        if (visited.Count >= _totalCheckpoints && checkpointIndex == 0)
        {
            // Lap complete — reset for next lap
            visited.Clear();
            _currentLap[slot] = currentLap + 1;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Get the number of checkpoints visited in the current lap for a slot.
    /// </summary>
    public int GetCheckpointsVisited(byte slot)
    {
        return _visitedCheckpoints.TryGetValue(slot, out var visited) ? visited.Count : 0;
    }

    /// <summary>
    /// Get the current lap number for a slot.
    /// </summary>
    public int GetCurrentLap(byte slot)
    {
        return _currentLap.TryGetValue(slot, out var lap) ? lap : 0;
    }

    /// <summary>
    /// Reset tracking for all slots.
    /// </summary>
    public void Reset()
    {
        _visitedCheckpoints.Clear();
        _currentLap.Clear();
    }
}
