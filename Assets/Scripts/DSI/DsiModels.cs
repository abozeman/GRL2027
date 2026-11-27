using System;
using System.Collections.Generic;
using UnityEngine;

namespace Racing.DSI
{
    /// <summary>
    /// Optional telemetry sub-metrics contributing to a lap's Driver Skill Index (DSI) score.
    /// </summary>
    [Serializable]
    public struct DsiSubMetrics
    {
        [Tooltip("Whether any sub-metric values were populated for this lap.")]
        public bool hasMetrics;

        [Tooltip("Spatial path error relative to the optimal racing line (meters; lower is better).")]
        public float spatialError;

        [Tooltip("Steering/trajectory smoothness or jerk metric (e.g., normalized 0-1 or m/s^3).")]
        public float smoothnessJerk;

        [Tooltip("Driver reaction lag in milliseconds (lower is better).")]
        public float reactionLagMs;

        [Tooltip("Velocity delta relative to target/reference pace (m/s).")]
        public float velocityDelta;

        public DsiSubMetrics(float spatialError, float smoothnessJerk, float reactionLagMs, float velocityDelta)
        {
            hasMetrics = true;
            this.spatialError = spatialError;
            this.smoothnessJerk = smoothnessJerk;
            this.reactionLagMs = reactionLagMs;
            this.velocityDelta = velocityDelta;
        }

        public string ToCompactString()
        {
            if (!hasMetrics) return string.Empty;
            string velSign = velocityDelta >= 0f ? "+" : string.Empty;
            return $"Err {spatialError:F2}m | Jerk {smoothnessJerk:F2} | Lag {reactionLagMs:F0}ms | dV {velSign}{velocityDelta:F2}";
        }
    }

    /// <summary>
    /// Immutable-style record of a single racer's DSI result on a specific lap.
    /// </summary>
    [Serializable]
    public class LapDsiEntry
    {
        public string racerId;
        public string displayName;
        public int lapNumber;
        public float dsiScore;
        public float lapTimeSeconds;
        public DsiSubMetrics subMetrics;
        public double recordedAtTime;
        public float? deltaFromPreviousLap;

        public LapDsiEntry() { }

        public LapDsiEntry(
            string racerId,
            int lapNumber,
            float dsiScore,
            string displayName = null,
            DsiSubMetrics subMetrics = default,
            float lapTimeSeconds = 0f,
            double recordedAtTime = 0.0)
        {
            this.racerId = racerId;
            this.displayName = string.IsNullOrEmpty(displayName) ? racerId : displayName;
            this.lapNumber = Mathf.Max(1, lapNumber);
            this.dsiScore = Mathf.Clamp(dsiScore, 0f, 100f);
            this.subMetrics = subMetrics;
            this.lapTimeSeconds = Mathf.Max(0f, lapTimeSeconds);
            this.recordedAtTime = recordedAtTime;
        }
    }

    /// <summary>
    /// Aggregated per-racer DSI history across all recorded laps, including latest, average, best, and delta.
    /// </summary>
    [Serializable]
    public class RacerDsiRecord
    {
        public string racerId;
        public string displayName;
        public int registrationOrder;

        [SerializeField] private List<LapDsiEntry> laps = new List<LapDsiEntry>();

        public IReadOnlyList<LapDsiEntry> Laps => laps;
        public int LapCount => laps.Count;
        public int LatestLapNumber => laps.Count > 0 ? laps[laps.Count - 1].lapNumber : 0;
        public float LatestDsi { get; private set; }
        public float AverageDsi { get; private set; }
        public float BestDsi { get; private set; }
        public bool HasLapDelta { get; private set; }
        public float LatestLapDelta { get; private set; }
        public DsiSubMetrics LatestSubMetrics => laps.Count > 0 ? laps[laps.Count - 1].subMetrics : default;

        public RacerDsiRecord(string racerId, string displayName, int registrationOrder)
        {
            this.racerId = racerId;
            this.displayName = string.IsNullOrEmpty(displayName) ? racerId : displayName;
            this.registrationOrder = registrationOrder;
        }

        public LapDsiEntry UpsertLap(LapDsiEntry entry)
        {
            if (entry == null) return null;

            if (!string.IsNullOrEmpty(entry.displayName))
                displayName = entry.displayName;

            int existingIndex = -1;
            for (int i = 0; i < laps.Count; i++)
            {
                if (laps[i].lapNumber == entry.lapNumber)
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                laps[existingIndex] = entry;
            }
            else
            {
                laps.Add(entry);
                laps.Sort((a, b) => a.lapNumber.CompareTo(b.lapNumber));
            }

            RecalculateStats();
            return entry;
        }

        public bool TryGetLap(int lapNumber, out LapDsiEntry entry)
        {
            for (int i = 0; i < laps.Count; i++)
            {
                if (laps[i].lapNumber == lapNumber)
                {
                    entry = laps[i];
                    return true;
                }
            }

            entry = null;
            return false;
        }

        private void RecalculateStats()
        {
            if (laps.Count == 0)
            {
                LatestDsi = 0f;
                AverageDsi = 0f;
                BestDsi = 0f;
                HasLapDelta = false;
                LatestLapDelta = 0f;
                return;
            }

            float sum = 0f;
            float best = float.MinValue;

            for (int i = 0; i < laps.Count; i++)
            {
                var lap = laps[i];
                sum += lap.dsiScore;
                if (lap.dsiScore > best) best = lap.dsiScore;
                lap.deltaFromPreviousLap = i > 0 ? lap.dsiScore - laps[i - 1].dsiScore : (float?)null;
            }

            AverageDsi = sum / laps.Count;
            BestDsi = best;
            LatestDsi = laps[laps.Count - 1].dsiScore;

            if (laps.Count >= 2)
            {
                HasLapDelta = true;
                LatestLapDelta = laps[laps.Count - 1].dsiScore - laps[laps.Count - 2].dsiScore;
            }
            else
            {
                HasLapDelta = false;
                LatestLapDelta = 0f;
            }
        }
    }

    /// <summary>
    /// Flat JSON DTO for ingesting per-lap DSI updates from MQTT, REST APIs, or test tools.
    /// </summary>
    [Serializable]
    public struct DsiLapPayloadJson
    {
        public string racer_id;
        public string display_name;
        public int lap;
        public float dsi;
        public float lap_time_seconds;
        public bool has_sub_metrics;
        public float spatial_error;
        public float smoothness_jerk;
        public float reaction_lag_ms;
        public float velocity_delta;
    }

    public enum DsiSortMode
    {
        LatestDsiDescending = 0,
        AverageDsiDescending = 1,
        RegistrationOrder = 2
    }
}
