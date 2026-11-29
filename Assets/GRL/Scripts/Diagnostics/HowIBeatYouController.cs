using System;
using System.Collections;
using System.Collections.Generic;
using Assets.Scripts.Cars;
using Fusion;
using Racing.DSI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace GRL.Diagnostics
{
    public enum MistakeCategory
    {
        LateTurnIn = 0,
        PanicSteering = 1,
        MissedApexWideLine = 2,
        SpeedMismatch = 3
    }

    /// <summary>
    /// Diagnostic summary and optional trajectory data for the client-only "How I Beat You" replay & coaching card.
    /// </summary>
    [Serializable]
    public class DiagnosticPayload
    {
        public string racerId = "local_racer";
        public string displayName = "DRIVER";

        [Range(0f, 100f)]
        public float dsi;
        public int lapNumber = 1;
        public float[] perLapDsi;

        [Tooltip("Peak/mean spatial path divergence off optimal line in centimeters.")]
        public float spatialErrorCm;

        [Tooltip("Mean steering/trajectory jerk metric (higher = harsher corrections).")]
        public float meanJerk;

        [Tooltip("Turn-in / steering reaction lag relative to ghost cue in milliseconds.")]
        public float reactionLagMs;

        [Tooltip("Apex speed delta vs. ghost in m/s (+ = too fast / hot entry, - = too slow).")]
        public float apexDeltaMps;

        [Tooltip("Index into ghostPoints / playerPoints for peak divergence. Set < 0 to auto-compute from max spatial divergence.")]
        public int worstFrameIdx = -1;

        [Tooltip("Optional ghost car trajectory samples (track-local by default when pointsAreTrackLocal is true).")]
        public Vector3[] ghostPoints;

        [Tooltip("Optional player car trajectory samples (track-local by default when pointsAreTrackLocal is true).")]
        public Vector3[] playerPoints;

        [Tooltip("True when ghostPoints/playerPoints are expressed in RaceTrackShell local space; false for world space.")]
        public bool pointsAreTrackLocal = true;

        [Tooltip("Sampling rate (Hz) of ghostPoints/playerPoints used to pace the ~0.4x slow-motion replay window.")]
        public float sampleRateHz = 30f;

        /// <summary>
        /// Resolves worstFrameIdx: uses pre-supplied valid index or computes the frame of maximum
        /// ghost-vs-player spatial divergence when worstFrameIdx &lt; 0 or out of range.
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
                return 0;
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
        /// Computes the DSI delta against the immediately preceding lap in perLapDsi (e.g., Lap 2 vs Lap 1).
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

            float currentScore = perLapDsi[currentIdx];
            float priorScore = perLapDsi[currentIdx - 1];
            delta = currentScore - priorScore;
            priorLapNumber = currentIdx; // 1-based lap index of prior lap
            return true;
        }
    }

    [Serializable]
    public struct MistakeCallout
    {
        public MistakeCategory Category;
        public string Title;
        public string Detail;
        public string MetricBadge;
        public float NormalizedSeverity;
    }

    /// <summary>
    /// Client-only (!Runner.IsServer) "How I Beat You" diagnostic replay, plain-English mistake callout,
    /// and per-lap Driver Skill Index (DSI) controller for Quest headsets and WebXR/Desktop clients.
    ///
    /// Safety guarantees:
    /// - Zero MQTT dependencies (receives diagnostics exclusively via NetworkHowIBeatYouRelay Fusion RPC/state).
    /// - Zero MRUK / OVR hardcoded head-pose lock (never overwrites CenterEyeAnchor rotation).
    /// - Server / headless batch-mode instances immediately disable UI and never run visual replays.
    /// </summary>
    public class HowIBeatYouController : MonoBehaviour
    {
        [Header("Scene & Relay Bindings (No Client MQTT)")]
        [Tooltip("Photon Fusion diagnostic relay on RaceTrackShell1. Auto-resolved in own scene if left unassigned.")]
        [SerializeField] private NetworkHowIBeatYouRelay diagnosticRelay;

        [Tooltip("Track root transform (RaceTrackShell1) used to convert track-local trajectory points to world space.")]
        [SerializeField] private Transform trackRoot;

        [Tooltip("Optional RacerLapDsiTracker to mirror received per-lap DSI scores into the leaderboard.")]
        [SerializeField] private RacerLapDsiTracker dsiTracker;
        [SerializeField] private bool syncReceivedLapsToDsiTracker = true;

        [Header("Slow-Motion Replay & Freeze-Frame Settings")]
        [Tooltip("Slow-motion playback speed multiplier leading into worstFrameIdx (default ~0.4x).")]
        [SerializeField, Range(0.15f, 1.0f)] private float replaySlowMoScale = 0.4f;

        [Tooltip("Duration in unscaled seconds to hold the freeze-frame on the exact worst divergence point.")]
        [SerializeField, Min(0.25f)] private float freezeFrameDurationSeconds = 1.5f;

        [Tooltip("Real-time seconds of trajectory to replay leading into worstFrameIdx (played at replaySlowMoScale).")]
        [SerializeField, Min(0.3f)] private float leadInWindowSeconds = 1.8f;

        [Tooltip("Real-time seconds of trajectory to play after the freeze-frame to show corner exit impact.")]
        [SerializeField, Min(0f)] private float leadOutWindowSeconds = 0.45f;

        [Tooltip("Automatically start slow-motion replay when a diagnostic payload arrives over Fusion.")]
        [SerializeField] private bool autoTriggerOnRelayReceipt = true;

        [Tooltip("Automatically clear replay visuals and hide diagnostic panel when a new race enters PreRace or InProgress.")]
        [SerializeField] private bool autoResetOnNewRace = true;

        [Header("Error Factor Normalization Thresholds")]
        [SerializeField, Min(1f)] private float reactionLagNormRefMs = 150f;
        [SerializeField, Min(0.05f)] private float meanJerkNormRef = 4.5f;
        [SerializeField, Min(1f)] private float spatialErrorNormRefCm = 25f;
        [SerializeField, Min(0.05f)] private float apexDeltaNormRefMps = 1.2f;

        [Header("Quest / XR-Safe World-Space Diagnostic Panel Placement")]
        [Tooltip("Root GameObject of the world-space / HUD diagnostic card.")]
        [SerializeField] private GameObject diagnosticPanelRoot;
        [SerializeField] private Canvas diagnosticCanvas;
        [Tooltip("Comfortable forward distance (meters) from the headset camera when positioning the card.")]
        [SerializeField, Min(0.6f)] private float panelDistanceMeters = 1.45f;
        [Tooltip("Vertical offset (meters) relative to eye height for comfortable downward gaze.")]
        [SerializeField] private float panelHeightOffsetMeters = -0.06f;
        [Tooltip("Reposition the diagnostic panel comfortably in front of the user when triggered.")]
        [SerializeField] private bool placePanelInFrontOfUserOnTrigger = true;
        [Tooltip("Optional gentle XR-safe alignment of LocalXRPersistence container toward the worst corner (never touches CenterEyeAnchor rotation).")]
        [SerializeField] private bool gentlyAlignRigToWorstCorner = false;

        [Header("Diagnostic Panel UI References")]
        [SerializeField] private TMP_Text dsiScoreText;
        [SerializeField] private TMP_Text dsiTierLabelText;
        [SerializeField] private TMP_Text lapDeltaBadgeText;
        [SerializeField] private Image lapDeltaBadgeBackground;
        [SerializeField] private TMP_Text perLapBreakdownText;
        [SerializeField] private TMP_Text mistakeTitleText;
        [SerializeField] private TMP_Text mistakeDetailText;
        [SerializeField] private TMP_Text metricsBreakdownText;
        [SerializeField] private TMP_Text replayStatusText;
        [SerializeField] private Image mistakeAccentBar;
        [SerializeField] private Button replayWorstCornerButton;
        [SerializeField] private Button dismissButton;

        [Header("Replay Visual Styling")]
        [SerializeField] private Color ghostPathColor = new Color(0.22f, 0.88f, 0.98f, 0.95f);
        [SerializeField] private Color playerPathColor = new Color(1.0f, 0.45f, 0.28f, 0.95f);
        [SerializeField] private Color divergenceColor = new Color(1.0f, 0.22f, 0.36f, 1.0f);
        [SerializeField] private Color positiveDeltaColor = new Color(0.22f, 0.90f, 0.55f, 1f);
        [SerializeField] private Color negativeDeltaColor = new Color(0.98f, 0.36f, 0.38f, 1f);
        [SerializeField] private Color neutralDeltaColor = new Color(0.66f, 0.73f, 0.84f, 1f);
        [SerializeField, Min(0.004f)] private float pathLineWidthLocal = 0.018f;
        [SerializeField, Min(0.01f)] private float replayMarkerRadiusLocal = 0.042f;
        [SerializeField, Min(0.005f)] private float pathElevationLocal = 0.025f;

        [Header("Client-Only Live Trajectory Fallback Buffer")]
        [Tooltip("Passively sample active GhostCar vs. PlayerCar positions during IN_PROGRESS so replays work even when a relay omits trajectory arrays.")]
        [SerializeField] private bool recordLocalTrajectoryFallback = true;
        [SerializeField, Range(5f, 30f)] private float localSampleRateHz = 15f;
        [SerializeField, Range(30, 300)] private int maxBufferedSamples = 180;

        // Runtime state
        private DiagnosticPayload _activePayload;
        private MistakeCallout _activeCallout;
        private Coroutine _replayCoroutine;
        private bool _isReplaying;
        private bool _isFrozenOnWorstCorner;
        private bool _isSubscribed;
        private RaceAnimationController _raceAnimationController;
        private bool _wasInProgress;
        private bool _wasPreRace;

        // Local trajectory ring buffer (client-only fallback when relay omits point arrays)
        private readonly List<Vector3> _bufferedGhostLocal = new List<Vector3>(180);
        private readonly List<Vector3> _bufferedPlayerLocal = new List<Vector3>(180);
        private float _sampleAccumulator;

        // Lazily created client-only 3D replay visuals
        private GameObject _replayVisualsRoot;
        private LineRenderer _ghostLine;
        private LineRenderer _playerLine;
        private LineRenderer _divergenceLine;
        private Transform _ghostMarker;
        private Transform _playerMarker;
        private Transform _worstBeacon;
        private TextMeshPro _worstBeaconLabel;
        private Material _lineMaterial;
        private Material _ghostMarkerMat;
        private Material _playerMarkerMat;
        private Material _beaconMat;

        public DiagnosticPayload ActivePayload => _activePayload;
        public MistakeCallout ActiveCallout => _activeCallout;
        public bool IsReplaying => _isReplaying;
        public bool IsFrozenOnWorstCorner => _isFrozenOnWorstCorner;

        public event Action<DiagnosticPayload, MistakeCallout> OnDiagnosticTriggered;
        public event Action<int, float> OnFreezeFrameEntered;
        public event Action OnReplayCompleted;

        private void Awake()
        {
            if (IsHeadlessOrServer())
            {
                DisablePanelForServerOrBatchMode();
                return;
            }

            ResolveSceneReferences();
            WireButtons();

            // Start hidden until a diagnostic payload arrives or test trigger is invoked
            SetPanelVisible(false);
        }

        private void OnEnable()
        {
            if (IsHeadlessOrServer())
            {
                DisablePanelForServerOrBatchMode();
                return;
            }

            ResolveSceneReferences();
            SubscribeToRelay();
        }

        private void OnDisable()
        {
            UnsubscribeFromRelay();
            StopReplayCoroutine();
        }

        private void OnDestroy()
        {
            UnsubscribeFromRelay();
            StopReplayCoroutine();
            DestroyReplayVisuals();
        }

        private void Update()
        {
            if (IsHeadlessOrServer())
            {
                if (diagnosticPanelRoot != null && diagnosticPanelRoot.activeSelf)
                {
                    DisablePanelForServerOrBatchMode();
                }
                return;
            }

            if (diagnosticRelay == null)
            {
                ResolveSceneReferences();
                SubscribeToRelay();
            }

            MonitorRacePhaseAndSampleTrajectories();
        }

        /// <summary>
        /// Evaluates a diagnostic payload, ranks the 4 normalized error factors, updates the world-space
        /// HUD diagnostic panel, positions it safely for Quest/XR, and starts the ~0.4x slow-motion
        /// replay with a ~1.5s freeze-frame on worstFrameIdx.
        /// </summary>
        public void TriggerHowIBeatYou(DiagnosticPayload payload)
        {
            if (IsHeadlessOrServer())
            {
                return;
            }

            if (payload == null)
            {
                Debug.LogWarning("[HowIBeatYouController] TriggerHowIBeatYou called with null payload.");
                return;
            }

            ResolveSceneReferences();

            // Clone/normalize payload and fall back to locally recorded trajectories if omitted
            DiagnosticPayload resolved = NormalizeAndHydratePayload(payload);
            int worstIdx = resolved.ResolveWorstFrameIndex(out float divergenceMeters);
            if (resolved.spatialErrorCm <= 0.01f && divergenceMeters > 0.0001f)
            {
                resolved.spatialErrorCm = divergenceMeters * 100f;
            }

            _activePayload = resolved;
            _activeCallout = EvaluateMistakeCallout(resolved);

            if (syncReceivedLapsToDsiTracker)
            {
                SyncPayloadToDsiTracker(resolved);
            }

            UpdateDiagnosticPanelUI(resolved, _activeCallout, worstIdx, divergenceMeters);
            SetPanelVisible(true);

            if (placePanelInFrontOfUserOnTrigger)
            {
                PositionPanelComfortablyInFrontOfUser();
            }

            if (gentlyAlignRigToWorstCorner && TryGetWorstCornerWorldPosition(resolved, worstIdx, out Vector3 worstWorldPos))
            {
                AlignViewerSafelyTowardPoint(worstWorldPos);
            }

            OnDiagnosticTriggered?.Invoke(resolved, _activeCallout);

            ReplayWorstCorner();
        }

        /// <summary>
        /// Replays the ~0.4x slow-motion window leading into worstFrameIdx with a ~1.5s freeze-frame
        /// on the exact ghost-vs-player divergence point.
        /// </summary>
        [ContextMenu("How I Beat You / Replay Worst Corner")]
        public void ReplayWorstCorner()
        {
            if (IsHeadlessOrServer())
            {
                return;
            }

            if (_activePayload == null)
            {
                Debug.LogWarning("[HowIBeatYouController] No diagnostic payload available to replay.");
                return;
            }

            StopReplayCoroutine();
            SetPanelVisible(true);
            _replayCoroutine = StartCoroutine(ReplayWorstCornerCoroutine(_activePayload));
        }

        /// <summary>
        /// Cleanly stops any active slow-mo replay, clears trajectory highlights, hides the diagnostic panel,
        /// and resets buffered telemetry for the next run.
        /// </summary>
        [ContextMenu("How I Beat You / Reset For Next Run")]
        public void ResetForNextRun()
        {
            StopReplayCoroutine();
            _isReplaying = false;
            _isFrozenOnWorstCorner = false;
            _activePayload = null;
            _bufferedGhostLocal.Clear();
            _bufferedPlayerLocal.Clear();
            _sampleAccumulator = 0f;

            HideReplayVisuals();
            SetPanelVisible(false);
        }

        /// <summary>
        /// Ranks the 4 normalized error factors (reactionLagMs, meanJerk, spatialErrorCm, apexDeltaMps)
        /// and produces a concise plain-English mistake callout title + detail.
        /// </summary>
        public MistakeCallout EvaluateMistakeCallout(DiagnosticPayload payload)
        {
            if (payload == null)
            {
                return new MistakeCallout
                {
                    Category = MistakeCategory.MissedApexWideLine,
                    Title = "Line Analysis Ready",
                    Detail = "Complete a lap to compare your corner line against the ghost.",
                    MetricBadge = "--",
                    NormalizedSeverity = 0f
                };
            }

            float normLag = Mathf.Abs(payload.reactionLagMs) / Mathf.Max(1f, reactionLagNormRefMs);
            float normJerk = Mathf.Abs(payload.meanJerk) / Mathf.Max(0.05f, meanJerkNormRef);
            float normSpatial = Mathf.Abs(payload.spatialErrorCm) / Mathf.Max(1f, spatialErrorNormRefCm);
            float normSpeed = Mathf.Abs(payload.apexDeltaMps) / Mathf.Max(0.05f, apexDeltaNormRefMps);

            MistakeCategory winner = MistakeCategory.LateTurnIn;
            float maxScore = normLag;

            if (normJerk > maxScore)
            {
                maxScore = normJerk;
                winner = MistakeCategory.PanicSteering;
            }
            if (normSpatial > maxScore)
            {
                maxScore = normSpatial;
                winner = MistakeCategory.MissedApexWideLine;
            }
            if (normSpeed > maxScore)
            {
                maxScore = normSpeed;
                winner = MistakeCategory.SpeedMismatch;
            }

            switch (winner)
            {
                case MistakeCategory.LateTurnIn:
                    return new MistakeCallout
                    {
                        Category = MistakeCategory.LateTurnIn,
                        Title = "Late Turn-In",
                        Detail = $"You turned in {payload.reactionLagMs:F0} ms after the ghost's entry cue, forcing a tighter recovery arc through the corner.",
                        MetricBadge = $"LAG {payload.reactionLagMs:F0} ms",
                        NormalizedSeverity = normLag
                    };

                case MistakeCategory.PanicSteering:
                    return new MistakeCallout
                    {
                        Category = MistakeCategory.PanicSteering,
                        Title = "Panic Steering",
                        Detail = $"Abrupt steering inputs (jerk {payload.meanJerk:F2}) scrubbed front grip mid-corner and slowed your exit onto the straight.",
                        MetricBadge = $"JERK {payload.meanJerk:F2}",
                        NormalizedSeverity = normJerk
                    };

                case MistakeCategory.MissedApexWideLine:
                    return new MistakeCallout
                    {
                        Category = MistakeCategory.MissedApexWideLine,
                        Title = "Missed Apex / Wide Line",
                        Detail = $"You drifted {payload.spatialErrorCm:F1} cm wide of the ghost's apex line, adding extra distance and delaying full throttle.",
                        MetricBadge = $"WIDE {payload.spatialErrorCm:F1} cm",
                        NormalizedSeverity = normSpatial
                    };

                case MistakeCategory.SpeedMismatch:
                default:
                    bool tooFast = payload.apexDeltaMps >= 0f;
                    string speedDetail = tooFast
                        ? $"You carried +{payload.apexDeltaMps:F2} m/s too much entry speed into the apex, pushing the car wide on corner exit."
                        : $"You dropped {Mathf.Abs(payload.apexDeltaMps):F2} m/s below the ghost's apex speed, giving up exit momentum onto the straight.";
                    string sign = tooFast ? "+" : "-";
                    return new MistakeCallout
                    {
                        Category = MistakeCategory.SpeedMismatch,
                        Title = "Speed Mismatch",
                        Detail = speedDetail,
                        MetricBadge = $"APEX {sign}{Mathf.Abs(payload.apexDeltaMps):F2} m/s",
                        NormalizedSeverity = normSpeed
                    };
            }
        }

        /// <summary>
        /// Debug / QA test trigger that exercises auto-computing worstFrameIdx, ranking error factors,
        /// per-lap DSI delta formatting (+4.8 vs Lap 1), and the 0.4x slow-mo + 1.5s freeze-frame replay
        /// without requiring a live race or MQTT broker.
        /// </summary>
        [ContextMenu("How I Beat You / Debug Trigger (Sample Late Turn-In)")]
        public void TriggerDebugSample()
        {
            TriggerDebugSample(MistakeCategory.LateTurnIn);
        }

        [ContextMenu("How I Beat You / Debug Trigger (Sample Missed Apex)")]
        public void TriggerDebugSampleMissedApex()
        {
            TriggerDebugSample(MistakeCategory.MissedApexWideLine);
        }

        [ContextMenu("How I Beat You / Debug Trigger (Sample Panic Steering)")]
        public void TriggerDebugSamplePanicSteering()
        {
            TriggerDebugSample(MistakeCategory.PanicSteering);
        }

        [ContextMenu("How I Beat You / Debug Trigger (Sample Speed Mismatch)")]
        public void TriggerDebugSampleSpeedMismatch()
        {
            TriggerDebugSample(MistakeCategory.SpeedMismatch);
        }

        public void TriggerDebugSample(MistakeCategory category)
        {
            if (IsHeadlessOrServer())
            {
                return;
            }

            BuildIllustrativeCornerTrajectories(75, out Vector3[] ghostPts, out Vector3[] playerPts);

            var payload = new DiagnosticPayload
            {
                racerId = "local_racer",
                displayName = "DRIVER_01",
                lapNumber = 2,
                dsi = 79.0f,
                perLapDsi = new[] { 74.2f, 79.0f },
                spatialErrorCm = 14.5f,
                meanJerk = 2.4f,
                reactionLagMs = 95f,
                apexDeltaMps = -0.35f,
                worstFrameIdx = -1, // Auto-compute from maximum spatial divergence
                ghostPoints = ghostPts,
                playerPoints = playerPts,
                pointsAreTrackLocal = true,
                sampleRateHz = 30f
            };

            switch (category)
            {
                case MistakeCategory.LateTurnIn:
                    payload.reactionLagMs = 215f;
                    break;
                case MistakeCategory.PanicSteering:
                    payload.meanJerk = 7.4f;
                    break;
                case MistakeCategory.MissedApexWideLine:
                    payload.spatialErrorCm = 34.2f;
                    break;
                case MistakeCategory.SpeedMismatch:
                    payload.apexDeltaMps = 1.65f;
                    break;
            }

            TriggerHowIBeatYou(payload);
        }

        /// <summary>
        /// Positions the world-space diagnostic panel comfortably in front of the active headset camera
        /// without ever modifying CenterEyeAnchor or locking the panel to head rotation.
        /// </summary>
        [ContextMenu("How I Beat You / Position Panel In Front Of User")]
        public void PositionPanelComfortablyInFrontOfUser()
        {
            if (IsHeadlessOrServer() || diagnosticPanelRoot == null) return;

            Camera activeCam = TrackCameraFramer.ResolveActiveCamera();
            if (activeCam == null) return;

            Vector3 flatForward = activeCam.transform.forward;
            flatForward.y = 0f;
            if (flatForward.sqrMagnitude < 0.0001f)
            {
                flatForward = Vector3.forward;
            }
            flatForward.Normalize();

            Vector3 targetPos = activeCam.transform.position
                + (flatForward * panelDistanceMeters)
                + (Vector3.up * panelHeightOffsetMeters);

            diagnosticPanelRoot.transform.position = targetPos;
            diagnosticPanelRoot.transform.rotation = Quaternion.LookRotation(flatForward, Vector3.up);

            if (diagnosticCanvas != null && diagnosticCanvas.renderMode == RenderMode.WorldSpace)
            {
                diagnosticCanvas.worldCamera = activeCam;
            }
        }

        private IEnumerator ReplayWorstCornerCoroutine(DiagnosticPayload payload)
        {
            _isReplaying = true;
            _isFrozenOnWorstCorner = false;

            Vector3[] ghostWorld = ConvertPointsToWorld(payload.ghostPoints, payload.pointsAreTrackLocal);
            Vector3[] playerWorld = ConvertPointsToWorld(payload.playerPoints, payload.pointsAreTrackLocal);
            int pointCount = Mathf.Min(ghostWorld.Length, playerWorld.Length);

            if (pointCount < 2)
            {
                // No trajectory points available; keep diagnostic card visible and show summary status
                SetReplayStatus("DIAGNOSTIC READY  •  NO PATH TRACE");
                _isReplaying = false;
                _replayCoroutine = null;
                OnReplayCompleted?.Invoke();
                yield break;
            }

            EnsureReplayVisuals();
            ShowReplayVisuals();

            int worstIdx = Mathf.Clamp(payload.ResolveWorstFrameIndex(out _), 0, pointCount - 1);
            float sampleHz = Mathf.Clamp(payload.sampleRateHz, 5f, 120f);
            float slowMo = Mathf.Clamp(replaySlowMoScale, 0.15f, 1.0f);

            int leadInFrames = Mathf.Max(6, Mathf.RoundToInt(leadInWindowSeconds * sampleHz));
            int leadOutFrames = Mathf.Max(0, Mathf.RoundToInt(leadOutWindowSeconds * sampleHz));
            int startIdx = Mathf.Max(0, worstIdx - leadInFrames);
            int endIdx = Mathf.Min(pointCount - 1, worstIdx + leadOutFrames);

            // Ensure there is a visible approach segment even if worstIdx is near frame 0
            if (startIdx == worstIdx && pointCount > 1)
            {
                startIdx = 0;
            }

            if (_worstBeacon != null)
            {
                _worstBeacon.gameObject.SetActive(false);
            }

            // Phase 1: ~0.4x slow-motion lead-in approaching worstFrameIdx
            SetReplayStatus($"SLOW-MO REPLAY  ({slowMo:0.0}x)  •  APPROACHING WORST CORNER");
            float framesPerSecond = sampleHz * slowMo;
            float cursor = startIdx;

            while (cursor < worstIdx)
            {
                int floorIdx = Mathf.Clamp(Mathf.FloorToInt(cursor), startIdx, worstIdx);
                int ceilIdx = Mathf.Min(floorIdx + 1, worstIdx);
                float frac = cursor - floorIdx;

                Vector3 gPos = Vector3.Lerp(ghostWorld[floorIdx], ghostWorld[ceilIdx], frac);
                Vector3 pPos = Vector3.Lerp(playerWorld[floorIdx], playerWorld[ceilIdx], frac);

                UpdateTrailLines(ghostWorld, playerWorld, startIdx, floorIdx, gPos, pPos);
                UpdateMarkersAndDivergence(gPos, pPos, pulseIntensity: 0f);

                cursor += Time.unscaledDeltaTime * framesPerSecond;
                yield return null;
            }

            // Snap cleanly onto exact worstFrameIdx
            Vector3 worstGhostPos = ghostWorld[worstIdx];
            Vector3 worstPlayerPos = playerWorld[worstIdx];
            float divergenceCm = Vector3.Distance(worstGhostPos, worstPlayerPos) * 100f;

            UpdateTrailLines(ghostWorld, playerWorld, startIdx, worstIdx, worstGhostPos, worstPlayerPos);
            UpdateMarkersAndDivergence(worstGhostPos, worstPlayerPos, pulseIntensity: 1f);
            ShowWorstCornerBeacon(worstGhostPos, worstPlayerPos, divergenceCm);

            // Phase 2: ~1.5s freeze-frame on the exact divergence point
            _isFrozenOnWorstCorner = true;
            SetReplayStatus($"FREEZE FRAME  •  MAX DIVERGENCE {divergenceCm:F1} cm  (FRAME #{worstIdx})");
            OnFreezeFrameEntered?.Invoke(worstIdx, divergenceCm);

            float freezeElapsed = 0f;
            float freezeDur = Mathf.Max(0.25f, freezeFrameDurationSeconds);
            while (freezeElapsed < freezeDur)
            {
                freezeElapsed += Time.unscaledDeltaTime;
                float pulse = 0.5f + 0.5f * Mathf.Sin(freezeElapsed * 8.0f);
                UpdateMarkersAndDivergence(worstGhostPos, worstPlayerPos, pulseIntensity: 0.65f + 0.35f * pulse);
                OrientBeaconLabelTowardCamera();
                yield return null;
            }

            _isFrozenOnWorstCorner = false;

            // Phase 3: Brief ~0.4x exit follow-through past worstFrameIdx
            if (endIdx > worstIdx)
            {
                SetReplayStatus($"SLOW-MO EXIT  ({slowMo:0.0}x)");
                cursor = worstIdx;
                while (cursor < endIdx)
                {
                    int floorIdx = Mathf.Clamp(Mathf.FloorToInt(cursor), worstIdx, endIdx);
                    int ceilIdx = Mathf.Min(floorIdx + 1, endIdx);
                    float frac = cursor - floorIdx;

                    Vector3 gPos = Vector3.Lerp(ghostWorld[floorIdx], ghostWorld[ceilIdx], frac);
                    Vector3 pPos = Vector3.Lerp(playerWorld[floorIdx], playerWorld[ceilIdx], frac);

                    UpdateTrailLines(ghostWorld, playerWorld, startIdx, floorIdx, gPos, pPos);
                    UpdateMarkersAndDivergence(worstGhostPos, worstPlayerPos, pulseIntensity: 0.45f);
                    if (_ghostMarker != null) _ghostMarker.position = gPos;
                    if (_playerMarker != null) _playerMarker.position = pPos;
                    OrientBeaconLabelTowardCamera();

                    cursor += Time.unscaledDeltaTime * framesPerSecond;
                    yield return null;
                }

                UpdateTrailLines(ghostWorld, playerWorld, startIdx, endIdx, ghostWorld[endIdx], playerWorld[endIdx]);
            }

            // Leave markers resting at the worst divergence point for easy inspection
            UpdateMarkersAndDivergence(worstGhostPos, worstPlayerPos, pulseIntensity: 0.55f);
            SetReplayStatus($"COMPLETE  •  PEAK GAP {divergenceCm:F1} cm  •  SELECT REPLAY TO WATCH AGAIN");

            _isReplaying = false;
            _replayCoroutine = null;
            OnReplayCompleted?.Invoke();
        }

        private void UpdateDiagnosticPanelUI(
            DiagnosticPayload payload,
            MistakeCallout callout,
            int worstIdx,
            float divergenceMeters)
        {
            float clampedDsi = Mathf.Clamp(payload.dsi, 0f, 100f);
            Color tierColor = EvaluateDsiTierColor(clampedDsi, out string tierLabel);

            if (dsiScoreText != null)
            {
                dsiScoreText.text = $"{clampedDsi:F1}";
                dsiScoreText.color = tierColor;
            }

            if (dsiTierLabelText != null)
            {
                string driverHeader = string.IsNullOrWhiteSpace(payload.displayName) ? "DRIVER" : payload.displayName.Trim();
                dsiTierLabelText.text = $"DSI  •  {tierLabel}  •  LAP {Mathf.Max(1, payload.lapNumber)}  ({driverHeader})";
                dsiTierLabelText.color = tierColor;
            }

            if (lapDeltaBadgeText != null)
            {
                if (payload.TryGetPriorLapDelta(out float delta, out int priorLap))
                {
                    string sign = delta > 0.05f ? "+" : string.Empty;
                    lapDeltaBadgeText.text = $"{sign}{delta:F1} vs Lap {priorLap}";
                    Color badgeColor = delta > 0.05f
                        ? positiveDeltaColor
                        : (delta < -0.05f ? negativeDeltaColor : neutralDeltaColor);
                    lapDeltaBadgeText.color = badgeColor;

                    if (lapDeltaBadgeBackground != null)
                    {
                        lapDeltaBadgeBackground.color = new Color(badgeColor.r * 0.22f, badgeColor.g * 0.22f, badgeColor.b * 0.22f, 0.92f);
                    }
                }
                else
                {
                    lapDeltaBadgeText.text = $"Baseline Lap {Mathf.Max(1, payload.lapNumber)}";
                    lapDeltaBadgeText.color = neutralDeltaColor;
                    if (lapDeltaBadgeBackground != null)
                    {
                        lapDeltaBadgeBackground.color = new Color(0.14f, 0.18f, 0.26f, 0.92f);
                    }
                }
            }

            if (perLapBreakdownText != null)
            {
                perLapBreakdownText.text = FormatPerLapBreakdown(payload);
            }

            if (mistakeTitleText != null)
            {
                mistakeTitleText.text = $"{callout.Title.ToUpperInvariant()}  <size=72%><color=#FDBA74>[{callout.MetricBadge}]</color></size>";
            }

            if (mistakeDetailText != null)
            {
                mistakeDetailText.text = callout.Detail;
            }

            if (metricsBreakdownText != null)
            {
                string velSign = payload.apexDeltaMps >= 0f ? "+" : string.Empty;
                float shownErrorCm = payload.spatialErrorCm > 0.01f ? payload.spatialErrorCm : divergenceMeters * 100f;
                metricsBreakdownText.text =
                    $"LINE ERR: <b>{shownErrorCm:F1} cm</b>   |   JERK: <b>{payload.meanJerk:F2}</b>   |   LAG: <b>{payload.reactionLagMs:F0} ms</b>   |   APEX dV: <b>{velSign}{payload.apexDeltaMps:F2} m/s</b>   |   FRAME: <b>#{worstIdx}</b>";
            }

            if (mistakeAccentBar != null)
            {
                mistakeAccentBar.color = callout.Category == MistakeCategory.MissedApexWideLine || callout.Category == MistakeCategory.LateTurnIn
                    ? divergenceColor
                    : new Color(0.98f, 0.72f, 0.22f, 1f);
            }
        }

        private string FormatPerLapBreakdown(DiagnosticPayload payload)
        {
            if (payload.perLapDsi == null || payload.perLapDsi.Length == 0)
            {
                return $"L{Mathf.Max(1, payload.lapNumber)}: <b>{Mathf.Clamp(payload.dsi, 0f, 100f):F1}</b>";
            }

            var parts = new List<string>(payload.perLapDsi.Length);
            int start = Mathf.Max(0, payload.perLapDsi.Length - 6);
            for (int i = start; i < payload.perLapDsi.Length; i++)
            {
                float score = Mathf.Clamp(payload.perLapDsi[i], 0f, 100f);
                Color c = EvaluateDsiTierColor(score, out _);
                string hex = ColorUtility.ToHtmlStringRGB(c);
                bool isCurrent = i == payload.perLapDsi.Length - 1;
                string deltaChunk = string.Empty;

                if (i > 0)
                {
                    float d = score - Mathf.Clamp(payload.perLapDsi[i - 1], 0f, 100f);
                    string dSign = d > 0.05f ? "+" : string.Empty;
                    string dHex = d > 0.05f ? "40E68C" : (d < -0.05f ? "FA5C61" : "A8BAD6");
                    deltaChunk = $" <size=80%><color=#{dHex}>({dSign}{d:F1})</color></size>";
                }

                string lapTag = isCurrent ? $"<b>L{i + 1}</b>" : $"L{i + 1}";
                parts.Add($"{lapTag}: <color=#{hex}><b>{score:F1}</b></color>{deltaChunk}");
            }

            return string.Join("   •   ", parts);
        }

        private void SyncPayloadToDsiTracker(DiagnosticPayload payload)
        {
            if (dsiTracker == null) return;

            string racerId = string.IsNullOrWhiteSpace(payload.racerId) ? "local_racer" : payload.racerId.Trim();
            string displayName = string.IsNullOrWhiteSpace(payload.displayName) ? racerId : payload.displayName.Trim();

            var subMetrics = new DsiSubMetrics(
                payload.spatialErrorCm * 0.01f,
                payload.meanJerk,
                payload.reactionLagMs,
                payload.apexDeltaMps);

            if (payload.perLapDsi != null && payload.perLapDsi.Length > 0)
            {
                for (int i = 0; i < payload.perLapDsi.Length; i++)
                {
                    bool isLast = i == payload.perLapDsi.Length - 1;
                    dsiTracker.RecordLapDsi(
                        racerId,
                        i + 1,
                        payload.perLapDsi[i],
                        displayName,
                        isLast ? subMetrics : default);
                }
            }
            else
            {
                dsiTracker.RecordLapDsi(
                    racerId,
                    Mathf.Max(1, payload.lapNumber),
                    payload.dsi,
                    displayName,
                    subMetrics);
            }
        }

        private DiagnosticPayload NormalizeAndHydratePayload(DiagnosticPayload src)
        {
            float[] perLapCopy = null;
            if (src.perLapDsi != null && src.perLapDsi.Length > 0)
            {
                perLapCopy = new float[src.perLapDsi.Length];
                Array.Copy(src.perLapDsi, perLapCopy, src.perLapDsi.Length);
            }
            else
            {
                perLapCopy = new[] { Mathf.Clamp(src.dsi, 0f, 100f) };
            }

            Vector3[] ghostPts = src.ghostPoints;
            Vector3[] playerPts = src.playerPoints;
            bool pointsLocal = src.pointsAreTrackLocal;
            float sampleHz = src.sampleRateHz > 0.1f ? src.sampleRateHz : 30f;

            // Fall back to locally recorded client-side ghost/player trajectories when relay omits paths
            if ((ghostPts == null || ghostPts.Length < 2 || playerPts == null || playerPts.Length < 2)
                && _bufferedGhostLocal.Count >= 2 && _bufferedPlayerLocal.Count >= 2)
            {
                int count = Mathf.Min(_bufferedGhostLocal.Count, _bufferedPlayerLocal.Count);
                ghostPts = new Vector3[count];
                playerPts = new Vector3[count];
                for (int i = 0; i < count; i++)
                {
                    ghostPts[i] = _bufferedGhostLocal[i];
                    playerPts[i] = _bufferedPlayerLocal[i];
                }
                pointsLocal = true;
                sampleHz = localSampleRateHz;
            }

            return new DiagnosticPayload
            {
                racerId = string.IsNullOrWhiteSpace(src.racerId) ? "local_racer" : src.racerId.Trim(),
                displayName = string.IsNullOrWhiteSpace(src.displayName) ? "DRIVER" : src.displayName.Trim(),
                dsi = Mathf.Clamp(src.dsi, 0f, 100f),
                lapNumber = Mathf.Max(1, src.lapNumber),
                perLapDsi = perLapCopy,
                spatialErrorCm = Mathf.Max(0f, src.spatialErrorCm),
                meanJerk = Mathf.Max(0f, src.meanJerk),
                reactionLagMs = Mathf.Max(0f, src.reactionLagMs),
                apexDeltaMps = src.apexDeltaMps,
                worstFrameIdx = src.worstFrameIdx,
                ghostPoints = ghostPts,
                playerPoints = playerPts,
                pointsAreTrackLocal = pointsLocal,
                sampleRateHz = sampleHz
            };
        }

        private void MonitorRacePhaseAndSampleTrajectories()
        {
            if (_raceAnimationController == null)
            {
                _raceAnimationController = FindInOwnScene<RaceAnimationController>();
            }

            bool isInProgress = _raceAnimationController != null && _raceAnimationController.AnimationStates.IsInProgress;
            bool isPreRace = _raceAnimationController != null && _raceAnimationController.AnimationStates.IsPreRace;

            if (autoResetOnNewRace)
            {
                if ((isPreRace && !_wasPreRace) || (isInProgress && !_wasInProgress))
                {
                    ResetForNextRun();
                }
            }

            _wasInProgress = isInProgress;
            _wasPreRace = isPreRace;

            if (!recordLocalTrajectoryFallback || !isInProgress || trackRoot == null)
            {
                return;
            }

            float sampleInterval = 1f / Mathf.Max(5f, localSampleRateHz);
            _sampleAccumulator += Time.deltaTime;
            if (_sampleAccumulator < sampleInterval) return;
            _sampleAccumulator = 0f;

            if (TryFindActiveGhostAndPlayerCars(out Transform ghostTf, out Transform playerTf))
            {
                Vector3 ghostLocal = trackRoot.InverseTransformPoint(ghostTf.position);
                Vector3 playerLocal = trackRoot.InverseTransformPoint(playerTf.position);

                if (_bufferedGhostLocal.Count >= maxBufferedSamples)
                {
                    _bufferedGhostLocal.RemoveAt(0);
                    _bufferedPlayerLocal.RemoveAt(0);
                }

                _bufferedGhostLocal.Add(ghostLocal);
                _bufferedPlayerLocal.Add(playerLocal);
            }
        }

        private bool TryFindActiveGhostAndPlayerCars(out Transform ghostCar, out Transform playerCar)
        {
            ghostCar = null;
            playerCar = null;
            if (trackRoot == null) return false;

            CarState[] states = trackRoot.GetComponentsInChildren<CarState>(true);
            for (int i = 0; i < states.Length; i++)
            {
                CarState st = states[i];
                if (st == null || !st.gameObject.activeInHierarchy || !st.IsActive) continue;

                if (st.name.StartsWith("GhostCar", StringComparison.OrdinalIgnoreCase))
                {
                    ghostCar = st.transform;
                }
                else
                {
                    if (playerCar == null || (st.Object != null && st.Object.IsValid && st.Object.HasInputAuthority))
                    {
                        playerCar = st.transform;
                    }
                }
            }

            return ghostCar != null && playerCar != null;
        }

        private Vector3[] ConvertPointsToWorld(Vector3[] points, bool pointsAreTrackLocal)
        {
            if (points == null || points.Length == 0)
            {
                return Array.Empty<Vector3>();
            }

            var result = new Vector3[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                Vector3 p = points[i];
                if (pointsAreTrackLocal && trackRoot != null)
                {
                    p.y += pathElevationLocal;
                    result[i] = trackRoot.TransformPoint(p);
                }
                else
                {
                    result[i] = p + Vector3.up * pathElevationLocal;
                }
            }

            return result;
        }

        private bool TryGetWorstCornerWorldPosition(DiagnosticPayload payload, int worstIdx, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (payload == null || payload.ghostPoints == null || payload.playerPoints == null) return false;

            int count = Mathf.Min(payload.ghostPoints.Length, payload.playerPoints.Length);
            if (count <= 0) return false;

            int idx = Mathf.Clamp(worstIdx, 0, count - 1);
            Vector3 midpoint = (payload.ghostPoints[idx] + payload.playerPoints[idx]) * 0.5f;
            worldPos = (payload.pointsAreTrackLocal && trackRoot != null)
                ? trackRoot.TransformPoint(midpoint)
                : midpoint;
            return true;
        }

        /// <summary>
        /// XR-safe viewer alignment: in XR mode only gently translates/yaw-rotates LocalXRPersistence
        /// container around the headset position (never overwrites CenterEyeAnchor rotation).
        /// </summary>
        private void AlignViewerSafelyTowardPoint(Vector3 worldFocusPoint)
        {
            Camera activeCam = TrackCameraFramer.ResolveActiveCamera();
            if (activeCam == null) return;

            if (UnityEngine.XR.XRSettings.enabled)
            {
                Transform xrRoot = LocalXRPersistence.Instance != null
                    ? LocalXRPersistence.Instance.transform
                    : activeCam.transform.root;
                if (xrRoot == null || xrRoot == activeCam.transform) return;

                Vector3 headPos = activeCam.transform.position;
                Vector3 toFocus = worldFocusPoint - headPos;
                toFocus.y = 0f;
                Vector3 gaze = activeCam.transform.forward;
                gaze.y = 0f;

                if (toFocus.sqrMagnitude > 0.001f && gaze.sqrMagnitude > 0.001f)
                {
                    float yawOffset = Vector3.SignedAngle(gaze, toFocus, Vector3.up);
                    xrRoot.RotateAround(headPos, Vector3.up, yawOffset);
                }
            }
            else
            {
                float scale = trackRoot != null ? Mathf.Max(0.2f, Mathf.Abs(trackRoot.lossyScale.x)) : 1f;
                Vector3 camPos = worldFocusPoint + new Vector3(-0.75f * scale, 0.72f * scale, -0.75f * scale);
                TrackCameraFramer.ApplyImmediateFraming(activeCam, activeCam.transform.root, camPos, worldFocusPoint);
            }
        }

        private void EnsureReplayVisuals()
        {
            if (_replayVisualsRoot != null) return;

            _replayVisualsRoot = new GameObject("HowIBeatYouReplayVisuals");
            _replayVisualsRoot.transform.SetParent(transform, false);

            Shader unlitShader = Shader.Find("Sprites/Default") ?? Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
            _lineMaterial = new Material(unlitShader);
            _ghostMarkerMat = CreateSolidMaterial(unlitShader, ghostPathColor);
            _playerMarkerMat = CreateSolidMaterial(unlitShader, playerPathColor);
            _beaconMat = CreateSolidMaterial(unlitShader, divergenceColor);

            float scale = trackRoot != null ? Mathf.Max(0.15f, Mathf.Abs(trackRoot.lossyScale.x)) : 1f;
            float lineW = pathLineWidthLocal * scale;

            _ghostLine = CreateLineRenderer("GhostTrajectoryLine", _replayVisualsRoot.transform, ghostPathColor, lineW);
            _playerLine = CreateLineRenderer("PlayerTrajectoryLine", _replayVisualsRoot.transform, playerPathColor, lineW);
            _divergenceLine = CreateLineRenderer("DivergenceLinkLine", _replayVisualsRoot.transform, divergenceColor, lineW * 1.25f);

            float diameter = replayMarkerRadiusLocal * 2f * scale;
            _ghostMarker = CreateMarkerSphere("GhostReplayMarker", _replayVisualsRoot.transform, _ghostMarkerMat, diameter);
            _playerMarker = CreateMarkerSphere("PlayerReplayMarker", _replayVisualsRoot.transform, _playerMarkerMat, diameter);

            // Worst-corner vertical pin + floating divergence label
            GameObject beaconGo = new GameObject("WorstCornerBeacon");
            beaconGo.transform.SetParent(_replayVisualsRoot.transform, false);
            _worstBeacon = beaconGo.transform;

            GameObject pin = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pin.name = "BeaconPin";
            pin.transform.SetParent(_worstBeacon, false);
            DestroyCollider(pin);
            pin.transform.localScale = new Vector3(diameter * 0.25f, 0.14f * scale, diameter * 0.25f);
            pin.transform.localPosition = new Vector3(0f, 0.14f * scale, 0f);
            var pinRenderer = pin.GetComponent<Renderer>();
            if (pinRenderer != null) pinRenderer.sharedMaterial = _beaconMat;

            GameObject labelGo = new GameObject("WorstCornerLabel");
            labelGo.transform.SetParent(_worstBeacon, false);
            labelGo.transform.localPosition = new Vector3(0f, 0.34f * scale, 0f);
            _worstBeaconLabel = labelGo.AddComponent<TextMeshPro>();
            _worstBeaconLabel.alignment = TextAlignmentOptions.Center;
            _worstBeaconLabel.fontSize = 1.4f;
            _worstBeaconLabel.color = Color.white;
            _worstBeaconLabel.outlineWidth = 0.2f;
            _worstBeaconLabel.outlineColor = new Color32(12, 14, 22, 235);
            _worstBeaconLabel.textWrappingMode = TextWrappingModes.NoWrap;
            labelGo.transform.localScale = Vector3.one * (0.24f * scale);
        }

        private void UpdateTrailLines(
            Vector3[] ghostWorld,
            Vector3[] playerWorld,
            int startIdx,
            int currentFloorIdx,
            Vector3 currentGhostHead,
            Vector3 currentPlayerHead)
        {
            if (_ghostLine == null || _playerLine == null) return;

            int baseCount = Mathf.Max(0, currentFloorIdx - startIdx + 1);
            int total = baseCount + 1;

            _ghostLine.positionCount = total;
            _playerLine.positionCount = total;

            for (int i = 0; i < baseCount; i++)
            {
                _ghostLine.SetPosition(i, ghostWorld[startIdx + i]);
                _playerLine.SetPosition(i, playerWorld[startIdx + i]);
            }

            _ghostLine.SetPosition(baseCount, currentGhostHead);
            _playerLine.SetPosition(baseCount, currentPlayerHead);
        }

        private void UpdateMarkersAndDivergence(Vector3 ghostPos, Vector3 playerPos, float pulseIntensity)
        {
            if (_ghostMarker != null) _ghostMarker.position = ghostPos;
            if (_playerMarker != null) _playerMarker.position = playerPos;

            if (_divergenceLine != null)
            {
                _divergenceLine.positionCount = 2;
                _divergenceLine.SetPosition(0, ghostPos);
                _divergenceLine.SetPosition(1, playerPos);

                Color c = Color.Lerp(new Color(1f, 0.72f, 0.25f, 0.85f), divergenceColor, Mathf.Clamp01(pulseIntensity));
                _divergenceLine.startColor = c;
                _divergenceLine.endColor = c;
            }
        }

        private void ShowWorstCornerBeacon(Vector3 ghostPos, Vector3 playerPos, float divergenceCm)
        {
            if (_worstBeacon == null) return;

            _worstBeacon.gameObject.SetActive(true);
            _worstBeacon.position = (ghostPos + playerPos) * 0.5f;

            if (_worstBeaconLabel != null)
            {
                _worstBeaconLabel.text = $"<color=#FF4D6D><b>WORST CORNER</b></color>\n<size=82%>GAP {divergenceCm:F1} cm</size>";
            }

            OrientBeaconLabelTowardCamera();
        }

        private void OrientBeaconLabelTowardCamera()
        {
            if (_worstBeaconLabel == null) return;
            Camera cam = TrackCameraFramer.ResolveActiveCamera();
            if (cam == null) return;

            Vector3 awayFromCam = _worstBeaconLabel.transform.position - cam.transform.position;
            if (awayFromCam.sqrMagnitude > 0.0001f)
            {
                _worstBeaconLabel.transform.rotation = Quaternion.LookRotation(awayFromCam.normalized, Vector3.up);
            }
        }

        private void ShowReplayVisuals()
        {
            if (_replayVisualsRoot != null)
            {
                _replayVisualsRoot.SetActive(true);
            }
        }

        private void HideReplayVisuals()
        {
            if (_ghostLine != null) _ghostLine.positionCount = 0;
            if (_playerLine != null) _playerLine.positionCount = 0;
            if (_divergenceLine != null) _divergenceLine.positionCount = 0;
            if (_worstBeacon != null) _worstBeacon.gameObject.SetActive(false);
            if (_replayVisualsRoot != null) _replayVisualsRoot.SetActive(false);
        }

        private void DestroyReplayVisuals()
        {
            if (_replayVisualsRoot != null)
            {
                Destroy(_replayVisualsRoot);
                _replayVisualsRoot = null;
            }
            if (_lineMaterial != null) { Destroy(_lineMaterial); _lineMaterial = null; }
            if (_ghostMarkerMat != null) { Destroy(_ghostMarkerMat); _ghostMarkerMat = null; }
            if (_playerMarkerMat != null) { Destroy(_playerMarkerMat); _playerMarkerMat = null; }
            if (_beaconMat != null) { Destroy(_beaconMat); _beaconMat = null; }
        }

        private LineRenderer CreateLineRenderer(string goName, Transform parent, Color color, float width)
        {
            GameObject go = new GameObject(goName);
            go.transform.SetParent(parent, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.loop = false;
            lr.widthMultiplier = width;
            lr.numCapVertices = 4;
            lr.numCornerVertices = 4;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.sharedMaterial = _lineMaterial;
            lr.startColor = color;
            lr.endColor = color;
            lr.positionCount = 0;
            return lr;
        }

        private static Transform CreateMarkerSphere(string goName, Transform parent, Material mat, float diameter)
        {
            GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = goName;
            sphere.transform.SetParent(parent, false);
            DestroyCollider(sphere);
            sphere.transform.localScale = Vector3.one * diameter;
            var r = sphere.GetComponent<Renderer>();
            if (r != null)
            {
                r.sharedMaterial = mat;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
            return sphere.transform;
        }

        private static Material CreateSolidMaterial(Shader shader, Color color)
        {
            var mat = new Material(shader);
            mat.color = color;
            return mat;
        }

        private static void DestroyCollider(GameObject go)
        {
            Collider col = go.GetComponent<Collider>();
            if (col != null)
            {
                Destroy(col);
            }
        }

        private void BuildIllustrativeCornerTrajectories(int sampleCount, out Vector3[] ghostPts, out Vector3[] playerPts)
        {
            int count = Mathf.Clamp(sampleCount, 24, 120);
            ghostPts = new Vector3[count];
            playerPts = new Vector3[count];

            // Clean 90-degree tabletop corner arc in RaceTrackShell local XZ coordinates
            float radius = 0.85f;
            Vector3 cornerCenter = new Vector3(0.0f, 0.0f, 0.0f);

            for (int i = 0; i < count; i++)
            {
                float t = i / (float)(count - 1);
                float angle = Mathf.Lerp(-Mathf.PI * 0.45f, Mathf.PI * 0.45f, t);

                // Ghost hugs the optimal apex cleanly
                Vector3 gLocal = cornerCenter + new Vector3(Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);

                // Player runs late and wide peaking around t = 0.62
                float envelope = Mathf.Exp(-Mathf.Pow((t - 0.62f) / 0.16f, 2f));
                float wideOffsetMeters = 0.24f * envelope;
                Vector3 radialOut = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
                Vector3 pLocal = gLocal + radialOut * wideOffsetMeters;

                ghostPts[i] = gLocal;
                playerPts[i] = pLocal;
            }
        }

        private void SubscribeToRelay()
        {
            if (_isSubscribed) return;

            if (diagnosticRelay != null)
            {
                diagnosticRelay.OnDiagnosticReceived -= HandleRelayDiagnostic;
                diagnosticRelay.OnDiagnosticReceived += HandleRelayDiagnostic;
            }

            NetworkHowIBeatYouRelay.OnAnyDiagnosticReceived -= HandleAnyRelayDiagnostic;
            NetworkHowIBeatYouRelay.OnAnyDiagnosticReceived += HandleAnyRelayDiagnostic;
            _isSubscribed = true;
        }

        private void UnsubscribeFromRelay()
        {
            if (diagnosticRelay != null)
            {
                diagnosticRelay.OnDiagnosticReceived -= HandleRelayDiagnostic;
            }

            NetworkHowIBeatYouRelay.OnAnyDiagnosticReceived -= HandleAnyRelayDiagnostic;
            _isSubscribed = false;
        }

        private void HandleAnyRelayDiagnostic(NetworkHowIBeatYouRelay sourceRelay, DiagnosticPayload payload)
        {
            // Avoid double-firing if already directly bound to sourceRelay
            if (diagnosticRelay != null && sourceRelay == diagnosticRelay)
            {
                return;
            }

            if (sourceRelay != null && sourceRelay.gameObject.scene != gameObject.scene)
            {
                return;
            }

            HandleRelayDiagnostic(payload);
        }

        private void HandleRelayDiagnostic(DiagnosticPayload payload)
        {
            if (IsHeadlessOrServer() || !autoTriggerOnRelayReceipt)
            {
                return;
            }

            TriggerHowIBeatYou(payload);
        }

        private void WireButtons()
        {
            if (replayWorstCornerButton != null)
            {
                replayWorstCornerButton.onClick.RemoveListener(ReplayWorstCorner);
                replayWorstCornerButton.onClick.AddListener(ReplayWorstCorner);
            }

            if (dismissButton != null)
            {
                dismissButton.onClick.RemoveListener(ResetForNextRun);
                dismissButton.onClick.AddListener(ResetForNextRun);
            }
        }

        private void ResolveSceneReferences()
        {
            if (diagnosticRelay == null)
            {
                diagnosticRelay = GetComponent<NetworkHowIBeatYouRelay>()
                    ?? FindInOwnScene<NetworkHowIBeatYouRelay>();
            }

            if (trackRoot == null)
            {
                if (diagnosticRelay != null)
                {
                    trackRoot = diagnosticRelay.transform;
                }
                else
                {
                    var trackDef = FindInOwnScene<TrackDefinitionManager>();
                    if (trackDef != null) trackRoot = trackDef.transform;
                }
            }

            if (dsiTracker == null)
            {
                dsiTracker = FindInOwnScene<RacerLapDsiTracker>() ?? RacerLapDsiTracker.Instance;
            }
        }

        private void SetReplayStatus(string text)
        {
            if (replayStatusText != null)
            {
                replayStatusText.text = text;
            }
        }

        private void SetPanelVisible(bool visible)
        {
            if (IsHeadlessOrServer())
            {
                visible = false;
            }

            if (diagnosticPanelRoot != null && diagnosticPanelRoot.activeSelf != visible)
            {
                diagnosticPanelRoot.SetActive(visible);
            }

            if (diagnosticCanvas != null)
            {
                diagnosticCanvas.enabled = visible;
            }
        }

        private void DisablePanelForServerOrBatchMode()
        {
            StopReplayCoroutine();
            if (diagnosticCanvas != null) diagnosticCanvas.enabled = false;
            if (diagnosticPanelRoot != null && diagnosticPanelRoot != gameObject)
            {
                diagnosticPanelRoot.SetActive(false);
            }
        }

        private void StopReplayCoroutine()
        {
            if (_replayCoroutine != null)
            {
                StopCoroutine(_replayCoroutine);
                _replayCoroutine = null;
            }
            _isReplaying = false;
            _isFrozenOnWorstCorner = false;
        }

        private bool IsHeadlessOrServer()
        {
            if (Application.isPlaying && Application.isBatchMode)
            {
                return true;
            }

            if (diagnosticRelay != null && diagnosticRelay.Runner != null && diagnosticRelay.Runner.IsServer)
            {
                return true;
            }

            if (_raceAnimationController != null && _raceAnimationController.Runner != null && _raceAnimationController.Runner.IsServer)
            {
                return true;
            }

            return false;
        }

        private static Color EvaluateDsiTierColor(float score, out string tierLabel)
        {
            if (score >= 85f)
            {
                tierLabel = "ELITE";
                return new Color(0.22f, 0.90f, 0.56f, 1f);
            }
            if (score >= 70f)
            {
                tierLabel = "STRONG";
                return new Color(0.24f, 0.78f, 0.98f, 1f);
            }
            if (score >= 55f)
            {
                tierLabel = "DEVELOPING";
                return new Color(0.98f, 0.76f, 0.24f, 1f);
            }
            tierLabel = "NEEDS WORK";
            return new Color(0.96f, 0.36f, 0.36f, 1f);
        }

        private T FindInOwnScene<T>() where T : Component
        {
            if (!gameObject.scene.IsValid() || !gameObject.scene.isLoaded) return null;
            foreach (GameObject rootObj in gameObject.scene.GetRootGameObjects())
            {
                if (rootObj == null) continue;
                T found = rootObj.GetComponentInChildren<T>(true);
                if (found != null) return found;
            }
            return null;
        }
    }
}
