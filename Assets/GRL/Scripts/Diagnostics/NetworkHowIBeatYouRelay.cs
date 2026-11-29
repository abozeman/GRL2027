using System;
using System.Collections.Concurrent;
using Fusion;
using UnityEngine;

namespace GRL.Diagnostics
{
    /// <summary>
    /// 100% pure Photon Fusion NetworkBehaviour relay for "How I Beat You" post-lap / post-session
    /// Driver Skill Index (DSI) diagnostics and ghost-vs-player worst-corner trajectory payloads.
    ///
    /// Zero MQTT dependencies and zero Meta/MRUK/OpenXR dependencies so this contract stays clean
    /// across Quest headsets (GRL2027), Headless Server, and WebXR (GRL2027WebXR).
    ///
    /// Server / StateAuthority callers invoke BroadcastDiagnostic(...), which replicates summary
    /// networked fields and dispatches RPC_BroadcastDiagnostic to all connected clients.
    /// Headless / server instances exit immediately on RPC receipt and never spawn UI or run replays.
    /// </summary>
    public class NetworkHowIBeatYouRelay : NetworkBehaviour
    {
        public const int MaxPerLapHistoryCount = 16;
        public const int MaxRpcTrajectoryPoints = 40;
        private const int MaxIdLength = 64;

        [Networked] public int DiagnosticSequence { get; set; }
        [Networked] public float LatestDsi { get; set; }
        [Networked] public int LatestLapNumber { get; set; }
        [Networked] public float LatestSpatialErrorCm { get; set; }
        [Networked] public float LatestMeanJerk { get; set; }
        [Networked] public float LatestReactionLagMs { get; set; }
        [Networked] public float LatestApexDeltaMps { get; set; }
        [Networked] public int LatestWorstFrameIdx { get; set; }
        [Networked] public int PerLapDsiCount { get; set; }

        [Networked, Capacity(MaxPerLapHistoryCount)]
        public NetworkArray<float> PerLapDsiHistory => default;

        /// <summary>
        /// Client-only (!Runner.IsServer) event fired when a diagnostic RPC arrives on this relay.
        /// </summary>
        public event Action<DiagnosticPayload> OnDiagnosticReceived;

        /// <summary>
        /// Static client-only convenience event for listeners not directly bound to a specific relay instance.
        /// </summary>
        public static event Action<NetworkHowIBeatYouRelay, DiagnosticPayload> OnAnyDiagnosticReceived;

        private readonly ConcurrentQueue<DiagnosticPayload> _serverOutboundQueue = new ConcurrentQueue<DiagnosticPayload>();

        public override void Despawned(NetworkRunner runner, bool hasState)
        {
            while (_serverOutboundQueue.TryDequeue(out _)) { }
        }

        /// <summary>
        /// Thread-safe StateAuthority entry point called when a lap or session evaluation finishes.
        /// Flushes on the next FixedUpdateNetwork tick via Fusion [Networked] fields + Reliable RPC.
        /// </summary>
        public void BroadcastDiagnostic(DiagnosticPayload payload)
        {
            if (payload == null) return;
            if (Runner == null || !Runner.IsServer) return;

            _serverOutboundQueue.Enqueue(payload);
        }

        /// <summary>
        /// Convenience overload for server-side callers with raw scalar metrics and optional path arrays.
        /// </summary>
        public void BroadcastDiagnostic(
            string racerId,
            string displayName,
            float dsi,
            int lapNumber,
            float[] perLapDsi,
            float spatialErrorCm,
            float meanJerk,
            float reactionLagMs,
            float apexDeltaMps,
            int worstFrameIdx = -1,
            Vector3[] ghostPoints = null,
            Vector3[] playerPoints = null,
            bool pointsAreTrackLocal = true,
            float sampleRateHz = 30f)
        {
            BroadcastDiagnostic(new DiagnosticPayload
            {
                racerId = racerId,
                displayName = displayName,
                dsi = dsi,
                lapNumber = lapNumber,
                perLapDsi = perLapDsi,
                spatialErrorCm = spatialErrorCm,
                meanJerk = meanJerk,
                reactionLagMs = reactionLagMs,
                apexDeltaMps = apexDeltaMps,
                worstFrameIdx = worstFrameIdx,
                ghostPoints = ghostPoints,
                playerPoints = playerPoints,
                pointsAreTrackLocal = pointsAreTrackLocal,
                sampleRateHz = sampleRateHz
            });
        }

        /// <summary>
        /// Reconstructs the latest replicated summary payload from [Networked] fields (useful for late-joining clients).
        /// </summary>
        public bool TryGetLatestNetworkedPayload(out DiagnosticPayload payload)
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

            payload = new DiagnosticPayload
            {
                racerId = "local_racer",
                displayName = "DRIVER",
                dsi = LatestDsi,
                lapNumber = Mathf.Max(1, LatestLapNumber),
                perLapDsi = perLap,
                spatialErrorCm = LatestSpatialErrorCm,
                meanJerk = LatestMeanJerk,
                reactionLagMs = LatestReactionLagMs,
                apexDeltaMps = LatestApexDeltaMps,
                worstFrameIdx = LatestWorstFrameIdx,
                pointsAreTrackLocal = true,
                sampleRateHz = 30f
            };
            return true;
        }

        public override void FixedUpdateNetwork()
        {
            if (Runner == null || !Runner.IsServer || Object == null || !Object.IsValid || !HasStateAuthority)
            {
                return;
            }

            while (_serverOutboundQueue.TryDequeue(out DiagnosticPayload payload))
            {
                if (payload == null) continue;

                int resolvedWorstIdx = payload.ResolveWorstFrameIndex(out _);
                float[] clampedPerLap = ClampPerLapArray(payload.perLapDsi, payload.dsi);

                ResampleTrajectoriesForRpc(
                    payload.ghostPoints,
                    payload.playerPoints,
                    resolvedWorstIdx,
                    payload.sampleRateHz,
                    out Vector3[] rpcGhostPoints,
                    out Vector3[] rpcPlayerPoints,
                    out int rpcWorstIdx,
                    out float rpcSampleRateHz);

                // Update replicated summary fields for state snapshots / late joiners
                DiagnosticSequence++;
                LatestDsi = Mathf.Clamp(payload.dsi, 0f, 100f);
                LatestLapNumber = Mathf.Max(1, payload.lapNumber);
                LatestSpatialErrorCm = Mathf.Max(0f, payload.spatialErrorCm);
                LatestMeanJerk = Mathf.Max(0f, payload.meanJerk);
                LatestReactionLagMs = Mathf.Max(0f, payload.reactionLagMs);
                LatestApexDeltaMps = payload.apexDeltaMps;
                LatestWorstFrameIdx = rpcWorstIdx;
                PerLapDsiCount = clampedPerLap.Length;

                for (int i = 0; i < MaxPerLapHistoryCount; i++)
                {
                    PerLapDsiHistory.Set(i, i < clampedPerLap.Length ? clampedPerLap[i] : 0f);
                }

                RPC_BroadcastDiagnostic(
                    DiagnosticSequence,
                    ClampString(payload.racerId, MaxIdLength),
                    ClampString(payload.displayName, MaxIdLength),
                    LatestDsi,
                    LatestLapNumber,
                    clampedPerLap,
                    LatestSpatialErrorCm,
                    LatestMeanJerk,
                    LatestReactionLagMs,
                    LatestApexDeltaMps,
                    rpcWorstIdx,
                    rpcGhostPoints,
                    rpcPlayerPoints,
                    payload.pointsAreTrackLocal,
                    rpcSampleRateHz);
            }
        }

        /// <summary>
        /// Photon Fusion reliable RPC delivering DSI, per-lap DSI array, error metrics, worstFrameIdx,
        /// and ghost-vs-player trajectory samples to all connected clients.
        /// Server / headless batch-mode instances exit immediately.
        /// </summary>
        [Rpc(RpcSources.StateAuthority, RpcTargets.All)]
        public void RPC_BroadcastDiagnostic(
            int sequenceId,
            string racerId,
            string displayName,
            float dsi,
            int lapNumber,
            float[] perLapDsi,
            float spatialErrorCm,
            float meanJerk,
            float reactionLagMs,
            float apexDeltaMps,
            int worstFrameIdx,
            Vector3[] ghostPoints,
            Vector3[] playerPoints,
            NetworkBool pointsAreTrackLocal,
            float sampleRateHz)
        {
            if (Runner == null || Runner.IsServer || Application.isBatchMode)
            {
                return;
            }

            var payload = new DiagnosticPayload
            {
                racerId = racerId,
                displayName = displayName,
                dsi = Mathf.Clamp(dsi, 0f, 100f),
                lapNumber = Mathf.Max(1, lapNumber),
                perLapDsi = perLapDsi ?? new[] { Mathf.Clamp(dsi, 0f, 100f) },
                spatialErrorCm = spatialErrorCm,
                meanJerk = meanJerk,
                reactionLagMs = reactionLagMs,
                apexDeltaMps = apexDeltaMps,
                worstFrameIdx = worstFrameIdx,
                ghostPoints = ghostPoints,
                playerPoints = playerPoints,
                pointsAreTrackLocal = pointsAreTrackLocal,
                sampleRateHz = sampleRateHz > 0.1f ? sampleRateHz : 30f
            };

            Debug.Log(
                $"[NetworkHowIBeatYouRelay] Client received diagnostic #{sequenceId} | racer={payload.displayName} | lap={payload.lapNumber} | dsi={payload.dsi:F1} | worstIdx={payload.worstFrameIdx} | pts={(ghostPoints != null ? ghostPoints.Length : 0)}");

            OnDiagnosticReceived?.Invoke(payload);
            OnAnyDiagnosticReceived?.Invoke(this, payload);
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

        private static void ResampleTrajectoriesForRpc(
            Vector3[] ghostSrc,
            Vector3[] playerSrc,
            int worstIdxSrc,
            float sampleRateHzSrc,
            out Vector3[] ghostDst,
            out Vector3[] playerDst,
            out int worstIdxDst,
            out float sampleRateHzDst)
        {
            sampleRateHzDst = sampleRateHzSrc > 0.1f ? sampleRateHzSrc : 30f;

            if (ghostSrc == null || playerSrc == null)
            {
                ghostDst = Array.Empty<Vector3>();
                playerDst = Array.Empty<Vector3>();
                worstIdxDst = Mathf.Max(0, worstIdxSrc);
                return;
            }

            int count = Mathf.Min(ghostSrc.Length, playerSrc.Length);
            if (count == 0)
            {
                ghostDst = Array.Empty<Vector3>();
                playerDst = Array.Empty<Vector3>();
                worstIdxDst = 0;
                return;
            }

            if (count <= MaxRpcTrajectoryPoints)
            {
                ghostDst = new Vector3[count];
                playerDst = new Vector3[count];
                Array.Copy(ghostSrc, ghostDst, count);
                Array.Copy(playerSrc, playerDst, count);
                worstIdxDst = Mathf.Clamp(worstIdxSrc, 0, count - 1);
                return;
            }

            int targetCount = MaxRpcTrajectoryPoints;
            ghostDst = new Vector3[targetCount];
            playerDst = new Vector3[targetCount];
            int clampedWorstSrc = Mathf.Clamp(worstIdxSrc, 0, count - 1);
            worstIdxDst = Mathf.Clamp(
                Mathf.RoundToInt((clampedWorstSrc / (float)(count - 1)) * (targetCount - 1)),
                0,
                targetCount - 1);

            for (int i = 0; i < targetCount; i++)
            {
                int srcIdx = Mathf.RoundToInt((i / (float)(targetCount - 1)) * (count - 1));
                ghostDst[i] = ghostSrc[srcIdx];
                playerDst[i] = playerSrc[srcIdx];
            }

            // Guarantee exact worst divergence point is preserved without downsampling loss
            ghostDst[worstIdxDst] = ghostSrc[clampedWorstSrc];
            playerDst[worstIdxDst] = playerSrc[clampedWorstSrc];

            sampleRateHzDst = sampleRateHzDst * ((targetCount - 1f) / Mathf.Max(1f, count - 1f));
        }

        private static string ClampString(string value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value.Substring(0, maxLen);
        }
    }
}
