using System;
using System.Collections.Generic;
using UnityEngine;

namespace Racing.DSI
{
    /// <summary>
    /// Tracks per-racer, per-lap Driver Skill Index (DSI) scores and optional telemetry sub-metrics.
    /// Emits live update events so HUD or World-Space visualizations refresh automatically as laps complete.
    /// </summary>
    [DisallowMultipleComponent]
    public class RacerLapDsiTracker : MonoBehaviour
    {
        public static RacerLapDsiTracker Instance { get; private set; }

        [Header("Tracker Settings")]
        [Tooltip("When enabled, sets static Instance on Awake if none is assigned.")]
        [SerializeField] private bool registerAsSingleton = true;

        [Tooltip("Emit structured [RacerLapDsiTracker] console logs when laps are recorded.")]
        [SerializeField] private bool verboseLogging = false;

        private readonly Dictionary<string, RacerDsiRecord> _recordsByRacerId =
            new Dictionary<string, RacerDsiRecord>(StringComparer.OrdinalIgnoreCase);

        private readonly List<RacerDsiRecord> _orderedRecords = new List<RacerDsiRecord>();
        private int _nextRegistrationOrder;

        public event Action<RacerDsiRecord, LapDsiEntry> OnLapDsiRecorded;
        public event Action OnTrackerCleared;

        public int RacerCount => _orderedRecords.Count;
        public int MaxRecordedLap { get; private set; }
        public IReadOnlyList<RacerDsiRecord> Racers => _orderedRecords;

        private void Awake()
        {
            if (registerAsSingleton && Instance == null)
            {
                Instance = this;
            }
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        /// <summary>
        /// Registers or updates a racer's display name before their first lap completes.
        /// </summary>
        public RacerDsiRecord RegisterRacer(string racerId, string displayName = null)
        {
            if (string.IsNullOrWhiteSpace(racerId))
            {
                Debug.LogWarning("[RacerLapDsiTracker] Ignored RegisterRacer call with empty racerId.");
                return null;
            }

            string normalizedId = racerId.Trim();
            if (!_recordsByRacerId.TryGetValue(normalizedId, out var record))
            {
                record = new RacerDsiRecord(normalizedId, displayName, _nextRegistrationOrder++);
                _recordsByRacerId[normalizedId] = record;
                _orderedRecords.Add(record);
            }
            else if (!string.IsNullOrWhiteSpace(displayName))
            {
                record.displayName = displayName.Trim();
            }

            return record;
        }

        /// <summary>
        /// Records or updates a single lap's DSI score (0..100) and optional sub-metrics for a racer.
        /// </summary>
        public LapDsiEntry RecordLapDsi(
            string racerId,
            int lapNumber,
            float dsiScore,
            string displayName = null,
            DsiSubMetrics subMetrics = default,
            float lapTimeSeconds = 0f,
            double? timestampOverride = null)
        {
            if (string.IsNullOrWhiteSpace(racerId))
            {
                Debug.LogWarning("[RacerLapDsiTracker] Ignored RecordLapDsi call with empty racerId.");
                return null;
            }

            int validLap = Mathf.Max(1, lapNumber);
            var record = RegisterRacer(racerId, displayName);
            double recordedAt = timestampOverride ?? Time.realtimeSinceStartupAsDouble;

            var entry = new LapDsiEntry(
                record.racerId,
                validLap,
                dsiScore,
                record.displayName,
                subMetrics,
                lapTimeSeconds,
                recordedAt);

            record.UpsertLap(entry);
            if (validLap > MaxRecordedLap)
            {
                MaxRecordedLap = validLap;
            }

            if (verboseLogging)
            {
                string deltaStr = record.HasLapDelta ? $"{record.LatestLapDelta:+0.0;-0.0;0.0}" : "--";
                Debug.Log(
                    $"[RacerLapDsiTracker] racer={record.racerId} ({record.displayName}) | lap={validLap} | dsi={entry.dsiScore:F1} | avg={record.AverageDsi:F1} | delta={deltaStr}");
            }

            OnLapDsiRecorded?.Invoke(record, entry);
            return entry;
        }

        /// <summary>
        /// Convenience overload for recording lap DSI using explicit optional sub-metrics.
        /// </summary>
        public LapDsiEntry RecordLapDsi(
            string racerId,
            int lapNumber,
            float dsiScore,
            float spatialError,
            float smoothnessJerk,
            float reactionLagMs,
            float velocityDelta,
            string displayName = null,
            float lapTimeSeconds = 0f)
        {
            var metrics = new DsiSubMetrics(spatialError, smoothnessJerk, reactionLagMs, velocityDelta);
            return RecordLapDsi(racerId, lapNumber, dsiScore, displayName, metrics, lapTimeSeconds);
        }

        /// <summary>
        /// Parses a JSON payload matching <see cref="DsiLapPayloadJson"/> and records the lap DSI entry.
        /// </summary>
        public LapDsiEntry RecordLapDsiFromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                Debug.LogWarning("[RacerLapDsiTracker] Ignored empty JSON payload.");
                return null;
            }

            try
            {
                var payload = JsonUtility.FromJson<DsiLapPayloadJson>(json);
                if (string.IsNullOrWhiteSpace(payload.racer_id))
                {
                    Debug.LogWarning("[RacerLapDsiTracker] JSON payload missing racer_id.");
                    return null;
                }

                DsiSubMetrics metrics = default;
                bool hasAnyMetric = payload.has_sub_metrics
                    || Mathf.Abs(payload.spatial_error) > 0.0001f
                    || Mathf.Abs(payload.smoothness_jerk) > 0.0001f
                    || Mathf.Abs(payload.reaction_lag_ms) > 0.0001f
                    || Mathf.Abs(payload.velocity_delta) > 0.0001f;

                if (hasAnyMetric)
                {
                    metrics = new DsiSubMetrics(
                        payload.spatial_error,
                        payload.smoothness_jerk,
                        payload.reaction_lag_ms,
                        payload.velocity_delta);
                }

                return RecordLapDsi(
                    payload.racer_id,
                    payload.lap,
                    payload.dsi,
                    payload.display_name,
                    metrics,
                    payload.lap_time_seconds);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[RacerLapDsiTracker] Failed to parse DSI JSON payload: {ex.Message}");
                return null;
            }
        }

        public bool TryGetRacer(string racerId, out RacerDsiRecord record)
        {
            if (string.IsNullOrWhiteSpace(racerId))
            {
                record = null;
                return false;
            }

            return _recordsByRacerId.TryGetValue(racerId.Trim(), out record);
        }

        public List<RacerDsiRecord> GetSortedRacers(DsiSortMode sortMode)
        {
            var sorted = new List<RacerDsiRecord>(_orderedRecords);
            switch (sortMode)
            {
                case DsiSortMode.LatestDsiDescending:
                    sorted.Sort((a, b) =>
                    {
                        int cmp = b.LatestDsi.CompareTo(a.LatestDsi);
                        return cmp != 0 ? cmp : a.registrationOrder.CompareTo(b.registrationOrder);
                    });
                    break;

                case DsiSortMode.AverageDsiDescending:
                    sorted.Sort((a, b) =>
                    {
                        int cmp = b.AverageDsi.CompareTo(a.AverageDsi);
                        return cmp != 0 ? cmp : a.registrationOrder.CompareTo(b.registrationOrder);
                    });
                    break;

                case DsiSortMode.RegistrationOrder:
                default:
                    sorted.Sort((a, b) => a.registrationOrder.CompareTo(b.registrationOrder));
                    break;
            }

            return sorted;
        }

        public void ClearAll()
        {
            _recordsByRacerId.Clear();
            _orderedRecords.Clear();
            _nextRegistrationOrder = 0;
            MaxRecordedLap = 0;
            OnTrackerCleared?.Invoke();
        }

        [ContextMenu("DSI Debug / Push Quick Sample (3 Racers x 3 Laps)")]
        public void PushQuickSampleData()
        {
            ClearAll();
            RecordLapDsi("car_01", 1, 82.4f, 0.19f, 0.84f, 84f, -0.35f, "APEX_01", 14.82f);
            RecordLapDsi("car_02", 1, 78.6f, 0.25f, 0.79f, 96f, -0.52f, "VORTEX_07", 15.14f);
            RecordLapDsi("car_03", 1, 71.2f, 0.34f, 0.71f, 118f, -0.88f, "NOVA_12", 15.63f);

            RecordLapDsi("car_01", 2, 86.1f, 0.14f, 0.89f, 72f, -0.18f, "APEX_01", 14.41f);
            RecordLapDsi("car_02", 2, 81.9f, 0.21f, 0.83f, 88f, -0.30f, "VORTEX_07", 14.89f);
            RecordLapDsi("car_03", 2, 68.5f, 0.39f, 0.67f, 126f, -1.04f, "NOVA_12", 15.91f);

            RecordLapDsi("car_01", 3, 91.3f, 0.10f, 0.94f, 61f, +0.12f, "APEX_01", 14.08f);
            RecordLapDsi("car_02", 3, 85.4f, 0.16f, 0.87f, 79f, -0.11f, "VORTEX_07", 14.56f);
            RecordLapDsi("car_03", 3, 74.8f, 0.28f, 0.76f, 105f, -0.61f, "NOVA_12", 15.27f);
        }

        [ContextMenu("DSI Debug / Clear All")]
        public void ClearAllContextMenu()
        {
            ClearAll();
        }
    }
}
