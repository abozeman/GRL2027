using System;
using Assets.Scripts.Playables;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Audio;
using UnityEngine.Playables;

namespace Racing.Playables
{
    /// <summary>
    /// Orchestrates the dynamic race playable sequence across race phases:
    /// PreRace (>= 15-20s floor):
    ///   Step 1: Animated track draw (_Draw_Amount 0 -> 1 over trackDrawDurationSeconds).
    ///   Step 2: Once track draw completes, start lead-up music AND smoothly move the camera into the
    ///           track center looking toward/down at the start line and ~2x scaled start lights.
    ///   Step 3: After the camera move reaches its framing position, raise the ~2x start lights out of
    ///           the ground so both the start line and start lights are framed as cars spawn/cross.
    /// InProgress: Trigger InProgress music transition (with seamless lead-up music fallback if inProgressMusicClip is unassigned).
    /// Finished / Reset: Clean end-of-race handling and full cycle reset for repeated Play Mode runs.
    /// </summary>
    public partial class DynamicRaceGraphManager : MonoBehaviour
    {
        [Header("Phase Timing Floors")]
        [Tooltip("Minimum enforced Pre-Race duration in seconds (always clamped to at least 15.0s).")]
        [SerializeField, Min(15f)] private double minPreRaceDurationSeconds = PlayableTimeMath.DefaultMinPreRaceDurationSeconds;

        [Header("Pre-Race Sequence Timing")]
        [Tooltip("Step 1: Duration in seconds to scrub _Draw_Amount from 0 to 1.")]
        [SerializeField, Min(0.1f)] private double trackDrawDurationSeconds = 3.0;

        [Tooltip("Step 2: Duration in seconds to smoothly move the camera to track center framing the start line & ~2x start lights.")]
        [SerializeField, Min(0.1f)] private double postDrawCameraMoveDurationSeconds = 2.0;

        [Tooltip("Step 3: Additional delay after the post-draw camera move completes before raising the ~2x start lights.")]
        [SerializeField, Min(0f)] private double startLightsLiftDelayAfterDrawSeconds = 0.25;

        [Tooltip("Step 3: Duration in seconds for the ~2x start lights to smoothly lift out of the ground.")]
        [SerializeField, Min(0.1f)] private double startLightsLiftDurationSeconds = 3.0;

        [Header("Track Draw Integration")]
        [Tooltip("Active TrackDrawPlayableController (drives _Draw_Amount across track LineRenderers).")]
        [SerializeField] private TrackDrawPlayableController trackDrawPlayableController;

        [Tooltip("Optional alternative TrackDrawController (MaterialPropertyBlock-based) if used instead.")]
        [SerializeField] private TrackDrawController trackDrawController;

        [Header("Post-Draw Camera Framing")]
        [Tooltip("Optional TrackCameraFramer (auto-resolved from LocalXRPersistence if left empty).")]
        [SerializeField] private TrackCameraFramer trackCameraFramer;

        [Header("Start Lights Integration")]
        [Tooltip("StartLightLiftController synchronized with the Pre-Race lift and phase bulb states.")]
        [SerializeField] private StartLightLiftController startLightLiftController;

        [Header("Music Integration")]
        [Tooltip("Dedicated RaceMusicController for continuous lead-up music, InProgress transition, and stingers.")]
        [SerializeField] private RaceMusicController raceMusicController;

        [Tooltip("Snap music weights/offsets immediately when elapsed time indicates a late join or fast-forward.")]
        [SerializeField] private double lateJoinSnapThresholdSeconds = 0.25;

        [Tooltip("Optional event types that also trigger a music stinger alongside visual/audio injection.")]
        [SerializeField]
        private RaceDynamicEventType[] stingerEventTypes =
        {
            RaceDynamicEventType.TrackIntro
        };

        private Func<double> _clockProvider;
        private RacePhase _currentPhase = RacePhase.None;
        private double _currentPhaseStartTime;
        private double _currentPhaseDuration;
        private bool _isFinalCountdown;
        private int _activeTurnIndex;

        // Pre-Race sequence state (Draw -> Music & Camera Move -> Start Lights Lift)
        private bool _preRaceSequenceActive;
        private double _preRaceStartTime;
        private bool _preRaceTrackDrawStarted;
        private bool _preRaceMusicStarted;
        private bool _preRaceCameraMoveStarted;
        private bool _preRaceLightsLiftStarted;
        private double _leadUpMusicStartTime;
        private Coroutine _fallbackCameraCoroutine;
        private readonly TrackCameraFramer.CarFollowState _fallbackFollowState = new TrackCameraFramer.CarFollowState();

        public double MinPreRaceDurationSeconds => PlayableTimeMath.ClampPreRaceFloor(minPreRaceDurationSeconds);
        public double TrackDrawDurationSeconds => Math.Max(0.1, trackDrawDurationSeconds);
        public double MusicStartOffsetSeconds => TrackDrawDurationSeconds;
        public double PostDrawCameraMoveOffsetSeconds => TrackDrawDurationSeconds;
        public double PostDrawCameraMoveDurationSeconds => Math.Max(0.1, postDrawCameraMoveDurationSeconds);
        public double StartLightsLiftOffsetSeconds =>
            TrackDrawDurationSeconds + PostDrawCameraMoveDurationSeconds + Math.Max(0.0, startLightsLiftDelayAfterDrawSeconds);
        public double StartLightsLiftDurationSeconds => Math.Max(0.1, startLightsLiftDurationSeconds);

        public RacePhase CurrentPhase => _currentPhase;
        public double CurrentPhaseDuration => _currentPhaseDuration;
        public int ActiveTurnIndex => _activeTurnIndex;
        public bool PreRaceTrackDrawStarted => _preRaceTrackDrawStarted;
        public bool PreRaceMusicStarted => _preRaceMusicStarted;
        public bool PreRaceCameraMoveStarted => _preRaceCameraMoveStarted;
        public bool PreRaceLightsLiftStarted => _preRaceLightsLiftStarted;

        public void SetActiveTurnIndex(int turnIndex)
        {
            _activeTurnIndex = Mathf.Max(0, turnIndex);
        }

        public RaceMusicController MusicController
        {
            get => raceMusicController;
            set => raceMusicController = value;
        }

        public StartLightLiftController StartLightsController
        {
            get => startLightLiftController;
            set => startLightLiftController = value;
        }

        public TrackDrawPlayableController TrackDrawPlayable
        {
            get => trackDrawPlayableController;
            set => trackDrawPlayableController = value;
        }

        protected virtual void OnValidate()
        {
            minPreRaceDurationSeconds = PlayableTimeMath.ClampPreRaceFloor(minPreRaceDurationSeconds);
            trackDrawDurationSeconds = Math.Max(0.1, trackDrawDurationSeconds);
            postDrawCameraMoveDurationSeconds = Math.Max(0.1, postDrawCameraMoveDurationSeconds);
            startLightsLiftDelayAfterDrawSeconds = Math.Max(0.0, startLightsLiftDelayAfterDrawSeconds);
            startLightsLiftDurationSeconds = Math.Max(0.1, startLightsLiftDurationSeconds);
        }

        protected virtual void Awake()
        {
            ResolveControllers();
        }

        protected virtual void Update()
        {
            if (!_preRaceSequenceActive) return;
            if (_preRaceTrackDrawStarted && _preRaceMusicStarted && _preRaceCameraMoveStarted && _preRaceLightsLiftStarted) return;

            EvaluatePreRaceSequence(GetCurrentClockTime());
        }

        protected virtual void LateUpdate()
        {
            if (!_fallbackFollowState.IsActive) return;
            if (GRL.BroadcastCamera.NascarBroadcastDirector.IsControllingCamera) return;

            Camera mainCam = TrackCameraFramer.ResolveActiveCamera();
            if (mainCam == null) return;

            TrackCameraFramer.StepCarFollowLateUpdate(_fallbackFollowState, mainCam, Time.deltaTime);
        }

        public void SetClockProvider(Func<double> clockProvider)
        {
            _clockProvider = clockProvider;
        }

        public double GetCurrentClockTime()
        {
            return _clockProvider != null ? _clockProvider() : Time.timeAsDouble;
        }

        public void ResolveControllers()
        {
            // Scope lookups strictly to this RaceTrackShell / Unity scene first so Multi-Peer
            // server & client instances never cross-bind to each other's controllers.
            if (raceMusicController == null)
            {
                raceMusicController = GetComponentInChildren<RaceMusicController>(true)
                    ?? FindInOwnScene<RaceMusicController>();
            }

            if (startLightLiftController == null)
            {
                startLightLiftController = GetComponentInChildren<StartLightLiftController>(true)
                    ?? FindInOwnScene<StartLightLiftController>();
            }

            if (trackDrawPlayableController == null)
            {
                trackDrawPlayableController = GetComponentInChildren<TrackDrawPlayableController>(true)
                    ?? FindInOwnScene<TrackDrawPlayableController>();
            }

            if (trackDrawController == null)
            {
                trackDrawController = GetComponentInChildren<TrackDrawController>(true);
            }

            if (trackCameraFramer == null)
            {
                // TrackCameraFramer lives on DontDestroyOnLoad LocalXRPersistence
                trackCameraFramer = LocalXRPersistence.Instance != null
                    ? LocalXRPersistence.Instance.GetComponent<TrackCameraFramer>()
                    : FindAnyObjectByType<TrackCameraFramer>(FindObjectsInactive.Include);
            }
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

        /// <summary>
        /// Called by GRLTrackVisualsManagerV2 once client track LineRenderers are populated.
        /// Synchronizes track draw, post-draw camera framing, and start lights lift immediately if PreRace or a later phase is active.
        /// </summary>
        public void NotifyTrackRenderersReady(
            TrackDrawPlayableController drawController,
            StartLightLiftController lightsController = null)
        {
            if (drawController != null) trackDrawPlayableController = drawController;
            if (lightsController != null) startLightLiftController = lightsController;

            double now = GetCurrentClockTime();
            if (_currentPhase == RacePhase.None || _currentPhase == RacePhase.Scheduled)
            {
                SetTrackDrawImmediate(0f);
                return;
            }

            if (_currentPhase == RacePhase.PreRace)
            {
                if (_activeTurnIndex >= 1)
                {
                    // Multi-turn inter-turn transition: skip re-drawing the track when ActiveTurnIndex >= 1
                    SetTrackDrawImmediate(1f);
                }
                else
                {
                    TriggerTrackDraw(_preRaceStartTime, now, TrackDrawDurationSeconds);
                }
                if (_preRaceCameraMoveStarted)
                {
                    double camElapsed = PlayableTimeMath.ComputeElapsed(_preRaceStartTime + PostDrawCameraMoveOffsetSeconds, now);
                    TriggerPostDrawCameraMove(camElapsed);
                }
                if (_preRaceLightsLiftStarted && startLightLiftController != null)
                {
                    startLightLiftController.PlayOrSeekLift(
                        _preRaceStartTime + StartLightsLiftOffsetSeconds,
                        now,
                        StartLightsLiftDurationSeconds);
                }
            }
            else if (_currentPhase == RacePhase.InProgress)
            {
                SetTrackDrawImmediate(1f);
                if (startLightLiftController != null)
                {
                    startLightLiftController.PlayOrSeekDropAndHide(_currentPhaseStartTime, now);
                }
                StartInProgressCarFollowCamera(snapImmediate: true);
            }
            else if (_currentPhase == RacePhase.Finished)
            {
                SetTrackDrawImmediate(1f);
                StopInProgressCarFollowCamera();
                if (startLightLiftController != null && !startLightLiftController.IsHidden)
                {
                    startLightLiftController.SnapLoweredAndHidden();
                }
            }
            else
            {
                SetTrackDrawImmediate(1f);
                if (!_preRaceCameraMoveStarted)
                {
                    _preRaceCameraMoveStarted = true;
                    TriggerPostDrawCameraMove(PostDrawCameraMoveDurationSeconds, forceSnap: true);
                }
            }
        }

        /// <summary>
        /// Returns an effective phase duration with the configurable Pre-Race minimum floor (>= 15.0s) enforced.
        /// </summary>
        public double ResolvePhaseDuration(RacePhase phase, double requestedDurationSeconds)
        {
            if (phase == RacePhase.PreRace)
            {
                return GetEffectivePreRaceDuration(requestedDurationSeconds);
            }

            return Math.Max(0.0, requestedDurationSeconds);
        }

        /// <summary>
        /// Enforces the Pre-Race duration floor (default 18.0s, clamped to >= 15.0s).
        /// </summary>
        public double GetEffectivePreRaceDuration(double requestedDurationSeconds)
        {
            return PlayableTimeMath.EnforceMinPreRaceDuration(requestedDurationSeconds, minPreRaceDurationSeconds);
        }

        /// <summary>
        /// Resets all race graph sub-systems (track draw, camera transition, start lights, music, sequence flags)
        /// so a new race cycle can run cleanly in Play Mode.
        /// </summary>
        public void ResetCycle(bool immediate = true)
        {
            ResolveControllers();

            _currentPhase = RacePhase.None;
            _currentPhaseStartTime = 0.0;
            _currentPhaseDuration = 0.0;
            _isFinalCountdown = false;

            _preRaceSequenceActive = false;
            _preRaceStartTime = 0.0;
            _preRaceTrackDrawStarted = false;
            _preRaceMusicStarted = false;
            _preRaceCameraMoveStarted = false;
            _preRaceLightsLiftStarted = false;
            _leadUpMusicStartTime = 0.0;

            CancelFallbackCameraMove();
            StopInProgressCarFollowCamera();
            if (trackCameraFramer != null)
            {
                trackCameraFramer.CancelCameraTransition();
            }

            SetTrackDrawImmediate(0f);

            if (startLightLiftController != null)
            {
                startLightLiftController.ResetToLowered();
            }

            if (raceMusicController != null)
            {
                raceMusicController.ResetMusicForNewCycle(immediate);
            }
        }

        /// <summary>
        /// Main entry point to apply a race phase with exact sequencing, late-join seeking, and music continuity.
        /// </summary>
        public void ApplyPhaseState(
            RacePhase phase,
            double phaseStartTime,
            double currentClockTime,
            double? requestedPhaseDurationSeconds = null,
            bool isFinalCountdown = false,
            int activeTurnIndex = -1)
        {
            ResolveControllers();

            if (activeTurnIndex >= 0)
            {
                _activeTurnIndex = activeTurnIndex;
            }

            double effectiveDuration = ResolvePhaseDuration(phase, requestedPhaseDurationSeconds ?? 0.0);
            double elapsed = PlayableTimeMath.ComputeElapsed(phaseStartTime, currentClockTime);
            bool isLateJoin = elapsed > lateJoinSnapThresholdSeconds;

            _currentPhase = phase;
            _currentPhaseStartTime = phaseStartTime;
            _currentPhaseDuration = effectiveDuration;
            _isFinalCountdown = isFinalCountdown;

            switch (phase)
            {
                case RacePhase.None:
                case RacePhase.Scheduled:
                    ResetCycle(immediate: true);
                    _activeTurnIndex = 0;
                    _currentPhase = phase;
                    _currentPhaseStartTime = phaseStartTime;
                    break;

                case RacePhase.PreRace:
                    BeginPreRaceSequence(phaseStartTime, currentClockTime, effectiveDuration);
                    break;

                case RacePhase.AcceptingContestants:
                    _preRaceSequenceActive = false;
                    _preRaceTrackDrawStarted = true;
                    SetTrackDrawImmediate(1f);

                    if (!_preRaceCameraMoveStarted)
                    {
                        _preRaceCameraMoveStarted = true;
                        TriggerPostDrawCameraMove(PostDrawCameraMoveDurationSeconds, forceSnap: true);
                    }

                    // Keep lead-up music playing continuously; only seek/snap if joining late without music started
                    if (raceMusicController != null)
                    {
                        bool needSnap = !raceMusicController.IsLeadUpMusicActive || isLateJoin;
                        double musicElapsed = _preRaceMusicStarted
                            ? PlayableTimeMath.ComputeElapsed(_leadUpMusicStartTime, currentClockTime)
                            : elapsed;
                        raceMusicController.StartLeadUpMusic(musicElapsed, snapImmediate: !raceMusicController.IsLeadUpMusicActive && needSnap);
                    }

                    if (startLightLiftController != null)
                    {
                        if (!startLightLiftController.IsRaised) startLightLiftController.SnapRaised();
                        startLightLiftController.SetBulbStateTrigger("PreRace");
                    }
                    break;

                case RacePhase.Countdown:
                    _preRaceSequenceActive = false;
                    _preRaceTrackDrawStarted = true;
                    // On inter-turn countdowns (ActiveTurnIndex >= 1), strictly skip re-drawing the track
                    // and cleanly snap back from car-follow to start-line framing while raising start lights.
                    SetTrackDrawImmediate(1f);

                    if (_activeTurnIndex >= 1)
                    {
                        StopInProgressCarFollowCamera();
                        _preRaceCameraMoveStarted = true;
                        TriggerPostDrawCameraMove(PostDrawCameraMoveDurationSeconds, forceSnap: true);
                    }
                    else if (!_preRaceCameraMoveStarted)
                    {
                        _preRaceCameraMoveStarted = true;
                        TriggerPostDrawCameraMove(PostDrawCameraMoveDurationSeconds, forceSnap: true);
                    }

                    // Keep lead-up music playing continuously through Countdown
                    if (raceMusicController != null)
                    {
                        bool needSnap = !raceMusicController.IsLeadUpMusicActive || isLateJoin;
                        double musicElapsed = _preRaceMusicStarted
                            ? PlayableTimeMath.ComputeElapsed(_leadUpMusicStartTime, currentClockTime)
                            : elapsed;
                        raceMusicController.StartLeadUpMusic(musicElapsed, snapImmediate: !raceMusicController.IsLeadUpMusicActive && needSnap);
                    }

                    if (startLightLiftController != null)
                    {
                        if (!startLightLiftController.IsRaised) startLightLiftController.SnapRaised();
                        startLightLiftController.SetBulbStateTrigger(isFinalCountdown ? "FinalCountdown" : "Countdown");
                    }
                    break;

                case RacePhase.InProgress:
                    _preRaceSequenceActive = false;
                    SetTrackDrawImmediate(1f);

                    if (startLightLiftController != null)
                    {
                        startLightLiftController.SetBulbStateTrigger("InProgress");
                        startLightLiftController.PlayOrSeekDropAndHide(phaseStartTime, currentClockTime);
                    }

                    StartInProgressCarFollowCamera(snapImmediate: isLateJoin);

                    if (raceMusicController != null)
                    {
                        raceMusicController.TransitionToInProgressMusic(elapsed, snapImmediate: isLateJoin);
                    }
                    break;

                case RacePhase.Finished:
                    _preRaceSequenceActive = false;
                    SetTrackDrawImmediate(1f);
                    StopInProgressCarFollowCamera();

                    if (startLightLiftController != null)
                    {
                        startLightLiftController.SetBulbStateTrigger("Finished");
                        if (!startLightLiftController.IsHidden) startLightLiftController.SnapLoweredAndHidden();
                    }

                    if (raceMusicController != null)
                    {
                        raceMusicController.TransitionToFinishedMusic(snapImmediate: isLateJoin);
                    }
                    break;
            }
        }

        /// <summary>
        /// Advances the Pre-Race sequence against an explicit clock timestamp (useful for Update or deterministic tests).
        /// </summary>
        public void TickSequence(double currentClockTime)
        {
            if (!_preRaceSequenceActive) return;
            EvaluatePreRaceSequence(currentClockTime);
        }

        private void BeginPreRaceSequence(double phaseStartTime, double currentClockTime, double effectiveDuration)
        {
            double elapsed = PlayableTimeMath.ComputeElapsed(phaseStartTime, currentClockTime);

            _preRaceSequenceActive = true;
            _preRaceStartTime = phaseStartTime;
            _preRaceTrackDrawStarted = false;
            _preRaceMusicStarted = false;
            _preRaceCameraMoveStarted = false;
            _preRaceLightsLiftStarted = false;
            _leadUpMusicStartTime = phaseStartTime + MusicStartOffsetSeconds;

            Debug.Log(
                $"[DynamicRaceGraphManager] Starting PreRace sequence | effectiveDuration={effectiveDuration:F1}s " +
                $"(floor={MinPreRaceDurationSeconds:F1}s) | draw={TrackDrawDurationSeconds:F2}s | " +
                $"cameraMoveAt={PostDrawCameraMoveOffsetSeconds:F2}s ({PostDrawCameraMoveDurationSeconds:F2}s) | " +
                $"lightsLiftAt={StartLightsLiftOffsetSeconds:F2}s | elapsed={elapsed:F2}s");

            // Prepare clean starting states for actions that have not yet begun (supports repeated cycles)
            StopInProgressCarFollowCamera();
            if (elapsed < MusicStartOffsetSeconds && raceMusicController != null)
            {
                raceMusicController.ResetMusicForNewCycle(immediate: true);
            }

            if (elapsed < StartLightsLiftOffsetSeconds && startLightLiftController != null)
            {
                startLightLiftController.ResetToLowered();
            }

            EvaluatePreRaceSequence(currentClockTime);
        }

        private void EvaluatePreRaceSequence(double currentClockTime)
        {
            double elapsed = PlayableTimeMath.ComputeElapsed(_preRaceStartTime, currentClockTime);

            // Step 1 (First action): Start animated track draw (_Draw_Amount 0 -> 1) on Turn 0 only;
            // skip re-drawing on inter-turn transitions when ActiveTurnIndex >= 1.
            if (!_preRaceTrackDrawStarted)
            {
                _preRaceTrackDrawStarted = true;
                if (_activeTurnIndex >= 1)
                {
                    SetTrackDrawImmediate(1f);
                }
                else
                {
                    TriggerTrackDraw(_preRaceStartTime, currentClockTime, TrackDrawDurationSeconds);
                }
            }

            // Step 2a (Once track draw completes): Start lead-up music (continuous through PreRace -> AcceptingContestants -> Countdown)
            if (!_preRaceMusicStarted && elapsed >= MusicStartOffsetSeconds)
            {
                _preRaceMusicStarted = true;
                _leadUpMusicStartTime = _preRaceStartTime + MusicStartOffsetSeconds;

                if (raceMusicController != null)
                {
                    double musicElapsed = PlayableTimeMath.ComputeElapsed(_leadUpMusicStartTime, currentClockTime);
                    bool snapImmediate = musicElapsed > lateJoinSnapThresholdSeconds;
                    raceMusicController.StartLeadUpMusic(musicElapsed, snapImmediate: snapImmediate);

                    if (!snapImmediate)
                    {
                        TryTriggerMusicStinger(RaceDynamicEventType.TrackIntro);
                    }
                }
            }

            // Step 2b (Immediately after track draw finishes, BEFORE start lights lift):
            // Smoothly move camera into track center looking toward/down at start line & ~2x start lights.
            if (!_preRaceCameraMoveStarted && elapsed >= PostDrawCameraMoveOffsetSeconds)
            {
                _preRaceCameraMoveStarted = true;
                double camElapsed = PlayableTimeMath.ComputeElapsed(_preRaceStartTime + PostDrawCameraMoveOffsetSeconds, currentClockTime);
                TriggerPostDrawCameraMove(camElapsed);
            }

            // Step 3 (Strictly AFTER camera move reaches its framing position):
            // Raise the ~2x start lights out of the ground + enable PreRace lights.
            if (!_preRaceLightsLiftStarted && elapsed >= StartLightsLiftOffsetSeconds)
            {
                _preRaceLightsLiftStarted = true;

                if (startLightLiftController != null)
                {
                    double liftStartTime = _preRaceStartTime + StartLightsLiftOffsetSeconds;
                    startLightLiftController.PlayOrSeekLift(
                        liftStartTime: liftStartTime,
                        currentClockTime: currentClockTime,
                        durationOverride: StartLightsLiftDurationSeconds);
                    startLightLiftController.SetBulbStateTrigger("PreRace");
                }
            }
        }

        /// <summary>
        /// Moves the client camera smoothly into the track center looking toward/down at the start line
        /// and ~2x scaled start lights. Skips safely on headless batch-mode servers.
        /// </summary>
        public void TriggerPostDrawCameraMove(double elapsedSinceCameraMoveStart = 0.0, bool forceSnap = false)
        {
            if (Application.isBatchMode) return;

            ResolveControllers();

            Transform visualsRoot = transform.Find("TrackVisualsRoot");
            Transform startLightRig = startLightLiftController != null
                ? startLightLiftController.transform
                : (visualsRoot != null ? visualsRoot.Find("StartLightRig") : null);

            LineRenderer startLineRenderer = null;
            LineRenderer outerBoundaryRenderer = null;
            if (visualsRoot != null)
            {
                Transform sl = visualsRoot.Find("TrackStartline");
                if (sl != null) startLineRenderer = sl.GetComponent<LineRenderer>();

                Transform ext = visualsRoot.Find("TrackExterior");
                if (ext != null) outerBoundaryRenderer = ext.GetComponent<LineRenderer>();
            }

            double remaining = PostDrawCameraMoveDurationSeconds - Math.Max(0.0, elapsedSinceCameraMoveStart);
            bool snap = forceSnap || remaining <= 0.05;
            float duration = snap ? 0f : (float)remaining;

            if (trackCameraFramer != null)
            {
                trackCameraFramer.MoveToTrackCenterFramingStartLineAndLights(
                    trackRoot: transform,
                    startLightRig: startLightRig,
                    startLineRenderer: startLineRenderer,
                    outerBoundaryRenderer: outerBoundaryRenderer,
                    durationSeconds: duration,
                    snapImmediate: snap);
                return;
            }

            // Fallback when running GRLGame standalone without LocalXRPersistence/TrackCameraFramer
            Camera mainCam = Camera.main;
            if (mainCam == null) return;

            TrackCameraFramer.ComputeTrackCenterFramingPose(
                trackRoot: transform,
                startLightRig: startLightRig,
                startLineRenderer: startLineRenderer,
                outerBoundaryRenderer: outerBoundaryRenderer,
                camHeightLocal: 0.72f,
                lookHeightLocal: 0.24f,
                minDistLocal: 0.95f,
                maxDistLocal: 2.20f,
                out Vector3 targetCamWorldPos,
                out Vector3 lookTargetWorldPos);

            CancelFallbackCameraMove();
            if (snap)
            {
                TrackCameraFramer.ApplyImmediateFraming(mainCam, mainCam.transform.root, targetCamWorldPos, lookTargetWorldPos);
            }
            else
            {
                _fallbackCameraCoroutine = StartCoroutine(TrackCameraFramer.TransitionFramingCoroutine(
                    mainCam,
                    mainCam.transform.root,
                    targetCamWorldPos,
                    lookTargetWorldPos,
                    duration));
            }
        }

        private void CancelFallbackCameraMove()
        {
            if (_fallbackCameraCoroutine != null)
            {
                StopCoroutine(_fallbackCameraCoroutine);
                _fallbackCameraCoroutine = null;
            }
        }

        /// <summary>
        /// Transitions the client camera from the static start-line view into a LateUpdate-driven
        /// dynamic elevated car-following chase perspective when the race enters IN_PROGRESS.
        /// Skips safely on headless batch-mode servers.
        /// </summary>
        public void StartInProgressCarFollowCamera(bool snapImmediate = false)
        {
            if (Application.isBatchMode) return;
            if (GRL.BroadcastCamera.NascarBroadcastDirector.IsControllingCamera) return;

            ResolveControllers();
            CancelFallbackCameraMove();
            StopInProgressCarFollowCamera();

            // Stop any conflicting PlayableDirector on RaceTrackShell
            var director = GetComponent<PlayableDirector>();
            if (director != null && director.state == PlayState.Playing)
            {
                director.Stop();
            }

            if (trackCameraFramer != null)
            {
                trackCameraFramer.StartCarFollow(transform, snapImmediate: snapImmediate);
                return;
            }

            Camera mainCam = TrackCameraFramer.ResolveActiveCamera();
            if (mainCam == null) return;

            Transform xrRoot = LocalXRPersistence.Instance != null
                ? LocalXRPersistence.Instance.transform
                : mainCam.transform.root;

            _fallbackFollowState.Begin(mainCam, xrRoot, transform, blendDuration: 1.0f, snapImmediate: snapImmediate);
            Debug.Log($"[DynamicRaceGraphManager] Started fallback LateUpdate IN_PROGRESS car-follow (track='{name}', XR={UnityEngine.XR.XRSettings.enabled}, snap={snapImmediate}).");
        }

        public void StopInProgressCarFollowCamera()
        {
            _fallbackFollowState.Stop();

            if (trackCameraFramer != null)
            {
                trackCameraFramer.StopCarFollow();
            }
        }

        private void TriggerTrackDraw(double drawStartTime, double currentClockTime, double durationSeconds)
        {
            if (trackDrawPlayableController != null)
            {
                trackDrawPlayableController.PlayOrSeekTrackDraw(drawStartTime, currentClockTime, durationSeconds);
            }

            if (trackDrawController != null)
            {
                trackDrawController.PlayOrSeekTrackDraw(drawStartTime, currentClockTime, durationSeconds);
            }
        }

        private void SetTrackDrawImmediate(float amount)
        {
            if (trackDrawPlayableController != null)
            {
                trackDrawPlayableController.SetDrawAmountImmediate(amount);
            }

            if (trackDrawController != null)
            {
                if (amount >= 0.999f) trackDrawController.SnapCompleted();
                else if (amount <= 0.001f) trackDrawController.ResetTrackDraw();
            }
        }

        /// <summary>
        /// Synchronizes the Start Lights lift rig and bulb state for the given race phase.
        /// </summary>
        protected void SyncStartLightsForPhase(
            RacePhase phase,
            double phaseStartTime,
            double currentClockTime)
        {
            if (startLightLiftController == null) return;
            startLightLiftController.ApplyRacePhase(phase, phaseStartTime, currentClockTime);
        }

        /// <summary>
        /// Synchronizes RaceMusicController for the given race phase.
        /// </summary>
        protected void SyncMusicForPhase(
            RacePhase phase,
            double phaseStartTime,
            double currentClockTime,
            bool forceSnap = false)
        {
            if (raceMusicController == null) return;

            double elapsed = PlayableTimeMath.ComputeElapsed(phaseStartTime, currentClockTime);
            bool snapImmediate = forceSnap || elapsed > lateJoinSnapThresholdSeconds;

            raceMusicController.ApplyRacePhase(
                phase: phase,
                elapsedInPhase: elapsed,
                snapImmediate: snapImmediate
            );
        }

        /// <summary>
        /// Triggers a music stinger when an event matches a configured stinger event.
        /// </summary>
        protected void TryTriggerMusicStinger(RaceDynamicEventType eventType, AudioClip overrideClip = null)
        {
            if (raceMusicController == null || stingerEventTypes == null) return;

            for (int i = 0; i < stingerEventTypes.Length; i++)
            {
                if (stingerEventTypes[i] == eventType)
                {
                    raceMusicController.PlayStinger(overrideClip);
                    break;
                }
            }
        }
    }
}
