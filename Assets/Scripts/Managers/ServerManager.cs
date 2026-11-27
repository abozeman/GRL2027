using Assets.Scripts.Config;
using Assets.Scripts.Models;
using Fusion;
using Fusion.Sockets;
using M2MqttUnity;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Racing.Playables;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using Application = UnityEngine.Application;

namespace Assets.Scripts.Managers
{
    [SimulationBehaviour(Modes = SimulationModes.Server)]
    public class ServerManager : ServerManagerBaseNetwork, INetworkRunnerCallbacks
    {
        private const string PendingRaceIdLabel = "(pending)";
        private const string UnassignedRaceIdLabel = "(none)";
        private const string GameScenePath = "Assets/Scenes/GRLGame.unity";

        [Serializable]
        private struct CreateRacePayload
        {
            public string lobby_name;
            public string room_name;
            public string track_level_id;
            public string track_id;
            public string race_type;
            public int target_laps;
            public int pre_race_secs;
            public int scheduled_secs;
            public int accept_contestants_secs;
            public int countdown_secs;
        }

        [Serializable]
        private struct StartOrchestratorPayload
        {
            public string race_id;
            public string lobby_name;
            public string room_name;
            public string session_name;
            public string track_level_id;
            public string track_id;
            public string race_type;
            public string server_type;
            public int target_laps;
            public int scheduled_secs;
            public int pre_race_secs;
            public int accept_contestants_secs;
            public int countdown_secs;
        }

        [Serializable]
        private struct UpdateRaceStatePayload
        {
            public string race_id;
            public string status;
        }

        [Serializable]
        private struct DeleteRacePayload
        {
            public string race_id;
        }

        private struct HttpJsonResult
        {
            public bool Success;
            public long StatusCode;
            public string ResponseBody;
            public string Error;
        }

        private struct DatabaseRegistrationResult
        {
            public bool Success;
            public string RaceId;
            public bool DatabaseRecordCreated;
            public string Error;
        }

        private readonly List<string> eventMessages = new List<string>();

        // Track active races (NetworkRunners) and their DB race_id UUIDs by Session/Room Name
        private readonly Dictionary<string, NetworkRunner> _activeRaces = new Dictionary<string, NetworkRunner>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _activeRaceIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _pendingRaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        [Header("API & Orchestrator Configuration (Dynamic)")]
        [Tooltip("Optional REST API base URL override. Leave blank to use GRLNetworkConfig / environment variables.")]
        [SerializeField] private string apiBaseUrlOverride = "";

        [Tooltip("Optional Orchestrator base URL override. Leave blank to use GRLNetworkConfig / REST API base URL.")]
        [SerializeField] private string orchestratorBaseUrlOverride = "";

        [Tooltip("Optional relative path override for DB race creation. Leave blank to use GRLNetworkConfig (default: api/races/create).")]
        [SerializeField] private string createRaceEndpointPath = "";

        [Tooltip("Optional relative path template override for starting the Orchestrator. Leave blank to use GRLNetworkConfig (default: api/races/{race_id}/start_orchestrator).")]
        [SerializeField] private string startOrchestratorEndpointPath = "";

        [Tooltip("Optional relative path override for DB race state update during rollback. Leave blank to use GRLNetworkConfig (default: api/races/update_state).")]
        [SerializeField] private string updateRaceStateEndpointPath = "";

        [Tooltip("Optional relative path override for DB race soft-delete during rollback. Leave blank to use GRLNetworkConfig (default: api/races/delete).")]
        [SerializeField] private string deleteRaceEndpointPath = "";

        [Tooltip("HTTP timeout in seconds for DB registration, Orchestrator start, and rollback requests.")]
        [SerializeField] private int httpTimeoutSeconds = 15;

        [Header("Race Phase Timing Floors")]
        [Tooltip("Minimum enforced Pre-Race duration in seconds (always clamped to at least 15s).")]
        [SerializeField, Min(15)] private int minPreRaceDurationSeconds = 18;

        private string API_BASE_URL => GRLNetworkConfig.ResolveApiRootUrl(apiBaseUrlOverride);
        private SceneRef sRef;
        private string _serverType;

        private void OnValidate()
        {
            minPreRaceDurationSeconds = Mathf.CeilToInt((float)PlayableTimeMath.ClampPreRaceFloor(minPreRaceDurationSeconds));
        }

        private int GetEffectivePreRaceSecs(int requestedPreRaceSecs)
        {
            return Mathf.CeilToInt((float)PlayableTimeMath.EnforceMinPreRaceDuration(requestedPreRaceSecs, minPreRaceDurationSeconds));
        }

        public void Awake()
        {
            // 1. Read the tag from the Docker environment (default to practice for safety)
            _serverType = System.Environment.GetEnvironmentVariable("SERVER_TYPE");
            if (string.IsNullOrEmpty(_serverType)) _serverType = "practice";

            Debug.Log($"[ServerManager] Booting as {_serverType.ToUpper()} server | api_root={API_BASE_URL}");

            if (M2MqttUnityClientNetwork.Instance != null)
            {
                M2MqttUnityClientNetwork.Instance.OnMessageReceived += DecodeMessage;
                // 2. Subscribe ONLY to this server's specific topic
                string scopedTopic = $"server/manager/{_serverType}/#";
                M2MqttUnityClientNetwork.Instance.SubscribeToTopic(scopedTopic);
                Debug.Log($"[ServerManager] Subscribed to MQTT topic '{scopedTopic}'.");
            }
        }

        private void OnDestroy()
        {
            if (M2MqttUnityClientNetwork.Instance != null)
            {
                M2MqttUnityClientNetwork.Instance.OnMessageReceived -= DecodeMessage;
            }
        }

        protected async void DecodeMessage(string topic, byte[] message)
        {
            try
            {
                string msg = Encoding.UTF8.GetString(message);
                Debug.Log($"[ServerManager] Master Agent command received | topic={topic} | payload={msg}");

                if (topic.StartsWith($"server/manager/{_serverType}/create_race"))
                {
                    StartGameResult result = await CreateNewRaceRoom(msg);
                    Debug.Log($"[ServerManager] CreateNewRaceRoom finished | ok={result.Ok} | shutdown_reason={result.ShutdownReason}");
                }
                else if (topic.StartsWith($"server/manager/{_serverType}/close_race"))
                {
                    CloseRaceRoom(msg);
                }

                StoreMessage(msg);
            }
            catch (Exception e)
            {
                Debug.LogError($"[ServerManager] DecodeMessage exception: {e}");
            }
        }

        private void StoreMessage(string eventMsg)
        {
            eventMessages.Add(eventMsg);
        }

        public override void FixedUpdateNetwork()
        {
            if (eventMessages.Count > 0)
            {
                eventMessages.Clear();
            }
        }

        /// <summary>
        /// Executes race provisioning as 3 distinct, verifiable steps with failure rollback:
        /// Step 1: Start Photon Fusion Room with placeholder "raceId" session property.
        /// Step 2: Register Race in DB, parse race_id UUID, and update SessionInfo.UpdateCustomProperties.
        /// Step 3: Call Orchestrator API with race_id and race/room/track/session parameters.
        /// </summary>
        public async Task<StartGameResult> CreateNewRaceRoom(string msg)
        {
            await Task.Yield();
            Application.targetFrameRate = 30;

            CreateRaceConfig config = new CreateRaceConfig(msg);
            string roomName = config.SessionName?.Trim();
            string lobbyName = config.LobbyName?.Trim();

            if (string.IsNullOrEmpty(roomName) || string.IsNullOrEmpty(lobbyName))
            {
                Debug.LogError($"[ServerManager] [Init] Aborting race creation: room_name='{roomName}' or lobby_name='{lobbyName}' is null/empty | race_id={UnassignedRaceIdLabel}");
                return default;
            }

            if (_activeRaces.ContainsKey(roomName) || _pendingRaces.Contains(roomName))
            {
                string existingRaceId = _activeRaceIds.TryGetValue(roomName, out string knownId) ? knownId : PendingRaceIdLabel;
                Debug.LogWarning($"[ServerManager] [Init] Race room already active or provisioning | room_name={roomName} | race_id={existingRaceId}");
                return default;
            }

            _pendingRaces.Add(roomName);
            NetworkRunner raceRunner = null;
            string raceId = PendingRaceIdLabel;

            try
            {
                Debug.Log($"[ServerManager] [Pipeline Start] room_name={roomName} | lobby_name={lobbyName} | track_id={config.TrackId} | race_type={config.RaceType} | race_id={raceId}");

                // =========================================================================
                // STEP 1: Start Photon Fusion Room
                // =========================================================================
                (StartGameResult startResult, NetworkRunner startedRunner) = await StartPhotonFusionRoomAsync(roomName, lobbyName, config);
                raceRunner = startedRunner;

                if (!startResult.Ok || raceRunner == null)
                {
                    Debug.LogError($"[ServerManager] [Step 1 FAILED] Photon Fusion StartGame failed; aborting immediately without calling DB or Orchestrator | room_name={roomName} | race_id={UnassignedRaceIdLabel} | reason={startResult.ShutdownReason}");
                    if (raceRunner != null)
                    {
                        await RollbackRunnerAsync(roomName, UnassignedRaceIdLabel, raceRunner, $"Step 1 StartGame failed ({startResult.ShutdownReason})");
                    }
                    return startResult;
                }

                // =========================================================================
                // STEP 2: Register Race in DB -> Obtain race_id UUID & Update SessionProperties
                // =========================================================================
                DatabaseRegistrationResult dbResult = await RegisterRaceInDatabaseAsync(raceRunner, roomName, lobbyName, config);
                raceId = string.IsNullOrEmpty(dbResult.RaceId) ? UnassignedRaceIdLabel : dbResult.RaceId;

                if (!dbResult.Success)
                {
                    Debug.LogError($"[ServerManager] [Step 2 FAILED] Database registration / SessionProperties update failed; rolling back runner (Orchestrator will NOT be called) | room_name={roomName} | race_id={raceId} | error={dbResult.Error}");

                    await RollbackRunnerAsync(roomName, raceId, raceRunner, $"Step 2 DB registration failed: {dbResult.Error}");

                    // Edge case: DB returned a valid race_id but updating live SessionProperties failed.
                    if (dbResult.DatabaseRecordCreated && !string.IsNullOrEmpty(dbResult.RaceId))
                    {
                        await RollbackDatabaseRaceAsync(roomName, dbResult.RaceId, $"Step 2 post-DB failure: {dbResult.Error}");
                    }

                    return default;
                }

                // =========================================================================
                // STEP 3: Call API to Start Orchestrator
                // =========================================================================
                (bool orchestratorOk, string orchestratorError) = await StartOrchestratorAsync(roomName, lobbyName, raceId, config);

                if (!orchestratorOk)
                {
                    Debug.LogError($"[ServerManager] [Step 3 FAILED] Orchestrator start failed; executing full rollback (runner shutdown + DB race cleanup) | room_name={roomName} | race_id={raceId} | error={orchestratorError}");

                    await RollbackRunnerAsync(roomName, raceId, raceRunner, $"Step 3 Orchestrator start failed: {orchestratorError}");
                    await RollbackDatabaseRaceAsync(roomName, raceId, $"Step 3 Orchestrator start failed: {orchestratorError}");

                    Debug.LogWarning($"[ServerManager] [Rollback Complete] Partial/orphaned state cleaned up | room_name={roomName} | race_id={raceId}");
                    return default;
                }

                Debug.Log($"[ServerManager] [Pipeline Complete] All 3 steps succeeded (Room -> DB -> Orchestrator) | room_name={roomName} | race_id={raceId}");
                return startResult;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ServerManager] [Pipeline Exception] Unhandled exception during race provisioning | room_name={roomName} | race_id={raceId} | error={ex}");

                if (raceRunner != null)
                {
                    await RollbackRunnerAsync(roomName, raceId, raceRunner, $"Unhandled exception: {ex.Message}");
                }

                if (Guid.TryParse(raceId, out _))
                {
                    await RollbackDatabaseRaceAsync(roomName, raceId, $"Unhandled exception: {ex.Message}");
                }

                return default;
            }
            finally
            {
                _pendingRaces.Remove(roomName);
            }
        }

        /// <summary>
        /// Step 1: Creates and starts the Photon Fusion NetworkRunner room with an initial placeholder "raceId" property.
        /// </summary>
        private async Task<(StartGameResult Result, NetworkRunner Runner)> StartPhotonFusionRoomAsync(
            string roomName,
            string lobbyName,
            CreateRaceConfig config)
        {
            Debug.Log($"[ServerManager] [Step 1/3 Start] Starting Photon Fusion room | room_name={roomName} | lobby_name={lobbyName} | race_id={PendingRaceIdLabel}");

            sRef = GetSceneRefFromPath(GameScenePath);
            if (!sRef.IsValid)
            {
                Debug.LogError($"[ServerManager] [Step 1/3 Error] Invalid SceneRef for '{GameScenePath}' | room_name={roomName} | race_id={UnassignedRaceIdLabel}");
                return (default, null);
            }

            if (_runnerServerPrefab == null)
            {
                Debug.LogError($"[ServerManager] [Step 1/3 Error] _runnerServerPrefab is not assigned | room_name={roomName} | race_id={UnassignedRaceIdLabel}");
                return (default, null);
            }

            NetworkRunner newRaceRunner = Instantiate(_runnerServerPrefab);
            newRaceRunner.name = $"ServerRunner_{roomName}";
            newRaceRunner.ProvideInput = true;

            GameManager gameManager = newRaceRunner.GetComponent<GameManager>();
            if (gameManager != null)
            {
                gameManager.SessionName = roomName;
                gameManager.SetRaceId(string.Empty);
            }

            // Pack all session metadata including placeholder "raceId" key so SessionInfo.UpdateCustomProperties can populate it in Step 2.
            int effectivePreRaceSecs = GetEffectivePreRaceSecs(config.PreRaceSecs);
            if (effectivePreRaceSecs != config.PreRaceSecs)
            {
                Debug.Log($"[ServerManager] [Step 1/3 Timing] Clamped preRaceSecs from {config.PreRaceSecs}s to floor {effectivePreRaceSecs}s | room_name={roomName} | race_id={PendingRaceIdLabel}");
            }

            var sessionProperties = new Dictionary<string, SessionProperty>
            {
                { "trackId", config.TrackId ?? string.Empty },
                { "racePlatformLevel", config.RacePlatformLevel ?? string.Empty },
                { "raceType", config.RaceType ?? string.Empty },
                { "raceId", string.Empty },
                { "lapTarget", config.LapTarget },
                { "preRaceSecs", effectivePreRaceSecs },
                { "acceptContestantsSecs", config.AcceptContestantsSecs },
                { "countdownSecs", config.CountdownSecs }
            };

            StartGameResult result = await StartSession(
                newRaceRunner,
                GameMode.Server,
                roomName,
                lobbyName,
                sRef,
                sessionProperties
            );

            if (!result.Ok)
            {
                return (result, newRaceRunner);
            }

            _activeRaces[roomName] = newRaceRunner;
            Debug.Log($"[ServerManager] [Step 1/3 Success] Photon Fusion room started | room_name={roomName} | lobby_name={lobbyName} | race_id={PendingRaceIdLabel}");
            return (result, newRaceRunner);
        }

        /// <summary>
        /// Step 2: Registers the race in the DB via dynamic API config, validates the returned race_id UUID,
        /// and updates the live runner's SessionProperties ("raceId").
        /// </summary>
        private async Task<DatabaseRegistrationResult> RegisterRaceInDatabaseAsync(
            NetworkRunner runner,
            string roomName,
            string lobbyName,
            CreateRaceConfig config)
        {
            string url = GRLNetworkConfig.ResolveCreateRaceUrl(apiBaseUrlOverride, createRaceEndpointPath);
            if (!GRLNetworkConfig.TryValidateHttpUrl(url, out string urlError))
            {
                return new DatabaseRegistrationResult
                {
                    Success = false,
                    RaceId = string.Empty,
                    DatabaseRecordCreated = false,
                    Error = $"Invalid Create Race API URL: {urlError}"
                };
            }

            int effectivePreRaceSecs = GetEffectivePreRaceSecs(config.PreRaceSecs);
            var payloadObj = new CreateRacePayload
            {
                lobby_name = lobbyName,
                room_name = roomName,
                track_level_id = config.RacePlatformLevel,
                track_id = config.TrackId,
                race_type = config.RaceType,
                target_laps = config.LapTarget,
                scheduled_secs = config.ScheduledSecs,
                pre_race_secs = effectivePreRaceSecs,
                accept_contestants_secs = config.AcceptContestantsSecs,
                countdown_secs = config.CountdownSecs
            };

            string jsonPayload = JsonConvert.SerializeObject(payloadObj);
            Debug.Log($"[ServerManager] [Step 2/3 Start] Registering race in DB | room_name={roomName} | race_id={PendingRaceIdLabel} | url={url} | payload={jsonPayload}");

            HttpJsonResult response = await SendJsonRequestAsync(url, UnityWebRequest.kHttpVerbPOST, jsonPayload, roomName, PendingRaceIdLabel);
            if (!response.Success)
            {
                return new DatabaseRegistrationResult
                {
                    Success = false,
                    RaceId = string.Empty,
                    DatabaseRecordCreated = false,
                    Error = $"DB create-race HTTP request failed (status={response.StatusCode}): {response.Error} | body={response.ResponseBody}"
                };
            }

            string generatedRaceId = TryExtractRaceIdUuid(response.ResponseBody, out string parseError);
            if (string.IsNullOrEmpty(generatedRaceId))
            {
                return new DatabaseRegistrationResult
                {
                    Success = false,
                    RaceId = string.Empty,
                    DatabaseRecordCreated = false,
                    Error = $"DB create-race response did not contain a valid race_id UUID: {parseError} | body={response.ResponseBody}"
                };
            }

            Debug.Log($"[ServerManager] [Step 2/3 DB Registered] Obtained valid race_id UUID | room_name={roomName} | race_id={generatedRaceId}");

            if (runner == null || !runner.IsRunning || runner.SessionInfo == null || !runner.SessionInfo.IsValid)
            {
                return new DatabaseRegistrationResult
                {
                    Success = false,
                    RaceId = generatedRaceId,
                    DatabaseRecordCreated = true,
                    Error = "NetworkRunner or SessionInfo is no longer valid after DB registration."
                };
            }

            var updatedProps = new Dictionary<string, SessionProperty>
            {
                { "raceId", generatedRaceId }
            };

            bool propertiesUpdated = runner.SessionInfo.UpdateCustomProperties(updatedProps);
            if (!propertiesUpdated)
            {
                return new DatabaseRegistrationResult
                {
                    Success = false,
                    RaceId = generatedRaceId,
                    DatabaseRecordCreated = true,
                    Error = "SessionInfo.UpdateCustomProperties returned false when applying raceId."
                };
            }

            _activeRaceIds[roomName] = generatedRaceId;

            GameManager gameManager = runner.GetComponent<GameManager>();
            if (gameManager != null)
            {
                gameManager.SetRaceId(generatedRaceId);
            }

            Debug.Log($"[ServerManager] [Step 2/3 Success] Live SessionProperties updated with raceId | room_name={roomName} | race_id={generatedRaceId}");

            return new DatabaseRegistrationResult
            {
                Success = true,
                RaceId = generatedRaceId,
                DatabaseRecordCreated = true,
                Error = null
            };
        }

        /// <summary>
        /// Step 3: Calls the Orchestrator API with race_id and all race/room/track/session parameters.
        /// </summary>
        private async Task<(bool Success, string Error)> StartOrchestratorAsync(
            string roomName,
            string lobbyName,
            string raceId,
            CreateRaceConfig config)
        {
            string url = GRLNetworkConfig.ResolveOrchestratorStartUrl(
                raceId,
                orchestratorBaseUrlOverride,
                apiBaseUrlOverride,
                startOrchestratorEndpointPath);

            if (!GRLNetworkConfig.TryValidateHttpUrl(url, out string urlError))
            {
                return (false, $"Invalid Orchestrator Start API URL: {urlError}");
            }

            int effectivePreRaceSecs = GetEffectivePreRaceSecs(config.PreRaceSecs);
            var payloadObj = new StartOrchestratorPayload
            {
                race_id = raceId,
                lobby_name = lobbyName,
                room_name = roomName,
                session_name = roomName,
                track_level_id = config.RacePlatformLevel,
                track_id = config.TrackId,
                race_type = config.RaceType,
                server_type = _serverType,
                target_laps = config.LapTarget,
                scheduled_secs = config.ScheduledSecs,
                pre_race_secs = effectivePreRaceSecs,
                accept_contestants_secs = config.AcceptContestantsSecs,
                countdown_secs = config.CountdownSecs
            };

            string jsonPayload = JsonConvert.SerializeObject(payloadObj);
            Debug.Log($"[ServerManager] [Step 3/3 Start] Calling Orchestrator start API | room_name={roomName} | race_id={raceId} | url={url} | payload={jsonPayload}");

            HttpJsonResult response = await SendJsonRequestAsync(url, UnityWebRequest.kHttpVerbPOST, jsonPayload, roomName, raceId);
            if (!response.Success)
            {
                return (false, $"Orchestrator start HTTP request failed (status={response.StatusCode}): {response.Error} | body={response.ResponseBody}");
            }

            Debug.Log($"[ServerManager] [Step 3/3 Success] Orchestrator started | room_name={roomName} | race_id={raceId} | status={response.StatusCode} | response={response.ResponseBody}");
            return (true, null);
        }

        /// <summary>
        /// Rollback helper: Shuts down and removes a Photon Fusion NetworkRunner from active tracking.
        /// </summary>
        private async Task RollbackRunnerAsync(string roomName, string raceId, NetworkRunner runner, string reason)
        {
            Debug.LogWarning($"[ServerManager] [Rollback: Runner] Shutting down and removing runner | room_name={roomName} | race_id={raceId} | reason={reason}");

            _activeRaces.Remove(roomName);
            _activeRaceIds.Remove(roomName);

            if (runner == null)
            {
                Debug.LogWarning($"[ServerManager] [Rollback: Runner] Runner reference already null | room_name={roomName} | race_id={raceId}");
                return;
            }

            try
            {
                await runner.Shutdown(destroyGameObject: true);
                Debug.Log($"[ServerManager] [Rollback: Runner Complete] Runner shut down and removed | room_name={roomName} | race_id={raceId}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ServerManager] [Rollback: Runner Error] Exception while shutting down runner | room_name={roomName} | race_id={raceId} | error={ex.Message}");
                if (runner != null && runner.gameObject != null)
                {
                    Destroy(runner.gameObject);
                }
            }
        }

        /// <summary>
        /// Rollback helper: Closes (PUT /api/races/update_state) and soft-deletes (POST /api/races/delete)
        /// a DB race record so orphaned active records do not remain when downstream steps fail.
        /// </summary>
        private async Task<bool> RollbackDatabaseRaceAsync(string roomName, string raceId, string reason)
        {
            if (string.IsNullOrWhiteSpace(raceId) || raceId == PendingRaceIdLabel || raceId == UnassignedRaceIdLabel)
            {
                Debug.LogWarning($"[ServerManager] [Rollback: DB] Skipping DB cleanup because no valid race_id was assigned | room_name={roomName} | race_id={raceId}");
                return false;
            }

            bool stateUpdated = false;
            bool softDeleted = false;

            // 1. Mark race CLOSED via PUT /api/races/update_state (sets status = 'CLOSED', ended_at = CURRENT_TIMESTAMP)
            string updateStateUrl = GRLNetworkConfig.ResolveUpdateRaceStateUrl(apiBaseUrlOverride, updateRaceStateEndpointPath);
            if (GRLNetworkConfig.TryValidateHttpUrl(updateStateUrl, out string stateUrlError))
            {
                var statePayload = new UpdateRaceStatePayload
                {
                    race_id = raceId,
                    status = "CLOSED"
                };

                string stateJson = JsonConvert.SerializeObject(statePayload);
                Debug.LogWarning($"[ServerManager] [Rollback: DB] Marking race CLOSED | room_name={roomName} | race_id={raceId} | url={updateStateUrl} | reason={reason}");

                HttpJsonResult stateResult = await SendJsonRequestAsync(updateStateUrl, UnityWebRequest.kHttpVerbPUT, stateJson, roomName, raceId);
                stateUpdated = stateResult.Success;
                if (stateUpdated)
                {
                    Debug.Log($"[ServerManager] [Rollback: DB] Race marked CLOSED | room_name={roomName} | race_id={raceId} | status={stateResult.StatusCode}");
                }
                else
                {
                    Debug.LogError($"[ServerManager] [Rollback: DB Error] Failed to mark race CLOSED | room_name={roomName} | race_id={raceId} | status={stateResult.StatusCode} | error={stateResult.Error} | body={stateResult.ResponseBody}");
                }
            }
            else
            {
                Debug.LogError($"[ServerManager] [Rollback: DB Error] Invalid update_state URL | room_name={roomName} | race_id={raceId} | error={stateUrlError}");
            }

            // 2. Archive/deactivate race via POST /api/races/delete (sets is_active = FALSE)
            string deleteUrl = GRLNetworkConfig.ResolveDeleteRaceUrl(apiBaseUrlOverride, deleteRaceEndpointPath);
            if (GRLNetworkConfig.TryValidateHttpUrl(deleteUrl, out string deleteUrlError))
            {
                var deletePayload = new DeleteRacePayload
                {
                    race_id = raceId
                };

                string deleteJson = JsonConvert.SerializeObject(deletePayload);
                Debug.LogWarning($"[ServerManager] [Rollback: DB] Archiving/deactivating DB race record | room_name={roomName} | race_id={raceId} | url={deleteUrl}");

                HttpJsonResult deleteResult = await SendJsonRequestAsync(deleteUrl, UnityWebRequest.kHttpVerbPOST, deleteJson, roomName, raceId);
                softDeleted = deleteResult.Success;
                if (softDeleted)
                {
                    Debug.Log($"[ServerManager] [Rollback: DB Complete] DB race record archived/deactivated | room_name={roomName} | race_id={raceId} | status={deleteResult.StatusCode}");
                }
                else
                {
                    Debug.LogError($"[ServerManager] [Rollback: DB Error] Failed to archive/deactivate DB race record | room_name={roomName} | race_id={raceId} | status={deleteResult.StatusCode} | error={deleteResult.Error} | body={deleteResult.ResponseBody}");
                }
            }
            else
            {
                Debug.LogError($"[ServerManager] [Rollback: DB Error] Invalid delete race URL | room_name={roomName} | race_id={raceId} | error={deleteUrlError}");
            }

            return stateUpdated || softDeleted;
        }

        private static string TryExtractRaceIdUuid(string responseBody, out string error)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                error = "Response body is empty.";
                return null;
            }

            try
            {
                JObject responseJson = JObject.Parse(responseBody);
                string rawRaceId = responseJson["race_id"]?.ToString()
                                ?? responseJson["data"]?["race_id"]?.ToString()
                                ?? responseJson["id"]?.ToString();

                if (string.IsNullOrWhiteSpace(rawRaceId))
                {
                    error = "JSON response is missing 'race_id'.";
                    return null;
                }

                string trimmed = rawRaceId.Trim();
                if (!Guid.TryParse(trimmed, out _))
                {
                    error = $"Extracted race_id '{trimmed}' is not a valid UUID.";
                    return null;
                }

                error = null;
                return trimmed;
            }
            catch (Exception ex)
            {
                error = $"JSON parse exception: {ex.Message}";
                return null;
            }
        }

        private async Task<HttpJsonResult> SendJsonRequestAsync(
            string url,
            string method,
            string jsonPayload,
            string roomName,
            string raceId)
        {
            using (UnityWebRequest request = new UnityWebRequest(url, method))
            {
                if (!string.IsNullOrEmpty(jsonPayload))
                {
                    byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonPayload);
                    request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                }

                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Accept", "application/json");
                if (httpTimeoutSeconds > 0)
                {
                    request.timeout = httpTimeoutSeconds;
                }

                var tcs = new TaskCompletionSource<bool>();
                UnityWebRequestAsyncOperation op = request.SendWebRequest();
                op.completed += _ => tcs.TrySetResult(true);

                await tcs.Task;

                string body = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
                bool isSuccess = request.result == UnityWebRequest.Result.Success &&
                                 request.responseCode >= 200 &&
                                 request.responseCode < 300;

                if (!isSuccess)
                {
                    Debug.LogError($"[ServerManager] [HTTP Error] method={method} | url={url} | room_name={roomName} | race_id={raceId} | status={request.responseCode} | result={request.result} | error={request.error}");
                }

                return new HttpJsonResult
                {
                    Success = isSuccess,
                    StatusCode = request.responseCode,
                    ResponseBody = body,
                    Error = request.error
                };
            }
        }

        public void CloseRaceRoom(string msg)
        {
            CreateRaceConfig config = new CreateRaceConfig(msg);
            string sessionToClose = config.SessionName?.Trim();

            if (string.IsNullOrEmpty(sessionToClose))
            {
                Debug.LogWarning($"[ServerManager] [CloseRace] Ignoring close_race with empty room_name | race_id={UnassignedRaceIdLabel}");
                return;
            }

            string raceId = _activeRaceIds.TryGetValue(sessionToClose, out string knownId) ? knownId : UnassignedRaceIdLabel;

            if (_activeRaces.TryGetValue(sessionToClose, out NetworkRunner runner))
            {
                Debug.Log($"[ServerManager] [CloseRace] Shutting down race room | room_name={sessionToClose} | race_id={raceId}");
                _activeRaces.Remove(sessionToClose);
                _activeRaceIds.Remove(sessionToClose);

                if (runner != null)
                {
                    runner.Shutdown();
                }
            }
            else
            {
                Debug.LogWarning($"[ServerManager] [CloseRace] No active runner found | room_name={sessionToClose} | race_id={raceId}");
            }
        }

        public Task<StartGameResult> StartSession(NetworkRunner runner, GameMode gameMode, string sessionName, string lobbyName, SceneRef scene, Dictionary<string, SessionProperty> customProps = null)
        {
            return runner.StartGame(new StartGameArgs()
            {
                CustomLobbyName = lobbyName,
                SessionName = sessionName,
                GameMode = gameMode,
                Address = Fusion.Sockets.NetAddress.Any(0),
                SceneManager = runner.gameObject.AddComponent<NetworkSceneManagerDefault>(),
                Scene = scene,
                SessionProperties = customProps
            });
        }

        public static SceneRef GetSceneRefFromPath(string scenePath)
        {
            int buildIndex = SceneUtility.GetBuildIndexByScenePath(scenePath);
            if (buildIndex >= 0)
            {
                return SceneRef.FromIndex(buildIndex);
            }
            else
            {
                UnityEngine.Debug.LogError($"[ServerManager] Failed to create SceneRef: '{scenePath}' is not in the Build Settings.");
                return default;
            }
        }

        #region Network Callbacks
        public void OnObjectExitAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
        public void OnObjectEnterAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
        public void OnPlayerJoined(NetworkRunner runner, PlayerRef player) { }
        public void OnPlayerLeft(NetworkRunner runner, PlayerRef player) { }
        public void OnShutdown(NetworkRunner runner, ShutdownReason shutdownReason) { }
        public void OnDisconnectedFromServer(NetworkRunner runner, NetDisconnectReason reason) { }
        public void OnConnectRequest(NetworkRunner runner, NetworkRunnerCallbackArgs.ConnectRequest request, byte[] token) { }
        public void OnConnectFailed(NetworkRunner runner, NetAddress remoteAddress, NetConnectFailedReason reason) { }
        public void OnUserSimulationMessage(NetworkRunner runner, SimulationMessagePtr message) { }
        public void OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, ArraySegment<byte> data) { }
        public void OnReliableDataProgress(NetworkRunner runner, PlayerRef player, ReliableKey key, float progress) { }
        public void OnInput(NetworkRunner runner, NetworkInput input) { }
        public void OnInputMissing(NetworkRunner runner, PlayerRef player, NetworkInput input) { }
        public void OnConnectedToServer(NetworkRunner runner) { }
        public void OnSessionListUpdated(NetworkRunner runner, List<SessionInfo> sessionList) { }
        public void OnCustomAuthenticationResponse(NetworkRunner runner, Dictionary<string, object> data) { }
        public void OnHostMigration(NetworkRunner runner, HostMigrationToken hostMigrationToken) { }
        public void OnSceneLoadDone(NetworkRunner runner) { }
        public void OnSceneLoadStart(NetworkRunner runner) { }

        void INetworkRunnerCallbacks.OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, ReadOnlySpan<byte> data)
        {
            throw new NotImplementedException();
        }
        #endregion
    }
}
