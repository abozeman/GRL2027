using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace Racing.Playables
{
    /// <summary>
    /// Client-side StartLight lift and IN_PROGRESS drop/hide controller.
    /// - Drives physical lift cleanly in local space under StartLightRig while preserving Layer 0 bulb states.
    /// - On IN_PROGRESS (and late-join), stops conflicting PlayableDirectors/Lift layers, smoothly drops
    ///   the StartLight visual rig downward in LateUpdate (~0.75s) so Animator/PlayableGraph cannot fight it,
    ///   and disables child MeshRenderers/Lights (never SetActive(false) on any NetworkObject root).
    /// - On PRE_RACE / Scheduled / Reset, restores original local scale, height, and mesh visibility cleanly.
    /// </summary>
    public class StartLightLiftController : MonoBehaviour
    {
        [Header("Rig References")]
        [Tooltip("Animator on the StartLight child object (whose local Y is lifted/dropped relative to StartLightRig).")]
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

        [Header("IN_PROGRESS Drop & Hide")]
        [Tooltip("Duration in seconds for the start lights to smoothly drop down and disappear when IN_PROGRESS begins.")]
        [SerializeField, Min(0.1f)] private double dropDurationSeconds = 0.75;

        [Tooltip("Hide all start light meshes/lights once the IN_PROGRESS drop completes.")]
        [SerializeField] private bool hideMeshesWhenDropped = true;

        [Header("Local-Space Heights (Used for procedural fallback & IN_PROGRESS drop)")]
        [SerializeField] private float loweredLocalY = -0.70f;
        [SerializeField] private float raisedLocalY = 0.02f;

        private PlayableGraph _graph;
        private AnimationLayerMixerPlayable _layerMixer;
        private AnimatorControllerPlayable _controllerPlayable;
        private AnimationClipPlayable _liftClipPlayable;
        private bool _hasControllerPlayable;

        private bool _isProceduralLiftActive;
        private double _proceduralElapsed;
        private double _proceduralDuration;

        private bool _isDropping;
        private double _dropElapsed;
        private double _dropDuration;
        private float _dropStartLocalY;
        private float _currentEnforcedLocalY;
        private bool _enforceLocalYInLateUpdate;

        private bool _isRaised;
        private bool _isHidden;
        private Vector3 _initialLocalScale = Vector3.one;
        private bool _capturedInitialScale;
        private Renderer[] _cachedRenderers;
        private Light[] _cachedLights;

        public bool IsRaised => _isRaised;
        public bool IsDropping => _isDropping;
        public bool IsHidden => _isHidden;
        public double LiftDurationSeconds => Math.Max(0.1, liftDurationSeconds);
        public double DropDurationSeconds => Math.Max(0.1, dropDurationSeconds);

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
            _isDropping = false;
            if (_graph.IsValid())
            {
                _graph.Stop();
            }
        }

        private void OnDestroy()
        {
            DestroyGraph();
        }

        private void LateUpdate()
        {
            // Run in LateUpdate (AFTER Animator, PlayableGraph, and PlayableDirector evaluation)
            // so no animation layer (e.g., StartLightController Lift Layer) can overwrite the drop transform.
            if (_isDropping)
            {
                _dropElapsed += Time.deltaTime;
                float t = _dropDuration > 0.0001
                    ? Mathf.Clamp01((float)(_dropElapsed / _dropDuration))
                    : 1f;

                ApplyProceduralDropHeight(t);

                if (t >= 1f)
                {
                    _isDropping = false;
                    _isRaised = false;
                    _currentEnforcedLocalY = loweredLocalY;
                    _enforceLocalYInLateUpdate = true;
                    StopConflictingAnimationOutputs();

                    if (hideMeshesWhenDropped)
                    {
                        SetMeshesVisible(false);
                    }

                    Debug.Log("[StartLightLiftController] Start lights dropped & hidden for IN_PROGRESS.");
                }
                return;
            }

            if (_isProceduralLiftActive)
            {
                _proceduralElapsed += Time.deltaTime;
                float liftT = _proceduralDuration > 0.0001
                    ? Mathf.Clamp01((float)(_proceduralElapsed / _proceduralDuration))
                    : 1f;

                ApplyProceduralHeight(liftT);

                if (liftT >= 1f)
                {
                    _isProceduralLiftActive = false;
                    _isRaised = true;
                }
                return;
            }

            // Keep lowered & hidden state locked even if an external timeline tries to re-evaluate
            if (_enforceLocalYInLateUpdate && animatedRigTransform != null)
            {
                Vector3 lp = animatedRigTransform.localPosition;
                if (Mathf.Abs(lp.y - _currentEnforcedLocalY) > 0.0005f)
                {
                    lp.x = 0f;
                    lp.y = _currentEnforcedLocalY;
                    lp.z = 0f;
                    animatedRigTransform.localPosition = lp;
                    RestoreSafeTransformBasis();
                }

                if (_isHidden && hideMeshesWhenDropped)
                {
                    EnforceHiddenRenderers();
                }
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

            RefreshVisualCaches();
        }

        private void RefreshVisualCaches()
        {
            Transform visualRoot = animatedRigTransform != null ? animatedRigTransform : transform;
            _cachedRenderers = visualRoot.GetComponentsInChildren<Renderer>(true);
            _cachedLights = visualRoot.GetComponentsInChildren<Light>(true);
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

        /// <summary>
        /// Toggles visibility of all StartLight child Renderers and Lights without ever calling
        /// SetActive(false) on a Fusion NetworkObject root.
        /// </summary>
        public void SetMeshesVisible(bool visible)
        {
            ResolveReferences();
            _isHidden = !visible;

            if (_cachedRenderers != null)
            {
                for (int i = 0; i < _cachedRenderers.Length; i++)
                {
                    if (_cachedRenderers[i] != null)
                    {
                        _cachedRenderers[i].enabled = visible;
                    }
                }
            }

            if (_cachedLights != null)
            {
                for (int i = 0; i < _cachedLights.Length; i++)
                {
                    if (_cachedLights[i] != null)
                    {
                        _cachedLights[i].enabled = visible;
                    }
                }
            }
        }

        private void EnforceHiddenRenderers()
        {
            if (_cachedRenderers != null)
            {
                for (int i = 0; i < _cachedRenderers.Length; i++)
                {
                    if (_cachedRenderers[i] != null && _cachedRenderers[i].enabled)
                    {
                        _cachedRenderers[i].enabled = false;
                    }
                }
            }

            if (_cachedLights != null)
            {
                for (int i = 0; i < _cachedLights.Length; i++)
                {
                    if (_cachedLights[i] != null && _cachedLights[i].enabled)
                    {
                        _cachedLights[i].enabled = false;
                    }
                }
            }
        }

        /// <summary>
        /// Stops any conflicting PlayableDirector on ancestor RaceTrackShell or Lift Layer on StartLight
        /// so nothing can hold the lights up at y=0.02 during/after IN_PROGRESS drop.
        /// </summary>
        private void StopConflictingAnimationOutputs()
        {
            // Stop any ancestor PlayableDirector (e.g., racelightsTimeline with InfiniteClipPostExtrapolation)
            var directors = GetComponentsInParent<PlayableDirector>(true);
            for (int i = 0; i < directors.Length; i++)
            {
                if (directors[i] != null && directors[i].state == PlayState.Playing)
                {
                    directors[i].Stop();
                }
            }

            if (_graph.IsValid())
            {
                if (_layerMixer.IsValid())
                {
                    _layerMixer.SetInputWeight(1, 0f);
                }
                if (_liftClipPlayable.IsValid())
                {
                    _liftClipPlayable.SetSpeed(0.0);
                    _liftClipPlayable.SetTime(0.0);
                }
                if (_hasControllerPlayable && _controllerPlayable.IsValid())
                {
                    _controllerPlayable.SetTrigger("ResetLift");
                }
                _graph.Stop();
            }

            if (startLightAnimator != null)
            {
                startLightAnimator.enabled = false;
            }
        }

        private void RestoreAnimatorForActiveUse()
        {
            if (startLightAnimator != null && !startLightAnimator.enabled)
            {
                startLightAnimator.enabled = true;
            }
        }

        public void EnsureGraph()
        {
            ResolveReferences();
            CaptureInitialScale();
            RestoreAnimatorForActiveUse();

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
            _isDropping = false;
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
        /// Resets the start lights rig cleanly to its lowered concealed position and restores mesh visibility
        /// and Animator state so a new race cycle (PRE_RACE) can lift it cleanly.
        /// </summary>
        public void ResetToLowered()
        {
            ResolveReferences();
            CaptureInitialScale();
            RestoreAnimatorForActiveUse();
            RestoreSafeTransformBasis();

            _isProceduralLiftActive = false;
            _isDropping = false;
            _enforceLocalYInLateUpdate = false;
            _isRaised = false;
            SetMeshesVisible(true);

            EnsureGraph();
            if (_graph.IsValid() && _liftClipPlayable.IsValid())
            {
                _layerMixer.SetInputWeight(1, 1f);
                _liftClipPlayable.SetSpeed(0.0);
                _liftClipPlayable.SetTime(0.0);
                if (_hasControllerPlayable && _controllerPlayable.IsValid())
                {
                    _controllerPlayable.SetTrigger("ResetLift");
                }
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
            RestoreAnimatorForActiveUse();
            RestoreSafeTransformBasis();

            _isDropping = false;
            _enforceLocalYInLateUpdate = false;
            SetMeshesVisible(true);

            double duration = Math.Max(0.1, durationOverride ?? liftDurationSeconds);
            double elapsed = PlayableTimeMath.ComputeElapsed(liftStartTime, currentClockTime);

            EnsureGraph();
            if (_graph.IsValid() && _liftClipPlayable.IsValid() && liftClip != null && liftClip.length > 0.001f)
            {
                _isProceduralLiftActive = false;
                _layerMixer.SetInputWeight(1, 1f);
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
        /// Smoothly drops the start lights down into the ground over dropDurationSeconds (default 0.75s)
        /// in LateUpdate and hides all visible meshes once lowered. For late joiners where elapsed >= duration,
        /// snaps immediately to lowered & hidden.
        /// </summary>
        public void PlayOrSeekDropAndHide(
            double dropStartTime,
            double currentClockTime,
            double? durationOverride = null)
        {
            ResolveReferences();
            CaptureInitialScale();
            RestoreSafeTransformBasis();

            double duration = Math.Max(0.1, durationOverride ?? dropDurationSeconds);
            double elapsed = PlayableTimeMath.ComputeElapsed(dropStartTime, currentClockTime);

            _isProceduralLiftActive = false;

            if (elapsed >= duration)
            {
                SnapLoweredAndHidden();
                return;
            }

            // Flash green InProgress lights for the drop, then release Animator/Lift ownership so LateUpdate drives the smooth drop cleanly
            RestoreAnimatorForActiveUse();
            EnsureGraph();
            SetBulbStateTrigger("InProgress");
            StopConflictingAnimationOutputs();

            SetMeshesVisible(true);
            _dropStartLocalY = animatedRigTransform != null
                ? Mathf.Max(loweredLocalY, animatedRigTransform.localPosition.y)
                : raisedLocalY;

            if (_dropStartLocalY <= loweredLocalY + 0.05f)
            {
                _dropStartLocalY = raisedLocalY;
            }

            _dropDuration = duration;
            _dropElapsed = elapsed;
            _isDropping = true;
            _isRaised = false;
            _enforceLocalYInLateUpdate = true;

            ApplyProceduralDropHeight(Mathf.Clamp01((float)(elapsed / duration)));
            Debug.Log($"[StartLightLiftController] Dropping start lights on IN_PROGRESS (elapsed={elapsed:F2}s / {duration:F2}s, startY={_dropStartLocalY:F2} -> {loweredLocalY:F2}).");
        }

        /// <summary>
        /// Immediately snaps the start lights to their lowered position and hides all visible meshes.
        /// Used for late joiners entering an already IN_PROGRESS race.
        /// </summary>
        public void SnapLoweredAndHidden()
        {
            ResolveReferences();
            CaptureInitialScale();

            _isProceduralLiftActive = false;
            _isDropping = false;
            _isRaised = false;
            _currentEnforcedLocalY = loweredLocalY;
            _enforceLocalYInLateUpdate = true;

            StopConflictingAnimationOutputs();

            if (animatedRigTransform != null)
            {
                Vector3 lp = animatedRigTransform.localPosition;
                lp.x = 0f;
                lp.y = loweredLocalY;
                lp.z = 0f;
                animatedRigTransform.localPosition = lp;
                RestoreSafeTransformBasis();
            }

            if (hideMeshesWhenDropped)
            {
                SetMeshesVisible(false);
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
        /// Applies both physical lift/drop state and light bulb Animator state for a given race phase.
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
                    if (!_isRaised || _isHidden) SnapRaised();
                    SetBulbStateTrigger("PreRace");
                    break;

                case RacePhase.Countdown:
                    if (!_isRaised || _isHidden) SnapRaised();
                    SetBulbStateTrigger("Countdown");
                    break;

                case RacePhase.InProgress:
                    PlayOrSeekDropAndHide(phaseStartTime, currentClockTime);
                    break;

                case RacePhase.Finished:
                    if (!_isHidden) SnapLoweredAndHidden();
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
            else if (startLightAnimator != null && startLightAnimator.enabled && startLightAnimator.runtimeAnimatorController != null)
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
            float y = Mathf.Lerp(loweredLocalY, raisedLocalY, smooth);
            _currentEnforcedLocalY = y;
            Vector3 lp = animatedRigTransform.localPosition;
            lp.x = 0f;
            lp.y = y;
            lp.z = 0f;
            animatedRigTransform.localPosition = lp;
            RestoreSafeTransformBasis();
        }

        private void ApplyProceduralDropHeight(float normalizedT)
        {
            if (animatedRigTransform == null) return;
            float smooth = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(normalizedT));
            float y = Mathf.Lerp(_dropStartLocalY, loweredLocalY, smooth);
            _currentEnforcedLocalY = y;
            Vector3 lp = animatedRigTransform.localPosition;
            lp.x = 0f;
            lp.y = y;
            lp.z = 0f;
            animatedRigTransform.localPosition = lp;
            RestoreSafeTransformBasis();
        }
    }
}
