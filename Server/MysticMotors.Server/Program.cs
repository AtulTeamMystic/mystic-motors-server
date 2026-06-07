using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MysticMotors.Server.AntiCheat;
using MysticMotors.Server.Config;
using MysticMotors.Server.Firebase;
using MysticMotors.Server.Network;
using MysticMotors.Server.Race;
using MysticMotors.Server.Spells;

namespace MysticMotors.Server;

/// <summary>
/// Dedicated game server entry point.
/// Orchestrates the game loop: networking, race state, anti-cheat, spell validation,
/// and Firebase interactions.
/// </summary>
public class Program
{
    private static GameServer? _server;
    private static RaceStateMachine? _raceStateMachine;
    private static CheckpointValidator? _checkpointValidator;
    private static LapTracker? _lapTracker;
    private static PositionSorter? _positionSorter;
    private static AntiCheatValidator? _antiCheat;
    private static SpellValidator? _spellValidator;
    private static FirebaseClient? _firebase;
    private static ServerConfig? _config;

    private static string? _raceId;
    private static bool _isShuttingDown;
    private static bool _processShouldExit;

    public static async Task Main(string[] args)
    {
        Console.WriteLine("═══════════════════════════════════════════════");
        Console.WriteLine("  MYSTIC MOTORS — Dedicated Game Server");
        Console.WriteLine("═══════════════════════════════════════════════");

        // ── Load Configuration ──
        _config = ServerConfig.FromEnvironment();
        Console.WriteLine(_config.ToString());

        // ── Handle graceful shutdown (wired once outside the restart loop) ──
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _isShuttingDown = true;
            _processShouldExit = true;
            Log("Shutdown requested (Ctrl+C)...");
        };

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            _isShuttingDown = true;
            _processShouldExit = true;
            _server?.Stop();
        };

        do
        {
            _isShuttingDown = false;
            _raceId = null;

            // ── Load Track Data ──
            TrackData trackData;
            try
            {
                if (!string.IsNullOrEmpty(_config.TrackId))
                {
                    trackData = TrackData.LoadByTrackId(_config.TrackId);
                    Log($"Loaded track data: {_config.TrackId} ({trackData.Checkpoints.Count} checkpoints, {trackData.TotalLaps} laps)");
                }
                else
                {
                    Log("No track ID specified. Using placeholder track data for testing.");
                    trackData = CreatePlaceholderTrackData();
                }
            }
            catch (Exception ex)
            {
                Log($"Failed to load track data: {ex.Message}. Using placeholder.");
                trackData = CreatePlaceholderTrackData();
            }

            // ── Initialize Subsystems ──
            _server = new GameServer(_config);
            _checkpointValidator = new CheckpointValidator(trackData);
            _lapTracker = new LapTracker(trackData.Checkpoints.Count, trackData.TotalLaps);
            _positionSorter = new PositionSorter(trackData.Checkpoints.Count);
            _antiCheat = new AntiCheatValidator(
                _config.MaxAllowedSpeedKmh,
                _config.TeleportThresholdMeters,
                _config.PositionReportTimeoutSeconds);
            _spellValidator = new SpellValidator(_server);

            _raceStateMachine = new RaceStateMachine(
                _server,
                _checkpointValidator,
                _lapTracker,
                _positionSorter,
                requiredPlayers: 1,  // Minimum players to start (can be configured)
                countdownSeconds: _config.CountdownSeconds,
                maxRaceDurationSeconds: _config.MaxRaceDurationSeconds,
                postRaceGraceSeconds: _config.PostRaceGracePeriodSeconds,
                totalLaps: trackData.TotalLaps);

            // ── Initialize Firebase ──
            if (!string.IsNullOrEmpty(_config.FirebaseFunctionsBaseUrl))
            {
                _firebase = new FirebaseClient(_config.FirebaseFunctionsBaseUrl, _config.FirebaseRtdbUrl);
                Log("Firebase client initialized.");

                // Overwrite server IP registration in RTDB with local LAN IP
                if (!string.IsNullOrEmpty(_config.LobbyId))
                {
                    string localIp = GetLocalIpAddress();
                    Log($"Self-registering LAN IP {localIp}:{_config.Port} to Lobby {_config.LobbyId}...");
                    try
                    {
                        // Run synchronously on startup to ensure registration completes before clients connect
                        _firebase.SelfRegisterAsync(_config.LobbyId, localIp, _config.Port, _config.ConnectionKey).GetAwaiter().GetResult();
                        Log("LAN IP self-registration completed.");
                    }
                    catch (Exception ex)
                    {
                        Log($"WARNING: LAN IP self-registration failed: {ex.Message}");
                    }
                }
            }
            else
            {
                Log("WARNING: No Firebase URL configured. Race results will not be submitted.");
            }

            // ── Wire Events ──
            WireServerEvents();
            WireRaceEvents();

            // ── Start Server ──
            _server.Start();

            // ── Main Game Loop ──
            var stopwatch = Stopwatch.StartNew();
            double tickInterval = 1.0 / _config.TickRateHz;
            double lastTick = 0;

            while (!_isShuttingDown && !_processShouldExit)
            {
                double now = stopwatch.Elapsed.TotalSeconds;
                double elapsed = now - lastTick;

                if (elapsed >= tickInterval)
                {
                    float dt = (float)elapsed;
                    lastTick = now;

                    // 1. Poll network events
                    _server.Tick(dt);

                    // 2. Update race state machine
                    _raceStateMachine.Tick(dt);

                    // 3. Update spell cooldowns
                    _spellValidator.Tick(_server.ServerTime);

                    // 4. Broadcast world snapshot (positions) if race is active
                    if (_raceStateMachine.State == RaceStateMachine.RaceState.Racing ||
                        _raceStateMachine.State == RaceStateMachine.RaceState.Countdown)
                    {
                        _server.BroadcastWorldSnapshot();
                    }

                    // 5. Check for shutdown condition
                    if (_raceStateMachine.State == RaceStateMachine.RaceState.Shutdown)
                    {
                        _isShuttingDown = true;
                    }
                }
                else
                {
                    // Sleep for remaining tick time to prevent busy-waiting
                    int sleepMs = Math.Max(1, (int)((tickInterval - elapsed) * 1000));
                    Thread.Sleep(sleepMs);
                }
            }

            // ── Cleanup ──
            Log("Disposing server instance for reset/restart...");
            _server.Dispose();
            _firebase?.Dispose();
            _firebase = null;

            if (_config.AutoRestart && !_processShouldExit)
            {
                Log("═══════════════════════════════════════════════");
                Log("  RESTARTING SERVER INSTANCE FOR NEXT RACE...");
                Log("═══════════════════════════════════════════════");
                await Task.Delay(1500); // 1.5-second delay to let OS release the port
            }
        } while (_config.AutoRestart && !_processShouldExit);

        Log("Server shutdown complete.");
    }

    // ═══════════════════════════════════════════════════════════════════
    // EVENT WIRING
    // ═══════════════════════════════════════════════════════════════════

    private static void WireServerEvents()
    {
        if (_server == null) return;

        _server.OnClientConnected += session =>
        {
            _lapTracker?.RegisterSlot(session.Slot);
            _positionSorter?.RegisterSlot(session.Slot);
            _antiCheat?.RegisterSlot(session.Slot);
            _spellValidator?.RegisterSlot(session.Slot);
        };

        _server.OnHandshakeReceived += (session, handshake) =>
        {
            Log($"Handshake from {session}: {handshake.Username} (Car={handshake.CarId}, Trophies={handshake.Trophies})");

            if (!string.IsNullOrEmpty(handshake.RaceId))
            {
                _raceId = handshake.RaceId;
                Log($"Authoritative Race ID resolved from handshake: {_raceId}");
            }

            // Send acknowledgement
            var ackPacket = PacketWriter.WriteServerMessage(ServerMessageType.HandshakeAck, w =>
            {
                new HandshakeAckMsg { AssignedSlot = session.Slot, Success = true }.Write(w);
            });
            session.SendReliable(ackPacket);

            // Notify other clients
            var joinPacket = PacketWriter.WriteServerMessage(ServerMessageType.PlayerJoined, w =>
            {
                new PlayerJoinedMsg
                {
                    Slot = session.Slot,
                    Username = handshake.Username,
                    CarId = handshake.CarId,
                    SkinId = handshake.SkinId,
                    WheelsSkuId = handshake.WheelsSkuId,
                    SpoilerSkuId = handshake.SpoilerSkuId,
                    BoostSkuId = handshake.BoostSkuId,
                    UnderglowSkuId = handshake.UnderglowSkuId,
                    Trophies = handshake.Trophies,
                    CarRating = handshake.CarRating,
                    AvatarId = handshake.AvatarId,
                }.Write(w);
            });
            _server.BroadcastReliable(joinPacket);

            // Send info about existing players to the new player
            foreach (var existing in _server.GetActiveSessions())
            {
                if (existing.Slot == session.Slot || !existing.IsHandshakeComplete) continue;
                var existingPacket = PacketWriter.WriteServerMessage(ServerMessageType.PlayerJoined, w =>
                {
                    new PlayerJoinedMsg
                    {
                        Slot = existing.Slot,
                        Username = existing.Username,
                        CarId = existing.CarId,
                        SkinId = existing.SkinId,
                        WheelsSkuId = existing.WheelsSkuId,
                        SpoilerSkuId = existing.SpoilerSkuId,
                        BoostSkuId = existing.BoostSkuId,
                        UnderglowSkuId = existing.UnderglowSkuId,
                        Trophies = existing.Trophies,
                        CarRating = existing.CarRating,
                        AvatarId = existing.AvatarId,
                    }.Write(w);
                });
                session.SendReliable(existingPacket);
            }
        };

        _server.OnPositionReceived += (session, posMsg) =>
        {
            // Anti-cheat validation
            var result = _antiCheat?.Validate(session.Slot, posMsg);
            if (result is { IsValid: false })
            {
                Log($"ANTI-CHEAT: {result.Value.Reason} for {session}");
                session.SpeedWarnings++;
                // Could kick player after repeated violations
            }
        };

        _server.OnCheckpointCrossed += (session, cpMsg) =>
        {
            _raceStateMachine?.HandleCheckpointCrossed(session, cpMsg);
        };

        _server.OnReadyForRaceReceived += session =>
        {
            Log($"{session} is ready for race.");
        };

        _server.OnSpellCastRequested += (session, spellMsg) =>
        {
            _spellValidator?.TryProcessCast(session.Slot, spellMsg, _server.ServerTime);
        };

        _server.OnClientDisconnected += session =>
        {
            Log($"Player disconnected: {session}");
            session.IsDisconnected = true;

            // Notify remaining clients
            var packet = PacketWriter.WriteServerMessage(ServerMessageType.PlayerLeft, w =>
            {
                w.Write(session.Slot);
            });
            _server.BroadcastReliable(packet);

            // If all players left, shutdown
            if (_server.ConnectedPlayerCount == 0)
            {
                Log("All players disconnected. Shutting down.");
                _isShuttingDown = true;
            }
        };
    }

    private static void WireRaceEvents()
    {
        if (_raceStateMachine == null) return;

        _raceStateMachine.OnRaceStarted += () =>
        {
            Log("Race started! All cars are GO.");
        };

        _raceStateMachine.OnPlayerFinished += (slot, position, time) =>
        {
            Log($"Player slot {slot} finished in P{position} at {time:F2}s");
        };

        _raceStateMachine.OnRaceComplete += async (finishOrder) =>
        {
            Log("Race complete. Submitting results to Firebase...");
            await SubmitRaceResults(finishOrder);
        };

        _raceStateMachine.OnShutdownReady += () =>
        {
            Log("Race lifecycle complete. Server will shut down.");
        };
    }

    // ═══════════════════════════════════════════════════════════════════
    // FIREBASE INTEGRATION
    // ═══════════════════════════════════════════════════════════════════

    private static async Task SubmitRaceResults(List<RaceStateMachine.FinishRecord> finishOrder)
    {
        if (_firebase == null || string.IsNullOrEmpty(_raceId))
        {
            Log("Cannot submit results: Firebase not configured or no race ID.");
            // Send a fallback result to clients so they can still see positions
            var fallbackJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                success = true,
                gamemode = _config?.GameMode ?? "Ranked",
                message = "Results submitted offline"
            });
            _raceStateMachine?.SendRaceResults(fallbackJson);
            return;
        }

        var finishOrderStrings = finishOrder.Select(f => f.Slot.ToString()).ToArray();
        var botNames = finishOrder.Where(f => f.IsBot).Select(f => $"Bot_{f.Slot}").ToArray();

        try
        {
            var result = await _firebase.RecordRaceResultAsync(_raceId, finishOrderStrings, botNames);

            if (result.ContainsKey("error"))
            {
                Log($"Firebase recordRaceResult error: {result["error"]}");
            }
            else
            {
                var json = System.Text.Json.JsonSerializer.Serialize(result);
                Log($"Race result recorded successfully. Sending to clients...");
                _raceStateMachine?.SendRaceResults(json);
            }
        }
        catch (Exception ex)
        {
            Log($"Failed to submit race results: {ex.Message}");
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // HELPERS
    // ═══════════════════════════════════════════════════════════════════

    private static TrackData CreatePlaceholderTrackData()
    {
        return new TrackData
        {
            TrackId = "test_track",
            TotalLaps = 3,
            Checkpoints = new List<TrackData.Checkpoint>
            {
                new() { Index = 0, Position = new[] { 0f, 0f, 0f }, Forward = new[] { 0f, 0f, 1f }, Radius = 15f },
                new() { Index = 1, Position = new[] { 100f, 0f, 100f }, Forward = new[] { 1f, 0f, 0f }, Radius = 15f },
                new() { Index = 2, Position = new[] { 200f, 0f, 0f }, Forward = new[] { 0f, 0f, -1f }, Radius = 15f },
                new() { Index = 3, Position = new[] { 100f, 0f, -100f }, Forward = new[] { -1f, 0f, 0f }, Radius = 15f },
            },
            FinishLine = new TrackData.Checkpoint
            {
                Index = 0,
                Position = new[] { 0f, 0f, 0f },
                Forward = new[] { 0f, 0f, 1f },
                Radius = 20f
            },
        };
    }

    private static string GetLocalIpAddress()
    {
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    // Return first IPv4 address that is not loopback
                    if (!IPAddress.IsLoopback(ip))
                    {
                        return ip.ToString();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error resolving local IP: {ex.Message}");
        }
        return "127.0.0.1";
    }

    private static void Log(string msg)
    {
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [Server] {msg}");
    }
}
