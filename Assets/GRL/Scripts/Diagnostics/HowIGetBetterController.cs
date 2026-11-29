using System;
using System.Collections;
using System.Collections.Generic;
using Assets.Scripts.Cars;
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
    /// Client-only (!Runner.IsServer) "How I Get Better" 3D track replay, plain-English coaching callout,
    /// and per-lap Driver Skill Index (DSI) controller for Meta Quest headsets and WebXR/Desktop clients.
    ///
    /// Safety & Quest MR guarantees:
    /// - Lives on an active GameObject (HowIGetBetterSystem) so it always hears NetworkHowIGetBetterRelay events;
    ///   only child UI & 3D replay visual containers toggle on/off.
    /// - Uses a World Space Canvas (~0.45m above RaceTrackShell, facing the user horizontally) because
    ///   Screen Space - Overlay Canvases are invisible on Meta Quest headsets.
    /// - NEVER overwrites or locks OVRCameraRig / CenterEyeAnchor rotation, and has ZERO OVR, MRUK, or MQTT references.
    /// - Skips all runtime execution when Runner.IsServer or Application.isBatchMode.
    /// </summary>
    public class HowIGetBetterController : MonoBehaviour
    {
        private sealed class LapTrajectoryBuffer
        {
            public readonly List<Vector3> GhostLocal = new List<Vector3>(600);
            public readonly List<Vector3> PlayerLocal = new List<Vector3>(600);

            public void Clear()
            {
                GhostLocal.Clear();
                PlayerLocal.Clear();
            }
        }

        [Header("Scene & Fusion Relay Bindings (No Client MQTT)")]
        [Tooltip("Photon Fusion diagnostic relay on RaceTrackShell1. Auto-resolved in own scene if blank.")]
        [SerializeField] private NetworkHowIGetBetterRelay diagnosticRelay;

        [Tooltip("Track root transform (RaceTrackShell1) used to anchor 3D replay lines and World Space panel.")]
        [SerializeField] private Transform trackRoot;

        [Tooltip("Optional RacerLapDsiTracker kept in sync with live per-lap DSI updates during the run.")]
        [SerializeField] private RacerLapDsiTracker dsiTracker;
        [SerializeField] private bool syncReceivedLapsToDsiTracker = true;

        [Header("Slow-Motion 3D Corner Replay & Loop Settings")]
        [Tooltip("Slow-motion playback speed multiplier leading into worstFrameIdx (default 0.4x).")]
        [SerializeField, Range(0.15f, 1.0f)] private float replaySlowMoScale = 0.4f;

        [Tooltip("Freeze-frame hold duration (unscaled seconds) directly on the peak mistake point.")]
        [SerializeField, Min(0.25f)] private float freezeFrameDurationSeconds = 1.5f;

        [Tooltip("Real-time seconds of corner approach to replay leading into worstFrameIdx.")]
        [SerializeField, Min(0.3f)] private float leadInWindowSeconds = 1.8f;

        [Tooltip("Real-time seconds of corner exit follow-through after the freeze-frame.")]
        [SerializeField, Min(0f)] private float leadOutWindowSeconds = 0.45f;

        [Tooltip("Loop the worst-corner slow-mo replay segment cleanly until dismissed or a new race starts.")]
        [SerializeField] private bool loopCornerReplay = true;

        [Tooltip("Brief unscaled pause before each replay loop restarts.")]
        [SerializeField, Min(0.1f)] private float loopRestartPauseSeconds = 0.65f;

        [SerializeField] private bool autoTriggerOnFinalRelayReceipt = true;
        [SerializeField] private bool autoResetOnNewRace = true;

        [Header("Error Factor Normalization Thresholds")]
        [SerializeField, Min(1f)] private float reactionLagNormRefMs = 150f;
        [SerializeField, Min(0.05f)] private float meanJerkNormRef = 4.5f;
        [SerializeField, Min(1f)] private float spatialErrorNormRefCm = 25f;
        [SerializeField, Min(0.05f)] private float apexDeltaNormRefMps = 1.2f;

        [Header("Quest MR World Space Canvas Placement (Relative to RaceTrackShell)")]
        [Tooltip("Child World Space diagnostic HUD root toggled on/off while this controller remains active.")]
        [SerializeField] private GameObject diagnosticPanelRoot;
        [SerializeField] private Canvas diagnosticCanvas;

        [Tooltip("Height (meters) above RaceTrackShell where the World Space coaching card floats (~0.45m).")]
        [SerializeField, Min(0.15f)] private float panelHeightAboveTrackMeters = 0.45f;

        [Tooltip("Fallback distance (meters) in front of active camera only if trackRoot is missing.")]
        [SerializeField, Min(0.6f)] private float fallbackDistanceFromCameraMeters = 1.45f;

        [Tooltip("Keep the World Space coaching card gently yaw-facing the user while active (never touches HMD rotation).")]
        [SerializeField] private bool keepPanelFacingUserYaw = true;

        [Header("Diagnostic Panel UI References (TextMeshProUGUI)")]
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

        [Header("3D Track Replay Visuals (Neon Green Ghost / Red SimCar / Yellow Divergence)")]
        [SerializeField] private Color ghostPathColor = new Color(0.12f, 1.0f, 0.42f, 0.96f);       // Neon green ideal Ghost path
        [SerializeField] private Color playerPathColor = new Color(1.0f, 0.18f, 0.23f, 0.96f);      // Red SimCar path
        [SerializeField] private Color divergenceColor = new Color(1.0f, 0.88f, 0.20f, 1.0f);       // Yellow divergence + pulsing marker
        [SerializeField] private Color positiveDeltaColor = new Color(0.22f, 0.90f, 0.55f, 1f);
        [SerializeField] private Color negativeDeltaColor = new Color(0.98f, 0.36f, 0.38f, 1f);
        [SerializeField] private Color neutralDeltaColor = new Color(0.66f, 0.73f, 0.84f, 1f);
        [SerializeField, Min(0.004f)] private float pathLineWidthLocal = 0.020f;
        [SerializeField, Min(0.01f)] private float replayMarkerRadiusLocal = 0.042f;
        [SerializeField, Min(0.005f)] private float pathElevationLocal = 0.028f;

        [Header("Client-Side 30 Hz Per-Lap Trajectory Buffer")]
        [SerializeField] private bool recordLocalTrajectoryBuffer = true;
        [SerializeField, Range(10f, 60f)] private float localSampleRateHz = 30f;
        [SerializeField, Range(90, 3600)] private int maxSamplesPerLap = 1800;

        private HowIGetBetterPayload _activePayload;
        private MistakeCallout _activeCallout;
        private Coroutine _replayCoroutine;
        private bool _isReplaying;
        private bool _isFrozenOnWorstCorner;
        private bool _isSubscribed;
        private RaceAnimationController _raceAnimationController;
        private bool _wasInProgress;
        private bool _wasPreRace;

        // Per-lap 30 Hz RaceTrackShell-local trajectory buffers (client-only)
        private readonly Dictionary<int, LapTrajectoryBuffer> _lapBuffers = new Dictionary<int, LapTrajectoryBuffer>(8);
        private int _currentRecordingLap = 1;
        private float _sampleAccumulator;

        // Lazily created client-only 3D replay visuals anchored on RaceTrackShell
        private GameObject _replayVisualsRoot;
        private LineRenderer _ghostLine;
        private LineRenderer _playerLine;
        private LineRenderer _divergenceLine;
        private Transform _ghostMarker;
        private Transform _playerMarker;
        private Transform _worstMarkerPulse;
        private Transform _worstBeacon;
        private TextMeshPro _worstBeaconLabel;
        private Material _lineMaterial;
        private Material _ghostMarkerMat;
        private Material _playerMarkerMat;
        private Material _divergenceMarkerMat;

        public HowIGetBetterPayload ActivePayload => _activePayload;
        public MistakeCallout ActiveCallout => _activeCallout;
        public bool IsReplaying => _isReplaying;
        public bool IsFrozenOnWorstCorner => _isFrozenOnWorstCorner;
        public int CurrentRecordingLap => _currentRecordingLap;

        public event Action<HowIGetBetterPayload, MistakeCallout> OnHowIGetBetterTriggered;
        public event Action<int, float> OnFreezeFrameEntered;
        public event Action OnReplayLoopCompleted;

        private void Awake()
        {
            if (IsHeadlessOrServer())
            {
                DisablePanelForServerOrBatchMode();
                return;
            }

            ResolveSceneReferences();
            EnforceWorldSpaceCanvasMode();
            WireButtons();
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
            EnforceWorldSpaceCanvasMode();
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

            if (keepPanelFacingUserYaw && diagnosticPanelRoot != null && diagnosticPanelRoot.activeSelf)
            {
                OrientPanelYawTowardUser(smooth: true);
            }
        }

        /// <summary>
        /// Immediately activates the World Space "How I Get Better" coaching card above RaceTrackShell
        /// and starts the automated 0.4x slow-motion 3D corner replay with 1.5s freeze-frame loop.
        /// </summary>
        public void TriggerHowIGetBetter(HowIGetBetterPayload payload)
        {
            if (IsHeadlessOrServer() || payload == null) return;

            ResolveSceneReferences();
            EnforceWorldSpaceCanvasMode();

            HowIGetBetterPayload resolved = NormalizeAndHydratePayload(payload);
            int worstIdx = ResolveWorstFrameIndexWithTrackPos(resolved, out float divergenceMeters);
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
            PositionPanelAboveTrackFacingUser();

            OnHowIGetBetterTriggered?.Invoke(resolved, _activeCallout);
            ReplayWorstCorner();
        }

        [ContextMenu("How I Get Better / Replay Worst Corner")]
        public void ReplayWorstCorner()
        {
            if (IsHeadlessOrServer() || _activePayload == null) return;

            StopReplayCoroutine();
            SetPanelVisible(true);
            PositionPanelAboveTrackFacingUser();
            _replayCoroutine = StartCoroutine(ReplayWorstCornerCoroutine(_activePayload));
        }

        [ContextMenu("How I Get Better / Reset For Next Run")]
        public void ResetForNextRun()
        {
            StopReplayCoroutine();
            _isReplaying = false;
            _isFrozenOnWorstCorner = false;
            _activePayload = null;
            ClearAllLapBuffers();
            _currentRecordingLap = 1;
            _sampleAccumulator = 0f;

            HideReplayVisuals();
            SetPanelVisible(false);
        }

        /// <summary>
        /// Instant Play Mode verification trigger with realistic 3-lap progression data:
        /// Lap 1: 68.2 | Lap 2: 73.0 (+4.8) | Lap 3: 78.4 (+5.4), plus a 30 Hz corner trajectory
        /// right on RaceTrackShell to verify World Space visibility and looping 0.4x + 1.5s freeze-frame replay.
        /// </summary>
        [ContextMenu("Test How I Get Better Replay")]
        public void TestHowIGetBetterReplay()
        {
            if (IsHeadlessOrServer()) return;

            BuildIllustrativeCornerTrajectories(90, out Vector3[] ghostPts, out Vector3[] playerPts);

            var payload = new HowIGetBetterPayload
            {
                vid = "sim_player_1",
                displayName = "SIM_DRIVER_01",
                lapNumber = 3,
                targetLaps = 3,
                isRunComplete = true,
                dsi = 78.4f,
                perLapDsi = new[] { 68.2f, 73.0f, 78.4f },
                spatialErrorCm = 24.0f,
                meanJerk = 3.1f,
                reactionLagMs = 198f,
                apexDeltaMps = -0.42f,
                worstFrameIdx = -1, // Auto-compute exact peak spatial divergence
                ghostPoints = ghostPts,
                playerPoints = playerPts,
                pointsAreTrackLocal = true,
                sampleRateHz = 30f
            };

            TriggerHowIGetBetter(payload);
        }

        /// <summary>
        /// Evaluates Hub-provided callout title/detail or ranks the 4 normalized error factors
        /// (reactionLagMs, meanJerk, spatialErrorCm, apexDeltaMps) into a plain-English coaching callout.
        /// </summary>
        public MistakeCallout EvaluateMistakeCallout(HowIGetBetterPayload payload)
        {
            if (payload == null)
            {
                return new MistakeCallout
                {
                    Category = MistakeCategory.MissedApexWideLine,
                    Title = "Line Analysis Ready",
                    Detail = "Complete a SimCar run to compare your corner line against the ghost.",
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

            if (normJerk > maxScore) { maxScore = normJerk; winner = MistakeCategory.PanicSteering; }
            if (normSpatial > maxScore) { maxScore = normSpatial; winner = MistakeCategory.MissedApexWideLine; }
            if (normSpeed > maxScore) { maxScore = normSpeed; winner = MistakeCategory.SpeedMismatch; }

            if (!string.IsNullOrWhiteSpace(payload.topFactor))
            {
                string tf = payload.topFactor.Trim().ToLowerInvariant();
                if (tf.Contains("lag") || tf.Contains("late") || tf.Contains("turn")) winner = MistakeCategory.LateTurnIn;
                else if (tf.Contains("jerk") || tf.Contains("panic") || tf.Contains("steer")) winner = MistakeCategory.PanicSteering;
                else if (tf.Contains("spatial") || (tf.Contains("apex") && tf.Contains("miss")) || tf.Contains("wide") || tf.Contains("line")) winner = MistakeCategory.MissedApexWideLine;
                else if (tf.Contains("speed") || tf.Contains("vel") || tf.Contains("delta")) winner = MistakeCategory.SpeedMismatch;
            }

            MistakeCallout computed;
            switch (winner)
            {
                case MistakeCategory.LateTurnIn:
                    computed = new MistakeCallout
                    {
                        Category = MistakeCategory.LateTurnIn,
                        Title = "Late Turn-In",
                        Detail = $"You turned in {payload.reactionLagMs:F0} ms after the ghost's entry cue, forcing a tighter recovery arc through the corner.",
                        MetricBadge = $"LAG {payload.reactionLagMs:F0} ms",
                        NormalizedSeverity = normLag
                    };
                    break;

                case MistakeCategory.PanicSteering:
                    computed = new MistakeCallout
                    {
                        Category = MistakeCategory.PanicSteering,
                        Title = "Panic Steering",
                        Detail = $"Abrupt steering inputs (jerk {payload.meanJerk:F2}) scrubbed front grip mid-corner and slowed your exit onto the straight.",
                        MetricBadge = $"JERK {payload.meanJerk:F2}",
                        NormalizedSeverity = normJerk
                    };
                    break;

                case MistakeCategory.MissedApexWideLine:
                    computed = new MistakeCallout
                    {
                        Category = MistakeCategory.MissedApexWideLine,
                        Title = "Missed Apex / Wide Line",
                        Detail = $"You drifted {payload.spatialErrorCm:F1} cm wide of the ghost's apex line, adding extra distance and delaying full throttle.",
                        MetricBadge = $"WIDE {payload.spatialErrorCm:F1} cm",
                        NormalizedSeverity = normSpatial
                    };
                    break;

                case MistakeCategory.SpeedMismatch:
                default:
                    bool tooFast = payload.apexDeltaMps >= 0f;
                    string speedDetail = tooFast
                        ? $"You carried +{payload.apexDeltaMps:F2} m/s too much entry speed into the apex, pushing the car wide on corner exit."
                        : $"You dropped {Mathf.Abs(payload.apexDeltaMps):F2} m/s below the ghost's apex speed, giving up exit momentum onto the straight.";
                    string sign = tooFast ? "+" : "-";
                    computed = new MistakeCallout
                    {
                        Category = MistakeCategory.SpeedMismatch,
                        Title = "Speed Mismatch",
                        Detail = speedDetail,
                        MetricBadge = $"APEX {sign}{Mathf.Abs(payload.apexDeltaMps):F2} m/s",
                        NormalizedSeverity = normSpeed
                    };
                    break;
            }

            if (!string.IsNullOrWhiteSpace(payload.calloutTitle))
            {
                computed.Title = payload.calloutTitle.Trim();
            }
            if (!string.IsNullOrWhiteSpace(payload.calloutDetail))
            {
                computed.Detail = payload.calloutDetail.Trim();
            }

            return computed;
        }

        /// <summary>
        /// Formats per-lap DSI progression cleanly: e.g. "Lap 1: 68.2 | Lap 2: 73.0 (+4.8) | Lap 3: 78.4 (+5.4)".
        /// </summary>
        public static string FormatPerLapProgressionText(HowIGetBetterPayload payload, bool useRichColorTags = true)
        {
            if (payload == null) return string.Empty;

            if (payload.perLapDsi == null || payload.perLapDsi.Length == 0)
            {
                return $"Lap {Mathf.Max(1, payload.lapNumber)}: {Mathf.Clamp(payload.dsi, 0f, 100f):F1}";
            }

            var parts = new List<string>(payload.perLapDsi.Length);
            int start = Mathf.Max(0, payload.perLapDsi.Length - 6);
            for (int i = start; i < payload.perLapDsi.Length; i++)
            {
                float score = Mathf.Clamp(payload.perLapDsi[i], 0f, 100f);
                string deltaChunk = string.Empty;
                if (i > 0)
                {
                    float d = score - Mathf.Clamp(payload.perLapDsi[i - 1], 0f, 100f);
                    string dSign = d > 0.05f ? "+" : string.Empty;
                    if (useRichColorTags)
                    {
                        string dHex = d > 0.05f ? "40E68C" : (d < -0.05f ? "FA5C61" : "A8BAD6");
                        deltaChunk = $" <color=#{dHex}>({dSign}{d:F1})</color>";
                    }
                    else
                    {
                        deltaChunk = $" ({dSign}{d:F1})";
                    }
                }

                if (useRichColorTags)
                {
                    Color c = EvaluateDsiTierColor(score, out _);
                    string hex = ColorUtility.ToHtmlStringRGB(c);
                    parts.Add($"Lap {i + 1}: <color=#{hex}><b>{score:F1}</b></color>{deltaChunk}");
                }
                else
                {
                    parts.Add($"Lap {i + 1}: {score:F1}{deltaChunk}");
                }
            }

            return string.Join(" | ", parts);
        }

        /// <summary>
        /// Positions the World Space coaching HUD ~0.45m above RaceTrackShell and faces the active user
        /// horizontally without ever modifying or locking OVRCameraRig / CenterEyeAnchor rotation.
        /// </summary>
        [ContextMenu("How I Get Better / Position Panel Above Track")]
        public void PositionPanelAboveTrackFacingUser()
        {
            if (IsHeadlessOrServer() || diagnosticPanelRoot == null) return;

            ResolveSceneReferences();
            EnforceWorldSpaceCanvasMode();

            Camera activeCam = TrackCameraFramer.ResolveActiveCamera();
            if (trackRoot != null)
            {
                Vector3 anchorPos = trackRoot.position + (Vector3.up * panelHeightAboveTrackMeters);
                diagnosticPanelRoot.transform.position = anchorPos;
                OrientPanelYawTowardUser(smooth: false);
            }
            else if (activeCam != null)
            {
                Vector3 flatForward = activeCam.transform.forward;
                flatForward.y = 0f;
                if (flatForward.sqrMagnitude < 0.0001f) flatForward = Vector3.forward;
                flatForward.Normalize();

                diagnosticPanelRoot.transform.position = activeCam.transform.position + (flatForward * fallbackDistanceFromCameraMeters);
                diagnosticPanelRoot.transform.rotation = Quaternion.LookRotation(flatForward, Vector3.up);
            }

            if (diagnosticCanvas != null && diagnosticCanvas.renderMode == RenderMode.WorldSpace && activeCam != null)
            {
                diagnosticCanvas.worldCamera = activeCam;
            }
        }

        private void OrientPanelYawTowardUser(bool smooth)
        {
            if (diagnosticPanelRoot == null) return;
            Camera activeCam = TrackCameraFramer.ResolveActiveCamera();
            if (activeCam == null) return;

            // World Space Canvas front face points along -forward (text reads cleanly when panel forward points away from user)
            Vector3 awayFromUser = diagnosticPanelRoot.transform.position - activeCam.transform.position;
            awayFromUser.y = 0f;
            if (awayFromUser.sqrMagnitude < 0.0001f) return;

            Quaternion targetRot = Quaternion.LookRotation(awayFromUser.normalized, Vector3.up);
            if (smooth)
            {
                float t = 1f - Mathf.Exp(-6f * Time.unscaledDeltaTime);
                diagnosticPanelRoot.transform.rotation = Quaternion.Slerp(diagnosticPanelRoot.transform.rotation, targetRot, t);
            }
            else
            {
                diagnosticPanelRoot.transform.rotation = targetRot;
            }
        }

        private void EnforceWorldSpaceCanvasMode()
        {
            if (diagnosticCanvas == null && diagnosticPanelRoot != null)
            {
                diagnosticCanvas = diagnosticPanelRoot.GetComponent<Canvas>();
            }

            if (diagnosticCanvas != null && diagnosticCanvas.renderMode != RenderMode.WorldSpace)
            {
                diagnosticCanvas.renderMode = RenderMode.WorldSpace;
            }
        }

        private IEnumerator ReplayWorstCornerCoroutine(HowIGetBetterPayload payload)
        {
            _isReplaying = true;
            _isFrozenOnWorstCorner = false;

            Vector3[] ghostWorld = ConvertPointsToWorld(payload.ghostPoints, payload.pointsAreTrackLocal);
            Vector3[] playerWorld = ConvertPointsToWorld(payload.playerPoints, payload.pointsAreTrackLocal);
            int pointCount = Mathf.Min(ghostWorld.Length, playerWorld.Length);

            if (pointCount < 2)
            {
                if (payload.worstTrackPos.sqrMagnitude > 0.0001f && trackRoot != null)
                {
                    EnsureReplayVisuals();
                    ShowReplayVisuals();
                    Vector3 worstWorld = trackRoot.TransformPoint(new Vector3(payload.worstTrackPos.x, pathElevationLocal, payload.worstTrackPos.y));
                    ShowWorstCornerBeacon(worstWorld, worstWorld, payload.spatialErrorCm);
                    UpdatePulsingMarker(worstWorld, 1f);

                    do
                    {
                        _isFrozenOnWorstCorner = true;
                        SetReplayStatus($"WORST CORNER HIGHLIGHT  •  GAP {payload.spatialErrorCm:F1} cm");
                        OnFreezeFrameEntered?.Invoke(Mathf.Max(0, payload.worstFrameIdx), payload.spatialErrorCm);

                        float elapsed = 0f;
                        while (elapsed < Mathf.Max(0.25f, freezeFrameDurationSeconds))
                        {
                            elapsed += Time.unscaledDeltaTime;
                            float pulse = 0.5f + 0.5f * Mathf.Sin(elapsed * 8.0f);
                            UpdatePulsingMarker(worstWorld, 0.7f + 0.6f * pulse);
                            OrientBeaconLabelTowardCamera();
                            yield return null;
                        }
                        _isFrozenOnWorstCorner = false;
                        OnReplayLoopCompleted?.Invoke();
                    }
                    while (loopCornerReplay && isActiveAndEnabled);
                }
                else
                {
                    SetReplayStatus("POST-RUN DIAGNOSTIC READY");
                    OnReplayLoopCompleted?.Invoke();
                }

                _isReplaying = false;
                _replayCoroutine = null;
                yield break;
            }

            EnsureReplayVisuals();
            ShowReplayVisuals();

            int worstIdx = Mathf.Clamp(ResolveWorstFrameIndexWithTrackPos(payload, out _), 0, pointCount - 1);
            float sampleHz = Mathf.Clamp(payload.sampleRateHz, 5f, 120f);
            float slowMo = Mathf.Clamp(replaySlowMoScale, 0.15f, 1.0f);

            int leadInFrames = Mathf.Max(6, Mathf.RoundToInt(leadInWindowSeconds * sampleHz));
            int leadOutFrames = Mathf.Max(0, Mathf.RoundToInt(leadOutWindowSeconds * sampleHz));
            int startIdx = Mathf.Max(0, worstIdx - leadInFrames);
            int endIdx = Mathf.Min(pointCount - 1, worstIdx + leadOutFrames);
            if (startIdx == worstIdx && pointCount > 1) startIdx = 0;

            float framesPerSecond = sampleHz * slowMo;

            do
            {
                // Re-convert each loop in case RaceTrackShell was moved/re-aligned in Quest MR
                ghostWorld = ConvertPointsToWorld(payload.ghostPoints, payload.pointsAreTrackLocal);
                playerWorld = ConvertPointsToWorld(payload.playerPoints, payload.pointsAreTrackLocal);

                if (_worstBeacon != null) _worstBeacon.gameObject.SetActive(false);
                if (_worstMarkerPulse != null) _worstMarkerPulse.gameObject.SetActive(false);

                // Phase 1: 0.4x slow-motion lead-in approaching worstFrameIdx
                SetReplayStatus($"SLOW-MO REPLAY ({slowMo:0.0}x)  •  APPROACHING WORST CORNER");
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

                // Snap onto peak mistake point
                Vector3 worstGhostPos = ghostWorld[worstIdx];
                Vector3 worstPlayerPos = playerWorld[worstIdx];
                Vector3 worstMidPos = (worstGhostPos + worstPlayerPos) * 0.5f;
                float divergenceCm = payload.spatialErrorCm > 0.1f
                    ? payload.spatialErrorCm
                    : Vector3.Distance(worstGhostPos, worstPlayerPos) * 100f;

                UpdateTrailLines(ghostWorld, playerWorld, startIdx, worstIdx, worstGhostPos, worstPlayerPos);
                UpdateMarkersAndDivergence(worstGhostPos, worstPlayerPos, pulseIntensity: 1f);
                ShowWorstCornerBeacon(worstGhostPos, worstPlayerPos, divergenceCm);
                UpdatePulsingMarker(worstMidPos, 1f);

                // Phase 2: 1.5s freeze-frame right on the mistake with pulsing yellow divergence highlight
                _isFrozenOnWorstCorner = true;
                SetReplayStatus($"FREEZE FRAME ({freezeFrameDurationSeconds:0.0}s)  •  PEAK GAP {divergenceCm:F1} cm");
                OnFreezeFrameEntered?.Invoke(worstIdx, divergenceCm);

                float freezeElapsed = 0f;
                float freezeDur = Mathf.Max(0.25f, freezeFrameDurationSeconds);
                while (freezeElapsed < freezeDur)
                {
                    freezeElapsed += Time.unscaledDeltaTime;
                    float pulse = 0.5f + 0.5f * Mathf.Sin(freezeElapsed * 9.0f);
                    UpdateMarkersAndDivergence(worstGhostPos, worstPlayerPos, pulseIntensity: 0.65f + 0.35f * pulse);
                    UpdatePulsingMarker(worstMidPos, 0.85f + 0.55f * pulse);
                    OrientBeaconLabelTowardCamera();
                    yield return null;
                }

                _isFrozenOnWorstCorner = false;

                // Phase 3: Brief 0.4x exit follow-through past worstFrameIdx
                if (endIdx > worstIdx)
                {
                    SetReplayStatus($"SLOW-MO EXIT ({slowMo:0.0}x)");
                    cursor = worstIdx;
                    while (cursor < endIdx)
                    {
                        int floorIdx = Mathf.Clamp(Mathf.FloorToInt(cursor), worstIdx, endIdx);
                        int ceilIdx = Mathf.Min(floorIdx + 1, endIdx);
                        float frac = cursor - floorIdx;

                        Vector3 gPos = Vector3.Lerp(ghostWorld[floorIdx], ghostWorld[ceilIdx], frac);
                        Vector3 pPos = Vector3.Lerp(playerWorld[floorIdx], playerWorld[ceilIdx], frac);

                        UpdateTrailLines(ghostWorld, playerWorld, startIdx, floorIdx, gPos, pPos);
                        UpdateMarkersAndDivergence(worstGhostPos, worstPlayerPos, pulseIntensity: 0.65f);
                        if (_ghostMarker != null) _ghostMarker.position = gPos;
                        if (_playerMarker != null) _playerMarker.position = pPos;
                        OrientBeaconLabelTowardCamera();

                        cursor += Time.unscaledDeltaTime * framesPerSecond;
                        yield return null;
                    }

                    UpdateTrailLines(ghostWorld, playerWorld, startIdx, endIdx, ghostWorld[endIdx], playerWorld[endIdx]);
                }

                OnReplayLoopCompleted?.Invoke();

                if (loopCornerReplay)
                {
                    SetReplayStatus($"LOOPING CORNER REPLAY ({slowMo:0.0}x)  •  PEAK GAP {divergenceCm:F1} cm");
                    float pauseElapsed = 0f;
                    while (pauseElapsed < loopRestartPauseSeconds)
                    {
                        pauseElapsed += Time.unscaledDeltaTime;
                        OrientBeaconLabelTowardCamera();
                        yield return null;
                    }
                }
            }
            while (loopCornerReplay && isActiveAndEnabled);

            SetReplayStatus($"REPLAY COMPLETE  •  PEAK GAP {payload.spatialErrorCm:F1} cm");
            _isReplaying = false;
            _replayCoroutine = null;
        }

        private int ResolveWorstFrameIndexWithTrackPos(HowIGetBetterPayload payload, out float maxDivergenceMeters)
        {
            int idx = payload.ResolveWorstFrameIndex(out maxDivergenceMeters);

            if (payload.worstTrackPos.sqrMagnitude > 0.0001f
                && payload.playerPoints != null
                && payload.playerPoints.Length > 0
                && (payload.worstFrameIdx < 0 || payload.worstFrameIdx >= payload.playerPoints.Length))
            {
                int bestIdx = 0;
                float bestSq = float.MaxValue;
                for (int i = 0; i < payload.playerPoints.Length; i++)
                {
                    Vector2 p2 = new Vector2(payload.playerPoints[i].x, payload.playerPoints[i].z);
                    float sq = (p2 - payload.worstTrackPos).sqrMagnitude;
                    if (sq < bestSq)
                    {
                        bestSq = sq;
                        bestIdx = i;
                    }
                }

                payload.worstFrameIdx = bestIdx;
                if (payload.ghostPoints != null && bestIdx < payload.ghostPoints.Length)
                {
                    maxDivergenceMeters = Vector3.Distance(payload.ghostPoints[bestIdx], payload.playerPoints[bestIdx]);
                }
                return bestIdx;
            }

            return idx;
        }

        private void UpdateDiagnosticPanelUI(
            HowIGetBetterPayload payload,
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
                string driverHeader = string.IsNullOrWhiteSpace(payload.displayName) ? "SIM_DRIVER" : payload.displayName.Trim();
                string lapSuffix = payload.targetLaps > 0
                    ? $"LAP {Mathf.Max(1, payload.lapNumber)}/{payload.targetLaps}"
                    : $"LAP {Mathf.Max(1, payload.lapNumber)}";
                dsiTierLabelText.text = $"DSI  •  {tierLabel}  •  {lapSuffix}  ({driverHeader})";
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
                perLapBreakdownText.text = FormatPerLapProgressionText(payload, useRichColorTags: true);
            }

            if (mistakeTitleText != null)
            {
                mistakeTitleText.text = $"{callout.Title.ToUpperInvariant()}  <size=72%><color=#FFE033>[{callout.MetricBadge}]</color></size>";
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
                    $"Spatial Error: <b>{shownErrorCm:F1} cm</b>  |  Steering Jerk: <b>{payload.meanJerk:F2}</b>  |  Turn-In Lag: <b>{payload.reactionLagMs:F0} ms</b>  |  Apex Speed Delta: <b>{velSign}{payload.apexDeltaMps:F2} m/s</b>";
            }

            if (mistakeAccentBar != null)
            {
                mistakeAccentBar.color = callout.Category == MistakeCategory.MissedApexWideLine || callout.Category == MistakeCategory.LateTurnIn
                    ? playerPathColor
                    : divergenceColor;
            }
        }

        private void SyncPayloadToDsiTracker(HowIGetBetterPayload payload)
        {
            if (dsiTracker == null || payload == null) return;

            string racerId = string.IsNullOrWhiteSpace(payload.vid) ? "sim_racer" : payload.vid.Trim();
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

        private HowIGetBetterPayload NormalizeAndHydratePayload(HowIGetBetterPayload src)
        {
            float[] perLapCopy = (src.perLapDsi != null && src.perLapDsi.Length > 0)
                ? (float[])src.perLapDsi.Clone()
                : new[] { Mathf.Clamp(src.dsi, 0f, 100f) };

            Vector3[] ghostPts = src.ghostPoints;
            Vector3[] playerPts = src.playerPoints;
            bool pointsLocal = src.pointsAreTrackLocal;
            float sampleHz = src.sampleRateHz > 0.1f ? src.sampleRateHz : 30f;

            if (ghostPts == null || ghostPts.Length < 2 || playerPts == null || playerPts.Length < 2)
            {
                LapTrajectoryBuffer chosen = SelectBestRecordedLapBuffer(src.lapNumber);
                if (chosen != null && chosen.GhostLocal.Count >= 2 && chosen.PlayerLocal.Count >= 2)
                {
                    int count = Mathf.Min(chosen.GhostLocal.Count, chosen.PlayerLocal.Count);
                    ghostPts = new Vector3[count];
                    playerPts = new Vector3[count];
                    for (int i = 0; i < count; i++)
                    {
                        ghostPts[i] = chosen.GhostLocal[i];
                        playerPts[i] = chosen.PlayerLocal[i];
                    }
                    pointsLocal = true;
                    sampleHz = localSampleRateHz;
                }
            }

            return new HowIGetBetterPayload
            {
                vid = string.IsNullOrWhiteSpace(src.vid) ? "sim_racer" : src.vid.Trim(),
                displayName = string.IsNullOrWhiteSpace(src.displayName) ? "SIM_DRIVER" : src.displayName.Trim(),
                dsi = Mathf.Clamp(src.dsi, 0f, 100f),
                lapNumber = Mathf.Max(1, src.lapNumber),
                targetLaps = Mathf.Max(0, src.targetLaps),
                isRunComplete = src.isRunComplete,
                perLapDsi = perLapCopy,
                spatialErrorCm = Mathf.Max(0f, src.spatialErrorCm),
                meanJerk = Mathf.Max(0f, src.meanJerk),
                reactionLagMs = Mathf.Max(0f, src.reactionLagMs),
                apexDeltaMps = src.apexDeltaMps,
                worstFrameIdx = src.worstFrameIdx,
                worstTrackPos = src.worstTrackPos,
                topFactor = src.topFactor ?? string.Empty,
                calloutTitle = src.calloutTitle ?? string.Empty,
                calloutDetail = src.calloutDetail ?? string.Empty,
                ghostPoints = ghostPts,
                playerPoints = playerPts,
                pointsAreTrackLocal = pointsLocal,
                sampleRateHz = sampleHz
            };
        }

        private LapTrajectoryBuffer SelectBestRecordedLapBuffer(int requestedLap)
        {
            if (_lapBuffers.TryGetValue(requestedLap, out LapTrajectoryBuffer exact) && exact.GhostLocal.Count >= 2)
            {
                return exact;
            }

            // Fall back to the highest recorded lap buffer that contains samples
            LapTrajectoryBuffer best = null;
            int bestLap = -1;
            foreach (var kvp in _lapBuffers)
            {
                if (kvp.Value != null && kvp.Value.GhostLocal.Count >= 2 && kvp.Key > bestLap)
                {
                    bestLap = kvp.Key;
                    best = kvp.Value;
                }
            }

            return best;
        }

        private LapTrajectoryBuffer GetOrCreateLapBuffer(int lapNumber)
        {
            int lapKey = Mathf.Max(1, lapNumber);
            if (!_lapBuffers.TryGetValue(lapKey, out LapTrajectoryBuffer buf))
            {
                buf = new LapTrajectoryBuffer();
                _lapBuffers[lapKey] = buf;
            }
            return buf;
        }

        private void ClearAllLapBuffers()
        {
            foreach (var kvp in _lapBuffers)
            {
                kvp.Value?.Clear();
            }
            _lapBuffers.Clear();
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

            if (!recordLocalTrajectoryBuffer || !isInProgress || trackRoot == null) return;

            float sampleInterval = 1f / Mathf.Max(10f, localSampleRateHz);
            _sampleAccumulator += Time.deltaTime;
            if (_sampleAccumulator < sampleInterval) return;

            // Step at fixed 30 Hz cadence without drift
            _sampleAccumulator = Mathf.Min(_sampleAccumulator - sampleInterval, sampleInterval);

            if (TryFindActiveGhostAndSimCar(out Transform ghostTf, out Transform simCarTf))
            {
                LapTrajectoryBuffer buf = GetOrCreateLapBuffer(_currentRecordingLap);
                Vector3 ghostLocal = trackRoot.InverseTransformPoint(ghostTf.position);
                Vector3 playerLocal = trackRoot.InverseTransformPoint(simCarTf.position);

                if (buf.GhostLocal.Count >= maxSamplesPerLap)
                {
                    buf.GhostLocal.RemoveAt(0);
                    buf.PlayerLocal.RemoveAt(0);
                }

                buf.GhostLocal.Add(ghostLocal);
                buf.PlayerLocal.Add(playerLocal);
            }
        }

        private bool TryFindActiveGhostAndSimCar(out Transform ghostCar, out Transform simCar)
        {
            ghostCar = null;
            simCar = null;
            if (trackRoot == null) return false;

            CarState[] states = trackRoot.GetComponentsInChildren<CarState>(true);
            for (int i = 0; i < states.Length; i++)
            {
                CarState st = states[i];
                if (st == null || !st.gameObject.activeInHierarchy || !st.IsActive) continue;

                var data = st.GetComponent<CarDataNetwork>();
                string vid = data != null ? data.Vid : string.Empty;

                if (CarState.IsGhostVehicle(vid, vehicleType: 1, objectName: st.name))
                {
                    ghostCar = st.transform;
                }
                else
                {
                    if (simCar == null || (st.Object != null && st.Object.IsValid && st.Object.HasInputAuthority))
                    {
                        simCar = st.transform;
                    }
                }
            }

            return ghostCar != null && simCar != null;
        }

        private Vector3[] ConvertPointsToWorld(Vector3[] points, bool pointsAreTrackLocal)
        {
            if (points == null || points.Length == 0) return Array.Empty<Vector3>();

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

        private void EnsureReplayVisuals()
        {
            if (_replayVisualsRoot != null) return;

            _replayVisualsRoot = new GameObject("HowIGetBetterReplayVisuals");
            _replayVisualsRoot.transform.SetParent(transform, false);

            Shader unlitShader = Shader.Find("Sprites/Default") ?? Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
            _lineMaterial = new Material(unlitShader);
            _ghostMarkerMat = CreateSolidMaterial(unlitShader, ghostPathColor);
            _playerMarkerMat = CreateSolidMaterial(unlitShader, playerPathColor);
            _divergenceMarkerMat = CreateSolidMaterial(unlitShader, divergenceColor);

            float scale = trackRoot != null ? Mathf.Max(0.15f, Mathf.Abs(trackRoot.lossyScale.x)) : 1f;
            float lineW = pathLineWidthLocal * scale;

            _ghostLine = CreateLineRenderer("GhostCornerPath_NeonGreen", _replayVisualsRoot.transform, ghostPathColor, lineW);
            _playerLine = CreateLineRenderer("SimCarCornerPath_Red", _replayVisualsRoot.transform, playerPathColor, lineW);
            _divergenceLine = CreateLineRenderer("PeakDivergenceLine_Yellow", _replayVisualsRoot.transform, divergenceColor, lineW * 1.3f);

            float diameter = replayMarkerRadiusLocal * 2f * scale;
            _ghostMarker = CreateMarkerSphere("GhostReplayMarker", _replayVisualsRoot.transform, _ghostMarkerMat, diameter);
            _playerMarker = CreateMarkerSphere("SimCarReplayMarker", _replayVisualsRoot.transform, _playerMarkerMat, diameter);
            _worstMarkerPulse = CreateMarkerSphere("PeakMistakePulseMarker_Yellow", _replayVisualsRoot.transform, _divergenceMarkerMat, diameter * 1.15f);
            _worstMarkerPulse.gameObject.SetActive(false);

            GameObject beaconGo = new GameObject("WorstCornerBeacon");
            beaconGo.transform.SetParent(_replayVisualsRoot.transform, false);
            _worstBeacon = beaconGo.transform;

            GameObject pin = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pin.name = "BeaconPin_Yellow";
            pin.transform.SetParent(_worstBeacon, false);
            DestroyCollider(pin);
            pin.transform.localScale = new Vector3(diameter * 0.25f, 0.14f * scale, diameter * 0.25f);
            pin.transform.localPosition = new Vector3(0f, 0.14f * scale, 0f);
            var pinRenderer = pin.GetComponent<Renderer>();
            if (pinRenderer != null) pinRenderer.sharedMaterial = _divergenceMarkerMat;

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

                Color c = Color.Lerp(new Color(1f, 0.88f, 0.20f, 0.85f), Color.white, Mathf.Clamp01(pulseIntensity) * 0.35f);
                _divergenceLine.startColor = c;
                _divergenceLine.endColor = c;
            }
        }

        private void UpdatePulsingMarker(Vector3 worldPos, float scaleMultiplier)
        {
            if (_worstMarkerPulse == null) return;

            if (!_worstMarkerPulse.gameObject.activeSelf)
            {
                _worstMarkerPulse.gameObject.SetActive(true);
            }

            float scale = trackRoot != null ? Mathf.Max(0.15f, Mathf.Abs(trackRoot.lossyScale.x)) : 1f;
            float baseDiameter = replayMarkerRadiusLocal * 2.3f * scale;
            _worstMarkerPulse.position = worldPos;
            _worstMarkerPulse.localScale = Vector3.one * (baseDiameter * Mathf.Max(0.4f, scaleMultiplier));
        }

        private void ShowWorstCornerBeacon(Vector3 ghostPos, Vector3 playerPos, float divergenceCm)
        {
            if (_worstBeacon == null) return;

            _worstBeacon.gameObject.SetActive(true);
            _worstBeacon.position = (ghostPos + playerPos) * 0.5f;

            if (_worstBeaconLabel != null)
            {
                _worstBeaconLabel.text = $"<color=#FFE033><b>PEAK MISTAKE</b></color>\n<size=82%>GAP {divergenceCm:F1} cm</size>";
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
            if (_replayVisualsRoot != null) _replayVisualsRoot.SetActive(true);
        }

        private void HideReplayVisuals()
        {
            if (_ghostLine != null) _ghostLine.positionCount = 0;
            if (_playerLine != null) _playerLine.positionCount = 0;
            if (_divergenceLine != null) _divergenceLine.positionCount = 0;
            if (_worstBeacon != null) _worstBeacon.gameObject.SetActive(false);
            if (_worstMarkerPulse != null) _worstMarkerPulse.gameObject.SetActive(false);
            if (_replayVisualsRoot != null) _replayVisualsRoot.SetActive(false);
        }

        private void DestroyReplayVisuals()
        {
            if (_replayVisualsRoot != null) { Destroy(_replayVisualsRoot); _replayVisualsRoot = null; }
            if (_lineMaterial != null) { Destroy(_lineMaterial); _lineMaterial = null; }
            if (_ghostMarkerMat != null) { Destroy(_ghostMarkerMat); _ghostMarkerMat = null; }
            if (_playerMarkerMat != null) { Destroy(_playerMarkerMat); _playerMarkerMat = null; }
            if (_divergenceMarkerMat != null) { Destroy(_divergenceMarkerMat); _divergenceMarkerMat = null; }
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
            if (col != null) Destroy(col);
        }

        private void BuildIllustrativeCornerTrajectories(int sampleCount, out Vector3[] ghostPts, out Vector3[] playerPts)
        {
            int count = Mathf.Clamp(sampleCount, 30, 180);
            ghostPts = new Vector3[count];
            playerPts = new Vector3[count];

            float radius = 0.85f;
            for (int i = 0; i < count; i++)
            {
                float t = i / (float)(count - 1);
                float angle = Mathf.Lerp(-Mathf.PI * 0.45f, Mathf.PI * 0.45f, t);

                Vector3 gLocal = new Vector3(Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);
                float envelope = Mathf.Exp(-Mathf.Pow((t - 0.62f) / 0.16f, 2f));
                Vector3 radialOut = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));

                ghostPts[i] = gLocal;
                playerPts[i] = gLocal + radialOut * (0.24f * envelope);
            }
        }

        private void SubscribeToRelay()
        {
            if (_isSubscribed) return;

            if (diagnosticRelay != null)
            {
                diagnosticRelay.OnLapDsiUpdated -= HandleRelayLapDsiUpdate;
                diagnosticRelay.OnLapDsiUpdated += HandleRelayLapDsiUpdate;
                diagnosticRelay.OnHowIGetBetterTriggered -= HandleRelayHowIGetBetterTriggered;
                diagnosticRelay.OnHowIGetBetterTriggered += HandleRelayHowIGetBetterTriggered;
            }

            NetworkHowIGetBetterRelay.OnAnyLapDsiUpdated -= HandleAnyRelayLapDsiUpdate;
            NetworkHowIGetBetterRelay.OnAnyLapDsiUpdated += HandleAnyRelayLapDsiUpdate;
            NetworkHowIGetBetterRelay.OnAnyHowIGetBetterTriggered -= HandleAnyRelayHowIGetBetterTriggered;
            NetworkHowIGetBetterRelay.OnAnyHowIGetBetterTriggered += HandleAnyRelayHowIGetBetterTriggered;
            _isSubscribed = true;
        }

        private void UnsubscribeFromRelay()
        {
            if (diagnosticRelay != null)
            {
                diagnosticRelay.OnLapDsiUpdated -= HandleRelayLapDsiUpdate;
                diagnosticRelay.OnHowIGetBetterTriggered -= HandleRelayHowIGetBetterTriggered;
            }

            NetworkHowIGetBetterRelay.OnAnyLapDsiUpdated -= HandleAnyRelayLapDsiUpdate;
            NetworkHowIGetBetterRelay.OnAnyHowIGetBetterTriggered -= HandleAnyRelayHowIGetBetterTriggered;
            _isSubscribed = false;
        }

        private void HandleAnyRelayLapDsiUpdate(NetworkHowIGetBetterRelay sourceRelay, HowIGetBetterPayload payload)
        {
            if (diagnosticRelay != null && sourceRelay == diagnosticRelay) return;
            if (sourceRelay != null && sourceRelay.gameObject.scene != gameObject.scene) return;
            HandleRelayLapDsiUpdate(payload);
        }

        private void HandleAnyRelayHowIGetBetterTriggered(NetworkHowIGetBetterRelay sourceRelay, HowIGetBetterPayload payload)
        {
            if (diagnosticRelay != null && sourceRelay == diagnosticRelay) return;
            if (sourceRelay != null && sourceRelay.gameObject.scene != gameObject.scene) return;
            HandleRelayHowIGetBetterTriggered(payload);
        }

        private void HandleRelayLapDsiUpdate(HowIGetBetterPayload payload)
        {
            if (IsHeadlessOrServer() || payload == null) return;

            // Advance active per-lap buffer cleanly to the next lap while preserving completed lap's 30 Hz samples
            _currentRecordingLap = Mathf.Max(_currentRecordingLap, payload.lapNumber + 1);

            if (syncReceivedLapsToDsiTracker)
            {
                ResolveSceneReferences();
                SyncPayloadToDsiTracker(payload);
            }
        }

        private void HandleRelayHowIGetBetterTriggered(HowIGetBetterPayload payload)
        {
            if (IsHeadlessOrServer() || !autoTriggerOnFinalRelayReceipt) return;
            TriggerHowIGetBetter(payload);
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
                diagnosticRelay = GetComponent<NetworkHowIGetBetterRelay>()
                    ?? FindInOwnScene<NetworkHowIGetBetterRelay>();
            }

            if (trackRoot == null)
            {
                if (diagnosticRelay != null) trackRoot = diagnosticRelay.transform;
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
            if (replayStatusText != null) replayStatusText.text = text;
        }

        private void SetPanelVisible(bool visible)
        {
            if (IsHeadlessOrServer()) visible = false;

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
            if (Application.isBatchMode) return true;
            if (diagnosticRelay != null && diagnosticRelay.Runner != null && diagnosticRelay.Runner.IsServer) return true;
            if (_raceAnimationController != null && _raceAnimationController.Runner != null && _raceAnimationController.Runner.IsServer) return true;
            return false;
        }

        private static Color EvaluateDsiTierColor(float score, out string tierLabel)
        {
            if (score >= 85f) { tierLabel = "ELITE"; return new Color(0.22f, 0.90f, 0.56f, 1f); }
            if (score >= 70f) { tierLabel = "STRONG"; return new Color(0.24f, 0.78f, 0.98f, 1f); }
            if (score >= 55f) { tierLabel = "DEVELOPING"; return new Color(0.98f, 0.76f, 0.24f, 1f); }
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
