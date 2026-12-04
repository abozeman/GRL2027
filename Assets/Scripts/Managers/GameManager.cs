using Assets.GRL.Scripts.Managers;
using Assets.Scripts.Audio;
using Assets.Scripts.Cars;
using Assets.Scripts.Config;
using Assets.Scripts.Diagnostics;
using cryptokartz.Scripts.Player;
using Fusion;
using Fusion.Sockets;
using M2MqttUnity;
using Newtonsoft.Json;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;            // Added for payload encoding
using Unity.VisualScripting;
using UnityEngine;
using UnityEngine.Networking; // Added for REST API
using uPLibrary.Networking.M2Mqtt.Messages;
using static RaceAnimationController;

namespace Assets.Scripts.Managers
{
    [SimulationBehaviour(Modes = SimulationModes.Server)]
    public class GameManager : SimulationBehaviour, INetworkRunnerCallbacks, ISpawned, IDespawned
    {
        [SerializeField] private NetworkObject _playerPrefab;
        [SerializeField] private NetworkObject _liveCarPrefab;
        [SerializeField] private NetworkObject _ghostCarPrefab;
        [SerializeField] private NetworkObject _simCarPrefab;

        [Header("Baked Vehicle Pool (RaceTrackShell1/BakedVehiclePool)")]
        [SerializeField] private NetworkObject _bakedLiveCar;
        [SerializeField] private NetworkObject _bakedGhostCar;
        [SerializeField] private List<NetworkObject> _bakedSimCars = new List<NetworkObject>();

        [Header("Start-Line Staging (Slot 0 = Ghost Left, Slot 1 = SimCar Right)")]
        [Tooltip("Lateral offset from start-line center for Slot 0 (-12 cm left) and Slot 1 (+12 cm right).")]
        [SerializeField] private float startLineRightOffsetMeters = 0.12f;
        [Tooltip("Longitudinal staging offset behind the start line along -forward so crossing triggers Lap 1 cleanly.")]
        [SerializeField, Min(0f)] private float startLineBehindOffsetMeters = 0.35f;

        private readonly List<NetworkObject> _pendingRightStagingCars = new List<NetworkObject>();
        private readonly Dictionary<NetworkObject, int> _pendingGridStagingSlots = new Dictionary<NetworkObject, int>();

        private GameObject _trackPlatform;
        private TrackDefinitionManager _trackDefinitionManager;
        private MasterTelemetrySubscriber _masterTelemetrySubscriber;
        private ServerAnnouncerMqttSubscriber _announcerMqttSubscriber;
        private ServerHowIGetBetterSubscriber _howIGetBetterSubscriber;
        RaceAnimationController raceAnimationController;

        private readonly Dictionary<PlayerRef, NetworkObject> _playerMap = new Dictionary<PlayerRef, NetworkObject>();
        private readonly Dictionary<PlayerRef, string> _playerPlatformMap = new Dictionary<PlayerRef, string>();
        private readonly List<PlayerRef> _contestantQueue = new List<PlayerRef>();
        private readonly Dictionary<PlayerRef, NetworkObject> _carMap = new Dictionary<PlayerRef, NetworkObject>();
        private readonly List<string> _subscribedTopics = new List<string>(8);
        private struct QueuedMessage
        {
            public string Topic;
            public string Payload;
        }
        private readonly ConcurrentQueue<QueuedMessage> _eventMessages = new ConcurrentQueue<QueuedMessage>();
        private readonly ConcurrentQueue<QueuedMessage> _aiCommandMessages = new ConcurrentQueue<QueuedMessage>();
        private readonly ConcurrentQueue<PlayerRef> _pendingSimCarAssignments = new ConcurrentQueue<PlayerRef>();
        private readonly ConcurrentQueue<PlayerRef> _pendingSimCarReleases = new ConcurrentQueue<PlayerRef>();
        private string _currentRaceState = "SCHEDULED";
        private int _activeTurnIndex = 0;
        private bool _hasStagedInitialTurn0;
        private bool _hasPublishedServerReady;
        private bool _hasLoggedFirstAICommand;
        private bool _hasActiveBrokerSubscriptions;

        private int TrackLevelId { get; set; }
        private string Vid { get; set; }

        [Header("API Configuration")]
        [Tooltip("Optional REST API base URL override. Leave blank to use GRLNetworkConfig / environment variables.")]
        [SerializeField] private string apiBaseUrlOverride = "";
        private string API_BASE_URL => GRLNetworkConfig.ResolveApiRootUrl(apiBaseUrlOverride);
        public string SessionName;
        public string RaceId { get; private set; } = string.Empty;

        public string RaceType { get; set; } = "practice"; // Defaults to practice for safety

        public void SetRaceId(string raceId)
        {
            RaceId = string.IsNullOrWhiteSpace(raceId) ? string.Empty : raceId.Trim();
            Debug.Log($"[GameManager] RaceId updated | room_name={SessionName} | race_id={(string.IsNullOrEmpty(RaceId) ? "(none)" : RaceId)}");
        }

        public string ResolveRaceId()
        {
            if (!string.IsNullOrEmpty(RaceId))
            {
                return RaceId;
            }

            if (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid &&
                Runner.SessionInfo.Properties != null &&
                Runner.SessionInfo.Properties.TryGetValue("raceId", out var raceIdProp))
            {
                string propValue = raceIdProp;
                if (!string.IsNullOrWhiteSpace(propValue))
                {
                    RaceId = propValue.Trim();
                    return RaceId;
                }
            }

            return string.Empty;
        }

        public void Spawned()
        {
            if (Runner == null)
            {
                Debug.LogError("[GameManager] Runner is null in Spawned(). This should never happen.");
                return;
            }

            if (Runner.IsServer)
            {
                SessionName = Runner.SessionInfo.Name.ToLower();
                Debug.Log($"[GameManager] has Spawned in room: {SessionName}");

                // Read the Race Type passed down from the Orchestrator/Database
                if (Runner.SessionInfo.Properties.TryGetValue("raceType", out var typeProp))
                {
                    RaceType = typeProp;
                }

                Debug.Log($"[GameManager] Spawned in room: {SessionName} | Race Type: {RaceType}");

                ResolveBakedVehiclePool();
                TryEnsureServerMqttSubscriptions();

                // Wire server-only MQTT announcer subscriber (race/{sessionName}/audio/# -> NetworkAnnouncerRelay RPC)
                if (_announcerMqttSubscriber == null)
                {
                    _announcerMqttSubscriber = GetComponent<ServerAnnouncerMqttSubscriber>()
                        ?? gameObject.AddComponent<ServerAnnouncerMqttSubscriber>();
                }
                _announcerMqttSubscriber.InitializeForServerRunner(Runner);

                // Wire server-only MQTT DSI / How I Get Better subscriber (car/dsi_eval & race/how_i_get_better -> NetworkHowIGetBetterRelay RPC)
                if (_howIGetBetterSubscriber == null)
                {
                    _howIGetBetterSubscriber = GetComponent<ServerHowIGetBetterSubscriber>()
                        ?? gameObject.AddComponent<ServerHowIGetBetterSubscriber>();
                }
                _howIGetBetterSubscriber.InitializeForServerRunner(Runner);

                // Default Turn 0 Fallback: stage SimCar_0 immediately if already spawned in the scene
                // so SimCar_0 is active and publishing 30 Hz grid telemetry from frame 1 even if Hub
                // published an early turn message before Unity subscribed to MQTT.
                TryStageDefaultTurn0Fallback();
                TryPublishServerReady();

            }
            else
            {
                Debug.Log($"[GameManager] Spawned as Client in room: {Runner.SessionInfo.Name}");

            }
        }

        public void Despawned(NetworkRunner runner, bool hasState)
        {
            if (_announcerMqttSubscriber != null)
            {
                _announcerMqttSubscriber.ShutdownSubscription();
            }

            if (_howIGetBetterSubscriber != null)
            {
                _howIGetBetterSubscriber.ShutdownSubscription();
            }

            if (Runner != null && Runner.IsServer && M2MqttUnityClientNetwork.Instance != null)
            {
                var mqtt = M2MqttUnityClientNetwork.Instance;
                mqtt.OnMessageReceived -= DecodeMessage;
                mqtt.ConnectionSucceeded -= HandleMqttReconnected;
                for (int i = 0; i < _subscribedTopics.Count; i++)
                {
                    mqtt.UnsubscribeFromTopic(_subscribedTopics[i]);
                }
            }
            _subscribedTopics.Clear();
            _hasStagedInitialTurn0 = false;
            _hasPublishedServerReady = false;
            _hasLoggedFirstAICommand = false;
            _hasActiveBrokerSubscriptions = false;
            while (_eventMessages.TryDequeue(out _)) { }
            while (_aiCommandMessages.TryDequeue(out _)) { }
        }

        private void TryEnsureServerMqttSubscriptions()
        {
            if (Runner == null || !Runner.IsServer) return;
            if (_hasActiveBrokerSubscriptions && _subscribedTopics.Count > 0) return;

            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null) return;

            string rawSessionName = (Runner.SessionInfo != null && Runner.SessionInfo.IsValid && !string.IsNullOrWhiteSpace(Runner.SessionInfo.Name))
                ? Runner.SessionInfo.Name.Trim()
                : SessionName;
            if (string.IsNullOrEmpty(rawSessionName)) return;

            SessionName = rawSessionName.ToLowerInvariant();

            mqtt.OnMessageReceived -= DecodeMessage;
            mqtt.OnMessageReceived += DecodeMessage;
            mqtt.ConnectionSucceeded -= HandleMqttReconnected;
            mqtt.ConnectionSucceeded += HandleMqttReconnected;

            _subscribedTopics.Clear();
            SubscribeUniqueTopic(mqtt, $"game/manager/{SessionName}/#");
            SubscribeUniqueTopic(mqtt, $"game/manager/{SessionName}/turn");
            SubscribeUniqueTopic(mqtt, $"race/{SessionName}/state");
            SubscribeUniqueTopic(mqtt, $"car/command/ai/{SessionName}/#");

            if (!string.Equals(rawSessionName, SessionName, StringComparison.Ordinal))
            {
                SubscribeUniqueTopic(mqtt, $"game/manager/{rawSessionName}/#");
                SubscribeUniqueTopic(mqtt, $"game/manager/{rawSessionName}/turn");
                SubscribeUniqueTopic(mqtt, $"race/{rawSessionName}/state");
                SubscribeUniqueTopic(mqtt, $"car/command/ai/{rawSessionName}/#");
            }

            if (mqtt.client != null && mqtt.client.IsConnected)
            {
                _hasActiveBrokerSubscriptions = true;
                Debug.Log($"[GameManager] Hooked into connected MQTT singleton and subscribed to: {string.Join(", ", _subscribedTopics)}");
            }
        }

        private void TryStageDefaultTurn0Fallback()
        {
            if (_hasStagedInitialTurn0 || Runner == null || !Runner.IsServer) return;
            if (string.Equals(RaceType?.Trim(), "live", StringComparison.OrdinalIgnoreCase)) return;

            ResolveBakedVehiclePool();
            NetworkObject simCar = GetPrimarySimCar();
            if (simCar == null || !simCar.IsValid) return;

            // Only apply default RL_AI Turn 0 fallback if no human currently holds InputAuthority
            if (simCar.InputAuthority != PlayerRef.None)
            {
                _hasStagedInitialTurn0 = true;
                return;
            }

            _hasStagedInitialTurn0 = true;
            Debug.Log($"[GameManager] Applying default Turn 0 fallback on server spawn -> staging '{simCar.name}' (vid='sim_car_01', IsSimulated=true, IsAIControlled=true).");
            StageRLAITurn(0, "sim_car_01");
        }

        private void TryPublishServerReady()
        {
            if (_hasPublishedServerReady || Runner == null || !Runner.IsServer) return;
            if (string.IsNullOrEmpty(SessionName)) return;

            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null || mqtt.client == null || !mqtt.client.IsConnected) return;

            string resolvedRaceId = ResolveRaceId();
            string readyTopic = $"game/manager/{SessionName}/ready";
            string payload = JsonConvert.SerializeObject(new
            {
                room_name = SessionName,
                race_id = !string.IsNullOrEmpty(resolvedRaceId) ? resolvedRaceId : SessionName,
                race_type = RaceType,
                sim_vid = "sim_car_01",
                ready = true,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });

            mqtt.client.Publish(readyTopic, Encoding.UTF8.GetBytes(payload));
            _hasPublishedServerReady = true;
            Debug.Log($"[GameManager] Published server ready handshake to '{readyTopic}' (sim_vid=sim_car_01, race_type={RaceType}).");
        }

        private void SubscribeUniqueTopic(M2MqttUnityClientNetwork mqtt, string topic)
        {
            if (mqtt == null || string.IsNullOrWhiteSpace(topic)) return;
            for (int i = 0; i < _subscribedTopics.Count; i++)
            {
                if (string.Equals(_subscribedTopics[i], topic, StringComparison.Ordinal))
                {
                    return;
                }
            }
            _subscribedTopics.Add(topic);
            mqtt.SubscribeToTopic(topic);
        }

        private void HandleMqttReconnected()
        {
            if (Runner == null || !Runner.IsServer || M2MqttUnityClientNetwork.Instance == null) return;
            var mqtt = M2MqttUnityClientNetwork.Instance;
            for (int i = 0; i < _subscribedTopics.Count; i++)
            {
                mqtt.SubscribeToTopic(_subscribedTopics[i]);
            }
            if (mqtt.client != null && mqtt.client.IsConnected && _subscribedTopics.Count > 0)
            {
                _hasActiveBrokerSubscriptions = true;
            }
            Debug.Log($"[GameManager] Re-subscribed after MQTT reconnect: {string.Join(", ", _subscribedTopics)}");
            _hasPublishedServerReady = false;
            TryPublishServerReady();
        }

        #region Message Decoding

        protected void DecodeMessage(string topic, byte[] message)
        {
            if (string.IsNullOrEmpty(topic) || message == null || message.Length == 0) return;
            if (topic.Contains("telemetry")) return;

            try
            {
                string myRoomName = !string.IsNullOrEmpty(SessionName)
                    ? SessionName
                    : (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid
                        ? Runner.SessionInfo.Name.ToLower()
                        : string.Empty);

                if (string.IsNullOrEmpty(myRoomName)) return;

                // 30 Hz RL AI steering/speed commands: car/command/ai/{SessionName}/#
                if (topic.StartsWith($"car/command/ai/{myRoomName}/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(topic, $"car/command/ai/{myRoomName}", StringComparison.OrdinalIgnoreCase))
                {
                    string aiMsg = Encoding.UTF8.GetString(message);
                    _aiCommandMessages.Enqueue(new QueuedMessage { Topic = topic, Payload = aiMsg });
                    return;
                }

                // Authoritative race phase state: race/{SessionName}/state
                if (string.Equals(topic, $"race/{myRoomName}/state", StringComparison.OrdinalIgnoreCase))
                {
                    string stateMsg = Encoding.UTF8.GetString(message);
                    Debug.Log($"[GameManager] Topic | Message: {topic} | {stateMsg}");
                    _eventMessages.Enqueue(new QueuedMessage { Topic = topic, Payload = stateMsg });
                    return;
                }

                // Game manager control & turn orchestration: game/manager/{SessionName}/... (including /turn)
                if (string.Equals(topic, $"game/manager/{myRoomName}", StringComparison.OrdinalIgnoreCase)
                    || topic.StartsWith($"game/manager/{myRoomName}/", StringComparison.OrdinalIgnoreCase))
                {
                    string msg = Encoding.UTF8.GetString(message);
                    Debug.Log($"[GameManager] Topic | Message: {topic} | {msg}");
                    _eventMessages.Enqueue(new QueuedMessage { Topic = topic, Payload = msg });
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[GameManager] DecodeMessage EXCEPTION: {e.StackTrace}");
            }
        }


        public override void FixedUpdateNetwork()
        {
            if (Runner == null || !Runner.IsServer) return;

            if (!_hasActiveBrokerSubscriptions || _subscribedTopics.Count == 0)
            {
                TryEnsureServerMqttSubscriptions();
            }

            if (!_hasStagedInitialTurn0)
            {
                TryStageDefaultTurn0Fallback();
            }

            if (!_hasPublishedServerReady)
            {
                TryPublishServerReady();
            }

            while (_eventMessages.TryDequeue(out QueuedMessage msg))
            {
                ProcessMessage(msg.Topic, msg.Payload);
            }

            // Drain 30 Hz RL AI commands cleanly on the simulation thread
            while (_aiCommandMessages.TryDequeue(out QueuedMessage aiMsg))
            {
                ProcessAICommandMessage(aiMsg.Topic, aiMsg.Payload);
            }

            while (_pendingSimCarAssignments.TryDequeue(out PlayerRef player))
            {
                if (_carMap.ContainsKey(player)) continue;

                NetworkObject simCar = grlSimulatedCarSpawn(_simCarPrefab, player);
                if (simCar != null)
                {
                    _carMap[player] = simCar;
                    Debug.Log($"[GameManager] Granted player {player.PlayerId} pooled simulated car '{simCar.name}' for practice.");
                }
                else
                {
                    Debug.LogWarning($"[GameManager] No inactive simulated cars available in BakedVehiclePool for player {player.PlayerId}.");
                }
            }

            while (_pendingSimCarReleases.TryDequeue(out PlayerRef player))
            {
                if (_carMap.TryGetValue(player, out NetworkObject pooledCar))
                {
                    DeactivatePooledCar(pooledCar);
                    _carMap.Remove(player);
                }
            }

            // Re-apply pending Slot 0 (Ghost) / Slot 1 (SimCar_0) grid staging once TrackDefinitionManager finishes loading StartLine
            if (_pendingGridStagingSlots.Count > 0 && TryComputeStartLineGridSlotPose(1, out _, out _))
            {
                var pendingPairs = new List<KeyValuePair<NetworkObject, int>>(_pendingGridStagingSlots);
                _pendingGridStagingSlots.Clear();

                ExtractTrackBoundaries(out Vector2[] ext, out Vector2[] inn, out Vector2[] sl);

                for (int i = 0; i < pendingPairs.Count; i++)
                {
                    NetworkObject pendingCar = pendingPairs[i].Key;
                    int slotIndex = pendingPairs[i].Value;
                    if (pendingCar == null) continue;

                    var cs = pendingCar.GetComponent<CarState>();
                    if (cs == null || !cs.IsActive) continue;

                    if (TryComputeStartLineGridSlotPose(slotIndex, out Vector3 slotPos, out Quaternion slotRot))
                    {
                        slotPos.y = pendingCar.transform.localPosition.y;

                        var localizer = pendingCar.GetComponent<SimulatedCarLocalizer>();
                        if (localizer != null)
                        {
                            if (ext != null && ext.Length > 0) localizer.OuterBoundary = ext;
                            if (inn != null && inn.Length > 0) localizer.InnerBoundary = inn;
                            if (sl != null && sl.Length > 0) localizer.StartLine = sl;
                        }

                        var inputMgr = pendingCar.GetComponent<CarInputManagerLive>();
                        if (inputMgr != null && inputMgr.IsSimulated)
                        {
                            inputMgr.ResetToGridPose(slotPos, slotRot);
                        }
                        else
                        {
                            cs.ApplyStagingPose(slotPos, slotRot, holdUntilInProgress: false);
                        }

                        Debug.Log($"[GameManager] Re-staged '{pendingCar.name}' into Grid Slot {slotIndex} once track loaded (localPos={slotPos:F3}).");
                    }
                }
            }

            // If any Live/SIM car activated via legacy path before TrackDefinitionManager finished loading StartLine coordinates,
            // re-apply Slot 1 right start-line staging pose as soon as the track data becomes available.
            if (_pendingRightStagingCars.Count > 0 && TryComputeStartLineRightStagingPose(out Vector3 stagedPos, out Quaternion stagedRot))
            {
                for (int i = _pendingRightStagingCars.Count - 1; i >= 0; i--)
                {
                    NetworkObject pendingCar = _pendingRightStagingCars[i];
                    _pendingRightStagingCars.RemoveAt(i);
                    if (pendingCar == null) continue;

                    var cs = pendingCar.GetComponent<CarState>();
                    if (cs != null && cs.IsActive)
                    {
                        var localizer = pendingCar.GetComponent<SimulatedCarLocalizer>();
                        if (localizer != null && (localizer.StartLine == null || localizer.StartLine.Length < 2))
                        {
                            ExtractTrackBoundaries(out Vector2[] ext, out Vector2[] inn, out Vector2[] sl);
                            if (ext != null && ext.Length > 0) localizer.OuterBoundary = ext;
                            if (inn != null && inn.Length > 0) localizer.InnerBoundary = inn;
                            if (sl != null && sl.Length > 0) localizer.StartLine = sl;
                        }

                        Vector3 pos = stagedPos;
                        pos.y = pendingCar.transform.localPosition.y;
                        cs.ApplyStagingPose(pos, stagedRot, holdUntilInProgress: true);
                        Debug.Log($"[GameManager] Re-staged '{pendingCar.name}' right of start-line center once track loaded (localPos={pos:F3}).");
                    }
                }
            }
        }

        private void ProcessMessage(string topic, string msg)
        {
            try
            {
                string myRoomName = !string.IsNullOrEmpty(SessionName) ? SessionName : Runner.SessionInfo.Name.ToLower();

                // 1. Authoritative race state -> Motion Gate (MotionLocked = state != "IN_PROGRESS")
                if (string.Equals(topic, $"race/{myRoomName}/state", StringComparison.OrdinalIgnoreCase))
                {
                    ProcessRaceStateMessage(msg);
                    return;
                }

                // 2. Multi-Turn RL-First Race Flow -> game/manager/{SessionName}/turn
                if (topic.EndsWith("/turn", StringComparison.OrdinalIgnoreCase))
                {
                    ProcessTurnMessage(msg);
                    return;
                }

                // 3. Legacy direct vehicle spawn/activation commands
                if (topic.Contains("livecar") || topic.Contains("ghostcar") || topic.Contains("simcar"))
                {
                    var jsonData = Newtonsoft.Json.Linq.JObject.Parse(msg);

                    string rawLevel = (string)jsonData.GetValue("raceplatformlevel", StringComparison.OrdinalIgnoreCase)
                                   ?? (string)jsonData.GetValue("RacePlatformLevel", StringComparison.OrdinalIgnoreCase)
                                   ?? "4";

                    TrackLevelId = int.Parse(rawLevel);
                    Vid = (string)jsonData.GetValue("vid", StringComparison.OrdinalIgnoreCase);

                    if (topic.Contains("livecar"))
                    {
                        grlLiveCarSpawn(_liveCarPrefab);
                    }
                    else if (topic.Contains("ghostcar"))
                    {
                        grlGhostCarSpawn(_ghostCarPrefab);
                    }
                    else if (topic.Contains("simcar"))
                    {
                        grlSimulatedCarSpawn(_simCarPrefab, PlayerRef.None);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[GameManager] ProcessMessage EXCEPTION: {e.Message}");
                Debug.LogError($"[GameManager] ProcessMessage StackTrace: {e.StackTrace}");
            }
        }

        private void ProcessRaceStateMessage(string msg)
        {
            string parsedState = RaceAnimationController.ParseRaceStatePayload(msg);
            if (string.IsNullOrWhiteSpace(parsedState)) return;

            _currentRaceState = parsedState;
            bool shouldLockMotion = !string.Equals(_currentRaceState, "IN_PROGRESS", StringComparison.Ordinal);

            // Keep RaceAnimationController synchronized even if GameManager received the state topic first
            RaceAnimationController rac = ResolveRaceAnimationController();
            if (rac != null)
            {
                rac.ApplyServerRaceState(_currentRaceState);
                shouldLockMotion = !rac.AnimationStates.IsInProgress;
            }

            SetAllSimCarsMotionLocked(shouldLockMotion);
            Debug.Log($"[GameManager] Race state -> '{_currentRaceState}' | SimCar MotionLocked={shouldLockMotion}");
        }

        private void ProcessTurnMessage(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) return;

            ResolveBakedVehiclePool();
            var json = Newtonsoft.Json.Linq.JObject.Parse(msg);

            string driverType = ((string)json.GetValue("driver_type", StringComparison.OrdinalIgnoreCase)
                ?? (string)json.GetValue("driverType", StringComparison.OrdinalIgnoreCase)
                ?? string.Empty).Trim().ToUpperInvariant();

            int parsedTurnIndex = ParseJsonInt(json, -1, "turn_index", "turnIndex", "turn");
            int parsedPlayerId = ParseJsonInt(json, -1, "player_id", "playerId");
            string payloadVid = ((string)json.GetValue("vid", StringComparison.OrdinalIgnoreCase)
                ?? (string)json.GetValue("sim_vid", StringComparison.OrdinalIgnoreCase)
                ?? (string)json.GetValue("simVid", StringComparison.OrdinalIgnoreCase)
                ?? string.Empty).Trim();
            string ghostVid = ((string)json.GetValue("ghost_vid", StringComparison.OrdinalIgnoreCase)
                ?? (string)json.GetValue("ghostVid", StringComparison.OrdinalIgnoreCase)
                ?? string.Empty).Trim();

            if (string.Equals(driverType, "RL_AI", StringComparison.OrdinalIgnoreCase))
            {
                _hasStagedInitialTurn0 = true;
                int turnIndex = parsedTurnIndex >= 0 ? parsedTurnIndex : 0;
                StageRLAITurn(turnIndex, payloadVid);
            }
            else if (string.Equals(driverType, "HUMAN", StringComparison.OrdinalIgnoreCase))
            {
                _hasStagedInitialTurn0 = true;
                int turnIndex = parsedTurnIndex >= 0 ? parsedTurnIndex : Mathf.Max(1, _activeTurnIndex + 1);
                StageHumanTurn(turnIndex, parsedPlayerId, payloadVid, ghostVid);
            }
            else
            {
                Debug.LogWarning($"[GameManager] Unrecognized driver_type '{driverType}' in turn payload: {msg}");
            }
        }

        private void StageRLAITurn(int turnIndex, string requestedSimVid)
        {
            NetworkObject simCar = GetPrimarySimCar();
            if (simCar == null)
            {
                Debug.LogError("[GameManager] Cannot stage RL_AI Turn 0: baked SimCar_0 not found in BakedVehiclePool.");
                return;
            }

            _activeTurnIndex = Mathf.Max(0, turnIndex);
            string simVid = (!string.IsNullOrEmpty(requestedSimVid) && !CarState.IsGhostVehicle(requestedSimVid, vehicleType: 1))
                ? requestedSimVid
                : "sim_car_01";

            // 1. Turn 0 is strictly server-driven AI: revoke any human InputAuthority
            if (simCar.InputAuthority != PlayerRef.None)
            {
                simCar.RemoveInputAuthority();
            }

            // 2. Activate baked SimCar_0 at Slot 1 (12cm right, 0.35m behind start line) with IsAIControlled = true, MotionLocked = true
            ActivateSimCarForTurn(simCar, PlayerRef.None, simVid, isAIControlled: true);

            // 3. Deactivate GhostCar_0 during solo RL_AI Turn 0 (keeping root GameObject activeSelf == true)
            if (_bakedGhostCar != null)
            {
                DeactivatePooledCar(_bakedGhostCar);
            }

            // 4. Replicate Turn 0 status to Quest & WebXR clients
            UpdateReplicatedTurnStatus(_activeTurnIndex, driverPlayerId: -1, isAITurn: true);

            Debug.Log($"[GameManager] Staged Turn {_activeTurnIndex} (RL_AI) | SimCar='{simCar.name}' vid='{simVid}' Slot=1 | GhostCar_0 deactivated.");
        }

        private void StageHumanTurn(int turnIndex, int requestedPlayerId, string requestedSimVid, string requestedGhostVid)
        {
            NetworkObject simCar = GetPrimarySimCar();
            if (simCar == null)
            {
                Debug.LogError("[GameManager] Cannot stage HUMAN turn: baked SimCar_0 not found in BakedVehiclePool.");
                return;
            }

            _activeTurnIndex = Mathf.Max(1, turnIndex);
            PlayerRef targetPlayer = ResolvePlayerRefById(requestedPlayerId);

            // Fallback to queued contestant if player_id wasn't specified
            if (targetPlayer == PlayerRef.None && _contestantQueue.Count > 0)
            {
                int queueIdx = Mathf.Clamp(_activeTurnIndex - 1, 0, _contestantQueue.Count - 1);
                targetPlayer = _contestantQueue[queueIdx];
                if (requestedPlayerId < 0)
                {
                    requestedPlayerId = targetPlayer.PlayerId;
                }
            }

            string existingVid = simCar.GetComponent<CarDataNetwork>()?.Vid ?? string.Empty;
            string simVid;
            if (!string.IsNullOrEmpty(requestedSimVid) && !CarState.IsGhostVehicle(requestedSimVid, vehicleType: 1))
            {
                simVid = requestedSimVid;
            }
            else if (!string.IsNullOrEmpty(existingVid) && !CarState.IsGhostVehicle(existingVid, vehicleType: 1))
            {
                simVid = existingVid;
            }
            else
            {
                simVid = targetPlayer != PlayerRef.None ? $"sim_player_{targetPlayer.PlayerId}" : "sim_car_01";
            }

            // 1. Activate & stage SimCar_0 at Slot 1 with IsAIControlled = false, MotionLocked = true, and AssignInputAuthority(targetPlayer)
            ActivateSimCarForTurn(simCar, targetPlayer, simVid, isAIControlled: false);

            // 2. Activate baked GhostCar_0 at Slot 0 (12cm left, 0.35m behind start line) and register with MasterTelemetrySubscriber
            string ghostVid = !string.IsNullOrWhiteSpace(requestedGhostVid) ? requestedGhostVid.Trim() : "ghost_rl_01";
            if (_bakedGhostCar != null)
            {
                ActivateGhostCarForTurn(_bakedGhostCar, ghostVid);
            }
            else
            {
                Debug.LogError("[GameManager] Baked GhostCar_0 not found under RaceTrackShell1/BakedVehiclePool.");
            }

            // 3. Replicate Human Turn status to Quest & WebXR clients
            int replicatedDriverId = targetPlayer != PlayerRef.None ? targetPlayer.PlayerId : requestedPlayerId;
            UpdateReplicatedTurnStatus(_activeTurnIndex, driverPlayerId: replicatedDriverId, isAITurn: false);

            Debug.Log($"[GameManager] Staged Turn {_activeTurnIndex} (HUMAN) | DriverPlayerId={replicatedDriverId} (PlayerRef={targetPlayer}) | SimCar='{simCar.name}' vid='{simVid}' Slot=1 | GhostCar='{(_bakedGhostCar != null ? _bakedGhostCar.name : "null")}' vid='{ghostVid}' Slot=0.");
        }

        private void ActivateSimCarForTurn(NetworkObject simCar, PlayerRef inputAuthority, string simVid, bool isAIControlled)
        {
            if (simCar == null) return;

            _pendingRightStagingCars.Remove(simCar);

            if (inputAuthority != PlayerRef.None)
            {
                simCar.AssignInputAuthority(inputAuthority);
            }
            else if (simCar.InputAuthority != PlayerRef.None)
            {
                simCar.RemoveInputAuthority();
            }

            var carData = simCar.GetComponent<CarDataNetwork>();
            if (carData != null)
            {
                carData.ColorId = 1;
                carData.LevelId = TrackLevelId;
                carData.Vid = simVid;
            }

            ExtractTrackBoundaries(out Vector2[] outerBoundary, out Vector2[] innerBoundary, out Vector2[] startLine);

            bool hasSlot1 = TryComputeStartLineGridSlotPose(1, out Vector3 slot1Pos, out Quaternion slot1Rot);
            if (hasSlot1)
            {
                slot1Pos.y = simCar.transform.localPosition.y;
                _pendingGridStagingSlots.Remove(simCar);
            }
            else
            {
                _pendingGridStagingSlots[simCar] = 1;
            }

            var carState = simCar.GetComponent<CarState>();
            if (carState != null)
            {
                carState.ConfigureAndActivate(
                    trackLevelId: TrackLevelId,
                    vid: simVid,
                    isSimulated: true,
                    outerBoundary: outerBoundary,
                    innerBoundary: innerBoundary,
                    startLine: startLine,
                    stagedLocalPosition: hasSlot1 ? slot1Pos : (Vector3?)null,
                    stagedLocalRotation: hasSlot1 ? slot1Rot : (Quaternion?)null,
                    holdAtStagingUntilInProgress: false
                );
            }

            var inputManager = simCar.GetComponent<CarInputManagerLive>();
            if (inputManager != null)
            {
                RaceAnimationController rac = ResolveRaceAnimationController();
                bool shouldLock = rac != null ? !rac.AnimationStates.IsInProgress : false;

                inputManager.IsSimulated = true;
                inputManager.IsAIControlled = isAIControlled;
                inputManager.UnlockDrivingForRun();

                if (hasSlot1)
                {
                    inputManager.ResetToGridPose(slot1Pos, slot1Rot);
                }
                else
                {
                    inputManager.ResetToGridPose(simCar.transform.localPosition, Quaternion.identity);
                }

                inputManager.SetMotionLocked(shouldLock);
            }

            var subscriber = ResolveTelemetrySubscriber(simCar.gameObject);
            if (subscriber != null && !string.IsNullOrEmpty(simVid))
            {
                subscriber.AddCar(simVid, simCar.gameObject);
            }
        }

        private void ActivateGhostCarForTurn(NetworkObject ghostCar, string ghostVid)
        {
            if (ghostCar == null) return;

            _pendingRightStagingCars.Remove(ghostCar);

            if (ghostCar.InputAuthority != PlayerRef.None)
            {
                ghostCar.RemoveInputAuthority();
            }

            bool hasSlot0 = TryComputeStartLineGridSlotPose(0, out Vector3 slot0Pos, out Quaternion slot0Rot);
            if (hasSlot0)
            {
                slot0Pos.y = ghostCar.transform.localPosition.y;
                _pendingGridStagingSlots.Remove(ghostCar);
            }
            else
            {
                _pendingGridStagingSlots[ghostCar] = 0;
            }

            var carData = ghostCar.GetComponent<CarDataNetwork>();
            if (carData != null)
            {
                carData.ColorId = 1;
                carData.LevelId = TrackLevelId;
                carData.Vid = ghostVid;
            }

            var carState = ghostCar.GetComponent<CarState>();
            if (carState != null)
            {
                carState.ConfigureAndActivate(
                    trackLevelId: TrackLevelId,
                    vid: ghostVid,
                    isSimulated: false,
                    outerBoundary: null,
                    innerBoundary: null,
                    startLine: null,
                    stagedLocalPosition: hasSlot0 ? slot0Pos : (Vector3?)null,
                    stagedLocalRotation: hasSlot0 ? slot0Rot : (Quaternion?)null,
                    holdAtStagingUntilInProgress: false
                );
            }

            // Explicitly register GhostCar_0 in MasterTelemetrySubscriber.cars[ghost_vid] = ghostCar
            var subscriber = ResolveTelemetrySubscriber(ghostCar.gameObject);
            if (subscriber != null && !string.IsNullOrEmpty(ghostVid))
            {
                subscriber.AddCar(ghostVid, ghostCar.gameObject);
                subscriber.cars[ghostVid] = ghostCar.gameObject;
            }
        }

        private void ProcessAICommandMessage(string topic, string msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) return;

            try
            {
                var json = Newtonsoft.Json.Linq.JObject.Parse(msg);

                string command = ((string)json.GetValue("command", StringComparison.OrdinalIgnoreCase) ?? string.Empty).Trim();
                bool isStop = string.Equals(command, "stop", StringComparison.OrdinalIgnoreCase);

                float rawSteer = 0f;
                float targetSpeedMps = 0f;

                if (!isStop)
                {
                    rawSteer = ParseJsonFloat(json, 0f, "steering", "steer", "raw_steering", "rawSteering", "steering_angle", "steeringAngle");

                    if (TryParseJsonFloat(json, out float explicitSpeed, "target_speed_mps", "targetSpeedMps", "target_speed", "targetSpeed", "speed_mps", "speedMps", "speed", "velocity"))
                    {
                        targetSpeedMps = Mathf.Clamp(explicitSpeed, 0f, 1.5f);
                    }
                    else if (TryParseJsonFloat(json, out float rawThrottle, "throttle", "raw_throttle", "rawThrottle", "strThrottle"))
                    {
                        // Match grl_racing_env.py: action[1] in [-1, 1] maps to [0, 1.5] m/s;
                        // if a caller sends > 1.0 (m/s directly), clamp to [0, 1.5].
                        targetSpeedMps = rawThrottle > 1.0f
                            ? Mathf.Clamp(rawThrottle, 0f, 1.5f)
                            : Mathf.Clamp(((Mathf.Clamp(rawThrottle, -1f, 1f) + 1f) * 0.5f) * 1.5f, 0f, 1.5f);
                    }
                }

                string requestedVid = ((string)json.GetValue("vid", StringComparison.OrdinalIgnoreCase) ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(requestedVid))
                {
                    string[] parts = topic.Split('/');
                    if (parts.Length >= 5) requestedVid = parts[4].Trim();
                }

                NetworkObject targetSimCar = ResolveActiveAISimCar(requestedVid);
                if (targetSimCar != null)
                {
                    var inputMgr = targetSimCar.GetComponent<CarInputManagerLive>();
                    if (inputMgr != null && inputMgr.IsSimulated && inputMgr.IsAIControlled)
                    {
                        inputMgr.SetAICommand(rawSteer, targetSpeedMps);
                        if (!_hasLoggedFirstAICommand)
                        {
                            _hasLoggedFirstAICommand = true;
                            Debug.Log($"[GameManager] Routed first AI command on '{topic}' -> '{targetSimCar.name}' (reqVid='{requestedVid}', steer={rawSteer:F3}, targetSpeed={targetSpeedMps:F2} m/s, MotionLocked={(bool)inputMgr.MotionLocked}).");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[GameManager] Failed to parse AI command on '{topic}': {e.Message}");
            }
        }

        private void SetAllSimCarsMotionLocked(bool locked)
        {
            ResolveBakedVehiclePool();
            if (_bakedSimCars == null) return;

            for (int i = 0; i < _bakedSimCars.Count; i++)
            {
                NetworkObject simCar = _bakedSimCars[i];
                if (simCar == null) continue;

                var inputMgr = simCar.GetComponent<CarInputManagerLive>();
                if (inputMgr != null && inputMgr.IsSimulated)
                {
                    inputMgr.SetMotionLocked(locked);
                }
            }
        }

        private NetworkObject GetPrimarySimCar()
        {
            ResolveBakedVehiclePool();
            if (_bakedSimCars == null || _bakedSimCars.Count == 0) return null;

            for (int i = 0; i < _bakedSimCars.Count; i++)
            {
                if (_bakedSimCars[i] != null && string.Equals(_bakedSimCars[i].name, "SimCar_0", StringComparison.OrdinalIgnoreCase))
                {
                    return _bakedSimCars[i];
                }
            }

            return _bakedSimCars[0];
        }

        private NetworkObject ResolveActiveAISimCar(string requestedVid)
        {
            ResolveBakedVehiclePool();
            if (_bakedSimCars == null) return null;

            NetworkObject primarySimCar = GetPrimarySimCar();
            NetworkObject fallback = null;
            for (int i = 0; i < _bakedSimCars.Count; i++)
            {
                NetworkObject candidate = _bakedSimCars[i];
                if (candidate == null) continue;

                var cs = candidate.GetComponent<CarState>();
                var inputMgr = candidate.GetComponent<CarInputManagerLive>();
                if (cs != null && !cs.IsActive) continue;
                if (inputMgr == null || !inputMgr.IsSimulated || !inputMgr.IsAIControlled) continue;

                if (fallback == null) fallback = candidate;

                if (!string.IsNullOrEmpty(requestedVid))
                {
                    var carData = candidate.GetComponent<CarDataNetwork>();
                    if (carData != null && string.Equals(carData.Vid, requestedVid, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }
            }

            // Route to SimCar_0 regardless of whether requestedVid is "sim_car_01" or CarDataNetwork.Vid
            if (primarySimCar != null)
            {
                var pcs = primarySimCar.GetComponent<CarState>();
                var pInput = primarySimCar.GetComponent<CarInputManagerLive>();
                if ((pcs == null || pcs.IsActive) && pInput != null && pInput.IsSimulated && pInput.IsAIControlled)
                {
                    return primarySimCar;
                }
            }

            return fallback;
        }

        private PlayerRef ResolvePlayerRefById(int playerId)
        {
            if (playerId < 0) return PlayerRef.None;

            for (int i = 0; i < _contestantQueue.Count; i++)
            {
                if (_contestantQueue[i].PlayerId == playerId)
                {
                    return _contestantQueue[i];
                }
            }

            foreach (var pRef in _playerMap.Keys)
            {
                if (pRef.PlayerId == playerId)
                {
                    return pRef;
                }
            }

            if (Runner != null)
            {
                foreach (var activePlayer in Runner.ActivePlayers)
                {
                    if (activePlayer.PlayerId == playerId)
                    {
                        return activePlayer;
                    }
                }
            }

            return PlayerRef.None;
        }

        private void UpdateReplicatedTurnStatus(int turnIndex, int driverPlayerId, bool isAITurn)
        {
            RaceAnimationController rac = ResolveRaceAnimationController();
            if (rac != null)
            {
                rac.SetTurnStatus(turnIndex, driverPlayerId, isAITurn);
            }
            else
            {
                Debug.LogWarning("[GameManager] Could not resolve RaceAnimationController to replicate turn status.");
            }
        }

        private RaceAnimationController ResolveRaceAnimationController()
        {
            if (raceAnimationController != null && (Runner == null || raceAnimationController.Runner == Runner || raceAnimationController.Runner == null))
            {
                return raceAnimationController;
            }
            raceAnimationController = null;

            int sceneCount = UnityEngine.SceneManagement.SceneManager.sceneCount;
            for (int s = 0; s < sceneCount; s++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                if (!scene.IsValid() || !scene.isLoaded) continue;

                foreach (GameObject rootObj in scene.GetRootGameObjects())
                {
                    if (rootObj == null) continue;
                    var controllers = rootObj.GetComponentsInChildren<RaceAnimationController>(true);
                    for (int i = 0; i < controllers.Length; i++)
                    {
                        var candidate = controllers[i];
                        if (candidate != null && (Runner == null || candidate.Runner == Runner))
                        {
                            raceAnimationController = candidate;
                            return raceAnimationController;
                        }
                    }
                }
            }

            return null;
        }

        private static int ParseJsonInt(Newtonsoft.Json.Linq.JObject obj, int fallback, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                var token = obj.GetValue(keys[i], StringComparison.OrdinalIgnoreCase);
                if (token == null || token.Type == Newtonsoft.Json.Linq.JTokenType.Null) continue;
                if (token.Type == Newtonsoft.Json.Linq.JTokenType.Integer) return (int)token;
                if (int.TryParse(token.ToString(), out int parsed)) return parsed;
            }
            return fallback;
        }

        private static float ParseJsonFloat(Newtonsoft.Json.Linq.JObject obj, float fallback, params string[] keys)
        {
            return TryParseJsonFloat(obj, out float val, keys) ? val : fallback;
        }

        private static bool TryParseJsonFloat(Newtonsoft.Json.Linq.JObject obj, out float result, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                var token = obj.GetValue(keys[i], StringComparison.OrdinalIgnoreCase);
                if (token == null || token.Type == Newtonsoft.Json.Linq.JTokenType.Null) continue;
                if (token.Type == Newtonsoft.Json.Linq.JTokenType.Float || token.Type == Newtonsoft.Json.Linq.JTokenType.Integer)
                {
                    result = (float)token;
                    return true;
                }
                if (float.TryParse(token.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result))
                {
                    return true;
                }
            }
            result = 0f;
            return false;
        }

        #endregion

        #region Player & Database Logic
        private static bool IsPureSpectatorToken(byte[] tokenBytes, string clientPlatform)
        {
            if (GRLClientRole.IsSpectatorConnectionToken(tokenBytes))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(clientPlatform))
            {
                return false;
            }

            string trimmed = clientPlatform.Trim();
            return trimmed.EndsWith("_SPECTATOR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "SPECTATOR", StringComparison.OrdinalIgnoreCase);
        }

        void INetworkRunnerCallbacks.OnPlayerJoined(NetworkRunner runner, PlayerRef player)
        {
            if (!runner.IsServer) return;

            // 1. Unpack the Connection Token to identify the client platform
            byte[] tokenBytes = runner.GetPlayerConnectionToken(player);
            string clientPlatform = tokenBytes != null ? System.Text.Encoding.UTF8.GetString(tokenBytes).Trim() : "UNKNOWN";

            Debug.Log($"[GameManager] PlayerRef {player.PlayerId} joined as {clientPlatform}. Race Type is {RaceType}");

            // *_SPECTATOR Gatekeeper: Pure spectators spawn nothing and never enter _contestantQueue or race/{SessionName}/roster
            if (IsPureSpectatorToken(tokenBytes, clientPlatform))
            {
                Debug.Log($"[GameManager] Pure Spectator ({clientPlatform}) joined (PlayerId={player.PlayerId}). No avatar spawned; excluded from roster.");
                return;
            }

            // Spawn the VR/WebXR Player Avatar for non-spectator players
            NetworkObject character = grlAvatarSpawn(_playerPrefab, player);
            _playerMap[player] = character;
            _playerPlatformMap[player] = clientPlatform;
            runner.SetPlayerObject(player, character);
            Debug.Log($"[GameManager] User connected ({clientPlatform}, PlayerId={player.PlayerId}). Avatar spawned.");

            // 2. Multi-Turn Practice Queue Gatekeeper:
            // Queue non-spectator QUEST and WEBXR players in join order WITHOUT immediately granting
            // InputAuthority on SimCar_0 while Turn 0 (RL_AI) or another player's turn is running.
            if (string.Equals(RaceType, "practice", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(clientPlatform, "WEBXR", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(clientPlatform, "QUEST", StringComparison.OrdinalIgnoreCase)))
            {
                if (!_contestantQueue.Contains(player))
                {
                    _contestantQueue.Add(player);
                }
                Debug.Log($"[GameManager] Enqueued {clientPlatform} player {player.PlayerId} at position #{_contestantQueue.Count} in _contestantQueue (awaiting turn assignment).");
            }
            else if (string.Equals(RaceType, "live", StringComparison.OrdinalIgnoreCase)
                && string.Equals(clientPlatform, "WEBXR", StringComparison.OrdinalIgnoreCase))
            {
                // REAL RACE SPECTATOR: Do NOT spawn a car. Do NOT grant input authority.
                Debug.Log("[GameManager] WebXR Spectator connected to Live race. No vehicle spawned.");
            }

            // 3. Broadcast updated contestant roster to Hub Node
            BroadcastActiveRoster();
        }

        private void BroadcastActiveRoster()
        {
            if (M2MqttUnityClientNetwork.Instance == null
                || M2MqttUnityClientNetwork.Instance.client == null
                || !M2MqttUnityClientNetwork.Instance.client.IsConnected
                || Runner == null)
            {
                return;
            }

            string activeSessionName = !string.IsNullOrEmpty(SessionName)
                ? SessionName
                : (Runner.SessionInfo != null && Runner.SessionInfo.IsValid ? Runner.SessionInfo.Name.ToLower() : string.Empty);
            if (string.IsNullOrEmpty(activeSessionName)) return;

            // Build ordered contestant roster including player_id = pRef.PlayerId and platform (never spectators)
            var activeRoster = new List<object>();
            var addedPlayers = new HashSet<PlayerRef>();

            for (int i = 0; i < _contestantQueue.Count; i++)
            {
                PlayerRef pRef = _contestantQueue[i];
                if (!addedPlayers.Add(pRef)) continue;

                byte[] tokenBytes = Runner.GetPlayerConnectionToken(pRef);
                string clientPlatform = _playerPlatformMap.TryGetValue(pRef, out string cachedPlatform)
                    ? cachedPlatform
                    : (tokenBytes != null ? Encoding.UTF8.GetString(tokenBytes).Trim() : "UNKNOWN");

                if (IsPureSpectatorToken(tokenBytes, clientPlatform)) continue;

                activeRoster.Add(new
                {
                    player_id = pRef.PlayerId,
                    platform = clientPlatform,
                    driver_id = $"Player_{pRef.PlayerId}_{clientPlatform}"
                });
            }

            // Include any non-spectator players in _playerMap for non-practice race modes
            if (!string.Equals(RaceType, "practice", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var kvp in _playerMap)
                {
                    PlayerRef pRef = kvp.Key;
                    if (!addedPlayers.Add(pRef)) continue;

                    byte[] tokenBytes = Runner.GetPlayerConnectionToken(pRef);
                    string clientPlatform = _playerPlatformMap.TryGetValue(pRef, out string cachedPlatform)
                        ? cachedPlatform
                        : (tokenBytes != null ? Encoding.UTF8.GetString(tokenBytes).Trim() : "UNKNOWN");

                    if (IsPureSpectatorToken(tokenBytes, clientPlatform)) continue;

                    activeRoster.Add(new
                    {
                        player_id = pRef.PlayerId,
                        platform = clientPlatform,
                        driver_id = $"Player_{pRef.PlayerId}_{clientPlatform}"
                    });
                }
            }

            string resolvedRaceId = ResolveRaceId();

            string rosterJson = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                race_id = !string.IsNullOrEmpty(resolvedRaceId) ? resolvedRaceId : activeSessionName,
                room_name = activeSessionName,
                contestants = activeRoster,
                timestamp = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });

            string topic = $"race/{activeSessionName}/roster";
            M2MqttUnityClientNetwork.Instance.client.Publish(topic, System.Text.Encoding.UTF8.GetBytes(rosterJson));
            Debug.Log($"[GameManager] Broadcasted updated roster to '{topic}': {activeRoster.Count} contestants | race_id={(string.IsNullOrEmpty(resolvedRaceId) ? "(pending)" : resolvedRaceId)}");
        }

        void INetworkRunnerCallbacks.OnPlayerLeft(NetworkRunner runner, PlayerRef player)
        {
            if (runner == null || !runner.IsServer) return;

            bool wasQueuedOrMapped = _contestantQueue.Remove(player);
            _playerPlatformMap.Remove(player);
            _pendingSimCarReleases.Enqueue(player);

            // If this leaving player currently holds InputAuthority on SimCar_0, revoke it cleanly
            NetworkObject primarySimCar = GetPrimarySimCar();
            if (primarySimCar != null && primarySimCar.InputAuthority == player)
            {
                primarySimCar.RemoveInputAuthority();
            }

            if (runner.TryGetPlayerObject(player, out NetworkObject character))
            {
                // Never Despawn a baked pooled vehicle Scene Object; only Despawn dynamically spawned avatars.
                if (character.GetComponent<CarState>() == null)
                {
                    runner.Despawn(character);
                }
                else
                {
                    runner.SetPlayerObject(player, null);
                }

                if (_playerMap.Remove(player))
                {
                    wasQueuedOrMapped = true;
                }
                Log.Info($"[GameManager] Cleaned up PlayerObject for Player: {player}");
            }
            else if (_playerMap.Remove(player))
            {
                wasQueuedOrMapped = true;
            }

            if (wasQueuedOrMapped)
            {
                BroadcastActiveRoster();
            }

            if (_playerMap.Count == 0)
            {
                Log.Info("[GameManager] Last player left, notifying Omnibus to shutdown room...");
            }
        }
        #endregion

        #region Helper & Spawning Methods
        private void ResolveBakedVehiclePool()
        {
            if (_trackPlatform == null)
            {
                _trackPlatform = FindInLoadedScenes("RaceTrackShell1");
            }

            if (_trackPlatform != null)
            {
                if (_trackDefinitionManager == null)
                {
                    _trackDefinitionManager = _trackPlatform.GetComponent<TrackDefinitionManager>();
                }

                Transform poolRoot = _trackPlatform.transform.Find("BakedVehiclePool");
                if (poolRoot != null)
                {
                    if (_bakedLiveCar == null)
                    {
                        Transform liveTf = poolRoot.Find("LiveCar_0");
                        if (liveTf != null) _bakedLiveCar = liveTf.GetComponent<NetworkObject>();
                    }

                    if (_bakedGhostCar == null)
                    {
                        Transform ghostTf = poolRoot.Find("GhostCar_0");
                        if (ghostTf != null) _bakedGhostCar = ghostTf.GetComponent<NetworkObject>();
                    }

                    if (_bakedSimCars == null)
                    {
                        _bakedSimCars = new List<NetworkObject>();
                    }

                    if (_bakedSimCars.Count == 0)
                    {
                        for (int i = 0; i < poolRoot.childCount; i++)
                        {
                            Transform child = poolRoot.GetChild(i);
                            if (child.name.StartsWith("SimCar_", StringComparison.OrdinalIgnoreCase))
                            {
                                var netObj = child.GetComponent<NetworkObject>();
                                if (netObj != null)
                                {
                                    _bakedSimCars.Add(netObj);
                                }
                            }
                        }
                    }
                }
                else
                {
                    Debug.LogWarning("[GameManager] RaceTrackShell1 found, but child 'BakedVehiclePool' is missing.");
                }
            }

            // Strictly scope MasterTelemetrySubscriber to this Runner / scene (never steal another race's subscriber)
            _masterTelemetrySubscriber = ResolveTelemetrySubscriber(_trackPlatform);
        }

        private MasterTelemetrySubscriber ResolveTelemetrySubscriber(GameObject contextObject = null)
        {
            if (_masterTelemetrySubscriber != null)
            {
                if (Runner == null || _masterTelemetrySubscriber.Runner == Runner || _masterTelemetrySubscriber.Runner == null)
                {
                    return _masterTelemetrySubscriber;
                }

                _masterTelemetrySubscriber = null;
            }

            var preferredScene = (contextObject != null && contextObject.scene.IsValid() && contextObject.scene.isLoaded)
                ? contextObject.scene
                : gameObject.scene;

            _masterTelemetrySubscriber = MasterTelemetrySubscriber.FindScoped(Runner, preferredScene);
            return _masterTelemetrySubscriber;
        }

        private GameObject FindInLoadedScenes(string objectName)
        {
            // 1. Prefer an exact NetworkRunner match in this runner's own scene first (critical for concurrent races / Multi-Peer)
            if (gameObject.scene.IsValid() && gameObject.scene.isLoaded)
            {
                GameObject inOwnScene = FindInScene(gameObject.scene, objectName, Runner);
                if (inOwnScene != null) return inOwnScene;
            }

            // 2. When Runner is known, search other loaded scenes ONLY for objects owned by the same Runner
            int sceneCount = UnityEngine.SceneManagement.SceneManager.sceneCount;
            if (Runner != null)
            {
                for (int s = 0; s < sceneCount; s++)
                {
                    var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                    if (!scene.isLoaded || scene == gameObject.scene) continue;

                    GameObject runnerMatch = FindInScene(scene, objectName, Runner, requireRunnerMatch: true);
                    if (runnerMatch != null) return runnerMatch;
                }
            }

            // 3. Final fallback within own scene even if NetworkObject has not spawned yet
            if (gameObject.scene.IsValid() && gameObject.scene.isLoaded)
            {
                return FindInScene(gameObject.scene, objectName, null);
            }

            return null;
        }

        private static GameObject FindInScene(
            UnityEngine.SceneManagement.Scene scene,
            string objectName,
            NetworkRunner targetRunner,
            bool requireRunnerMatch = false)
        {
            GameObject unownedFallback = null;
            foreach (var rootObj in scene.GetRootGameObjects())
            {
                Transform[] transforms = rootObj.GetComponentsInChildren<Transform>(true);
                foreach (Transform t in transforms)
                {
                    if (t.name != objectName) continue;

                    if (targetRunner == null)
                    {
                        return t.gameObject;
                    }

                    var netObj = t.GetComponent<NetworkObject>();
                    if (netObj != null && netObj.Runner == targetRunner)
                    {
                        return t.gameObject;
                    }

                    if (!requireRunnerMatch && (netObj == null || netObj.Runner == null) && unownedFallback == null)
                    {
                        unownedFallback = t.gameObject;
                    }
                }
            }
            return unownedFallback;
        }

        private TrackDefinitionManager GetTrackDefinitionManager(int level)
        {
            ResolveBakedVehiclePool();
            if (_trackDefinitionManager != null) return _trackDefinitionManager;

            var tpc = GameObject.Find("TrackPlatformContainer");
            if (tpc == null) return null;

            TrackDefinitionManager[] trackDefinitionManagers = tpc.GetComponentsInChildren<TrackDefinitionManager>();
            foreach (TrackDefinitionManager trackDefManager in trackDefinitionManagers)
            {
                if (trackDefManager.LevelId == level) return trackDefManager;
            }
            return null;
        }

        private NetworkObject grlAvatarSpawn(NetworkObject _objPrefab, PlayerRef player)
        {
            return Runner.Spawn(_objPrefab, GetRacePlatformLevelVector(4), Quaternion.identity, inputAuthority: player);
        }

        private NetworkObject grlGhostCarSpawn(NetworkObject _objPrefab)
        {
            ResolveBakedVehiclePool();
            if (_bakedGhostCar == null)
            {
                Debug.LogError("[GameManager] Baked GhostCar_0 not found under RaceTrackShell1/BakedVehiclePool.");
                return null;
            }

            string assignedVid = string.IsNullOrEmpty(Vid) ? "grlghostracer1" : Vid;
            // Ghost Car placement/staging is left completely untouched
            ActivatePooledCar(_bakedGhostCar, PlayerRef.None, assignedVid, isSimulated: false, applyStartLineRightStaging: false);
            return _bakedGhostCar;
        }

        private NetworkObject grlLiveCarSpawn(NetworkObject _objPrefab)
        {
            ResolveBakedVehiclePool();
            if (_bakedLiveCar == null)
            {
                Debug.LogError("[GameManager] Baked LiveCar_0 not found under RaceTrackShell1/BakedVehiclePool.");
                return null;
            }

            string assignedVid = string.IsNullOrEmpty(Vid) ? "grlracer1" : Vid;
            InitializeCarBeforeSpawn(_bakedLiveCar, assignedVid);
            return _bakedLiveCar;
        }

        private NetworkObject grlSimulatedCarSpawn(NetworkObject _objPrefab, PlayerRef player)
        {
            ResolveBakedVehiclePool();
            NetworkObject availableSimCar = GetFirstInactiveSimCar();
            if (availableSimCar == null)
            {
                Debug.LogError("[GameManager] No inactive baked SimCar available under RaceTrackShell1/BakedVehiclePool.");
                return null;
            }

            string assignedVid = (!string.IsNullOrEmpty(Vid) && !CarState.IsGhostVehicle(Vid, vehicleType: 1))
                ? Vid
                : (player != PlayerRef.None ? $"sim_player_{player.PlayerId}" : availableSimCar.name.ToLower());

            InitializeSimulatedCarBeforeSpawn(availableSimCar, player, assignedVid);

            if (player != PlayerRef.None)
            {
                _carMap[player] = availableSimCar;
                if (!_playerMap.ContainsKey(player))
                {
                    _playerMap[player] = availableSimCar;
                }

                if (Runner != null && !Runner.TryGetPlayerObject(player, out _))
                {
                    Runner.SetPlayerObject(player, availableSimCar);
                }
            }

            return availableSimCar;
        }

        /// <summary>
        /// Initializes and activates a Live Car staged 15 cm (+0.15 m) to the right of the start-line center.
        /// </summary>
        private void InitializeCarBeforeSpawn(NetworkObject liveCarObj, string vid)
        {
            ActivatePooledCar(liveCarObj, PlayerRef.None, vid, isSimulated: false, applyStartLineRightStaging: true);
        }

        /// <summary>
        /// Initializes and activates a SIM Car staged 15 cm (+0.15 m) to the right of the start-line center.
        /// </summary>
        private void InitializeSimulatedCarBeforeSpawn(NetworkObject simCarObj, PlayerRef inputAuthority, string vid)
        {
            ActivatePooledCar(simCarObj, inputAuthority, vid, isSimulated: true, applyStartLineRightStaging: true);
        }

        /// <summary>
        /// Computes the exact start-line grid pose in RaceTrackShell/BakedVehiclePool local space:
        ///   - Slot 0 (Ghost): 12 cm left of start-line midpoint, 0.35 m behind start line, facing track forward (+Z on ovalV2)
        ///   - Slot 1 (SimCar_0 / LiveCar): 12 cm right of start-line midpoint, 0.35 m behind start line, facing track forward (+Z on ovalV2)
        /// </summary>
        private bool TryComputeStartLineGridSlotPose(int slotIndex, out Vector3 stagedLocalPos, out Quaternion stagedLocalRot)
        {
            stagedLocalPos = Vector3.zero;
            stagedLocalRot = Quaternion.identity;

            ExtractTrackBoundaries(out _, out _, out Vector2[] startLine);
            if (startLine == null || startLine.Length < 2)
            {
                return false;
            }

            // 1. Midpoint of start-line segment (or XZ centroid if quad with >= 4 points)
            Vector3 startCenter;
            if (startLine.Length >= 4)
            {
                int count = startLine.Length;
                if ((startLine[count - 1] - startLine[0]).sqrMagnitude < 0.000001f)
                {
                    count--;
                }
                Vector2 sum = Vector2.zero;
                for (int i = 0; i < count; i++)
                {
                    sum += startLine[i];
                }
                Vector2 centroid = sum / Mathf.Max(1, count);
                startCenter = new Vector3(centroid.x, 0f, centroid.y);
            }
            else
            {
                Vector2 mid = (startLine[0] + startLine[1]) * 0.5f;
                startCenter = new Vector3(mid.x, 0f, mid.y);
            }

            // 2. Track forward direction perpendicular to start line (+Z on ovalV2)
            Vector2 p0 = startLine[0];
            Vector2 p1 = startLine[1];
            Vector3 lineDir = new Vector3(p1.x - p0.x, 0f, p1.y - p0.y);
            if (lineDir.sqrMagnitude < 0.000001f)
            {
                return false;
            }

            Vector3 forward = Vector3.Cross(Vector3.up, lineDir.normalized).normalized;
            if (forward.sqrMagnitude < 0.000001f)
            {
                forward = Vector3.forward;
            }

            // 3. Perpendicular right-hand unit vector in Unity's left-handed XZ plane (+X when forward is +Z)
            Vector3 right = Vector3.Cross(Vector3.up, forward).normalized;

            // 4. Slot 0 = -12 cm (left) for Ghost; Slot 1 = +12 cm (right) for SimCar_0; both 0.35 m behind start line
            float lateralSign = (slotIndex == 0) ? -1f : 1f;
            float lateralMeters = Mathf.Abs(startLineRightOffsetMeters) > 0.0001f ? Mathf.Abs(startLineRightOffsetMeters) : 0.12f;
            stagedLocalPos = startCenter + (right * (lateralSign * lateralMeters)) - (forward * startLineBehindOffsetMeters);
            stagedLocalRot = Quaternion.LookRotation(forward, Vector3.up);
            return true;
        }

        private bool TryComputeStartLineRightStagingPose(out Vector3 stagedLocalPos, out Quaternion stagedLocalRot)
        {
            return TryComputeStartLineGridSlotPose(1, out stagedLocalPos, out stagedLocalRot);
        }

        private NetworkObject GetFirstInactiveSimCar()
        {
            if (_bakedSimCars == null) return null;

            for (int i = 0; i < _bakedSimCars.Count; i++)
            {
                NetworkObject candidate = _bakedSimCars[i];
                if (candidate == null) continue;

                var state = candidate.GetComponent<CarState>();
                if (state == null || !state.IsActive)
                {
                    return candidate;
                }
            }

            return null;
        }

        private void ActivatePooledCar(
            NetworkObject carObj,
            PlayerRef inputAuthority,
            string vid,
            bool isSimulated,
            bool applyStartLineRightStaging = false)
        {
            if (carObj == null) return;

            Vector3? stagedLocalPos = null;
            Quaternion? stagedLocalRot = null;

            if (applyStartLineRightStaging)
            {
                if (TryComputeStartLineRightStagingPose(out Vector3 computedPos, out Quaternion computedRot))
                {
                    computedPos.y = carObj.transform.localPosition.y;
                    stagedLocalPos = computedPos;
                    stagedLocalRot = computedRot;
                    _pendingRightStagingCars.Remove(carObj);
                }
                else
                {
                    // TrackDefinitionManager may still be loading StartLine coordinates; queue re-staging once loaded
                    if (!_pendingRightStagingCars.Contains(carObj))
                    {
                        _pendingRightStagingCars.Add(carObj);
                    }
                    carObj.transform.localPosition = Vector3.zero;
                    carObj.transform.localRotation = Quaternion.identity;
                }
            }
            else
            {
                // Ghost Car (or non-staged car): keep existing reset behavior untouched
                carObj.transform.localPosition = Vector3.zero;
                carObj.transform.localRotation = Quaternion.identity;
            }

            if (inputAuthority != PlayerRef.None)
            {
                carObj.AssignInputAuthority(inputAuthority);
            }
            else if (carObj.InputAuthority != PlayerRef.None)
            {
                carObj.RemoveInputAuthority();
            }

            var objCarDataNetwork = carObj.GetComponent<CarDataNetwork>();
            if (objCarDataNetwork != null)
            {
                objCarDataNetwork.ColorId = 1;
            }

            Vector2[] outerBoundary = null;
            Vector2[] innerBoundary = null;
            Vector2[] startLine = null;
            if (isSimulated)
            {
                ExtractTrackBoundaries(out outerBoundary, out innerBoundary, out startLine);
            }

            var carState = carObj.GetComponent<CarState>();
            if (carState != null)
            {
                carState.ConfigureAndActivate(
                    trackLevelId: TrackLevelId,
                    vid: vid,
                    isSimulated: isSimulated,
                    outerBoundary: outerBoundary,
                    innerBoundary: innerBoundary,
                    startLine: startLine,
                    stagedLocalPosition: stagedLocalPos,
                    stagedLocalRotation: stagedLocalRot,
                    holdAtStagingUntilInProgress: applyStartLineRightStaging
                );
            }
            else
            {
                Debug.LogWarning($"[GameManager] CarState component missing on '{carObj.name}'; falling back to direct setup.");
                if (stagedLocalPos.HasValue && stagedLocalRot.HasValue)
                {
                    carObj.transform.localPosition = stagedLocalPos.Value;
                    carObj.transform.localRotation = stagedLocalRot.Value;
                    var nt = carObj.GetComponent<NetworkTransform>();
                    if (nt != null && carObj.IsValid)
                    {
                        Vector3 worldPos = carObj.transform.parent != null
                            ? carObj.transform.parent.TransformPoint(stagedLocalPos.Value)
                            : stagedLocalPos.Value;
                        Quaternion worldRot = carObj.transform.parent != null
                            ? carObj.transform.parent.rotation * stagedLocalRot.Value
                            : stagedLocalRot.Value;
                        nt.Teleport(worldPos, worldRot);
                    }
                }

                if (objCarDataNetwork != null)
                {
                    objCarDataNetwork.LevelId = TrackLevelId;
                    objCarDataNetwork.Vid = vid;
                }

                var inputManager = carObj.GetComponent<CarInputManagerLive>();
                if (inputManager != null) inputManager.IsSimulated = isSimulated;
            }

            // Guarantee telemetry registration with this runner/scene's MasterTelemetrySubscriber (idempotent)
            if (!string.IsNullOrEmpty(vid))
            {
                var subscriber = ResolveTelemetrySubscriber(carObj.gameObject);
                if (subscriber != null)
                {
                    subscriber.AddCar(vid, carObj.gameObject);
                }
                else
                {
                    string sessionName = (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid)
                        ? Runner.SessionInfo.Name
                        : (!string.IsNullOrEmpty(SessionName) ? SessionName : "(unknown)");
                    Debug.LogError($"[GameManager] No matching MasterTelemetrySubscriber found for car '{carObj.name}' (vid='{vid}', session='{sessionName}', scene='{carObj.gameObject.scene.name}'). Telemetry registration skipped.");
                }
            }

            string stageInfo = stagedLocalPos.HasValue
                ? $"stagedLocalPos={stagedLocalPos.Value:F3} (+{startLineRightOffsetMeters:F2}m right, -{startLineBehindOffsetMeters:F2}m behind)"
                : (applyStartLineRightStaging ? "stagingPendingTrackLoad" : "ghostUntouched");
            Debug.Log($"[GameManager] Activated pooled vehicle '{carObj.name}' (vid={vid}, sim={isSimulated}, inputAuth={inputAuthority}, {stageInfo}).");
        }

        public void DeactivatePooledCar(NetworkObject carObj)
        {
            if (carObj == null) return;
            _pendingRightStagingCars.Remove(carObj);
            _pendingGridStagingSlots.Remove(carObj);

            if (carObj.InputAuthority != PlayerRef.None)
            {
                carObj.RemoveInputAuthority();
            }

            var carState = carObj.GetComponent<CarState>();
            if (carState != null)
            {
                carState.DeactivateCar();
            }
            else
            {
                var carData = carObj.GetComponent<CarDataNetwork>();
                var subscriber = ResolveTelemetrySubscriber(carObj.gameObject);
                if (carData != null && subscriber != null)
                {
                    subscriber.RemoveCar(carData.Vid);
                }

                carObj.transform.localPosition = Vector3.zero;
                carObj.transform.localRotation = Quaternion.identity;
            }

            Debug.Log($"[GameManager] Deactivated pooled vehicle '{carObj.name}' and returned it to BakedVehiclePool.");
        }

        private void ExtractTrackBoundaries(out Vector2[] outerBoundary, out Vector2[] innerBoundary, out Vector2[] startLine)
        {
            outerBoundary = null;
            innerBoundary = null;
            startLine = null;

            TrackDefinitionManager trackDefManager = _trackDefinitionManager ?? GetTrackDefinitionManager(TrackLevelId);
            if (trackDefManager == null) return;

            int extCount = Mathf.Min(trackDefManager.ExteriorCoordinatesLength, trackDefManager.ExteriorCoordinates.Length);
            if (extCount > 0)
            {
                outerBoundary = new Vector2[extCount];
                for (int i = 0; i < extCount; i++)
                {
                    outerBoundary[i] = trackDefManager.ExteriorCoordinates[i];
                }
            }

            int intCount = Mathf.Min(trackDefManager.InteriorCoordinatesLength, trackDefManager.InteriorCoordinates.Length);
            if (intCount > 0)
            {
                innerBoundary = new Vector2[intCount];
                for (int i = 0; i < intCount; i++)
                {
                    innerBoundary[i] = trackDefManager.InteriorCoordinates[i];
                }
            }

            int startCount = Mathf.Min(trackDefManager.StartlineCoordinatesLength, trackDefManager.StartlineCoordinates.Length);
            if (startCount > 0)
            {
                startLine = new Vector2[startCount];
                for (int i = 0; i < startCount; i++)
                {
                    startLine[i] = trackDefManager.StartlineCoordinates[i];
                }
            }
        }

        private Vector3 GetRacePlatformLevelVector(int level)
        {
            switch (level)
            {
                case 1: return new Vector3(0, 0.016f, 0);
                case 2: return new Vector3(0, 0.366f, 0);
                case 3: return new Vector3(0, 0.716f, 0);
                case 4:
                default: return new Vector3(0, 1.07f, 0);
            }
        }

        #endregion

        #region Unused Callbacks
        // (Keep the rest of your unused INetworkRunnerCallbacks here as they were before)
        public void OnObjectExitAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
        public void OnObjectEnterAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
        public void OnInput(NetworkRunner runner, NetworkInput input) { }
        public void OnInputMissing(NetworkRunner runner, PlayerRef player, NetworkInput input) { }
        public void OnShutdown(NetworkRunner runner, ShutdownReason shutdownReason) { }
        public void OnConnectedToServer(NetworkRunner runner) { }
        public void OnDisconnectedFromServer(NetworkRunner runner, NetDisconnectReason reason) { }
        public void OnConnectRequest(NetworkRunner runner, NetworkRunnerCallbackArgs.ConnectRequest request, byte[] token) { }
        public void OnConnectFailed(NetworkRunner runner, NetAddress remoteAddress, NetConnectFailedReason reason) { }
        public void OnUserSimulationMessage(NetworkRunner runner, SimulationMessagePtr message) { }
        public void OnCustomAuthenticationResponse(NetworkRunner runner, Dictionary<string, object> data) { }
        public void OnHostMigration(NetworkRunner runner, HostMigrationToken hostMigrationToken) { }
        public void OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, ArraySegment<byte> data) { }
        public void OnReliableDataProgress(NetworkRunner runner, PlayerRef player, ReliableKey key, float progress) { }
        public void OnSceneLoadDone(NetworkRunner runner) { }
        public void OnSceneLoadStart(NetworkRunner runner) { }

        void INetworkRunnerCallbacks.OnObjectExitAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player)
        {

        }

        void INetworkRunnerCallbacks.OnObjectEnterAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player)
        {

        }

        void INetworkRunnerCallbacks.OnShutdown(NetworkRunner runner, ShutdownReason shutdownReason)
        {

        }

        void INetworkRunnerCallbacks.OnDisconnectedFromServer(NetworkRunner runner, NetDisconnectReason reason)
        {

        }

        void INetworkRunnerCallbacks.OnConnectRequest(NetworkRunner runner, NetworkRunnerCallbackArgs.ConnectRequest request, byte[] token)
        {

        }

        void INetworkRunnerCallbacks.OnConnectFailed(NetworkRunner runner, NetAddress remoteAddress, NetConnectFailedReason reason)
        {

        }

        void INetworkRunnerCallbacks.OnUserSimulationMessage(NetworkRunner runner, SimulationMessagePtr message)
        {

        }

        void INetworkRunnerCallbacks.OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, ReadOnlySpan<byte> data)
        {

        }

        void INetworkRunnerCallbacks.OnReliableDataProgress(NetworkRunner runner, PlayerRef player, ReliableKey key, float progress)
        {

        }

        void INetworkRunnerCallbacks.OnInput(NetworkRunner runner, NetworkInput input)
        {

        }

        void INetworkRunnerCallbacks.OnInputMissing(NetworkRunner runner, PlayerRef player, NetworkInput input)
        {

        }

        void INetworkRunnerCallbacks.OnConnectedToServer(NetworkRunner runner)
        {

        }

        void INetworkRunnerCallbacks.OnCustomAuthenticationResponse(NetworkRunner runner, Dictionary<string, object> data)
        {

        }

        void INetworkRunnerCallbacks.OnHostMigration(NetworkRunner runner, HostMigrationToken hostMigrationToken)
        {

        }

        void INetworkRunnerCallbacks.OnSceneLoadDone(NetworkRunner runner)
        {
            if (runner != null && runner.IsServer)
            {
                ResolveBakedVehiclePool();
                TryStageDefaultTurn0Fallback();
                TryPublishServerReady();
            }
        }

        void INetworkRunnerCallbacks.OnSceneLoadStart(NetworkRunner runner)
        {

        }

        void INetworkRunnerCallbacks.OnSessionListUpdated(NetworkRunner runner, List<SessionInfo> sessionList)
        {
        }
        #endregion
    }
}