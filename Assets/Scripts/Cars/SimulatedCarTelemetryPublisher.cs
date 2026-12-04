using Fusion;
using UnityEngine;
using System;
using Google.Protobuf;
using Grl;
#if !UNITY_WEBGL || UNITY_EDITOR
using M2MqttUnity;
#endif

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// Server-only (Runner.IsServer) 30 Hz outbound MQTT Protobuf telemetry publisher for active Simulation Cars (SimCar).
    /// Publishes pose and real planar XZ velocity (VelX, VelZ) with Type = 1 and the SimCar's non-ghost VID
    /// to car/telemetry/vr/{RoomName}/{Vid} so the RL inference worker, Telemetry Recorder, and DSI Evaluator receive it.
    ///
    /// Strictly never runs on clients (!Runner.IsServer) and strictly ignores Ghost Cars (type == 2 or
    /// vid starting with "ghost" / containing "echoghost" case-insensitively) and inactive pooled cars.
    /// </summary>
    public class SimulatedCarTelemetryPublisher : NetworkBehaviour
    {
        [SerializeField] private CarInputManagerLive _inputManager;

        // Dynamically assigned on activation from Runner.SessionInfo.Name.ToLower() and CarDataNetwork.Vid
        public string RoomName = string.Empty;
        public string Vid = string.Empty;

        // 30 Hz broadcast cadence (~0.0333s)
        public float PublishRate = 1f / 30f;

        private float _timeSinceLastPublish;
        private CarState _carState;
        private CarDataNetwork _carData;
        private Vector3 _prevLocalPos;
        private bool _hasPrevPos;
        private float _lastTickVelX;
        private float _lastTickVelZ;

        public override void Spawned()
        {
            if (_inputManager == null) _inputManager = GetComponent<CarInputManagerLive>();
            _carState = GetComponent<CarState>();
            _carData = GetComponent<CarDataNetwork>();
            ResetVelocityTracking();
        }

        /// <summary>
        /// Server-side activation hook invoked by CarState.ConfigureAndActivate(...) so outbound telemetry
        /// always targets the active lowercase sessionName and non-ghost SimCar VID.
        /// </summary>
        public void ConfigureForActivation(string sessionName, string vid, bool isSimulated)
        {
            RoomName = string.IsNullOrWhiteSpace(sessionName) ? string.Empty : sessionName.Trim().ToLowerInvariant();
            Vid = string.IsNullOrWhiteSpace(vid) ? string.Empty : vid.Trim();
            ResetVelocityTracking();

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
            _lastTickVelX = 0f;
            _lastTickVelZ = 0f;
        }

        /// <summary>
        /// Resets frame-delta velocity tracking after a grid snap/teleport so no velocity spike is published,
        /// while priming _timeSinceLastPublish so an active SimCar immediately emits its first 30 Hz pose frame.
        /// </summary>
        public void ResetVelocityTracking()
        {
            _prevLocalPos = transform.localPosition;
            _hasPrevPos = true;
            _lastTickVelX = 0f;
            _lastTickVelZ = 0f;
            _timeSinceLastPublish = PublishRate > 0.005f ? PublishRate : (1f / 30f);
        }

        public override void FixedUpdateNetwork()
        {
            // Strictly server-only and active Simulation Car (SimCar) only
            if (Runner == null || !Runner.IsServer) return;

            if (_inputManager == null) _inputManager = GetComponent<CarInputManagerLive>();
            if (_carState == null) _carState = GetComponent<CarState>();
            if (_carData == null) _carData = GetComponent<CarDataNetwork>();

            if (_inputManager == null || !_inputManager.IsSimulated) return;
            if (_carState != null && !_carState.IsActive)
            {
                _hasPrevPos = false;
                return;
            }

            // Track per-tick planar velocity fallback from transform delta
            Vector3 currentLocalPos = transform.localPosition;
            float dt = Runner.DeltaTime;
            if (_hasPrevPos && dt > 0.0001f)
            {
                Vector3 delta = currentLocalPos - _prevLocalPos;
                if (delta.sqrMagnitude < 4.0f)
                {
                    _lastTickVelX = delta.x / dt;
                    _lastTickVelZ = delta.z / dt;
                }
                else
                {
                    _lastTickVelX = 0f;
                    _lastTickVelZ = 0f;
                }
            }
            else
            {
                _lastTickVelX = 0f;
                _lastTickVelZ = 0f;
            }
            _prevLocalPos = currentLocalPos;
            _hasPrevPos = true;

            string resolvedSession = ResolveSessionName();
            string resolvedVid = ResolveVid();

            // Never publish without a valid session/VID or for any Ghost Car
            if (string.IsNullOrEmpty(resolvedSession) || string.IsNullOrEmpty(resolvedVid)) return;
            if (CarState.IsGhostVehicle(resolvedVid, vehicleType: 1, objectName: name)) return;

            _timeSinceLastPublish += dt;
            float interval = PublishRate > 0.005f ? PublishRate : (1f / 30f);

            if (_timeSinceLastPublish >= interval)
            {
                PublishTelemetry(resolvedSession, resolvedVid);
                _timeSinceLastPublish = 0f;
            }
        }

        private void PublishTelemetry(string sessionName, string vid)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null || mqtt.client == null || !mqtt.client.IsConnected) return;

            Vector3 localPos = transform.localPosition;
            Quaternion localRot = transform.localRotation;

            float velX = 0f;
            float velZ = 0f;
            bool isLockedOrHolding = (_carState != null && _carState.IsHoldingAtStartLine)
                || (_inputManager != null && (_inputManager.MotionLocked || _inputManager.IsDrivingLocked));

            if (!isLockedOrHolding)
            {
                if (_inputManager != null && _inputManager.HasPlanarVelocity)
                {
                    velX = _inputManager.CurrentVelX;
                    velZ = _inputManager.CurrentVelZ;
                }
                else
                {
                    velX = _lastTickVelX;
                    velZ = _lastTickVelZ;
                }
            }

            double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

            Telemetry pbPacket = new Telemetry
            {
                Type = 1,
                Vid = vid,
                PosX = localPos.x,
                PosZ = localPos.z,
                VelX = velX,
                VelZ = velZ,
                RotW = localRot.w,
                RotX = localRot.x,
                RotY = localRot.y,
                RotZ = localRot.z,
                Timestamp = nowUnix
            };

            byte[] rawBytes = pbPacket.ToByteArray();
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

            if (string.IsNullOrWhiteSpace(Vid)
                && _inputManager != null
                && _inputManager.IsSimulated
                && !CarState.IsGhostVehicle(string.Empty, vehicleType: 1, objectName: name))
            {
                Vid = "sim_car_01";
            }

            return string.IsNullOrWhiteSpace(Vid) ? string.Empty : Vid.Trim();
        }
    }
}
