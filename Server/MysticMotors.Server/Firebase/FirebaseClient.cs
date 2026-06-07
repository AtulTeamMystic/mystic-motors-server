using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MysticMotors.Server.Firebase;

/// <summary>
/// HTTP client for calling Firebase Cloud Functions from the dedicated server.
/// Uses a service account token or ID token for authentication.
/// </summary>
public class FirebaseClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _functionsBaseUrl;
    private readonly string _rtdbUrl;
    private string? _authToken;

    public FirebaseClient(string functionsBaseUrl, string rtdbUrl)
    {
        _functionsBaseUrl = functionsBaseUrl.TrimEnd('/');
        _rtdbUrl = rtdbUrl.TrimEnd('/');
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>
    /// Set the auth token (Firebase ID token or service account token).
    /// </summary>
    public void SetAuthToken(string token)
    {
        _authToken = token;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>
    /// Call a Firebase Cloud Function by name with a JSON payload.
    /// Returns the deserialized response.
    /// </summary>
    public async Task<Dictionary<string, object?>> CallFunctionAsync(
        string functionName,
        Dictionary<string, object> payload,
        int maxRetries = 3)
    {
        var url = $"{_functionsBaseUrl}/{functionName}";
        var jsonPayload = JsonSerializer.Serialize(new { data = payload });
        var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                var response = await _http.PostAsync(url, content);
                var responseBody = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    Log($"Function '{functionName}' returned {response.StatusCode}: {responseBody}");

                    if (attempt < maxRetries)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
                        continue;
                    }

                    return new Dictionary<string, object?>
                    {
                        ["error"] = $"HTTP {response.StatusCode}: {responseBody}"
                    };
                }

                // Firebase callable functions wrap results in { "result": { ... } }
                var parsed = JsonSerializer.Deserialize<JsonElement>(responseBody);

                if (parsed.TryGetProperty("result", out var resultElement))
                {
                    return DeserializeJsonElement(resultElement);
                }

                // Fallback: treat entire response as result
                return DeserializeJsonElement(parsed);
            }
            catch (Exception ex)
            {
                lastException = ex;
                Log($"Function '{functionName}' attempt {attempt} failed: {ex.Message}");

                if (attempt < maxRetries)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)));
            }
        }

        return new Dictionary<string, object?>
        {
            ["error"] = lastException?.Message ?? "Unknown error"
        };
    }

    /// <summary>
    /// Call prepareRace Cloud Function.
    /// </summary>
    public async Task<Dictionary<string, object?>> PrepareRaceAsync(
        string gameMode,
        string carId,
        int carLevel,
        string[] spellIds,
        int trophies)
    {
        var payload = new Dictionary<string, object>
        {
            ["gamemode"] = gameMode,
            ["carId"] = carId,
            ["carLevel"] = carLevel,
            ["spells"] = spellIds,
            ["trophies"] = trophies,
        };

        return await CallFunctionAsync("prepareRace", payload);
    }

    /// <summary>
    /// Call recordRaceResult Cloud Function.
    /// </summary>
    public async Task<Dictionary<string, object?>> RecordRaceResultAsync(
        string raceId,
        string[] finishOrder,
        string[]? botNames = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["raceId"] = raceId,
            ["finishOrder"] = finishOrder,
        };

        if (botNames != null && botNames.Length > 0)
            payload["botNames"] = botNames;

        return await CallFunctionAsync("recordRaceResult", payload);
    }

    /// <summary>
    /// Write data to Firebase RTDB.
    /// </summary>
    public async Task WriteToRtdbAsync(string path, object data)
    {
        var url = $"{_rtdbUrl}/{path}.json";
        if (!string.IsNullOrEmpty(_authToken))
            url += $"?auth={_authToken}";

        var json = JsonSerializer.Serialize(data);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            var response = await _http.PutAsync(url, content);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                Log($"RTDB write to '{path}' failed: {response.StatusCode} — {body}");
            }
        }
        catch (Exception ex)
        {
            Log($"RTDB write to '{path}' exception: {ex.Message}");
        }
    }

    /// <summary>
    /// Read data from Firebase RTDB.
    /// </summary>
    public async Task<string?> ReadFromRtdbAsync(string path)
    {
        var url = $"{_rtdbUrl}/{path}.json";
        if (!string.IsNullOrEmpty(_authToken))
            url += $"?auth={_authToken}";

        try
        {
            var response = await _http.GetAsync(url);
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadAsStringAsync();

            Log($"RTDB read from '{path}' failed: {response.StatusCode}");
            return null;
        }
        catch (Exception ex)
        {
            Log($"RTDB read from '{path}' exception: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Send heartbeat to Firebase (called periodically by the game server).
    /// </summary>
    public async Task SendHeartbeatAsync(string lobbyId, int connectedPlayers, string raceState)
    {
        var payload = new Dictionary<string, object>
        {
            ["lobbyId"] = lobbyId,
            ["connectedPlayers"] = connectedPlayers,
            ["raceState"] = raceState,
        };

        await CallFunctionAsync("serverHeartbeat", payload, maxRetries: 1);
    }

    /// <summary>
    /// Announce race state change to Firebase.
    /// </summary>
    public async Task UpdateRaceStateAsync(string lobbyId, string state)
    {
        var payload = new Dictionary<string, object>
        {
            ["lobbyId"] = lobbyId,
            ["state"] = state,
        };

        await CallFunctionAsync("serverUpdateRaceState", payload, maxRetries: 2);
    }

    /// <summary>
    /// Self-register server IP on boot (for GCP mode).
    /// </summary>
    public async Task SelfRegisterAsync(string lobbyId, string ip, int port, string connectionKey = "MysticMotors_v1")
    {
        var payload = new Dictionary<string, object>
        {
            ["lobbyId"] = lobbyId,
            ["ip"] = ip,
            ["port"] = port,
            ["connectionKey"] = connectionKey,
        };

        await CallFunctionAsync("serverSelfRegister", payload, maxRetries: 3);
    }

    /// <summary>
    /// Call serverRecordRaceResult for each player (authoritative server result).
    /// </summary>
    public async Task<Dictionary<string, object?>> ServerRecordRaceResultAsync(
        string lobbyId,
        string playerUid,
        string raceId,
        int[] finishOrder,
        string[]? botNames = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["lobbyId"] = lobbyId,
            ["playerUid"] = playerUid,
            ["raceId"] = raceId,
            ["finishOrder"] = finishOrder,
        };

        if (botNames != null && botNames.Length > 0)
            payload["botNames"] = botNames;

        return await CallFunctionAsync("serverRecordRaceResult", payload);
    }

    /// <summary>
    /// Update (PATCH) data at a Firebase RTDB path.
    /// </summary>
    public async Task UpdateRtdbAsync(string path, object data)
    {
        var url = $"{_rtdbUrl}/{path}.json";
        if (!string.IsNullOrEmpty(_authToken))
            url += $"?auth={_authToken}";

        var json = JsonSerializer.Serialize(data);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        try
        {
            var request = new HttpRequestMessage(new HttpMethod("PATCH"), url) { Content = content };
            var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                Log($"RTDB update at '{path}' failed: {response.StatusCode} — {body}");
            }
        }
        catch (Exception ex)
        {
            Log($"RTDB update at '{path}' exception: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }

    // ── Helpers ──

    private static Dictionary<string, object?> DeserializeJsonElement(JsonElement element)
    {
        var result = new Dictionary<string, object?>();

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                result[prop.Name] = ConvertJsonElement(prop.Value);
            }
        }

        return result;
    }

    private static object? ConvertJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Object => DeserializeJsonElement(element),
            JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonElement).ToArray(),
            _ => element.GetRawText(),
        };
    }

    private static void Log(string msg)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [FirebaseClient] {msg}");
    }
}
