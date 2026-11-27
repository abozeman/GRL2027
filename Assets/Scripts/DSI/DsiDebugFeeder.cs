using System;
using UnityEngine;

namespace Racing.DSI
{
    /// <summary>
    /// Test and debug helper for pushing either realistic live lap-by-lap DSI updates
    /// or instant multi-racer sample snapshots into a <see cref="RacerLapDsiTracker"/>.
    /// </summary>
    public class DsiDebugFeeder : MonoBehaviour
    {
        [Serializable]
        public struct SampleRacerProfile
        {
            public string racerId;
            public string displayName;
            [Range(30f, 98f)] public float baseDsi;
            public float trendPerLap;
            public float baseSpatialError;
            public float baseSmoothnessJerk;
            public float baseReactionLagMs;
            public float baseVelocityDelta;
        }

        [Header("Target Tracker")]
        [SerializeField] private RacerLapDsiTracker tracker;
        [SerializeField] private bool autoFindTracker = true;

        [Header("Live Simulation Playback")]
        [Tooltip("Automatically stream simulated lap completions when entering Play Mode.")]
        [SerializeField] private bool autoStreamOnStart = false;

        [Tooltip("Push Lap 1 for all racers immediately before streaming subsequent laps.")]
        [SerializeField] private bool seedLapOneImmediately = true;

        [SerializeField, Min(0.15f)] private float secondsBetweenUpdates = 1.1f;
        [SerializeField, Min(1)] private int maxSimulatedLaps = 5;
        [SerializeField] private int deterministicSeed = 2027;

        [Header("Sample Racer Roster")]
        [SerializeField]
        private SampleRacerProfile[] sampleRacers =
        {
            new SampleRacerProfile
            {
                racerId = "car_01",
                displayName = "APEX_01",
                baseDsi = 83.2f,
                trendPerLap = +2.4f,
                baseSpatialError = 0.18f,
                baseSmoothnessJerk = 0.85f,
                baseReactionLagMs = 78f,
                baseVelocityDelta = -0.22f
            },
            new SampleRacerProfile
            {
                racerId = "car_02",
                displayName = "VORTEX_07",
                baseDsi = 79.4f,
                trendPerLap = +1.8f,
                baseSpatialError = 0.24f,
                baseSmoothnessJerk = 0.79f,
                baseReactionLagMs = 92f,
                baseVelocityDelta = -0.40f
            },
            new SampleRacerProfile
            {
                racerId = "car_03",
                displayName = "NOVA_12",
                baseDsi = 72.5f,
                trendPerLap = -1.1f,
                baseSpatialError = 0.31f,
                baseSmoothnessJerk = 0.72f,
                baseReactionLagMs = 112f,
                baseVelocityDelta = -0.75f
            },
            new SampleRacerProfile
            {
                racerId = "car_04",
                displayName = "KINETIC_99",
                baseDsi = 65.8f,
                trendPerLap = +3.1f,
                baseSpatialError = 0.38f,
                baseSmoothnessJerk = 0.66f,
                baseReactionLagMs = 124f,
                baseVelocityDelta = -0.95f
            }
        };

        [Header("Manual Single-Entry Push")]
        [SerializeField] private string manualRacerId = "car_01";
        [SerializeField] private string manualDisplayName = "APEX_01";
        [SerializeField, Min(1)] private int manualLapNumber = 1;
        [SerializeField, Range(0f, 100f)] private float manualDsiScore = 88.5f;
        [SerializeField] private float manualSpatialError = 0.12f;
        [SerializeField] private float manualSmoothnessJerk = 0.91f;
        [SerializeField] private float manualReactionLagMs = 64f;
        [SerializeField] private float manualVelocityDelta = 0.08f;

        private System.Random _rng;
        private int _currentSimLap = 1;
        private int _currentSimRacerIndex;
        private float _timer;
        private bool _isStreaming;

        public bool IsStreaming => _isStreaming;

        private void Awake()
        {
            ResolveTracker();
            ResetSimulationCursor();
        }

        private void Start()
        {
            if (autoStreamOnStart)
            {
                StartLiveSimulation();
            }
        }

        private void Update()
        {
            if (!_isStreaming) return;

            _timer += Time.deltaTime;
            if (_timer >= secondsBetweenUpdates)
            {
                _timer = 0f;
                if (!PushNextSimulatedLap())
                {
                    _isStreaming = false;
                }
            }
        }

        [ContextMenu("DSI Debug / Start Live Lap Stream")]
        public void StartLiveSimulation()
        {
            ResolveTracker();
            if (tracker == null || sampleRacers == null || sampleRacers.Length == 0) return;

            tracker.ClearAll();
            ResetSimulationCursor();

            if (seedLapOneImmediately)
            {
                for (int i = 0; i < sampleRacers.Length; i++)
                {
                    PushSimulatedEntry(sampleRacers[i], 1);
                }

                _currentSimLap = 2;
                _currentSimRacerIndex = 0;
            }

            _timer = 0f;
            _isStreaming = _currentSimLap <= maxSimulatedLaps;
        }

        [ContextMenu("DSI Debug / Push Full Sample Race")]
        public void PushFullSampleSnapshot()
        {
            ResolveTracker();
            if (tracker == null || sampleRacers == null || sampleRacers.Length == 0) return;

            _isStreaming = false;
            tracker.ClearAll();
            ResetSimulationCursor();

            int lapsToPush = Mathf.Max(1, maxSimulatedLaps);
            for (int lap = 1; lap <= lapsToPush; lap++)
            {
                for (int i = 0; i < sampleRacers.Length; i++)
                {
                    PushSimulatedEntry(sampleRacers[i], lap);
                }
            }

            _currentSimLap = lapsToPush + 1;
            _currentSimRacerIndex = 0;
        }

        [ContextMenu("DSI Debug / Push Next Live Lap Entry")]
        public bool PushNextSimulatedLap()
        {
            ResolveTracker();
            if (tracker == null || sampleRacers == null || sampleRacers.Length == 0) return false;
            if (_currentSimLap > maxSimulatedLaps) return false;

            if (_rng == null) _rng = new System.Random(deterministicSeed);

            var profile = sampleRacers[_currentSimRacerIndex];
            PushSimulatedEntry(profile, _currentSimLap);

            _currentSimRacerIndex++;
            if (_currentSimRacerIndex >= sampleRacers.Length)
            {
                _currentSimRacerIndex = 0;
                _currentSimLap++;
            }

            return _currentSimLap <= maxSimulatedLaps;
        }

        [ContextMenu("DSI Debug / Push Manual Inspector Entry")]
        public LapDsiEntry PushManualEntry()
        {
            ResolveTracker();
            if (tracker == null) return null;

            return tracker.RecordLapDsi(
                manualRacerId,
                manualLapNumber,
                manualDsiScore,
                manualSpatialError,
                manualSmoothnessJerk,
                manualReactionLagMs,
                manualVelocityDelta,
                manualDisplayName);
        }

        [ContextMenu("DSI Debug / Clear Tracker")]
        public void ClearTracker()
        {
            ResolveTracker();
            _isStreaming = false;
            ResetSimulationCursor();
            if (tracker != null) tracker.ClearAll();
        }

        private void PushSimulatedEntry(SampleRacerProfile profile, int lapNumber)
        {
            if (_rng == null) _rng = new System.Random(deterministicSeed);

            float jitter = (float)(_rng.NextDouble() * 4.4 - 2.2);
            int lapOffset = lapNumber - 1;
            float score = Mathf.Clamp(profile.baseDsi + profile.trendPerLap * lapOffset + jitter, 35f, 99.5f);

            float improvementFactor = Mathf.Clamp01((score - 50f) / 50f);
            float spatialErr = Mathf.Max(0.05f, profile.baseSpatialError - 0.025f * lapOffset + (float)(_rng.NextDouble() * 0.05 - 0.025));
            float smoothness = Mathf.Clamp(profile.baseSmoothnessJerk + 0.02f * lapOffset + (float)(_rng.NextDouble() * 0.06 - 0.03), 0.4f, 0.99f);
            float lagMs = Mathf.Max(42f, profile.baseReactionLagMs - 4.5f * lapOffset + (float)(_rng.NextDouble() * 10.0 - 5.0));
            float velDelta = profile.baseVelocityDelta + 0.14f * lapOffset + (float)(_rng.NextDouble() * 0.18 - 0.09);
            float lapTime = Mathf.Max(11.5f, 16.2f - improvementFactor * 2.4f + (float)(_rng.NextDouble() * 0.35 - 0.15));

            tracker.RecordLapDsi(
                profile.racerId,
                lapNumber,
                score,
                spatialErr,
                smoothness,
                lagMs,
                velDelta,
                profile.displayName,
                lapTime);
        }

        private void ResetSimulationCursor()
        {
            _rng = new System.Random(deterministicSeed);
            _currentSimLap = 1;
            _currentSimRacerIndex = 0;
            _timer = 0f;
        }

        private void ResolveTracker()
        {
            if (tracker != null || !autoFindTracker) return;
            tracker = GetComponent<RacerLapDsiTracker>();
            if (tracker == null) tracker = GetComponentInParent<RacerLapDsiTracker>();
            if (tracker == null) tracker = RacerLapDsiTracker.Instance;
            if (tracker == null) tracker = FindAnyObjectByType<RacerLapDsiTracker>();
        }
    }
}
