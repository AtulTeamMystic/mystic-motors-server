namespace MysticMotors.Server.Config;

/// <summary>
/// Central configuration for the dedicated game server.
/// Values are read from environment variables (for cloud deployment)
/// with sensible defaults for local development.
/// </summary>
public sealed class ServerConfig
{
    // ── Networking ──
    public int Port { get; init; }
    public int MaxPlayers { get; init; }
    public int TickRateHz { get; init; }
    public string ConnectionKey { get; init; }

    // ── Race ──
    public int CountdownSeconds { get; init; }
    public int MaxRaceDurationSeconds { get; init; }
    public int PostRaceGracePeriodSeconds { get; init; }

    // ── Firebase ──
    public string FirebaseProjectId { get; init; }
    public string FirebaseFunctionsRegion { get; init; }
    public string FirebaseFunctionsBaseUrl { get; init; }
    public string FirebaseServiceAccountKeyPath { get; init; }
    public string FirebaseRtdbUrl { get; init; }

    // ── Anti-Cheat ──
    public float MaxAllowedSpeedKmh { get; init; }
    public float TeleportThresholdMeters { get; init; }
    public float PositionReportTimeoutSeconds { get; init; }

    // ── Instance Identity ──
    public string LobbyId { get; init; }
    public string TrackId { get; init; }
    public string GameMode { get; init; }
    public bool AutoRestart { get; init; }

    /// <summary>
    /// Creates a ServerConfig from environment variables with defaults for local dev.
    /// </summary>
    public static ServerConfig FromEnvironment()
    {
        return new ServerConfig
        {
            // Networking
            Port = GetEnvInt("MM_SERVER_PORT", 7777),
            MaxPlayers = GetEnvInt("MM_MAX_PLAYERS", 8),
            TickRateHz = GetEnvInt("MM_TICK_RATE", 30),
            ConnectionKey = GetEnvString("MM_CONNECTION_KEY", "MysticMotors_v1"),

            // Race
            CountdownSeconds = GetEnvInt("MM_COUNTDOWN_SECONDS", 6),
            MaxRaceDurationSeconds = GetEnvInt("MM_MAX_RACE_DURATION", 300),
            PostRaceGracePeriodSeconds = GetEnvInt("MM_POST_RACE_GRACE", 15),

            // Firebase
            FirebaseProjectId = GetEnvString("MM_FIREBASE_PROJECT", "mystic-motors-sandbox"),
            FirebaseFunctionsRegion = GetEnvString("MM_FIREBASE_REGION", "us-central1"),
            FirebaseFunctionsBaseUrl = GetEnvString("MM_FIREBASE_FUNCTIONS_URL", ""),
            FirebaseServiceAccountKeyPath = GetEnvString("MM_FIREBASE_SA_KEY_PATH", ""),
            FirebaseRtdbUrl = GetEnvString("MM_FIREBASE_RTDB_URL", "https://mystic-motors-sandbox-default-rtdb.firebaseio.com"),

            // Anti-Cheat
            MaxAllowedSpeedKmh = GetEnvFloat("MM_MAX_SPEED_KMH", 450f),
            TeleportThresholdMeters = GetEnvFloat("MM_TELEPORT_THRESHOLD", 50f),
            PositionReportTimeoutSeconds = GetEnvFloat("MM_POSITION_TIMEOUT", 5f),

            // Instance identity (set by provisioning system)
            LobbyId = GetEnvString("MM_LOBBY_ID", ""),
            TrackId = GetEnvString("MM_TRACK_ID", ""),
            GameMode = GetEnvString("MM_GAME_MODE", "Ranked"),
            AutoRestart = GetEnvBool("MM_AUTO_RESTART", true),
        };
    }

    // ── Helpers ──

    private static string GetEnvString(string key, string defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrEmpty(value) ? defaultValue : value;
    }

    private static int GetEnvInt(string key, int defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return int.TryParse(value, out int result) ? result : defaultValue;
    }

    private static float GetEnvFloat(string key, float defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return float.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float result) ? result : defaultValue;
    }

    private static bool GetEnvBool(string key, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return bool.TryParse(value, out bool result) ? result : defaultValue;
    }

    public override string ToString()
    {
        return $"""
            [ServerConfig]
              Port={Port}, MaxPlayers={MaxPlayers}, TickRate={TickRateHz}Hz
              LobbyId={LobbyId}, TrackId={TrackId}, GameMode={GameMode}, AutoRestart={AutoRestart}
              Firebase: {FirebaseProjectId} ({FirebaseFunctionsRegion})
              AntiCheat: MaxSpeed={MaxAllowedSpeedKmh}km/h, TeleportThreshold={TeleportThresholdMeters}m
            """;
    }
}
