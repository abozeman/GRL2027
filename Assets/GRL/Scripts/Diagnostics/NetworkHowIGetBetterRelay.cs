using System;
using System.Collections.Concurrent;
using Fusion;
using UnityEngine;

namespace GRL.Diagnostics
{
    /// <summary>
    /// Compact, packet-safe diagnostic payload shared across Photon Fusion Server, Quest Client (GRL2027),
    /// and WebXR Client (GRL2027WebXR) for live per-lap DSI updates and the post-run "How I Get Better" transition.
    /// Zero MQTT, OVR, MRUK, or OpenXR dependencies.
    /// </summary>
    [Serializable]
    public class HowIGetBetterPayload
    {
        public string vid = string.Empty;
        public string displayName = "SIM_DRIVER";

        [Range(0f, 100f)]
        public float dsi;
        public int lapNumber = 1;
        public int targetLaps;
        public bool isRunComplete;
        public float[] perLapDsi;

        public float spatialErrorCm;
        public float meanJerk;
        public float reactionLagMs;
        public float apexDeltaMps;

        public int worstFrameIdx = -1;
        public Vector2 worstTrackPos;

        public string topFactor = string.Empty;
        public string calloutTitle = string.Empty;
        public string calloutDetail = string.Empty;

        // Optional client-local trajectory overlay arrays (never sent over compact Fusion RPC)
        public Vector3[] ghostPoints;
        public Vector3[] playerPoints;
        public bool pointsAreTrackLocal = true;
        public float sampleRateHz = 30f;

        /// <summary>
        /// Resolves worstFrameIdx from local trajectory arrays when worstFrameIdx &lt; 0 or out of range.
        /// </summary>
        public int ResolveWorstFrameIndex(out float maxDivergenceMeters)
        {
            maxDivergenceMeters = Mathf.Max(0f, spatialErrorCm) * 0.01f;

            if (ghostPoints == null || playerPoints == null)
            {
                return Mathf.Max(0, worstFrameIdx);
            }

            int count = Mathf.Min(ghostPoints.Length, playerPoints.Length);
            if (count <= 0)
            {
                return Mathf.Max(0, worstFrameIdx);
            }

            if (worstFrameIdx >= 0 && worstFrameIdx < count)
            {
                maxDivergenceMeters = Vector3.Distance(ghostPoints[worstFrameIdx], playerPoints[worstFrameIdx]);
                return worstFrameIdx;
            }

            int bestIdx = 0;
            float bestDistSq = -1f;
            for (int i = 0; i < count; i++)
            {
                float distSq = (ghostPoints[i] - playerPoints[i]).sqrMagnitude;
                if (distSq > bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIdx = i;
                }
            }

            worstFrameIdx = bestIdx;
            maxDivergenceMeters = bestDistSq > 0f ? Mathf.Sqrt(bestDistSq) : 0f;
            return bestIdx;
        }

        /// <summary>
        /// Computes DSI delta relative to the previous lap in perLapDsi (e.g., +4.8 vs Lap 1).
        /// </summary>
        public bool TryGetPriorLapDelta(out float delta, out int priorLapNumber)
        {
            delta = 0f;
            priorLapNumber = 0;

            if (perLapDsi == null || perLapDsi.Length < 2)
            {
                return false;
            }

            int currentIdx = (lapNumber >= 1 && lapNumber <= perLapDsi.Length)
                ? lapNumber - 1
                : perLapDsi.Length - 1;

            if (currentIdx <= 0)
            {
                return false;
            }

            delta = perLapDsi[currentIdx] - perLapDsi[currentIdx - 1];
            priorLapNumber = currentIdx;
            return true;
        }
    }

    /// <summary>
    /// 100% pure Photon Fusion NetworkBehaviour relay for live Simulation Car (SimCar) per-lap DSI updates
    /// and the post-run "How I Get Better" transition.
    ///
    /// ZERO M2MqttUnity, OVR, MRUK, or OpenXR dependencies so GRL2027 and GRL2027WebXR can share
    /// the exact binary Photon Fusion Network Contract byte-for-byte.
    /// </summary>
    public class NetworkHowIGetBetterRelay : NetworkBehaviour
    {
        public const int MaxPerLapHistoryCount = 16;
        private const int MaxVidLength = 64;
        private const int MaxShortLabelLength = 64;
        private const int MaxDetailLength = 256;

        [Networked] public int DiagnosticSequence { get; set; }
        [Networked] public NetworkBool IsRunComplete { get; set; }
        [Networked] public float LatestDsi { get; set; }
        [Networked] public int LatestLapNumber { get; set; }
        [Networked] public int TargetLaps { get; set; }
        [Networked] public float LatestSpatialErrorCm { get; set; }
        [Networked] public float LatestMeanJerk { get; set; }
        [Networked] public float LatestReactionLagMs { get; set; }
        [Networked] public float LatestApexDeltaMps { get; set; }
        [Networked] public int LatestWorstFrameIdx { get; set; }
        [Networked] public Vector2 LatestWorstTrackPos { get; set; }
        [Networked] public int PerLapDsiCount { get; set; }

        [Networked, Capacity(MaxPerLapHistoryCount)]
        public NetworkArray<float> PerLapDsiHistory => default;

        /// <summary>
        /// Client-only (!Runner.IsServer) event fired on intermediate per-lap DSI updates during the run.
        /// </summary>
        public event Action<HowIGetBetterPayload> OnLapDsiUpdated;

        /// <summary>
        /// Static client-only event fired on intermediate per-lap DSI updates from any relay instance.
        /// </summary>
        public static event Action<NetworkHowIGetBetterRelay, HowIGetBetterPayload> OnAnyLapDsiUpdated;

        /// <summary>
        /// Client-only (!Runner.IsServer) event fired immediately when the active SimCar completes
        /// its final target lap / receives the final Hub evaluation to enter "How I Get Better".
        /// </summary>
        public event Action<HowIGetBetterPayload> OnHowIGetBetterTriggered;

        /// <summary>
        /// Static client-only event fired when any relay triggers "How I Get Better".
        /// </summary>
        public static event Action<NetworkHowIGetBetterRelay, HowIGetBetterPayload> OnAnyHowIGetBetterTriggered;

        private struct QueuedDiagnostic
        {
            public HowIGetBetterPayload Payload;
            public bool TriggerPostRun;
        }

        private readonly ConcurrentQueue<QueuedDiagnostic> _serverOutboundQueue = new ConcurrentQueue<QueuedDiagnostic>();

        public override void Despawned(NetworkRunner runner, bool hasState)
        {
            while (_serverOutboundQueue.TryDequeue(out _)) { }
        }

        /// <summary>
        /// Thread-safe server-side entry point for live per-lap DSI updates during an active SimCar run.
        /// Flushes via Fusion Reliable RPC on the next FixedUpdateNetwork tick.
        /// </summary>
        public void BroadcastLapDsiUpdate(HowIGetBetterPayload payload)
        {
            if (payload == null) return;
            if (Runner == null || !Runner.IsServer) return;

            _serverOutboundQueue.Enqueue(new QueuedDiagnostic
            {
                Payload = payload,
                TriggerPostRun = false
            });
        }

        /// <summary>
        /// Thread-safe server-side entry point fired immediately when the active SimCar completes
        /// its final target lap / receives the final Hub evaluation.
        /// </summary>
        public void TriggerHowIGetBetter(HowIGetBetterPayload payload)
        {
            if (payload == null) return;
            if (Runner == null || !Runner.IsServer) return;

            payload.isRunComplete = true;
            _serverOutboundQueue.Enqueue(new QueuedDiagnostic
            {
                Payload = payload,
                TriggerPostRun = true
            });
        }

        /// <summary>
        /// Reconstructs the latest replicated summary payload from [Networked] fields for late-joining clients.
        /// </summary>
        public bool TryGetLatestNetworkedPayload(out HowIGetBetterPayload payload)
        {
            payload = null;
            if (Object == null || !Object.IsValid || DiagnosticSequence <= 0)
            {
                return false;
            }

            int lapCount = Mathf.Clamp(PerLapDsiCount, 0, MaxPerLapHistoryCount);
            float[] perLap = new float[lapCount];
            for (int i = 0; i < lapCount; i++)
            {
                perLap[i] = PerLapDsiHistory.Get(i);
            }

            payload = new HowIGetBetterPayload
            {
                vid = string.Empty,
                displayName = "SIM_DRIVER",
                dsi = LatestDsi,
                lapNumber = Mathf.Max(1, LatestLapNumber),
                targetLaps = Mathf.Max(0, TargetLaps),
                isRunComplete = IsRunComplete,
                perLapDsi = perLap,
                spatialErrorCm = LatestSpatialErrorCm,
                meanJerk = LatestMeanJerk,
                reactionLagMs = LatestReactionLagMs,
                apexDeltaMps = LatestApexDeltaMps,
                worstFrameIdx = LatestWorstFrameIdx,
                worstTrackPos = LatestWorstTrackPos
            };
            return true;
        }

        public override void FixedUpdateNetwork()
        {
            if (Runner == null || !Runner.IsServer || Object == null || !Object.IsValid || !HasStateAuthority)
            {
                return;
            }

            while (_serverOutboundQueue.TryDequeue(out QueuedDiagnostic item))
            {
                HowIGetBetterPayload payload = item.Payload;
                if (payload == null) continue;

                float clampedDsi = Mathf.Clamp(payload.dsi, 0f, 100f);
                int validLap = Mathf.Max(1, payload.lapNumber);
                int validTargetLaps = Mathf.Max(0, payload.targetLaps);
                float[] clampedPerLap = ClampPerLapArray(payload.perLapDsi, clampedDsi);

                DiagnosticSequence++;
                IsRunComplete = item.TriggerPostRun || payload.isRunComplete;
                LatestDsi = clampedDsi;
                LatestLapNumber = validLap;
                TargetLaps = validTargetLaps;
                LatestSpatialErrorCm = Mathf.Max(0f, payload.spatialErrorCm);
                LatestMeanJerk = Mathf.Max(0f, payload.meanJerk);
                LatestReactionLagMs = Mathf.Max(0f, payload.reactionLagMs);
                LatestApexDeltaMps = payload.apexDeltaMps;
                LatestWorstFrameIdx = payload.worstFrameIdx;
                LatestWorstTrackPos = payload.worstTrackPos;
                PerLapDsiCount = clampedPerLap.Length;

                for (int i = 0; i < MaxPerLapHistoryCount; i++)
                {
                    PerLapDsiHistory.Set(i, i < clampedPerLap.Length ? clampedPerLap[i] : 0f);
                }

                string safeVid = ClampString(payload.vid, MaxVidLength);
                string safeName = ClampString(string.IsNullOrWhiteSpace(payload.displayName) ? safeVid : payload.displayName, MaxShortLabelLength);
                string safeTopFactor = ClampString(payload.topFactor, MaxShortLabelLength);
                string safeTitle = ClampString(payload.calloutTitle, MaxShortLabelLength);
                string safeDetail = ClampString(payload.calloutDetail, MaxDetailLength);

                if (item.TriggerPostRun)
                {
                    RPC_TriggerHowIGetBetter(
                        DiagnosticSequence,
                        safeVid,
                        safeName,
                        clampedDsi,
                        validLap,
                        validTargetLaps,
                        clampedPerLap,
                        LatestSpatialErrorCm,
                        LatestMeanJerk,
                        LatestReactionLagMs,
                        LatestApexDeltaMps,
                        LatestWorstFrameIdx,
                        LatestWorstTrackPos,
                        safeTopFactor,
                        safeTitle,
                        safeDetail,
                        true);
                }
                else
                {
                    RPC_BroadcastLapDsiUpdate(
                        DiagnosticSequence,
                        safeVid,
                        safeName,
                        clampedDsi,
                        validLap,
                        validTargetLaps,
                        clampedPerLap,
                        LatestSpatialErrorCm,
                        LatestMeanJerk,
                        LatestReactionLagMs,
                        LatestApexDeltaMps,
                        LatestWorstFrameIdx,
                        LatestWorstTrackPos,
                        safeTopFactor,
                        safeTitle,
                        safeDetail);
                }
            }
        }

        /// <summary>
        /// Compact Photon Fusion RPC for live per-lap DSI updates during an active SimCar run.
        /// Server and headless batch-mode instances immediately exit.
        /// </summary>
        [Rpc(RpcSources.StateAuthority, RpcTargets.All)]
        public void RPC_BroadcastLapDsiUpdate(
            int sequenceId,
            string vid,
            string displayName,
            float dsi,
            int lapNumber,
            int targetLaps,
            float[] perLapDsi,
            float spatialErrorCm,
            float meanJerk,
            float reactionLagMs,
            float apexDeltaMps,
            int worstFrameIdx,
            Vector2 worstTrackPos,
            string topFactor,
            string calloutTitle,
            string calloutDetail)
        {
            if (Runner == null || Runner.IsServer || Application.isBatchMode)
            {
                return;
            }

            HowIGetBetterPayload payload = BuildClientPayload(
                vid,
                displayName,
                dsi,
                lapNumber,
                targetLaps,
                perLapDsi,
                spatialErrorCm,
                meanJerk,
                reactionLagMs,
                apexDeltaMps,
                worstFrameIdx,
                worstTrackPos,
                topFactor,
                calloutTitle,
                calloutDetail,
                isRunComplete: false);

            Debug.Log(
                $"[NetworkHowIGetBetterRelay] Client received RPC_BroadcastLapDsiUpdate #{sequenceId} | vid={payload.vid} | lap={payload.lapNumber}/{payload.targetLaps} | dsi={payload.dsi:F1}");

            OnLapDsiUpdated?.Invoke(payload);
            OnAnyLapDsiUpdated?.Invoke(this, payload);
        }

        /// <summary>
        /// Compact Photon Fusion RPC fired immediately when the active SimCar finishes its final target lap
        /// / receives the final Hub evaluation, triggering the client "How I Get Better" transition.
        /// Server and headless batch-mode instances immediately exit.
        /// </summary>
        [Rpc(RpcSources.StateAuthority, RpcTargets.All)]
        public void RPC_TriggerHowIGetBetter(
            int sequenceId,
            string vid,
            string displayName,
            float dsi,
            int lapNumber,
            int targetLaps,
            float[] perLapDsi,
            float spatialErrorCm,
            float meanJerk,
            float reactionLagMs,
            float apexDeltaMps,
            int worstFrameIdx,
            Vector2 worstTrackPos,
            string topFactor,
            string calloutTitle,
            string calloutDetail,
            NetworkBool isRunComplete)
        {
            if (Runner == null || Runner.IsServer || Application.isBatchMode)
            {
                return;
            }

            HowIGetBetterPayload payload = BuildClientPayload(
                vid,
                displayName,
                dsi,
                lapNumber,
                targetLaps,
                perLapDsi,
                spatialErrorCm,
                meanJerk,
                reactionLagMs,
                apexDeltaMps,
                worstFrameIdx,
                worstTrackPos,
                topFactor,
                calloutTitle,
                calloutDetail,
                isRunComplete: isRunComplete);

            Debug.Log(
                $"[NetworkHowIGetBetterRelay] Client received RPC_TriggerHowIGetBetter #{sequenceId} | vid={payload.vid} | lap={payload.lapNumber}/{payload.targetLaps} | dsi={payload.dsi:F1} | worstIdx={payload.worstFrameIdx} | worstPos=({payload.worstTrackPos.x:F2},{payload.worstTrackPos.y:F2}) | final={payload.isRunComplete}");

            OnHowIGetBetterTriggered?.Invoke(payload);
            OnAnyHowIGetBetterTriggered?.Invoke(this, payload);
        }

        private static HowIGetBetterPayload BuildClientPayload(
            string vid,
            string displayName,
            float dsi,
            int lapNumber,
            int targetLaps,
            float[] perLapDsi,
            float spatialErrorCm,
            float meanJerk,
            float reactionLagMs,
            float apexDeltaMps,
            int worstFrameIdx,
            Vector2 worstTrackPos,
            string topFactor,
            string calloutTitle,
            string calloutDetail,
            bool isRunComplete)
        {
            float clampedDsi = Mathf.Clamp(dsi, 0f, 100f);
            return new HowIGetBetterPayload
            {
                vid = vid ?? string.Empty,
                displayName = string.IsNullOrWhiteSpace(displayName) ? (vid ?? "SIM_DRIVER") : displayName,
                dsi = clampedDsi,
                lapNumber = Mathf.Max(1, lapNumber),
                targetLaps = Mathf.Max(0, targetLaps),
                isRunComplete = isRunComplete,
                perLapDsi = (perLapDsi != null && perLapDsi.Length > 0) ? perLapDsi : new[] { clampedDsi },
                spatialErrorCm = Mathf.Max(0f, spatialErrorCm),
                meanJerk = Mathf.Max(0f, meanJerk),
                reactionLagMs = Mathf.Max(0f, reactionLagMs),
                apexDeltaMps = apexDeltaMps,
                worstFrameIdx = worstFrameIdx,
                worstTrackPos = worstTrackPos,
                topFactor = topFactor ?? string.Empty,
                calloutTitle = calloutTitle ?? string.Empty,
                calloutDetail = calloutDetail ?? string.Empty
            };
        }

        private static float[] ClampPerLapArray(float[] source, float fallbackDsi)
        {
            if (source == null || source.Length == 0)
            {
                return new[] { Mathf.Clamp(fallbackDsi, 0f, 100f) };
            }

            int count = Mathf.Min(source.Length, MaxPerLapHistoryCount);
            int start = source.Length - count;
            var result = new float[count];
            for (int i = 0; i < count; i++)
            {
                result[i] = Mathf.Clamp(source[start + i], 0f, 100f);
            }
            return result;
        }

        private static string ClampString(string value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value.Substring(0, maxLen);
        }
    }
}
