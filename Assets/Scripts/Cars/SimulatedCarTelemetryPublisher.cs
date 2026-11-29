using Fusion;
using UnityEngine;
using System;
using System.Text;
#if !UNITY_WEBGL || UNITY_EDITOR
using M2MqttUnity;
#endif

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// Server-only (Runner.IsServer) 30 Hz outbound MQTT telemetry publisher for active Simulation Cars (SimCar).
    /// Publishes pose, linear XZ velocity, steering, and throttle with type = 1 and the SimCar's non-ghost VID
    /// to car/telemetry/vr/{sessionName}/{vid} so the Hub Node's Telemetry Recorder and DSI Evaluator receive it.
    ///
    /// Strictly never runs on clients (!Runner.IsServer) and strictly ignores Ghost Cars (type == 2 or
    /// vid starting with "ghost" / containing "echoghost" case-insensitively) and inactive pooled cars.
    /// </summary>
    public class SimulatedCarTelemetryPublisher : NetworkBehaviour
    {
        [SerializeField] private CarInputManagerLive _inputManager;

        // Dynamically assigned on activation from Runner.SessionInfo.Name and CarDataNetwork.Vid
        public string RoomName = string.Empty;
        public string Vid = string.Empty;

        // 30 Hz broadcast cadence (~0.0333s)
        public float PublishRate = 1f / 30f;

        private float _timeSinceLastPublish;
        private CarState _carState;
        private CarDataNetwork _carData;
        private Vector3 _prevLocalPos;
        private bool _hasPrevPos;

        [Serializable]
        private struct JsonTelemetryPayload
        {
            public int type;          // 1 = Simulation Car (SimCar); Ghost = 2 (never published here)
            public string vid;
            public string room_name;
            public float posX;
            public float posY;
            public float posZ;
            public float velX;
            public float velZ;
            public float rotW;
            public float rotX;
            public float rotY;
            public float rotZ;
            public float steering;
            public float steeringAngle;
            public float throttle;
            public double timestamp;
            public double Timestamp;
        }

        public override void Spawned()
        {
            if (_inputManager == null) _inputManager = GetComponent<CarInputManagerLive>();
            _carState = GetComponent<CarState>();
            _carData = GetComponent<CarDataNetwork>();
            _prevLocalPos = transform.localPosition;
            _hasPrevPos = true;
            _timeSinceLastPublish = 0f;
        }

        /// <summary>
        /// Server-side activation hook invoked by CarState.ConfigureAndActivate(...) so outbound telemetry
        /// always targets the active sessionName and non-ghost SimCar VID.
        /// </summary>
        public void ConfigureForActivation(string sessionName, string vid, bool isSimulated)
        {
            RoomName = string.IsNullOrWhiteSpace(sessionName) ? string.Empty : sessionName.Trim().ToLowerInvariant();
            Vid = string.IsNullOrWhiteSpace(vid) ? string.Empty : vid.Trim();
            _prevLocalPos = transform.localPosition;
            _hasPrevPos = true;
            _timeSinceLastPublish = 0f;

            if (!isSimulated || CarState.IsGhostVehicle(Vid, vehicleType: 1, objectName: name))
            {
                Vid = string.Empty;
            }
        }

        public void ResetForDeactivation()
        {
            Vid = string.Empty;
            _timeSinceLastPublish = 0f;
            _hasPrevPos = false;
        }

        public override void FixedUpdateNetwork()
        {
            // Strictly server-only and active Simulation Car (SimCar) only
            if (Runner == null || !Runner.IsServer) return;

            if (_inputManager == null) _inputManager = GetComponent<CarInputManagerLive>();
            if (_carState == null) _carState = GetComponent<CarState>();
            if (_carData == null) _carData = GetComponent<CarDataNetwork>();

            if (_inputManager == null || !_inputManager.IsSimulated) return;
            if (_carState != null && !_carState.IsActive) return;

            string resolvedSession = ResolveSessionName();
            string resolvedVid = ResolveVid();

            // Never publish without a valid session/VID or for any Ghost Car
            if (string.IsNullOrEmpty(resolvedSession) || string.IsNullOrEmpty(resolvedVid)) return;
            if (CarState.IsGhostVehicle(resolvedVid, vehicleType: 1, objectName: name)) return;

            _timeSinceLastPublish += Runner.DeltaTime;
            float interval = PublishRate > 0.005f ? PublishRate : (1f / 30f);

            if (_timeSinceLastPublish >= interval)
            {
                PublishTelemetry(resolvedSession, resolvedVid, _timeSinceLastPublish);
                _timeSinceLastPublish = 0f;
            }
        }

        private void PublishTelemetry(string sessionName, string vid, float elapsedSeconds)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null || mqtt.client == null || !mqtt.client.IsConnected) return;

            Vector3 localPos = transform.localPosition;
            Quaternion localRot = transform.localRotation;

            float velX = 0f;
            float velZ = 0f;
            bool isLockedOrHolding = (_carState != null && _carState.IsHoldingAtStartLine)
                || (_inputManager != null && _inputManager.IsDrivingLocked);

            if (!isLockedOrHolding && _hasPrevPos && elapsedSeconds > 0.0001f)
            {
                Vector3 delta = localPos - _prevLocalPos;
                // Guard against teleport/reset velocity spikes
                if (delta.sqrMagnitude < 4.0f)
                {
                    velX = delta.x / elapsedSeconds;
                    velZ = delta.z / elapsedSeconds;
                }
            }

            _prevLocalPos = localPos;
            _hasPrevPos = true;

            float steering = (!isLockedOrHolding && _inputManager != null) ? _inputManager.CurrentSteeringInput : 0f;
            float throttle = (!isLockedOrHolding && _inputManager != null) ? _inputManager.CurrentThrottleInput : 0f;
            double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

            JsonTelemetryPayload payload = new JsonTelemetryPayload
            {
                type = 1,
                vid = vid,
                room_name = sessionName,
                posX = localPos.x,
                posY = localPos.y,
                posZ = localPos.z,
                velX = velX,
                velZ = velZ,
                rotW = localRot.w,
                rotX = localRot.x,
                rotY = localRot.y,
                rotZ = localRot.z,
                steering = steering,
                steeringAngle = steering,
                throttle = throttle,
                timestamp = nowUnix,
                Timestamp = nowUnix
            };

            string jsonString = JsonUtility.ToJson(payload);
            byte[] rawBytes = Encoding.UTF8.GetBytes(jsonString);
            string topic = $"car/telemetry/vr/{sessionName}/{vid}";
            mqtt.client.Publish(topic, rawBytes);
#endif
        }

        private string ResolveSessionName()
        {
            if (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid
                && !string.IsNullOrWhiteSpace(Runner.SessionInfo.Name))
            {
                RoomName = Runner.SessionInfo.Name.Trim().ToLowerInvariant();
            }

            return string.IsNullOrWhiteSpace(RoomName) ? string.Empty : RoomName.Trim().ToLowerInvariant();
        }

        private string ResolveVid()
        {
            if (_carData != null && !string.IsNullOrWhiteSpace(_carData.Vid))
            {
                Vid = _carData.Vid.Trim();
            }

            return string.IsNullOrWhiteSpace(Vid) ? string.Empty : Vid.Trim();
        }
    }
}
