using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Assets.Scripts.Cars;
using Fusion;
using GRL.Diagnostics;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
#if !UNITY_WEBGL || UNITY_EDITOR
using M2MqttUnity;
#endif

namespace Assets.Scripts.Diagnostics
{
    /// <summary>
    /// Server-only (Runner.IsServer) MQTT subscriber for Hub Node DSI evaluations and "How I Get Better"
    /// post-run transitions for active Simulation Cars (SimCar, type = 1, non-ghost VID).
    ///
    /// Subscribed topics (exact-case and .ToLowerInvariant() matching Runner.SessionInfo.Name):
    ///   - car/dsi_eval/{sessionName}/#
    ///   - race/{sessionName}/how_i_get_better/#
    ///   - race/{sessionName}/# (strictly filtered to DSI / eval / how_i_get_better payloads)
    ///
    /// Architectural guardrails:
    ///   - Clients (!Runner.IsServer) NEVER subscribe to or reference MQTT.
    ///   - Ghost Cars (type == 2, or vid starting with "ghost" / containing "echoghost" case-insensitively)
    ///     are strictly ignored.
    ///   - If no active non-ghost SimCar is present in this room, no contestant DSI update or post-run
    ///     transition is dispatched.
    ///   - When the final lap completes for the active SimCar, active driving input on that SimCar is
    ///     immediately locked/released on the server and RPC_TriggerHowIGetBetter is dispatched via
    ///     NetworkHowIGetBetterRelay.
    /// </summary>
    [SimulationBehaviour(Modes = SimulationModes.Server)]
    public class ServerHowIGetBetterSubscriber : SimulationBehaviour, ISpawned, IDespawned
    {
        private struct ParsedHubMessage
        {
            public string Topic;
            public HowIGetBetterPayload Payload;
            public bool IsFinalTrigger;
        }

        private readonly List<string> _subscribedTopics = new List<string>(6);
        private readonly ConcurrentQueue<ParsedHubMessage> _pendingDispatchQueue = new ConcurrentQueue<ParsedHubMessage>();
        private readonly Dictionary<string, List<float>> _perLapHistoryByVid = new Dictionary<string, List<float>>(StringComparer.OrdinalIgnoreCase);

        private NetworkRunner _boundRunner;
        private NetworkHowIGetBetterRelay _cachedRelay;
        private string _sessionNameRaw = string.Empty;
        private string _sessionNameNormalized = string.Empty;
        private bool _isSubscribed;

        public IReadOnlyList<string> SubscribedTopics => _subscribedTopics;

        public void Spawned()
        {
            if (Runner != null && Runner.IsServer)
            {
                InitializeForServerRunner(Runner);
            }
        }

        public void Despawned(NetworkRunner runner, bool hasState)
        {
            ShutdownSubscription();
        }

        private void OnDestroy()
        {
            ShutdownSubscription();
        }

        /// <summary>
        /// Explicit server initialization hook called from Spawned() or GameManager.Spawned() on Runner.IsServer.
        /// </summary>
        public void InitializeForServerRunner(NetworkRunner serverRunner)
        {
            if (serverRunner == null || !serverRunner.IsServer) return;

            _boundRunner = serverRunner;
            string rawName = (serverRunner.SessionInfo != null
                && serverRunner.SessionInfo.IsValid
                && !string.IsNullOrWhiteSpace(serverRunner.SessionInfo.Name))
                ? serverRunner.SessionInfo.Name.Trim()
                : string.Empty;

            if (string.IsNullOrEmpty(rawName))
            {
                Debug.LogWarning("[HowIGetBetter-Server] Server SessionInfo.Name is empty; skipping MQTT DSI/HowIGetBetter subscription.");
                return;
            }

            if (_isSubscribed && string.Equals(_sessionNameRaw, rawName, StringComparison.Ordinal))
            {
                return;
            }

            ShutdownSubscription();

            _boundRunner = serverRunner;
            _sessionNameRaw = rawName;
            _sessionNameNormalized = rawName.ToLowerInvariant();

#if !UNITY_WEBGL || UNITY_EDITOR
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null)
            {
                Debug.LogWarning($"[HowIGetBetter-Server] M2MqttUnityClientNetwork.Instance is null (session='{_sessionNameRaw}').");
                return;
            }

            mqtt.OnMessageReceived -= HandleMqttMessage;
            mqtt.OnMessageReceived += HandleMqttMessage;
            mqtt.ConnectionSucceeded -= HandleMqttReconnected;
            mqtt.ConnectionSucceeded += HandleMqttReconnected;

            _subscribedTopics.Clear();
            SubscribeUniqueTopic(mqtt, $"car/dsi_eval/{_sessionNameRaw}/#");
            SubscribeUniqueTopic(mqtt, $"car/dsi_eval/{_sessionNameNormalized}/#");
            SubscribeUniqueTopic(mqtt, $"race/{_sessionNameRaw}/how_i_get_better/#");
            SubscribeUniqueTopic(mqtt, $"race/{_sessionNameNormalized}/how_i_get_better/#");
            SubscribeUniqueTopic(mqtt, $"race/{_sessionNameRaw}/#");
            SubscribeUniqueTopic(mqtt, $"race/{_sessionNameNormalized}/#");

            _isSubscribed = true;
            Debug.Log($"[HowIGetBetter-Server] Subscribed on server for session '{_sessionNameRaw}' to topics: {string.Join(", ", _subscribedTopics)}");
#endif
        }

        public void ShutdownSubscription()
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt != null)
            {
                mqtt.OnMessageReceived -= HandleMqttMessage;
                mqtt.ConnectionSucceeded -= HandleMqttReconnected;

                for (int i = 0; i < _subscribedTopics.Count; i++)
                {
                    mqtt.UnsubscribeFromTopic(_subscribedTopics[i]);
                }
            }
#endif
            _subscribedTopics.Clear();
            while (_pendingDispatchQueue.TryDequeue(out _)) { }
            _perLapHistoryByVid.Clear();
            _isSubscribed = false;
            _cachedRelay = null;
        }

        public override void FixedUpdateNetwork()
        {
            if (_boundRunner == null) _boundRunner = Runner;
            if (_boundRunner == null || !_boundRunner.IsServer) return;

            while (_pendingDispatchQueue.TryDequeue(out ParsedHubMessage msg))
            {
                DispatchOnServerMainThread(msg);
            }
        }

        private void DispatchOnServerMainThread(ParsedHubMessage msg)
        {
            HowIGetBetterPayload payload = msg.Payload;
            if (payload == null) return;

            // Final belt-and-suspenders ghost filter
            if (CarState.IsGhostVehicle(payload.vid, vehicleType: 1))
            {
                return;
            }

            // Enforce Hub rule: if no active contestant SimCar is present in this room, NEVER fire DSI or post-run transition
            if (!TryResolveActiveSimCarForRoom(payload.vid, out CarState activeSimCar, out string resolvedSimVid))
            {
                Debug.Log(
                    $"[HowIGetBetter-Server] Ignored Hub message on '{msg.Topic}' (vid='{payload.vid}'): no active contestant SimCar in session '{_sessionNameRaw}'.");
                return;
            }

            if (string.IsNullOrWhiteSpace(payload.vid))
            {
                payload.vid = resolvedSimVid;
            }
            if (string.IsNullOrWhiteSpace(payload.displayName))
            {
                payload.displayName = payload.vid;
            }

            // Maintain server-side per-lap DSI history if Hub sends single-lap snapshots without full array
            payload.perLapDsi = MergePerLapHistory(payload.vid, payload.lapNumber, payload.dsi, payload.perLapDsi);

            NetworkHowIGetBetterRelay relay = ResolveScopedRelay();
            if (relay == null)
            {
                Debug.LogWarning(
                    $"[HowIGetBetter-Server] No NetworkHowIGetBetterRelay found for session '{_sessionNameRaw}'; dropping payload for SimCar vid='{payload.vid}'.");
                return;
            }

            string phaseTag = msg.IsFinalTrigger ? "FINAL_HOW_I_GET_BETTER" : "LAP_DSI_UPDATE";
            Debug.Log(
                $"[HowIGetBetter-Server] {phaseTag} | session={_sessionNameRaw} | vid={payload.vid} | lap={payload.lapNumber}/{payload.targetLaps} | " +
                $"dsi={payload.dsi:F1} | errCm={payload.spatialErrorCm:F1} | jerk={payload.meanJerk:F2} | lagMs={payload.reactionLagMs:F0} | " +
                $"apexDv={payload.apexDeltaMps:F2} | worstIdx={payload.worstFrameIdx} | worstPos=({payload.worstTrackPos.x:F2},{payload.worstTrackPos.y:F2}) | " +
                $"topFactor={payload.topFactor} | title=\"{payload.calloutTitle}\" | topic={msg.Topic}");

            if (msg.IsFinalTrigger)
            {
                // Immediately lock/release active driving input on the SimCar so it stops racing
                // while clients transition cleanly into the "How I Get Better" replay before teardown.
                if (activeSimCar != null)
                {
                    activeSimCar.LockForPostRun();
                    Debug.Log($"[HowIGetBetter-Server] Locked active SimCar '{activeSimCar.name}' (vid='{payload.vid}') for post-run How I Get Better replay.");
                }

                relay.TriggerHowIGetBetter(payload);
            }
            else
            {
                relay.BroadcastLapDsiUpdate(payload);
            }
        }

#if !UNITY_WEBGL || UNITY_EDITOR
        private void SubscribeUniqueTopic(M2MqttUnityClientNetwork mqtt, string topic)
        {
            if (string.IsNullOrEmpty(topic)) return;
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
            if (_boundRunner == null || !_boundRunner.IsServer) return;
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null) return;

            for (int i = 0; i < _subscribedTopics.Count; i++)
            {
                mqtt.SubscribeToTopic(_subscribedTopics[i]);
            }
            Debug.Log($"[HowIGetBetter-Server] Re-subscribed after MQTT reconnect: {string.Join(", ", _subscribedTopics)}");
        }
#endif

        private void HandleMqttMessage(string topic, byte[] message)
        {
            if (_boundRunner == null || !_boundRunner.IsServer) return;
            if (string.IsNullOrEmpty(topic) || message == null || message.Length == 0) return;
            if (string.IsNullOrEmpty(_sessionNameNormalized)) return;

            if (!IsMatchingTopicForSession(topic, out bool isDirectHowIGetBetterTopic, out bool isDirectDsiEvalTopic, out string topicVid))
            {
                return;
            }

            // Early reject ghost VIDs directly from topic segment
            if (!string.IsNullOrEmpty(topicVid) && CarState.IsGhostVehicle(topicVid, vehicleType: 1))
            {
                return;
            }

            try
            {
                string rawJson = Encoding.UTF8.GetString(message);
                if (string.IsNullOrWhiteSpace(rawJson)) return;

                JObject root = JObject.Parse(rawJson);
                JObject dataObj = (root["data"] as JObject)
                    ?? (root["payload"] as JObject)
                    ?? (root["diagnostic"] as JObject)
                    ?? (root["evaluation"] as JObject)
                    ?? root;

                // Verify optional payload room_name / session_name matches this runner's room
                string payloadRoom = GetString(root, dataObj, "room_name", "roomName", "session_name", "sessionName");
                if (!string.IsNullOrEmpty(payloadRoom)
                    && !string.Equals(payloadRoom.Trim(), _sessionNameNormalized, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // For fallback race/{sessionName}/# topics, ignore non-DSI/non-HowIGetBetter payloads (e.g. audio, roster, state)
                bool hasDsiSignal = isDirectHowIGetBetterTopic
                    || isDirectDsiEvalTopic
                    || HasAnyKey(root, dataObj,
                        "dsi", "dsi_score", "dsiScore",
                        "per_lap_dsi", "perLapDsi",
                        "trigger_how_i_get_better", "triggerHowIGetBetter",
                        "how_i_get_better", "howIGetBetter",
                        "callout_title", "calloutTitle",
                        "worst_frame_idx", "worstFrameIdx");

                if (!hasDsiSignal)
                {
                    return;
                }

                // Strictly reject Ghost Cars (type == 2 or "ghost", or vid starting with "ghost" / containing "echoghost")
                int vehicleType = ParseVehicleType(root, dataObj);
                string vid = GetString(root, dataObj, "vid", "vehicle_id", "vehicleId", "racer_id", "racerId");
                if (string.IsNullOrWhiteSpace(vid))
                {
                    vid = topicVid;
                }

                if (CarState.IsGhostVehicle(vid, vehicleType))
                {
                    return;
                }

                string displayName = GetString(root, dataObj, "display_name", "displayName", "driver_name", "driverName");
                float dsi = GetFloat(root, dataObj, 0f, "dsi", "dsi_score", "dsiScore", "score");
                int lapNum = GetInt(root, dataObj, 1, "lap_num", "lapNum", "lapNumber", "lap");
                int targetLaps = GetInt(root, dataObj, 0, "target_laps", "targetLaps", "total_laps", "totalLaps", "max_laps", "maxLaps");

                bool explicitFinal = GetBool(
                    root,
                    dataObj,
                    false,
                    "is_final",
                    "isFinal",
                    "trigger_how_i_get_better",
                    "triggerHowIGetBetter",
                    "is_run_complete",
                    "isRunComplete",
                    "run_complete",
                    "runComplete");

                string eventType = GetString(root, dataObj, "event", "event_type", "eventType", "phase", "state");
                bool eventIndicatesFinal = !string.IsNullOrEmpty(eventType)
                    && (eventType.IndexOf("how_i_get_better", StringComparison.OrdinalIgnoreCase) >= 0
                        || eventType.IndexOf("final_eval", StringComparison.OrdinalIgnoreCase) >= 0
                        || eventType.IndexOf("run_complete", StringComparison.OrdinalIgnoreCase) >= 0);

                bool reachedTargetLaps = targetLaps > 0 && lapNum >= targetLaps;
                bool isFinal = isDirectHowIGetBetterTopic || explicitFinal || eventIndicatesFinal || reachedTargetLaps;

                float[] perLapDsi = GetFloatArray(root, dataObj, "per_lap_dsi", "perLapDsi", "lap_dsi_history", "lapDsiHistory");

                // Support both spatial_error_cm and meter-based spatial_error fallback
                float spatialErrorCm = GetFloat(root, dataObj, -1f, "spatial_error_cm", "spatialErrorCm");
                if (spatialErrorCm < 0f)
                {
                    float spatialErrorMeters = GetFloat(root, dataObj, 0f, "spatial_error", "spatialError");
                    spatialErrorCm = spatialErrorMeters * 100f;
                }

                float meanJerk = GetFloat(root, dataObj, 0f, "mean_jerk", "meanJerk", "smoothness_jerk", "smoothnessJerk", "jerk");
                float reactionLagMs = GetFloat(root, dataObj, 0f, "reaction_lag_ms", "reactionLagMs", "reaction_lag", "reactionLag");
                float apexDeltaMps = GetFloat(root, dataObj, 0f, "apex_delta_mps", "apexDeltaMps", "velocity_delta", "velocityDelta");
                int worstFrameIdx = GetInt(root, dataObj, -1, "worst_frame_idx", "worstFrameIdx");

                float worstX = GetFloat(root, dataObj, 0f, "worst_x", "worstX");
                float worstZ = GetFloat(root, dataObj, 0f, "worst_z", "worstZ");

                string topFactor = GetString(root, dataObj, "top_factor", "topFactor", "primary_mistake", "primaryMistake", "mistake_category");
                string calloutTitle = GetString(root, dataObj, "callout_title", "calloutTitle", "mistake_title", "mistakeTitle", "title");
                string calloutDetail = GetString(root, dataObj, "callout_detail", "calloutDetail", "mistake_detail", "mistakeDetail", "coaching_tip", "detail", "message");

                var payload = new HowIGetBetterPayload
                {
                    vid = vid ?? string.Empty,
                    displayName = string.IsNullOrWhiteSpace(displayName) ? (vid ?? "SIM_DRIVER") : displayName,
                    dsi = Mathf.Clamp(dsi, 0f, 100f),
                    lapNumber = Mathf.Max(1, lapNum),
                    targetLaps = Mathf.Max(0, targetLaps),
                    isRunComplete = isFinal,
                    perLapDsi = perLapDsi,
                    spatialErrorCm = Mathf.Max(0f, spatialErrorCm),
                    meanJerk = Mathf.Max(0f, meanJerk),
                    reactionLagMs = Mathf.Max(0f, reactionLagMs),
                    apexDeltaMps = apexDeltaMps,
                    worstFrameIdx = worstFrameIdx,
                    worstTrackPos = new Vector2(worstX, worstZ),
                    topFactor = topFactor,
                    calloutTitle = calloutTitle,
                    calloutDetail = calloutDetail
                };

                _pendingDispatchQueue.Enqueue(new ParsedHubMessage
                {
                    Topic = topic,
                    Payload = payload,
                    IsFinalTrigger = isFinal
                });
            }
            catch (Exception ex)
            {
                Debug.LogError($"[HowIGetBetter-Server] Failed to parse Hub diagnostic JSON on '{topic}': {ex.Message}");
            }
        }

        private bool IsMatchingTopicForSession(
            string topic,
            out bool isDirectHowIGetBetterTopic,
            out bool isDirectDsiEvalTopic,
            out string topicVid)
        {
            isDirectHowIGetBetterTopic = false;
            isDirectDsiEvalTopic = false;
            topicVid = string.Empty;

            string[] segments = topic.Split('/');
            if (segments.Length < 3) return false;

            // 1. car/dsi_eval/{sessionName}/... (optional 4th segment = vid)
            if (string.Equals(segments[0], "car", StringComparison.OrdinalIgnoreCase)
                && string.Equals(segments[1], "dsi_eval", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(segments[2].Trim(), _sessionNameNormalized, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                isDirectDsiEvalTopic = true;
                if (segments.Length >= 4)
                {
                    topicVid = segments[3].Trim();
                }
                return true;
            }

            // 2. race/{sessionName}/...
            if (string.Equals(segments[0], "race", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(segments[1].Trim(), _sessionNameNormalized, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string subchannel = segments[2].Trim();

                // Fast-skip known unrelated race subchannels
                if (string.Equals(subchannel, "audio", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(subchannel, "roster", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(subchannel, "lap_event", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.Equals(subchannel, "how_i_get_better", StringComparison.OrdinalIgnoreCase))
                {
                    isDirectHowIGetBetterTopic = true;
                    if (segments.Length >= 4)
                    {
                        topicVid = segments[3].Trim();
                    }
                    return true;
                }

                if (string.Equals(subchannel, "dsi_eval", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(subchannel, "dsi", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(subchannel, "eval", StringComparison.OrdinalIgnoreCase))
                {
                    isDirectDsiEvalTopic = true;
                    if (segments.Length >= 4)
                    {
                        topicVid = segments[3].Trim();
                    }
                    return true;
                }

                // Allow race/{sessionName}/state or other fallback subtopics to be inspected for DSI/eval keys
                return true;
            }

            return false;
        }

        private bool TryResolveActiveSimCarForRoom(string requestedVid, out CarState matchedSimCar, out string resolvedVid)
        {
            matchedSimCar = null;
            resolvedVid = string.Empty;

            CarState firstActiveSimCar = null;
            string firstActiveSimVid = string.Empty;

            int sceneCount = SceneManager.sceneCount;
            for (int s = 0; s < sceneCount; s++)
            {
                Scene scene = SceneManager.GetSceneAt(s);
                if (!scene.IsValid() || !scene.isLoaded) continue;

                foreach (GameObject rootObj in scene.GetRootGameObjects())
                {
                    if (rootObj == null) continue;
                    CarState[] states = rootObj.GetComponentsInChildren<CarState>(true);
                    for (int i = 0; i < states.Length; i++)
                    {
                        CarState st = states[i];
                        if (st == null || st.Runner != _boundRunner) continue;
                        if (!st.IsActiveContestantSimCar(out string carVid)) continue;

                        if (firstActiveSimCar == null)
                        {
                            firstActiveSimCar = st;
                            firstActiveSimVid = carVid;
                        }

                        if (!string.IsNullOrWhiteSpace(requestedVid)
                            && string.Equals(carVid, requestedVid.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            matchedSimCar = st;
                            resolvedVid = carVid;
                            return true;
                        }
                    }
                }
            }

            // If at least one active contestant SimCar is racing in this room, bind to it
            if (firstActiveSimCar != null)
            {
                matchedSimCar = firstActiveSimCar;
                resolvedVid = firstActiveSimVid;
                return true;
            }

            return false;
        }

        private float[] MergePerLapHistory(string vid, int lapNumber, float dsi, float[] incomingPerLap)
        {
            string key = string.IsNullOrWhiteSpace(vid) ? "sim_racer" : vid.Trim();
            if (!_perLapHistoryByVid.TryGetValue(key, out List<float> history))
            {
                history = new List<float>(8);
                _perLapHistoryByVid[key] = history;
            }

            if (incomingPerLap != null && incomingPerLap.Length > 0)
            {
                history.Clear();
                for (int i = 0; i < incomingPerLap.Length; i++)
                {
                    history.Add(Mathf.Clamp(incomingPerLap[i], 0f, 100f));
                }
                return history.ToArray();
            }

            int idx = Mathf.Max(0, lapNumber - 1);
            while (history.Count <= idx)
            {
                history.Add(Mathf.Clamp(dsi, 0f, 100f));
            }
            history[idx] = Mathf.Clamp(dsi, 0f, 100f);
            return history.ToArray();
        }

        private NetworkHowIGetBetterRelay ResolveScopedRelay()
        {
            if (_cachedRelay != null && (_boundRunner == null || _cachedRelay.Runner == _boundRunner))
            {
                return _cachedRelay;
            }
            _cachedRelay = null;

            int sceneCount = SceneManager.sceneCount;
            for (int s = 0; s < sceneCount; s++)
            {
                Scene scene = SceneManager.GetSceneAt(s);
                if (!scene.IsValid() || !scene.isLoaded) continue;

                foreach (GameObject rootObj in scene.GetRootGameObjects())
                {
                    if (rootObj == null) continue;
                    NetworkHowIGetBetterRelay[] relays = rootObj.GetComponentsInChildren<NetworkHowIGetBetterRelay>(true);
                    for (int i = 0; i < relays.Length; i++)
                    {
                        var candidate = relays[i];
                        if (candidate != null && candidate.Runner == _boundRunner)
                        {
                            _cachedRelay = candidate;
                            return _cachedRelay;
                        }
                    }
                }
            }

            return null;
        }

        private static JToken FindToken(JObject primary, JObject secondary, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                JToken t = primary?.GetValue(key, StringComparison.OrdinalIgnoreCase);
                if (t != null && t.Type != JTokenType.Null) return t;

                if (secondary != null && secondary != primary)
                {
                    t = secondary.GetValue(key, StringComparison.OrdinalIgnoreCase);
                    if (t != null && t.Type != JTokenType.Null) return t;
                }

                // Also check nested metrics object if present
                if (secondary != null && secondary["metrics"] is JObject metricsObj)
                {
                    t = metricsObj.GetValue(key, StringComparison.OrdinalIgnoreCase);
                    if (t != null && t.Type != JTokenType.Null) return t;
                }
            }

            return null;
        }

        private static bool HasAnyKey(JObject primary, JObject secondary, params string[] keys)
        {
            return FindToken(primary, secondary, keys) != null;
        }

        private static string GetString(JObject primary, JObject secondary, params string[] keys)
        {
            JToken token = FindToken(primary, secondary, keys);
            return token != null ? token.ToString().Trim() : string.Empty;
        }

        private static float GetFloat(JObject primary, JObject secondary, float fallback, params string[] keys)
        {
            JToken token = FindToken(primary, secondary, keys);
            if (token == null) return fallback;
            if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
            {
                return token.Value<float>();
            }
            return float.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                ? parsed
                : fallback;
        }

        private static int GetInt(JObject primary, JObject secondary, int fallback, params string[] keys)
        {
            JToken token = FindToken(primary, secondary, keys);
            if (token == null) return fallback;
            if (token.Type == JTokenType.Integer)
            {
                return token.Value<int>();
            }
            if (token.Type == JTokenType.Float)
            {
                return Mathf.RoundToInt(token.Value<float>());
            }
            if (int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }
            if (float.TryParse(token.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fParsed))
            {
                return Mathf.RoundToInt(fParsed);
            }
            return fallback;
        }

        private static bool GetBool(JObject primary, JObject secondary, bool fallback, params string[] keys)
        {
            JToken token = FindToken(primary, secondary, keys);
            if (token == null) return fallback;
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (token.Type == JTokenType.Integer) return token.Value<int>() != 0;
            string s = token.ToString().Trim();
            if (bool.TryParse(s, out bool b)) return b;
            if (s == "1") return true;
            if (s == "0") return false;
            return fallback;
        }

        private static float[] GetFloatArray(JObject primary, JObject secondary, params string[] keys)
        {
            JToken token = FindToken(primary, secondary, keys);
            if (token is JArray arr && arr.Count > 0)
            {
                var values = new List<float>(arr.Count);
                for (int i = 0; i < arr.Count; i++)
                {
                    JToken item = arr[i];
                    if (item == null || item.Type == JTokenType.Null) continue;
                    if (item.Type == JTokenType.Float || item.Type == JTokenType.Integer)
                    {
                        values.Add(item.Value<float>());
                    }
                    else if (item is JObject lapObj)
                    {
                        float nestedDsi = GetFloat(lapObj, lapObj, -1f, "dsi", "dsi_score", "dsiScore", "score");
                        if (nestedDsi >= 0f) values.Add(nestedDsi);
                    }
                    else if (float.TryParse(item.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                    {
                        values.Add(parsed);
                    }
                }
                return values.Count > 0 ? values.ToArray() : null;
            }
            return null;
        }

        private static int ParseVehicleType(JObject primary, JObject secondary)
        {
            JToken token = FindToken(primary, secondary, "type", "car_type", "carType", "vehicle_type", "vehicleType");
            if (token == null) return 1;
            if (token.Type == JTokenType.Integer) return token.Value<int>();

            string s = token.ToString().Trim();
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intVal))
            {
                return intVal;
            }
            if (s.IndexOf("ghost", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return 2;
            }
            return 1;
        }
    }
}
