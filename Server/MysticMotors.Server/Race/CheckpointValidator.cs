using MysticMotors.Server.Network;

namespace MysticMotors.Server.Race;

/// <summary>
/// Validates checkpoint crossings using track geometry and sequence rules.
/// Ensures players visit checkpoints in order and are physically near them.
/// </summary>
public class CheckpointValidator
{
    private readonly TrackData _trackData;
    private readonly float _maxValidationDistance;  // Max acceptable distance from checkpoint center

    public bool IsPlaceholder => _trackData == null || _trackData.TrackId == "test_track" || _trackData.Checkpoints.Count <= 4;

    public CheckpointValidator(TrackData trackData, float maxValidationDistanceMultiplier = 2.5f)
    {
        _trackData = trackData;
        // Allow some tolerance beyond the checkpoint radius
        _maxValidationDistance = maxValidationDistanceMultiplier;
    }

    /// <summary>
    /// Validate a checkpoint crossing.
    /// Returns true if the crossing is valid (correct sequence + close enough to checkpoint).
    /// </summary>
    public bool ValidateCrossing(byte slot, int checkpointIndex, int lastValidCheckpoint, NetVector3 playerPosition)
    {
        // 1. Validate checkpoint index exists
        if (checkpointIndex < 0 || checkpointIndex >= _trackData.Checkpoints.Count)
        {
            Log($"Slot {slot}: Invalid checkpoint index {checkpointIndex} (max: {_trackData.Checkpoints.Count - 1})");
            return false;
        }

        // 2. Validate sequence — must be the next checkpoint in order
        if (lastValidCheckpoint != -1)
        {
            int expectedNext = (lastValidCheckpoint + 1) % _trackData.Checkpoints.Count;
            if (checkpointIndex != expectedNext)
            {
                Log($"Slot {slot}: Checkpoint {checkpointIndex} out of sequence " +
                    $"(last={lastValidCheckpoint}, expected={expectedNext})");
                return false;
            }
        }

        // 3. Validate proximity — player must be reasonably close to the checkpoint
        var checkpoint = _trackData.Checkpoints[checkpointIndex];
        var cpPosition = checkpoint.GetPosition();
        float maxDist = checkpoint.Radius * _maxValidationDistance;
        float sqrDist = playerPosition.SqrDistanceTo(cpPosition);

        if (sqrDist > maxDist * maxDist)
        {
            Log($"Slot {slot}: Too far from checkpoint {checkpointIndex} " +
                $"(distance={MathF.Sqrt(sqrDist):F1}m, max={maxDist:F1}m)");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Check if a position is near the finish line (for finish validation).
    /// </summary>
    public bool IsNearFinishLine(NetVector3 position)
    {
        if (_trackData.FinishLine == null) return true; // No explicit finish line = always valid

        var finishPos = _trackData.FinishLine.GetPosition();
        float maxDist = _trackData.FinishLine.Radius * _maxValidationDistance;
        return position.SqrDistanceTo(finishPos) <= maxDist * maxDist;
    }

    private static void Log(string msg)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [CheckpointValidator] {msg}");
    }
}
