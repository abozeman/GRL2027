using Fusion;
using Fusion.Sockets;
using M2MqttUnity;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using Google.Protobuf; // Required for Protobuf parser
using Grl; // Your generated Protobuf namespace

namespace Assets.GRL.Scripts.Managers
{
    public class MasterTelemetrySubscriber : NetworkBehaviour
    {
        private List<string> eventMessages = new List<string>();

        //Manager Transform Data
        public Vector3 masterPosition;
        public Quaternion masterRotation;

        //Car Metadata
        public int CurrentLap = 0;
        public bool IsOffTrack;
        public bool IsOverlapping;
        public float Velocity;
        public string SessionName;

        // Always initialized immediately so AddCar() is safe regardless of Spawned() execution order.
        public Dictionary<string, GameObject> cars = new Dictionary<string, GameObject>();

        // Thread-safe lookup of active Simulation Car (SimCar) VIDs populated on the main thread
        // so MQTT background callbacks never call GetComponent off-thread or overwrite SimCar poses.
        private readonly ConcurrentDictionary<string, byte> _simulatedCarVids =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Resolves the MasterTelemetrySubscriber scoped strictly to the given NetworkRunner
        /// (preferred) or Unity Scene. Never falls back to an unscoped global lookup that could
        /// return another concurrent race's subscriber.
        /// </summary>
        public static MasterTelemetrySubscriber FindScoped(NetworkRunner targetRunner, Scene preferredScene)
        {
            // 1. Search preferredScene first, requiring exact Runner match whenever targetRunner is known.
            if (preferredScene.IsValid() && preferredScene.isLoaded)
            {
                MasterTelemetrySubscriber sceneFallback = null;
                foreach (GameObject rootObj in preferredScene.GetRootGameObjects())
                {
                    if (rootObj == null) continue;
                    var candidates = rootObj.GetComponentsInChildren<MasterTelemetrySubscriber>(true);
                    for (int i = 0; i < candidates.Length; i++)
                    {
                        var candidate = candidates[i];
                        if (candidate == null) continue;

                        if (targetRunner != null)
                        {
                            if (candidate.Runner == targetRunner)
                            {
                                return candidate;
                            }

                            // Keep unspawned same-scene candidate only if its Runner hasn't been assigned yet
                            if (candidate.Runner == null && sceneFallback == null)
                            {
                                sceneFallback = candidate;
                            }
                        }
                        else
                        {
                            return candidate;
                        }
                    }
                }

                if (targetRunner == null && sceneFallback != null)
                {
                    return sceneFallback;
                }

                // If targetRunner is known, search other loaded scenes ONLY for an exact Runner match
                // (e.g. Server_Runner in DontDestroyOnLoad with additive GRLGame scene).
                if (targetRunner != null)
                {
                    int sceneCount = SceneManager.sceneCount;
                    for (int s = 0; s < sceneCount; s++)
                    {
                        Scene scene = SceneManager.GetSceneAt(s);
                        if (!scene.IsValid() || !scene.isLoaded || scene == preferredScene) continue;

                        foreach (GameObject rootObj in scene.GetRootGameObjects())
                        {
                            if (rootObj == null) continue;
                            var candidates = rootObj.GetComponentsInChildren<MasterTelemetrySubscriber>(true);
                            for (int i = 0; i < candidates.Length; i++)
                            {
                                var candidate = candidates[i];
                                if (candidate != null && candidate.Runner == targetRunner)
                                {
                                    return candidate;
                                }
                            }
                        }
                    }

                    // Fall back to the unspawned same-scene subscriber (never another runner's subscriber)
                    if (sceneFallback != null)
                    {
                        return sceneFallback;
                    }
                }

                return null;
            }

            // 2. If preferredScene wasn't valid/loaded, still allow an exact Runner match across loaded scenes.
            if (targetRunner != null)
            {
                int sceneCount = SceneManager.sceneCount;
                for (int s = 0; s < sceneCount; s++)
                {
                    Scene scene = SceneManager.GetSceneAt(s);
                    if (!scene.IsValid() || !scene.isLoaded) continue;

                    foreach (GameObject rootObj in scene.GetRootGameObjects())
                    {
                        if (rootObj == null) continue;
                        var candidates = rootObj.GetComponentsInChildren<MasterTelemetrySubscriber>(true);
                        for (int i = 0; i < candidates.Length; i++)
                        {
                            var candidate = candidates[i];
                            if (candidate != null && candidate.Runner == targetRunner)
                            {
                                return candidate;
                            }
                        }
                    }
                }
            }

            return null;
        }

        public override void Spawned()
        {
            if (Runner != null && Runner.IsServer)
            {
                // Preserve any cars registered prior to Spawned(); never wipe the dictionary.
                cars ??= new Dictionary<string, GameObject>();
                SessionName = (Runner.SessionInfo != null && Runner.SessionInfo.IsValid && !string.IsNullOrEmpty(Runner.SessionInfo.Name))
                    ? Runner.SessionInfo.Name.Trim().ToLowerInvariant()
                    : string.Empty;

                if (M2MqttUnityClientNetwork.Instance != null)
                {
                    M2MqttUnityClientNetwork.Instance.OnMessageReceived -= DecodeMessage;
                    M2MqttUnityClientNetwork.Instance.OnMessageReceived += DecodeMessage;
                    // Subscribing explicitly to the Protobuf 'vr' topic[cite: 3, 5]
                    if (!string.IsNullOrEmpty(SessionName))
                    {
                        M2MqttUnityClientNetwork.Instance.SubscribeToTopic($"car/telemetry/vr/{SessionName}/#");
                    }

                    // Note: You must ensure 'vracestate' and 'lapupdate' are either published under this 
                    // root or you explicitly subscribe to their specific topics here as well.
                }
                Debug.Log($"MasterTelemetrySubscriber Spawned & Subscribed to Protobuf stream for session '{SessionName}' (pre-registered cars={cars.Count})...");
            }
            else
            {
                Debug.Log("MasterTelemetrySubscriber Disabled Itself...");
                gameObject.SetActive(false);
            }
        }

        public override void Despawned(NetworkRunner runner, bool hasState)
        {
            if (runner != null && runner.IsServer && M2MqttUnityClientNetwork.Instance != null)
            {
                M2MqttUnityClientNetwork.Instance.OnMessageReceived -= DecodeMessage;
                if (!string.IsNullOrEmpty(SessionName))
                {
                    M2MqttUnityClientNetwork.Instance.UnsubscribeFromTopic($"car/telemetry/vr/{SessionName}/#");
                }
            }
        }

        public void AddCar(string vid, GameObject car)
        {
            string resolvedSession = GetNormalizedSessionName();
            if (string.IsNullOrWhiteSpace(vid) || car == null)
            {
                Debug.LogWarning($"[MasterTelemetrySubscriber] Ignoring invalid AddCar call (vid='{vid ?? "(null)"}', car='{(car != null ? car.name : "(null)")}', session='{resolvedSession}').");
                return;
            }

            cars ??= new Dictionary<string, GameObject>();
            cars[vid] = car;

            var simInput = car.GetComponent<Assets.Scripts.Cars.CarInputManagerLive>();
            if (simInput != null && simInput.IsSimulated)
            {
                _simulatedCarVids[vid] = 1;
            }
            else
            {
                _simulatedCarVids.TryRemove(vid, out _);
            }

            Debug.Log($"[MasterTelemetrySubscriber] Registered VID '{vid}' -> '{car.name}' (session='{resolvedSession}', sim={simInput != null && simInput.IsSimulated}).");
        }

        public void RemoveCar(string vid)
        {
            if (string.IsNullOrEmpty(vid) || cars == null) return;

            _simulatedCarVids.TryRemove(vid, out _);

            if (cars.Remove(vid))
            {
                Debug.Log($"[MasterTelemetrySubscriber] Removed VID '{vid}' (session='{GetNormalizedSessionName()}').");
            }
        }

        private string GetNormalizedSessionName()
        {
            if (!string.IsNullOrWhiteSpace(SessionName))
            {
                return SessionName.Trim().ToLowerInvariant();
            }

            if (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid && !string.IsNullOrWhiteSpace(Runner.SessionInfo.Name))
            {
                SessionName = Runner.SessionInfo.Name.Trim().ToLowerInvariant();
                return SessionName;
            }

            return string.Empty;
        }

        private void handleLapUpdate(LapData lapData)
        {
            Debug.Log("lap: " + lapData.lap);
            foreach (string lapTime in lapData.lapTimes)
            {
                Debug.Log(lapTime);
            }
        }

        private void handleTelemetryData(Telemetry pbData)
        {
            if (pbData == null || string.IsNullOrEmpty(pbData.Vid) || cars == null) return;

            var vid = pbData.Vid;

            if (cars.TryGetValue(vid, out GameObject targetCar) && targetCar != null)
            {
                // Map directly to Unity's coordinate system from Protobuf properties (PascalCase)
                masterPosition = new Vector3(pbData.PosX, targetCar.transform.localPosition.y, pbData.PosZ);
                masterRotation = new Quaternion(pbData.RotX, pbData.RotY, pbData.RotZ, pbData.RotW);

                targetCar.transform.localPosition = masterPosition;
                targetCar.transform.localRotation = masterRotation;
            }
            else
            {
                Debug.Log($"[MasterTelemetrySubscriber] Car with vid '{pbData.Vid}' not found in cars dictionary for session '{GetNormalizedSessionName()}'.");
            }
        }

        private void handleVRaceStateData(VRaceStateData vRaceStateData)
        {
            IsOffTrack = vRaceStateData.offtrackFlag;
            IsOverlapping = vRaceStateData.overlapFlag;
        }

        protected void DecodeMessage(string topic, byte[] message)
        {
            if (cars == null || string.IsNullOrEmpty(topic) || message == null) return;

            string[] topicSegments = topic.Split('/');
            if (topicSegments.Length < 5) return;

            // Strict room/session isolation: ignore messages belonging to any other concurrent race room.
            string expectedSession = GetNormalizedSessionName();
            if (string.IsNullOrEmpty(expectedSession)) return;

            string topicSession = topicSegments[3].Trim().ToLowerInvariant();
            if (!string.Equals(topicSession, expectedSession, StringComparison.Ordinal)) return;

            string vid = topicSegments[4];
            if (string.IsNullOrEmpty(vid) || !cars.TryGetValue(vid, out GameObject targetCar) || targetCar == null) return;

            // Active Simulation Cars (SimCar) are driven server-side and publish outbound JSON telemetry
            // to car/telemetry/vr/{sessionName}/{vid}; ignore their own echoed MQTT messages (thread-safe).
            if (_simulatedCarVids.ContainsKey(vid) && topic.Contains("telemetry"))
            {
                return;
            }

            try
            {
                if (topic.Contains("telemetry"))
                {
                    // DIRECT BINARY DESERIALIZATION: Zero string allocation overhead[cite: 3]
                    Telemetry pbData = Telemetry.Parser.ParseFrom(message);
                    handleTelemetryData(pbData);
                }
                else
                {
                    // Fallback string conversion ONLY for legacy JSON event messages
                    string msgRaw = System.Text.Encoding.UTF8.GetString(message);

                    if (topic.Contains("vracestate"))
                    {
                        IsOffTrack = false;
                        IsOverlapping = false;
                        VRaceStateData vRaceStateData = new VRaceStateData(msgRaw);
                        handleVRaceStateData(vRaceStateData);
                        StoreMessage(msgRaw);
                    }
                    else if (topic.Contains("lapupdate"))
                    {
                        LapData lapData = new LapData(msgRaw);
                        CurrentLap = lapData.lap;
                        handleLapUpdate(lapData);
                        StoreMessage(msgRaw);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.Log("MasterTelemetrySubscriber Decode EXCEPTION: " + e.Message);
            }
        }

        private void StoreMessage(string eventMsg)
        {
            eventMessages.Add(eventMsg);
        }

        private void ProcessMessage(string msg) { }

        public override void FixedUpdateNetwork()
        {
            if (eventMessages.Count > 0)
            {
                foreach (string msg in eventMessages)
                {
                    ProcessMessage(msg);
                }
                eventMessages.Clear();
            }
        }
    }
}
