using Assets.GRL.Scripts.Managers;
using Assets.Scripts.Cars;
using Assets.Scripts.Config;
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

        private GameObject _trackPlatform;
        private TrackDefinitionManager _trackDefinitionManager;
        private MasterTelemetrySubscriber _masterTelemetrySubscriber;
        RaceAnimationController raceAnimationController;

        private readonly Dictionary<PlayerRef, NetworkObject> _playerMap = new Dictionary<PlayerRef, NetworkObject>();
        private readonly Dictionary<PlayerRef, NetworkObject> _carMap = new Dictionary<PlayerRef, NetworkObject>();
        private struct QueuedMessage
        {
            public string Topic;
            public string Payload;
        }
        private readonly ConcurrentQueue<QueuedMessage> _eventMessages = new ConcurrentQueue<QueuedMessage>();
        private readonly ConcurrentQueue<PlayerRef> _pendingSimCarAssignments = new ConcurrentQueue<PlayerRef>();
        private readonly ConcurrentQueue<PlayerRef> _pendingSimCarReleases = new ConcurrentQueue<PlayerRef>();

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

                if (M2MqttUnityClientNetwork.Instance != null && Runner != null)
                {
                    // Subscribe to the global event
                    M2MqttUnityClientNetwork.Instance.OnMessageReceived += DecodeMessage;

                    string commandTopic = $"game/manager/{SessionName}/#";
                    M2MqttUnityClientNetwork.Instance.SubscribeToTopic(commandTopic);
                    Debug.Log($"[GameManager] Hooked into Singleton and subscribed to {commandTopic}");

                }

            }
            else
            {
                Debug.Log($"[GameManager] Spawned as Client in room: {Runner.SessionInfo.Name}");

            }
        }

        public void Despawned(NetworkRunner runner, bool hasState)
        {
            if (Runner.IsServer && M2MqttUnityClientNetwork.Instance != null)
            {
                string scopedTopic = $"game/manager/{SessionName}/#";
                M2MqttUnityClientNetwork.Instance.OnMessageReceived -= DecodeMessage;
                M2MqttUnityClientNetwork.Instance.UnsubscribeFromTopic(scopedTopic);
            }
        }

        #region Message Decoding

        protected void DecodeMessage(string topic, byte[] message)
        {
            if (topic.Contains($"telemetry")) return;

            Debug.Log($"[GameManager] Topic: {topic}");


            try
            {
                string msg = System.Text.Encoding.UTF8.GetString(message);
                string myRoomName = Runner.SessionInfo.Name.ToLower();

                Debug.Log($"[GameManager] Topic | Message: {topic} | {msg}");


                if (topic.StartsWith($"game/manager/{myRoomName}"))
                {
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

            while (_eventMessages.TryDequeue(out QueuedMessage msg))
            {
                ProcessMessage(msg.Topic, msg.Payload);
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
        }

        private void ProcessMessage(string topic, string msg)
        {
            try
            {
                string myRoomName = Runner.SessionInfo.Name.ToLower();

                if (topic.Contains("livecar") || topic.Contains("ghostcar") || topic.Contains("simcar"))
                {
                    // FIX 2: Safely parse the JSON using Newtonsoft (JObject) 
                    // to completely ignore case-sensitivity mismatches in the Python payloads
                    var jsonData = Newtonsoft.Json.Linq.JObject.Parse(msg);

                    string rawLevel = (string)jsonData.GetValue("raceplatformlevel", StringComparison.OrdinalIgnoreCase)
                                   ?? (string)jsonData.GetValue("RacePlatformLevel", StringComparison.OrdinalIgnoreCase)
                                   ?? "4";

                    TrackLevelId = int.Parse(rawLevel);
                    Vid = (string)jsonData.GetValue("vid", StringComparison.OrdinalIgnoreCase);

                    if (topic.Contains("livecar"))
                    {
                        NetworkObject car = grlLiveCarSpawn(_liveCarPrefab);
                    }
                    else if (topic.Contains("ghostcar"))
                    {
                        NetworkObject car = grlGhostCarSpawn(_ghostCarPrefab);
                    }
                    else if (topic.Contains("simcar"))
                    {
                        NetworkObject car = grlSimulatedCarSpawn(_simCarPrefab, PlayerRef.None);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[GameManager] ProcessMessage EXCEPTION: {e.Message}");
                Debug.LogError($"[GameManager] ProcessMessage StackTrace: {e.StackTrace}");
            }
        }

        #endregion

        #region Player & Database Logic
        void INetworkRunnerCallbacks.OnPlayerJoined(NetworkRunner runner, PlayerRef player)
        {
            if (!runner.IsServer) return;

            // 1. Unpack the Connection Token to identify the client platform
            byte[] tokenBytes = runner.GetPlayerConnectionToken(player);
            string clientPlatform = tokenBytes != null ? System.Text.Encoding.UTF8.GetString(tokenBytes) : "UNKNOWN";

            Debug.Log($"[GameManager] PlayerRef {player.PlayerId} joined as {clientPlatform}. Race Type is {RaceType}");

            // PHYSICAL COMPETITOR: Spawn the floating VR Avatar 
            NetworkObject character = grlAvatarSpawn(_playerPrefab, player);
            _playerMap[player] = character;
            runner.SetPlayerObject(player, character);
            Debug.Log("[GameManager] User connected. Avatar spawned.");

            // 2. The Gatekeeper Logic
            if (RaceType == "practice" && (clientPlatform == "WEBXR" || clientPlatform == "QUEST"))
            {
                // PURE SIMULATION: Queue pooled simulated car activation for FixedUpdateNetwork()
                _pendingSimCarAssignments.Enqueue(player);
                Debug.Log($"[GameManager] Queued pooled simulated car assignment for {clientPlatform} player {player.PlayerId}.");
            }
            else if (RaceType == "live" && clientPlatform == "WEBXR")
            {
                // REAL RACE SPECTATOR: Do NOT spawn a car. Do NOT grant input authority.
                // They exist in the room purely to receive the network transforms and watch.
                Debug.Log("[GameManager] WebXR Spectator connected to Live race. No vehicle spawned.");
            }
            else if (RaceType == "live" && clientPlatform == "QUEST")
            {
                // PHYSICAL COMPETITOR: Spawn the floating VR Avatar 
                //NetworkObject character = grlAvatarSpawn(_playerPrefab, player);
                //_playerMap[player] = character;
                //runner.SetPlayerObject(player, character);
                //Debug.Log("[GameManager] Quest user connected. Avatar spawned.");
            }

            // 3. Database Registration (Run for everyone who connects)

            string raceId = ResolveRaceId();
            if (string.IsNullOrEmpty(raceId))
            {
                raceId = "unknown";
            }

            string mockUserId = System.Guid.NewGuid().ToString();
            string mockWallet = "0xMockWalletAddress123456789";
            BroadcastActiveRoster();
        }

        private void BroadcastActiveRoster()
        {
            if (M2MqttUnityClientNetwork.Instance == null || Runner == null) return;

            // Create a simple list of active contestant identifiers
            List<string> activeRoster = new List<string>();

            foreach (var kvp in _playerMap)
            {
                PlayerRef pRef = kvp.Key;
                NetworkObject netObj = kvp.Value;

                // Extract their persistent ID (e.g., from the ConnectionToken or a Networked variable on their avatar)
                byte[] tokenBytes = Runner.GetPlayerConnectionToken(pRef);
                string clientPlatform = tokenBytes != null ? System.Text.Encoding.UTF8.GetString(tokenBytes) : "UNKNOWN";

                // For this example, we just use their PlayerId and Platform, but you can include their username or VID
                activeRoster.Add($"Player_{pRef.PlayerId}_{clientPlatform}");
            }

            string resolvedRaceId = ResolveRaceId();

            // Serialize and Publish
            string rosterJson = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                race_id = !string.IsNullOrEmpty(resolvedRaceId) ? resolvedRaceId : Runner.SessionInfo.Name,
                room_name = Runner.SessionInfo.Name,
                contestants = activeRoster,
                timestamp = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });

            string topic = $"race/{Runner.SessionInfo.Name}/roster";
            M2MqttUnityClientNetwork.Instance.client.Publish(topic, System.Text.Encoding.UTF8.GetBytes(rosterJson));
            Debug.Log($"[GameManager] Broadcasted updated roster: {activeRoster.Count} contestants | room_name={Runner.SessionInfo.Name} | race_id={(string.IsNullOrEmpty(resolvedRaceId) ? "(pending)" : resolvedRaceId)}");
        }

        void INetworkRunnerCallbacks.OnPlayerLeft(NetworkRunner runner, PlayerRef player)
        {
            _pendingSimCarReleases.Enqueue(player);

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

                _playerMap.Remove(player);
                Log.Info($"[GameManager] Cleaned up PlayerObject for Player: {player}");

                // TODO: Optionally trigger an API call here to update contestant status to 'DNF' or 'LEFT'
            }

            if (_playerMap.Count == 0)
            {
                Log.Info("[GameManager] Last player left, notifying Omnibus to shutdown room...");
                // Note: The actual shutdown should likely be coordinated by the Master Agent via MQTT, 
                // but you can call runner.Shutdown() here if you want it to auto-close.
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

            if (_masterTelemetrySubscriber == null)
            {
                GameObject telemetryGo = FindInLoadedScenes("MasterTelemetryProvider");
                if (telemetryGo != null)
                {
                    _masterTelemetrySubscriber = telemetryGo.GetComponent<MasterTelemetrySubscriber>();
                }
            }
        }

        private GameObject FindInLoadedScenes(string objectName)
        {
            // 1. Prefer the runner/GameManager's own Unity scene first (important for Multi-Peer)
            if (gameObject.scene.IsValid() && gameObject.scene.isLoaded)
            {
                GameObject inOwnScene = FindInScene(gameObject.scene, objectName);
                if (inOwnScene != null) return inOwnScene;
            }

            // 2. Fallback across all loaded scenes (e.g. Server_Runner in DontDestroyOnLoad + additive GRLGame)
            int sceneCount = UnityEngine.SceneManagement.SceneManager.sceneCount;
            for (int s = 0; s < sceneCount; s++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                if (!scene.isLoaded || scene == gameObject.scene) continue;

                GameObject found = FindInScene(scene, objectName);
                if (found != null) return found;
            }
            return null;
        }

        private static GameObject FindInScene(UnityEngine.SceneManagement.Scene scene, string objectName)
        {
            foreach (var rootObj in scene.GetRootGameObjects())
            {
                if (rootObj.name == objectName) return rootObj;

                Transform[] transforms = rootObj.GetComponentsInChildren<Transform>(true);
                foreach (Transform t in transforms)
                {
                    if (t.name == objectName) return t.gameObject;
                }
            }
            return null;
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
            ActivatePooledCar(_bakedGhostCar, PlayerRef.None, assignedVid, isSimulated: false);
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
            ActivatePooledCar(_bakedLiveCar, PlayerRef.None, assignedVid, isSimulated: false);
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

            string assignedVid = !string.IsNullOrEmpty(Vid)
                ? Vid
                : (player != PlayerRef.None ? $"sim_player_{player.PlayerId}" : availableSimCar.name.ToLower());

            ActivatePooledCar(availableSimCar, player, assignedVid, isSimulated: true);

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

        private void ActivatePooledCar(NetworkObject carObj, PlayerRef inputAuthority, string vid, bool isSimulated)
        {
            if (carObj == null) return;

            // Reset local transform inside BakedVehiclePool without reparenting or destroying
            carObj.transform.localPosition = Vector3.zero;
            carObj.transform.localRotation = Quaternion.identity;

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
                    startLine: startLine
                );
            }
            else
            {
                Debug.LogWarning($"[GameManager] CarState component missing on '{carObj.name}'; falling back to direct setup.");
                if (objCarDataNetwork != null)
                {
                    objCarDataNetwork.LevelId = TrackLevelId;
                    objCarDataNetwork.Vid = vid;
                }

                var inputManager = carObj.GetComponent<CarInputManagerLive>();
                if (inputManager != null) inputManager.IsSimulated = isSimulated;
            }

            // Guarantee telemetry registration with the scene's MasterTelemetrySubscriber (idempotent)
            if (_masterTelemetrySubscriber != null && !string.IsNullOrEmpty(vid))
            {
                _masterTelemetrySubscriber.AddCar(vid, carObj.gameObject);
            }

            Debug.Log($"[GameManager] Activated pooled vehicle '{carObj.name}' (vid={vid}, sim={isSimulated}, inputAuth={inputAuthority}).");
        }

        public void DeactivatePooledCar(NetworkObject carObj)
        {
            if (carObj == null) return;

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
                if (carData != null && _masterTelemetrySubscriber != null)
                {
                    _masterTelemetrySubscriber.RemoveCar(carData.Vid);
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