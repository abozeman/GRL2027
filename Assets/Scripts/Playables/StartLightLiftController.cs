using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace Racing.Playables
{
    /// <summary>
    /// Drives the StartLight rig's physical lift animation cleanly in local space under a parent pivot
    /// (StartLightRig) while preserving AnimatorController bulb emission states on Layer 0.
    /// Safe across Play Mode transitions, late-join seeking, and repeated race cycles.
    /// </summary>
    public class StartLightLiftController : MonoBehaviour
    {
        [Header("Rig References")]
        [Tooltip("Animator on the StartLight child object (whose local Y is lifted relative to StartLightRig).")]
        [SerializeField] private Animator startLightAnimator;

        [Tooltip("Transform of the StartLight child object moved vertically. Auto-resolved from Animator if blank.")]
        [SerializeField] private Transform animatedRigTransform;

        [Header("Lift Animation")]
        [Tooltip("Non-looping Lift AnimationClip (Assets/Animation/Lift.anim).")]
        [SerializeField] private AnimationClip liftClip;

        [Tooltip("Duration in seconds for the start lights to smoothly rise into position.")]
        [SerializeField, Min(0.1f)] private double liftDurationSeconds = 3.0;

        [Tooltip("Start lowered in Awake/OnEnable so the rig rises cleanly when Pre-Race begins.")]
        [SerializeField] private bool startLoweredOnAwake = true;

        [Header("Local-Space Fallback Heights (Used if Lift clip is missing)")]
        [SerializeField] private float loweredLocalY = -0.35f;
        [SerializeField] private float raisedLocalY = 0.02f;

        private PlayableGraph _graph;
        private AnimationLayerMixerPlayable _layerMixer;
        private AnimatorControllerPlayable _controllerPlayable;
        private AnimationClipPlayable _liftClipPlayable;
        private bool _hasControllerPlayable;

        private bool _isProceduralLiftActive;
        private double _proceduralElapsed;
        private double _proceduralDuration;
        private bool _isRaised;
        private Vector3 _initialLocalScale = Vector3.one;
        private bool _capturedInitialScale;

        public bool IsRaised => _isRaised;
        public double LiftDurationSeconds => Math.Max(0.1, liftDurationSeconds);

        private void Awake()
        {
            ResolveReferences();
            CaptureInitialScale();
            EnsureGraph();

            if (startLoweredOnAwake)
            {
                ResetToLowered();
            }
        }

        private void OnDisable()
        {
            _isProceduralLiftActive = false;
            if (_graph.IsValid())
            {
                _graph.Stop();
            }
        }

        private void OnDestroy()
        {
            DestroyGraph();
        }

        private void Update()
        {
            if (!_isProceduralLiftActive) return;

            _proceduralElapsed += Time.deltaTime;
            float t = _proceduralDuration > 0.0001
                ? Mathf.Clamp01((float)(_proceduralElapsed / _proceduralDuration))
                : 1f;

            ApplyProceduralHeight(t);

            if (t >= 1f)
            {
                _isProceduralLiftActive = false;
                _isRaised = true;
            }
        }

        private void ResolveReferences()
        {
            if (startLightAnimator == null)
            {
                startLightAnimator = GetComponentInChildren<Animator>(true);
            }

            if (animatedRigTransform == null)
            {
                animatedRigTransform = startLightAnimator != null ? startLightAnimator.transform : transform;
            }
        }

        private void CaptureInitialScale()
        {
            if (_capturedInitialScale || animatedRigTransform == null) return;
            _initialLocalScale = animatedRigTransform.localScale;
            _capturedInitialScale = true;
        }

        private void RestoreSafeTransformBasis()
        {
            if (animatedRigTransform == null) return;
            if (_capturedInitialScale && _initialLocalScale.sqrMagnitude > 0.000001f)
            {
                animatedRigTransform.localScale = _initialLocalScale;
            }
        }

        public void EnsureGraph()
        {
            ResolveReferences();
            CaptureInitialScale();

            if (_graph.IsValid()) return;
            if (startLightAnimator == null || liftClip == null) return;

            // Ensure Animator does not apply root motion that could fight track-aligned placement.
            startLightAnimator.applyRootMotion = false;

            _graph = PlayableGraph.Create($"StartLightLiftGraph_{gameObject.name}");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);

            var animOutput = AnimationPlayableOutput.Create(_graph, "StartLightAnimation", startLightAnimator);
            _layerMixer = AnimationLayerMixerPlayable.Create(_graph, 2);
            animOutput.SetSourcePlayable(_layerMixer);

            // Layer 0: RuntimeAnimatorController drives bulb emission states (IdleOff, PreRace, Countdown, etc.)
            RuntimeAnimatorController controller = startLightAnimator.runtimeAnimatorController;
            if (controller != null)
            {
                _controllerPlayable = AnimatorControllerPlayable.Create(_graph, controller);
                _graph.Connect(_controllerPlayable, 0, _layerMixer, 0);
                _layerMixer.SetInputWeight(0, 1f);
                _hasControllerPlayable = true;
            }
            else
            {
                _hasControllerPlayable = false;
            }

            // Layer 1: Lift AnimationClip drives local Y smoothly without clobbering bulb emissions
            _liftClipPlayable = AnimationClipPlayable.Create(_graph, liftClip);
            _liftClipPlayable.SetApplyFootIK(false);
            _liftClipPlayable.SetApplyPlayableIK(false);
            _liftClipPlayable.SetDuration(liftClip.length > 0.001f ? liftClip.length : 1.0);
            _liftClipPlayable.SetSpeed(0.0);
            _liftClipPlayable.SetTime(0.0);

            _graph.Connect(_liftClipPlayable, 0, _layerMixer, 1);
            _layerMixer.SetLayerAdditive(1, false);
            _layerMixer.SetInputWeight(1, 1f);

            _graph.Play();
            _graph.Evaluate(0f);
        }

        private void DestroyGraph()
        {
            _isProceduralLiftActive = false;
            _hasControllerPlayable = false;
            if (_graph.IsValid())
            {
                _graph.Destroy();
            }
            _layerMixer = default;
            _controllerPlayable = default;
            _liftClipPlayable = default;
        }

        /// <summary>
        /// Resets the start lights rig cleanly to its lowered concealed position for a new race cycle.
        /// </summary>
        public void ResetToLowered()
        {
            ResolveReferences();
            CaptureInitialScale();
            RestoreSafeTransformBasis();

            _isProceduralLiftActive = false;
            _isRaised = false;

            EnsureGraph();
            if (_graph.IsValid() && _liftClipPlayable.IsValid())
            {
                _liftClipPlayable.SetSpeed(0.0);
                _liftClipPlayable.SetTime(0.0);
                _graph.Play();
                _graph.Evaluate(0f);
                RestoreSafeTransformBasis();
            }
            else
            {
                ApplyProceduralHeight(0f);
            }

            SetBulbStateTrigger("IdleOff");
        }

        /// <summary>
        /// Smoothly raises the start lights rig into position over liftDurationSeconds,
        /// seeking automatically for late joiners.
        /// </summary>
        public void PlayOrSeekLift(
            double liftStartTime,
            double currentClockTime,
            double? durationOverride = null)
        {
            ResolveReferences();
            CaptureInitialScale();
            RestoreSafeTransformBasis();

            double duration = Math.Max(0.1, durationOverride ?? liftDurationSeconds);
            double elapsed = PlayableTimeMath.ComputeElapsed(liftStartTime, currentClockTime);

            EnsureGraph();
            if (_graph.IsValid() && _liftClipPlayable.IsValid() && liftClip != null && liftClip.length > 0.001f)
            {
                _isProceduralLiftActive = false;
                double clipLength = liftClip.length;

                if (elapsed >= duration)
                {
                    _liftClipPlayable.SetSpeed(0.0);
                    _liftClipPlayable.SetTime(clipLength);
                    _isRaised = true;
                }
                else
                {
                    double speed = clipLength / duration;
                    double clipTime = Math.Min(clipLength, elapsed * speed);
                    _liftClipPlayable.SetTime(clipTime);
                    _liftClipPlayable.SetSpeed(speed);
                    _isRaised = true;
                }

                _graph.Play();
                _graph.Evaluate(0f);
                RestoreSafeTransformBasis();
                return;
            }

            // Fallback procedural smoothstep lift if clip or Animator is missing
            if (elapsed >= duration)
            {
                _isProceduralLiftActive = false;
                _isRaised = true;
                ApplyProceduralHeight(1f);
            }
            else
            {
                _proceduralDuration = duration;
                _proceduralElapsed = elapsed;
                _isProceduralLiftActive = true;
                ApplyProceduralHeight(Mathf.Clamp01((float)(elapsed / duration)));
            }
        }

        /// <summary>
        /// Immediately snaps the start lights rig to its raised resting position.
        /// </summary>
        public void SnapRaised()
        {
            PlayOrSeekLift(0.0, LiftDurationSeconds, LiftDurationSeconds);
        }

        /// <summary>
        /// Applies both physical lift state and light bulb Animator state for a given race phase.
        /// </summary>
        public void ApplyRacePhase(RacePhase phase, double phaseStartTime, double currentClockTime)
        {
            switch (phase)
            {
                case RacePhase.None:
                case RacePhase.Scheduled:
                    ResetToLowered();
                    break;

                case RacePhase.PreRace:
                    PlayOrSeekLift(phaseStartTime, currentClockTime);
                    SetBulbStateTrigger("PreRace");
                    break;

                case RacePhase.AcceptingContestants:
                    if (!_isRaised) SnapRaised();
                    SetBulbStateTrigger("PreRace");
                    break;

                case RacePhase.Countdown:
                    if (!_isRaised) SnapRaised();
                    SetBulbStateTrigger("Countdown");
                    break;

                case RacePhase.InProgress:
                    if (!_isRaised) SnapRaised();
                    SetBulbStateTrigger("InProgress");
                    break;

                case RacePhase.Finished:
                    if (!_isRaised) SnapRaised();
                    SetBulbStateTrigger("Finished");
                    break;
            }
        }

        /// <summary>
        /// Triggers a bulb emission state on Layer 0 (AnimatorControllerPlayable or Animator fallback).
        /// </summary>
        public void SetBulbStateTrigger(string triggerOrStateName)
        {
            if (string.IsNullOrEmpty(triggerOrStateName)) return;

            if (_hasControllerPlayable && _controllerPlayable.IsValid())
            {
                if (triggerOrStateName == "IdleOff")
                {
                    _controllerPlayable.Play("IdleOff", 0, 0f);
                }
                else
                {
                    _controllerPlayable.SetTrigger(triggerOrStateName);
                }
                if (_graph.IsValid())
                {
                    _graph.Evaluate(0f);
                }
            }
            else if (startLightAnimator != null && startLightAnimator.runtimeAnimatorController != null)
            {
                if (triggerOrStateName == "IdleOff")
                {
                    startLightAnimator.Play("IdleOff", 0, 0f);
                }
                else
                {
                    startLightAnimator.SetTrigger(triggerOrStateName);
                }
            }
        }

        private void ApplyProceduralHeight(float normalizedT)
        {
            if (animatedRigTransform == null) return;
            float smooth = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(normalizedT));
            Vector3 lp = animatedRigTransform.localPosition;
            lp.x = 0f;
            lp.y = Mathf.Lerp(loweredLocalY, raisedLocalY, smooth);
            lp.z = 0f;
            animatedRigTransform.localPosition = lp;
            RestoreSafeTransformBasis();
        }
    }
}
