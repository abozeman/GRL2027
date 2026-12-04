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
    /// Server-only (Runner.IsServer) start-line lap crossing and track boundary localizer for active
    /// Simulation Cars (SimCar, IsSimulated == true, type = 1, non-ghost VID).
    /// Publishes lap crossings with type = 1 to car/lap_cross/{sessionName}/{vid} and race/{sessionName}/lap_event.
    /// </summary>
    public class SimulatedCarLocalizer : NetworkBehaviour
    {
        [SerializeField] private CarInputManagerLive _inputManager;

        public string RaceId = string.Empty;
        public string Vid = string.Empty;

        [Header("Car Footprint (Meters)")]
        public float CarWidth = 0.20f;
        public float CarLength = 0.36f;

        [Header("Lap Cross Safety Guards")]
        [SerializeField, Min(0.25f)] private float lapCrossCooldownSeconds = 1.0f;
        [SerializeField, Min(0.2f)] private float maxValidStepDistanceMeters = 1.0f;

        [Header("Track Data (Populate on Spawn)")]
        public Vector2[] OuterBoundary;
        public Vector2[] InnerBoundary;
        public Vector2[] StartLine; // 2 points making up the line segment

        private Vector2 _lastPosition;
        private int _lapCount;
        private double _lastLapCrossTime = -999.0;
        private CarState _carState;
        private CarDataNetwork _carData;

        [Serializable]
        private struct LapCrossPayload
        {
            public int type;          // 1 = Simulation Car (SimCar)
            public string vid;
            public string race_id;
            public string room_name;
            public double timestamp;
            public int lap_num;
        }

        [Serializable]
        private struct VRaceStatePayload
        {
            public int type;
            public string vid;
            public string room_name;
            public bool offtrackFlag;
            public bool overlapFlag;
            public double timestamp;
        }

        public override void Spawned()
        {
            if (_inputManager == null) _inputManager = GetComponent<CarInputManagerLive>();
            _carState = GetComponent<CarState>();
            _carData = GetComponent<CarDataNetwork>();
            if (Runner != null && Runner.IsServer)
            {
                _lastPosition = new Vector2(transform.localPosition.x, transform.localPosition.z);
            }
        }

        public void ResetForActivation(string raceId, string vid)
        {
            RaceId = string.IsNullOrWhiteSpace(raceId) ? string.Empty : raceId.Trim().ToLowerInvariant();
            Vid = string.IsNullOrWhiteSpace(vid) ? string.Empty : vid.Trim();
            ResetLapState();
        }

        public void ResetLapState()
        {
            _lapCount = 0;
            _lastLapCrossTime = -999.0;
            SyncPositionToTransform();
        }

        public void SyncPositionToTransform()
        {
            _lastPosition = new Vector2(transform.localPosition.x, transform.localPosition.z);
        }

        public override void FixedUpdateNetwork()
        {
            // Strictly server-only and active Simulation Car (SimCar) only
            if (Runner == null || !Runner.IsServer) return;
            if (_inputManager == null) _inputManager = GetComponent<CarInputManagerLive>();
            if (_carState == null) _carState = GetComponent<CarState>();
            if (_carData == null) _carData = GetComponent<CarDataNetwork>();

            if (_inputManager == null || !_inputManager.IsSimulated || _inputManager.MotionLocked || _inputManager.IsDrivingLocked) return;
            if (_carState != null && (!_carState.IsActive || _carState.IsHoldingAtStartLine)) return;

            string sessionName = ResolveSessionName();
            string resolvedVid = ResolveVid();
            if (string.IsNullOrEmpty(sessionName) || string.IsNullOrEmpty(resolvedVid)) return;

            // Strictly ignore Ghost Cars
            if (CarState.IsGhostVehicle(resolvedVid, vehicleType: 1, objectName: name)) return;

            if (OuterBoundary == null || OuterBoundary.Length == 0) return;

            Vector2 currentPos = new Vector2(transform.localPosition.x, transform.localPosition.z);
            float sqrStep = (currentPos - _lastPosition).sqrMagnitude;
            if (sqrStep > maxValidStepDistanceMeters * maxValidStepDistanceMeters)
            {
                // Teleport / staging snap guard
                _lastPosition = currentPos;
                return;
            }

            double currentTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

            // 1. Evaluate Start Line Crossing with cooldown guard
            if (StartLine != null && StartLine.Length >= 2)
            {
                if (sqrStep > 0.000004f
                    && (currentTimestamp - _lastLapCrossTime) >= lapCrossCooldownSeconds
                    && LineIntersects(_lastPosition, currentPos, StartLine[0], StartLine[1]))
                {
                    _lapCount++;
                    _lastLapCrossTime = currentTimestamp;
                    PublishLapCross(sessionName, resolvedVid, currentTimestamp);
                }
            }

            // 2. Evaluate Boundaries (Center Point for Off-Track)
            bool isOffTrack = !IsPointInDrivableArea(currentPos);
            bool isOverlapping = false;

            // 3. Evaluate Footprint (4 Corners for Overlap)
            if (!isOffTrack)
            {
                Vector2[] corners = GetCarCorners();
                foreach (Vector2 corner in corners)
                {
                    if (!IsPointInDrivableArea(corner))
                    {
                        isOverlapping = true;
                        break;
                    }
                }
            }

            // 4. Publish Violations
            if (isOffTrack || isOverlapping)
            {
                PublishVRaceState(sessionName, resolvedVid, isOffTrack, isOverlapping, currentTimestamp);
            }

            _lastPosition = currentPos;
        }

        private string ResolveSessionName()
        {
            if (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid
                && !string.IsNullOrWhiteSpace(Runner.SessionInfo.Name))
            {
                RaceId = Runner.SessionInfo.Name.Trim().ToLowerInvariant();
            }

            return string.IsNullOrWhiteSpace(RaceId) ? string.Empty : RaceId.Trim().ToLowerInvariant();
        }

        private string ResolveVid()
        {
            if (_carData != null && !string.IsNullOrWhiteSpace(_carData.Vid))
            {
                Vid = _carData.Vid.Trim();
            }

            return string.IsNullOrWhiteSpace(Vid) ? string.Empty : Vid.Trim();
        }

        // --- CORE GEOMETRY MATH (Replacing Shapely) ---

        private bool IsPointInDrivableArea(Vector2 point)
        {
            return IsPointInPolygon(point, OuterBoundary) && !IsPointInPolygon(point, InnerBoundary);
        }

        private bool IsPointInPolygon(Vector2 p, Vector2[] polygon)
        {
            bool isInside = false;
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            {
                if (((polygon[i].y > p.y) != (polygon[j].y > p.y)) &&
                    (p.x < (polygon[j].x - polygon[i].x) * (p.y - polygon[i].y) / (polygon[j].y - polygon[i].y) + polygon[i].x))
                {
                    isInside = !isInside;
                }
            }
            return isInside;
        }

        private bool LineIntersects(Vector2 p1, Vector2 p2, Vector2 p3, Vector2 p4)
        {
            float denominator = ((p1.x - p2.x) * (p3.y - p4.y)) - ((p1.y - p2.y) * (p3.x - p4.x));
            if (Mathf.Abs(denominator) < 0.001f) return false;

            float t = (((p1.x - p3.x) * (p3.y - p4.y)) - ((p1.y - p3.y) * (p3.x - p4.x))) / denominator;
            float u = -(((p1.x - p2.x) * (p1.y - p3.y)) - ((p1.y - p2.y) * (p1.x - p3.x))) / denominator;

            return (t >= 0f && t <= 1f && u >= 0f && u <= 1f);
        }

        private Vector2[] GetCarCorners()
        {
            float hw = CarWidth / 2f;
            float hl = CarLength / 2f;

            Vector3[] localCorners =
            {
                new Vector3(-hw, 0, -hl),
                new Vector3(hw, 0, -hl),
                new Vector3(hw, 0, hl),
                new Vector3(-hw, 0, hl)
            };

            Vector2[] worldCorners = new Vector2[4];
            for (int i = 0; i < 4; i++)
            {
                Vector3 worldPos = transform.TransformPoint(localCorners[i]);
                worldCorners[i] = new Vector2(worldPos.x, worldPos.z);
            }
            return worldCorners;
        }

        // --- SERVER-ONLY MQTT PUBLISHERS ---

        private void PublishLapCross(string sessionName, string vid, double timestamp)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null || mqtt.client == null || !mqtt.client.IsConnected) return;

            LapCrossPayload payload = new LapCrossPayload
            {
                type = 1,
                vid = vid,
                race_id = sessionName,
                room_name = sessionName,
                timestamp = timestamp,
                lap_num = _lapCount
            };

            string jsonString = JsonUtility.ToJson(payload);
            byte[] bytes = Encoding.UTF8.GetBytes(jsonString);

            mqtt.client.Publish($"car/lap_cross/{sessionName}/{vid}", bytes);
            mqtt.client.Publish($"race/{sessionName}/lap_event", bytes);
            Debug.Log($"[HowIGetBetter-Server] Published SimCar lap crossing | session={sessionName} | vid={vid} | type=1 | lap_num={_lapCount}");
#endif
        }

        private void PublishVRaceState(string sessionName, string vid, bool offTrack, bool overlap, double timestamp)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            var mqtt = M2MqttUnityClientNetwork.Instance;
            if (mqtt == null || mqtt.client == null || !mqtt.client.IsConnected) return;

            VRaceStatePayload payload = new VRaceStatePayload
            {
                type = 1,
                vid = vid,
                room_name = sessionName,
                offtrackFlag = offTrack,
                overlapFlag = overlap,
                timestamp = timestamp
            };

            string jsonString = JsonUtility.ToJson(payload);
            byte[] bytes = Encoding.UTF8.GetBytes(jsonString);
            mqtt.client.Publish($"car/vracestate/{vid}", bytes);
#endif
        }
    }
}
