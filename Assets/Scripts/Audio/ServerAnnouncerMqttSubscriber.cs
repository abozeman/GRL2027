using System;
using System.Collections.Generic;
using System.Text;
using Fusion;
using GRL.Audio;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
#if !UNITY_WEBGL || UNITY_EDITOR
using M2MqttUnity;
#endif

namespace Assets.Scripts.Audio
{
    /// <summary>
    /// Server-only MQTT subscriber that listens to scoped room announcer topics:
    ///   race/{sessionName}/audio/# (both exact case and .ToLower())
    /// parses the grl-announcer JSON payload { race_id, room_name, event, lang, text, audio_url, format, timestamp },
    /// resolves THIS runner's NetworkAnnouncerRelay (never leaking across concurrent rooms), and calls
    /// relay.BroadcastAnnouncement(...) so clients receive announcements strictly via Photon Fusion RPC.
    ///
    /// Keeps NetworkAnnouncerRelay.cs 100% free of M2MqttUnity dependencies for clean WebGL/WebXR parity.
    /// </summary>
    [SimulationBehaviour(Modes = SimulationModes.Server)]
    public class ServerAnnouncerMqttSubscriber : SimulationBehaviour, ISpawned, IDespawned
    {
        private readonly List<string> _subscribedTopics = new List<string>(2);
        private NetworkRunner _boundRunner;
        private NetworkAnnouncerRelay _cachedRelay;
        private string _sessionNameRaw = string.Empty;
        private string _sessionNameNormalized = string.Empty;
        private bool _isSubscribed;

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
        /// Explicit server initialization hook (called from Spawned() or GameManager.Spawned() on Runner.IsServer).
        /// </summary>
        public void InitializeForServerRunner(NetworkRunner serverRunner)
        {
            if (serverRunner == null || !serverRunner.IsServer) return;

            _boundRunner = serverRunner;
            string rawName = (serverRunner.SessionInfo != null && serverRunner.SessionInfo.IsValid && !string.IsNullOrWhiteSpace(serverRunner.SessionInfo.Name))
                ? serverRunner.SessionInfo.Name.Trim()
                : string.Empty;

            if (string.IsNullOrEmpty(rawName))
            {
                Debug.LogWarning("[ServerAnnouncerMqttSubscriber] Server SessionInfo.Name is empty; skipping MQTT audio subscription.");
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
                Debug.LogWarning($"[ServerAnnouncerMqttSubscriber] M2MqttUnityClientNetwork.Instance is null (session='{_sessionNameRaw}').");
                return;
            }

            mqtt.OnMessageReceived -= HandleMqttMessage;
            mqtt.OnMessageReceived += HandleMqttMessage;
            mqtt.ConnectionSucceeded -= HandleMqttReconnected;
            mqtt.ConnectionSucceeded += HandleMqttReconnected;

            _subscribedTopics.Clear();

            string exactTopic = $"race/{_sessionNameRaw}/audio/#";
            _subscribedTopics.Add(exactTopic);
            mqtt.SubscribeToTopic(exactTopic);

            string lowerTopic = $"race/{_sessionNameNormalized}/audio/#";
            if (!string.Equals(exactTopic, lowerTopic, StringComparison.Ordinal))
            {
                _subscribedTopics.Add(lowerTopic);
                mqtt.SubscribeToTopic(lowerTopic);
            }

            _isSubscribed = true;
            Debug.Log($"[ServerAnnouncerMqttSubscriber] Server subscribed to MQTT audio topic(s): {string.Join(", ", _subscribedTopics)}");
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
            _isSubscribed = false;
            _cachedRelay = null;
        }

        private void HandleMqttReconnected()
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            if (_boundRunner == null || !_boundRunner.IsServer) return;
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null) return;

            for (int i = 0; i < _subscribedTopics.Count; i++)
            {
                mqtt.SubscribeToTopic(_subscribedTopics[i]);
            }
            Debug.Log($"[ServerAnnouncerMqttSubscriber] Re-subscribed after MQTT reconnect: {string.Join(", ", _subscribedTopics)}");
#endif
        }

        private void HandleMqttMessage(string topic, byte[] message)
        {
            if (_boundRunner == null || !_boundRunner.IsServer) return;
            if (string.IsNullOrEmpty(topic) || message == null || message.Length == 0) return;
            if (string.IsNullOrEmpty(_sessionNameNormalized)) return;

            // Strict room & channel filter: race/{sessionName}/audio/... (case-insensitive room match)
            string[] segments = topic.Split('/');
            if (segments.Length < 3) return;
            if (!string.Equals(segments[0], "race", StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(segments[1].Trim(), _sessionNameNormalized, StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(segments[2], "audio", StringComparison.OrdinalIgnoreCase)) return;

            try
            {
                string rawJson = Encoding.UTF8.GetString(message);
                if (string.IsNullOrWhiteSpace(rawJson)) return;

                JObject json = JObject.Parse(rawJson);

                string payloadRoom = GetJsonString(json, "room_name");
                if (!string.IsNullOrEmpty(payloadRoom)
                    && !string.Equals(payloadRoom.Trim(), _sessionNameNormalized, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string lang = GetJsonString(json, "lang");
                string eventType = GetJsonString(json, "event");
                string audioUrl = GetJsonString(json, "audio_url");
                string subtitleText = GetJsonString(json, "text");
                double unixTimestamp = GetJsonDouble(json, "timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                if (string.IsNullOrEmpty(audioUrl) && string.IsNullOrEmpty(subtitleText))
                {
                    return;
                }

                NetworkAnnouncerRelay relay = ResolveScopedRelay();
                if (relay == null)
                {
                    Debug.LogWarning($"[ServerAnnouncerMqttSubscriber] No matching NetworkAnnouncerRelay found for session '{_sessionNameRaw}'; dropping event '{eventType}'.");
                    return;
                }

                relay.BroadcastAnnouncement(lang, eventType, audioUrl, subtitleText, unixTimestamp);
            }
            catch (Exception e)
            {
                Debug.LogError($"[ServerAnnouncerMqttSubscriber] Failed to parse announcer JSON on '{topic}': {e.Message}");
            }
        }

        private NetworkAnnouncerRelay ResolveScopedRelay()
        {
            if (_cachedRelay != null && (_boundRunner == null || _cachedRelay.Runner == _boundRunner))
            {
                return _cachedRelay;
            }
            _cachedRelay = null;

            // Search all loaded scenes strictly for a NetworkAnnouncerRelay owned by _boundRunner
            int sceneCount = SceneManager.sceneCount;
            for (int s = 0; s < sceneCount; s++)
            {
                Scene scene = SceneManager.GetSceneAt(s);
                if (!scene.IsValid() || !scene.isLoaded) continue;

                foreach (GameObject rootObj in scene.GetRootGameObjects())
                {
                    if (rootObj == null) continue;
                    var relays = rootObj.GetComponentsInChildren<NetworkAnnouncerRelay>(true);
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

        private static string GetJsonString(JObject obj, string key)
        {
            JToken token = obj.GetValue(key, StringComparison.OrdinalIgnoreCase);
            return token != null && token.Type != JTokenType.Null ? token.ToString() : string.Empty;
        }

        private static double GetJsonDouble(JObject obj, string key, double fallback)
        {
            JToken token = obj.GetValue(key, StringComparison.OrdinalIgnoreCase);
            if (token == null || token.Type == JTokenType.Null) return fallback;
            if (double.TryParse(token.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
            {
                return parsed;
            }
            return fallback;
        }
    }
}
