using MysticMotors.Server.Network;

namespace MysticMotors.Server.AntiCheat;

/// <summary>
/// Validates car speed and position updates to detect obvious cheating.
/// Operates on the principle of "trust but verify" — the server doesn't simulate
/// physics, but catches impossible states (teleportation, speed hacking).
/// </summary>
public class AntiCheatValidator
{
    private readonly float _maxAllowedSpeedKmh;
    private readonly float _teleportThresholdMeters;
    private readonly float _positionReportTimeoutSeconds;

    // Per-slot tracking
    private readonly Dictionary<byte, CarTrack> _tracks = new();

    private struct CarTrack
    {
        public NetVector3 LastPosition;
        public float LastSpeed;
        public DateTime LastUpdateTime;
        public bool HasInitialPosition;
        public int ConsecutiveSpeedViolations;
        public int ConsecutiveTeleportViolations;
    }

    public AntiCheatValidator(float maxSpeedKmh, float teleportThreshold, float positionTimeout)
    {
        _maxAllowedSpeedKmh = maxSpeedKmh;
        _teleportThresholdMeters = teleportThreshold;
        _positionReportTimeoutSeconds = positionTimeout;
    }

    public void RegisterSlot(byte slot)
    {
        _tracks[slot] = new CarTrack();
    }

    /// <summary>
    /// Validate a position update. Returns a ValidationResult with any warnings.
    /// </summary>
    public ValidationResult Validate(byte slot, CarPositionMsg state)
    {
        var result = new ValidationResult { IsValid = true };

        if (!_tracks.ContainsKey(slot))
            RegisterSlot(slot);

        var track = _tracks[slot];

        // 1. Speed check — convert m/s to km/h
        float speedKmh = state.Speed * 3.6f;
        if (speedKmh > _maxAllowedSpeedKmh)
        {
            track.ConsecutiveSpeedViolations++;
            result.SpeedWarning = true;
            result.ReportedSpeedKmh = speedKmh;

            if (track.ConsecutiveSpeedViolations >= 10)
            {
                result.IsValid = false;
                result.Reason = $"Speed hack detected: {speedKmh:F0} km/h " +
                                $"(max {_maxAllowedSpeedKmh} km/h, {track.ConsecutiveSpeedViolations} consecutive violations)";
            }
        }
        else
        {
            track.ConsecutiveSpeedViolations = 0;
        }

        // 2. Teleport check — position delta vs time delta
        if (track.HasInitialPosition)
        {
            float sqrDist = state.BrainPosition.SqrDistanceTo(track.LastPosition);
            float distMeters = MathF.Sqrt(sqrDist);

            if (distMeters > _teleportThresholdMeters)
            {
                float timeDelta = (float)(DateTime.UtcNow - track.LastUpdateTime).TotalSeconds;
                float maxPossibleDistance = (_maxAllowedSpeedKmh / 3.6f) * timeDelta * 1.5f; // 50% tolerance

                if (distMeters > maxPossibleDistance && timeDelta < 5f)
                {
                    track.ConsecutiveTeleportViolations++;
                    result.TeleportWarning = true;
                    result.TeleportDistance = distMeters;

                    if (track.ConsecutiveTeleportViolations >= 3)
                    {
                        result.IsValid = false;
                        result.Reason = $"Teleport detected: {distMeters:F1}m in {timeDelta:F2}s " +
                                        $"(max possible: {maxPossibleDistance:F1}m)";
                    }
                }
                else
                {
                    track.ConsecutiveTeleportViolations = 0;
                }
            }
        }

        // 3. Update tracking state
        track.LastPosition = state.BrainPosition;
        track.LastSpeed = state.Speed;
        track.LastUpdateTime = DateTime.UtcNow;
        track.HasInitialPosition = true;
        _tracks[slot] = track;

        return result;
    }

    /// <summary>
    /// Check if a slot has timed out (no position updates received).
    /// </summary>
    public bool IsPositionTimedOut(byte slot)
    {
        if (!_tracks.ContainsKey(slot)) return false;
        var track = _tracks[slot];
        if (!track.HasInitialPosition) return false;

        var elapsed = (DateTime.UtcNow - track.LastUpdateTime).TotalSeconds;
        return elapsed > _positionReportTimeoutSeconds;
    }

    public struct ValidationResult
    {
        public bool IsValid;
        public bool SpeedWarning;
        public float ReportedSpeedKmh;
        public bool TeleportWarning;
        public float TeleportDistance;
        public string? Reason;
    }
}
