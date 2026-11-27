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
    ///   Step 2: Once track draw completes, start lead-up music continuously through PreRace -> AcceptingContestants -> Countdown.
    ///   Step 3: After track draw completes, raise start lights out of the ground, followed by phase light states.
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

        [Tooltip("Step 3: Additional delay after track draw completes before raising the start lights.")]
        [SerializeField, Min(0f)] private double startLightsLiftDelayAfterDrawSeconds = 0.25;

        [Tooltip("Step 3: Duration in seconds for the start lights to smoothly lift out of the ground.")]
        [SerializeField, Min(0.1f)] private double startLightsLiftDurationSeconds = 3.0;

        [Header("Track Draw Integration")]
        [Tooltip("Active TrackDrawPlayableController (drives _Draw_Amount across track LineRenderers).")]
        [SerializeField] private TrackDrawPlayableController trackDrawPlayableController;

        [Tooltip("Optional alternative TrackDrawController (MaterialPropertyBlock-based) if used instead.")]
        [SerializeField] private TrackDrawController trackDrawController;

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

        // Pre-Race 3-step sequence state
        private bool _preRaceSequenceActive;
        private double _preRaceStartTime;
        private bool _preRaceTrackDrawStarted;
        private bool _preRaceMusicStarted;
        private bool _preRaceLightsLiftStarted;
        private double _leadUpMusicStartTime;

        public double MinPreRaceDurationSeconds => PlayableTimeMath.ClampPreRaceFloor(minPreRaceDurationSeconds);
        public double TrackDrawDurationSeconds => Math.Max(0.1, trackDrawDurationSeconds);
        public double MusicStartOffsetSeconds => TrackDrawDurationSeconds;
        public double StartLightsLiftOffsetSeconds => TrackDrawDurationSeconds + Math.Max(0.0, startLightsLiftDelayAfterDrawSeconds);
        public double StartLightsLiftDurationSeconds => Math.Max(0.1, startLightsLiftDurationSeconds);

        public RacePhase CurrentPhase => _currentPhase;
        public double CurrentPhaseDuration => _currentPhaseDuration;
        public bool PreRaceTrackDrawStarted => _preRaceTrackDrawStarted;
        public bool PreRaceMusicStarted => _preRaceMusicStarted;
        public bool PreRaceLightsLiftStarted => _preRaceLightsLiftStarted;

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
            if (_preRaceTrackDrawStarted && _preRaceMusicStarted && _preRaceLightsLiftStarted) return;

            EvaluatePreRaceSequence(GetCurrentClockTime());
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
            if (raceMusicController == null)
            {
                raceMusicController = GetComponentInChildren<RaceMusicController>(true)
                    ?? FindAnyObjectByType<RaceMusicController>(FindObjectsInactive.Include);
            }

            if (startLightLiftController == null)
            {
                startLightLiftController = GetComponentInChildren<StartLightLiftController>(true)
                    ?? FindAnyObjectByType<StartLightLiftController>(FindObjectsInactive.Include);
            }

            if (trackDrawPlayableController == null)
            {
                trackDrawPlayableController = GetComponentInChildren<TrackDrawPlayableController>(true)
                    ?? FindAnyObjectByType<TrackDrawPlayableController>(FindObjectsInactive.Include);
            }

            if (trackDrawController == null)
            {
                trackDrawController = GetComponentInChildren<TrackDrawController>(true);
            }
        }

        /// <summary>
        /// Called by GRLTrackVisualsManagerV2 once client track LineRenderers are populated.
        /// Synchronizes track draw immediately if PreRace or a later phase is already active.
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
                TriggerTrackDraw(_preRaceStartTime, now, TrackDrawDurationSeconds);
                if (_preRaceLightsLiftStarted && startLightLiftController != null)
                {
                    startLightLiftController.PlayOrSeekLift(
                        _preRaceStartTime + StartLightsLiftOffsetSeconds,
                        now,
                        StartLightsLiftDurationSeconds);
                }
            }
            else
            {
                SetTrackDrawImmediate(1f);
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
        /// Resets all race graph sub-systems (track draw, start lights, music, sequence flags)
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
            _preRaceLightsLiftStarted = false;
            _leadUpMusicStartTime = 0.0;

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
            bool isFinalCountdown = false)
        {
            ResolveControllers();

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
                    _currentPhase = phase;
                    _currentPhaseStartTime = phaseStartTime;
                    break;

                case RacePhase.PreRace:
                    BeginPreRaceSequence(phaseStartTime, currentClockTime, effectiveDuration);
                    break;

                case RacePhase.AcceptingContestants:
                    _preRaceSequenceActive = false;
                    SetTrackDrawImmediate(1f);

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
                    SetTrackDrawImmediate(1f);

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
                        if (!startLightLiftController.IsRaised) startLightLiftController.SnapRaised();
                        startLightLiftController.SetBulbStateTrigger("InProgress");
                    }

                    if (raceMusicController != null)
                    {
                        raceMusicController.TransitionToInProgressMusic(elapsed, snapImmediate: isLateJoin);
                    }
                    break;

                case RacePhase.Finished:
                    _preRaceSequenceActive = false;
                    SetTrackDrawImmediate(1f);

                    if (startLightLiftController != null)
                    {
                        if (!startLightLiftController.IsRaised) startLightLiftController.SnapRaised();
                        startLightLiftController.SetBulbStateTrigger("Finished");
                    }

                    if (raceMusicController != null)
                    {
                        raceMusicController.TransitionToFinishedMusic(snapImmediate: isLateJoin);
                    }
                    break;
            }
        }

        /// <summary>
        /// Advances the Pre-Race 3-step sequence against an explicit clock timestamp (useful for Update or deterministic tests).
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
            _preRaceLightsLiftStarted = false;
            _leadUpMusicStartTime = phaseStartTime + MusicStartOffsetSeconds;

            Debug.Log(
                $"[DynamicRaceGraphManager] Starting PreRace sequence | effectiveDuration={effectiveDuration:F1}s " +
                $"(floor={MinPreRaceDurationSeconds:F1}s) | draw={TrackDrawDurationSeconds:F2}s | " +
                $"musicAt={MusicStartOffsetSeconds:F2}s | lightsLiftAt={StartLightsLiftOffsetSeconds:F2}s | elapsed={elapsed:F2}s");

            // Prepare clean starting states for actions that have not yet begun (supports repeated cycles)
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

            // Step 1 (First action): Start animated track draw (_Draw_Amount 0 -> 1)
            if (!_preRaceTrackDrawStarted)
            {
                _preRaceTrackDrawStarted = true;
                TriggerTrackDraw(_preRaceStartTime, currentClockTime, TrackDrawDurationSeconds);
            }

            // Step 2 (Once track draw completes): Start lead-up music (continuous through PreRace -> AcceptingContestants -> Countdown)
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

            // Step 3 (After track draw completes): Trigger start lights lift rising out of the ground + PreRace lights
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
