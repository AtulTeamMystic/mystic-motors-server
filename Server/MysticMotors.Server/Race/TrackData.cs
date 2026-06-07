using MysticMotors.Server.Network;

namespace MysticMotors.Server.Race;

/// <summary>
/// Track data: checkpoint positions, radii, and normals.
/// Loaded from JSON files exported by the Unity Editor tool.
/// </summary>
public class TrackData
{
    public string TrackId { get; set; } = "";
    public int TotalLaps { get; set; } = 3;
    public List<Checkpoint> Checkpoints { get; set; } = new();
    public Checkpoint? FinishLine { get; set; }

    public class Checkpoint
    {
        public int Index { get; set; }
        public float[] Position { get; set; } = new float[3];   // [x, y, z]
        public float[] Forward { get; set; } = new float[3];    // Normal direction
        public float Radius { get; set; } = 10f;                // Trigger radius

        public NetVector3 GetPosition() => new(Position[0], Position[1], Position[2]);
        public NetVector3 GetForward() => new(Forward[0], Forward[1], Forward[2]);
    }

    /// <summary>
    /// Load track data from a JSON file.
    /// </summary>
    public static TrackData LoadFromFile(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Track data file not found: {path}");

        var json = File.ReadAllText(path);
        var data = System.Text.Json.JsonSerializer.Deserialize<TrackData>(json,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        return data ?? throw new InvalidOperationException($"Failed to parse track data from {path}");
    }

    /// <summary>
    /// Load track data from the tracks directory by track ID.
    /// </summary>
    public static TrackData LoadByTrackId(string trackId, string tracksDirectory = "TrackData")
    {
        var path = Path.Combine(tracksDirectory, $"{trackId}.json");
        return LoadFromFile(path);
    }
}
