using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Audio;
using UnityEngine.Playables;

namespace Racing.Playables
{
    public enum RacePhase : byte
    {
        None = 0,
        Scheduled = 1,
        PreRace = 2,
        AcceptingContestants = 3,
        Countdown = 4,
        InProgress = 5,
        Finished = 6
    }

    public enum RaceDynamicEventType : byte
    {
        None = 0,
        TrackIntro = 1,
        LapCross = 2,
        OffTrack = 3,
        Penalty = 4
    }

    [Serializable]
    public struct PhaseCinematicConfig
    {
        public RacePhase phase;

        [Tooltip("Optional short intro animation played at the start of this phase (e.g., track draw/lights).")]
        public AnimationClip introAnimation;

        [Tooltip("Looping idle/ambient animation while waiting in this phase.")]
        public AnimationClip loopingAmbientAnimation;

        [Tooltip("Looping ambient audio for this phase.")]
        public AudioClip loopingAmbientAudio;

        [Tooltip("If true, snaps intro animation to end when elapsed >= introAnimation.length.")]
        public bool snapIntroToEndWhenExpired;
    }

    [Serializable]
    public struct DynamicEventConfig
    {
        public RaceDynamicEventType eventType;

        [Tooltip("Optional PlayableDirector prefab for multi-track/complex effects.")]
        public PlayableDirector eventDirectorPrefab;

        [Tooltip("Optional standalone animation clip if not using a PlayableDirector prefab.")]
        public AnimationClip eventAnimationClip;

        [Tooltip("Optional standalone audio clip if not using a PlayableDirector prefab.")]
        public AudioClip eventAudioClip;

        [Tooltip("Fallback duration (seconds) if no director/clip duration is available.")]
        public double fallbackDurationSeconds;

        public double GetDuration()
        {
            if (eventDirectorPrefab != null && eventDirectorPrefab.playableAsset != null)
                return eventDirectorPrefab.playableAsset.duration;
            if (eventAnimationClip != null)
                return eventAnimationClip.length;
            if (eventAudioClip != null)
                return eventAudioClip.length;
            return Math.Max(0.0, fallbackDurationSeconds);
        }
    }

    /// <summary>
    /// Custom PlayableBehaviour that drives a material float property over normalized playable progress.
    /// Useful for dynamic track/shader reveals without Timeline asset bloat.
    /// </summary>
    public class MaterialFloatScrubBehaviour : PlayableBehaviour
    {
        public Material TargetMaterial;
        public string PropertyName;
        public float StartValue;
        public float EndValue;

        private int _propertyId;
        private bool _hasProperty;

        public void Initialize(Material mat, string propName, float startVal, float endVal)
        {
            TargetMaterial = mat;
            PropertyName = propName;
            StartValue = startVal;
            EndValue = endVal;

            if (!string.IsNullOrEmpty(PropertyName))
            {
                _propertyId = Shader.PropertyToID(PropertyName);
                _hasProperty = TargetMaterial != null && TargetMaterial.HasProperty(_propertyId);
            }
        }

        public override void ProcessFrame(Playable playable, FrameData info, object playerData)
        {
            if (!_hasProperty || TargetMaterial == null) return;

            double duration = playable.GetDuration();
            float t = 1f;
            if (duration > 0.0001)
            {
                t = Mathf.Clamp01((float)(playable.GetTime() / duration));
            }

            TargetMaterial.SetFloat(_propertyId, Mathf.Lerp(StartValue, EndValue, t));
        }

        public void SnapToEnd()
        {
            if (_hasProperty && TargetMaterial != null)
            {
                TargetMaterial.SetFloat(_propertyId, EndValue);
            }
        }
    }

    /// <summary>
    /// Self-contained Playables API manager supporting:
    /// - Dynamic phase transitions & late-join phase time-seeking
    /// - Looping base animation/audio layers
    /// - Mid-race transient event injection with elapsed-time fast-forwarding & expiration checks
    /// - Self-contained orphan AnimationClip / AudioClip injection with automatic lifetime reaping
    /// </summary>
    public class DynamicRaceGraphManager : MonoBehaviour
    {
        private struct ActiveOrphanPlayable
        {
            public Playable Playable;
            public int MixerPort;
            public bool IsAnimation;
            public double ExpiresAtClock;
            public GameObject SpawnedObject;
        }

        [Header("Scene Targets (Optional)")]
        [SerializeField] private Animator targetAnimator;
        [SerializeField] private AudioSource targetAudioSource;
        [SerializeField] private Transform dynamicEventSpawnRoot;

        [Header("Optional Shader Scrubbing")]
        [SerializeField] private Renderer trackShaderRenderer;
        [SerializeField] private string drawAmountProperty = "_Draw_Amount";

        [Header("Orphan Clip Mixer Ports")]
        [Tooltip("Mixer port on _baseAnimMixer reserved for orphan animation clips.")]
        [SerializeField] private int orphanAnimPort = 0;

        [Tooltip("Mixer port on _baseAudioMixer reserved for orphan audio clips.")]
        [SerializeField] private int orphanAudioPort = 0;

        [Header("Phase & Event Configurations")]
        [SerializeField] private List<PhaseCinematicConfig> phaseConfigs = new List<PhaseCinematicConfig>();
        [SerializeField] private List<DynamicEventConfig> eventConfigs = new List<DynamicEventConfig>();

        [Header("Clock Source")]
        [Tooltip("If true, uses Time.timeAsDouble unless an explicit clock value is passed.")]
        [SerializeField] private bool useUnityTimeAsDefaultClock = true;

        private PlayableGraph _graph;
        private AnimationMixerPlayable _baseAnimMixer;
        private AudioMixerPlayable _baseAudioMixer;

        private ScriptPlayable<MaterialFloatScrubBehaviour> _shaderScrubPlayable;
        private PlayableDirector _spawnedEventDirector;

        private readonly Dictionary<RacePhase, PhaseCinematicConfig> _phaseLookup = new Dictionary<RacePhase, PhaseCinematicConfig>();
        private readonly Dictionary<RaceDynamicEventType, DynamicEventConfig> _eventLookup = new Dictionary<RaceDynamicEventType, DynamicEventConfig>();
        private readonly List<ActiveOrphanPlayable> _activeOrphans = new List<ActiveOrphanPlayable>();

        private RacePhase _currentPhase = RacePhase.None;
        private double _currentPhaseStartTime;
        private double _currentPhaseDuration;

        public RacePhase CurrentPhase => _currentPhase;
        public bool IsGraphValid => _graph.IsValid();

        private void Awake()
        {
            if (dynamicEventSpawnRoot == null)
                dynamicEventSpawnRoot = transform;

            RebuildLookups();
            InitializeGraph();
        }

        private void LateUpdate()
        {
            TickOrphanCleanup();
        }

        private void OnDestroy()
        {
            ClearAllOrphans();
            CleanupSpawnedEventDirector();

            if (_graph.IsValid())
            {
                _graph.Destroy();
            }
        }

        private void RebuildLookups()
        {
            _phaseLookup.Clear();
            foreach (var cfg in phaseConfigs)
            {
                _phaseLookup[cfg.phase] = cfg;
            }

            _eventLookup.Clear();
            foreach (var cfg in eventConfigs)
            {
                _eventLookup[cfg.eventType] = cfg;
            }
        }

        /// <summary>
        /// Initializes the master PlayableGraph with base animation and audio mixers.
        /// </summary>
        public void InitializeGraph()
        {
            if (_graph.IsValid())
            {
                _graph.Destroy();
            }

            _graph = PlayableGraph.Create($"DynamicRaceGraph_{gameObject.name}");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);

            // Port 0 = One-shot / Orphan / Intro clip, Port 1 = Looping ambient phase clip
            if (targetAnimator != null)
            {
                var animOutput = AnimationPlayableOutput.Create(_graph, "RaceAnimOutput", targetAnimator);
                _baseAnimMixer = AnimationMixerPlayable.Create(_graph, 2);
                _baseAnimMixer.SetInputWeight(0, 0f);
                _baseAnimMixer.SetInputWeight(1, 0f);
                animOutput.SetSourcePlayable(_baseAnimMixer);
            }

            // Port 0 = Orphan / Overlay / Ambient phase audio
            if (targetAudioSource != null)
            {
                var audioOutput = AudioPlayableOutput.Create(_graph, "RaceAudioOutput", targetAudioSource);
                _baseAudioMixer = AudioMixerPlayable.Create(_graph, 1);
                _baseAudioMixer.SetInputWeight(0, 1f);
                audioOutput.SetSourcePlayable(_baseAudioMixer);
            }

            _graph.Play();
        }

        /// <summary>
        /// Injects a standalone AnimationClip and/or AudioClip as a self-contained, time-bounded
        /// orphan playable with late-join seeking and automatic cleanup on expiration.
        /// </summary>
        public bool InjectOrphanClip(
            AnimationClip animClip,
            AudioClip audioClip,
            double eventStartTime,
            double currentClockTime = -1.0,
            double? durationOverrideSeconds = null,
            GameObject optionalOwnedObject = null,
            float animWeight = 1f,
            float audioWeight = 1f)
        {
            if (animClip == null && audioClip == null) return false;

            if (!_graph.IsValid())
                InitializeGraph();

            double now = currentClockTime >= 0.0 ? currentClockTime : GetDefaultClock();
            double elapsed = Math.Max(0.0, now - eventStartTime);

            double duration = durationOverrideSeconds ??
                Math.Max(
                    animClip != null ? animClip.length : 0.0,
                    audioClip != null ? audioClip.length : 0.0
                );

            if (duration > 0.0 && elapsed >= duration)
            {
                if (optionalOwnedObject != null)
                    Destroy(optionalOwnedObject);
                return false;
            }

            double expiresAt = now + Math.Max(0.0, duration - elapsed);
            bool injectedAny = false;

            if (animClip != null && _baseAnimMixer.IsValid() &&
                orphanAnimPort >= 0 && orphanAnimPort < _baseAnimMixer.GetInputCount())
            {
                ClearMixerInput(orphanAnimPort, _baseAnimMixer);
                var clipPlayable = AnimationClipPlayable.Create(_graph, animClip);
                double seekTime = animClip.length > 0.0001 ? Math.Min(elapsed, animClip.length) : 0.0;
                clipPlayable.SetTime(seekTime);

                _graph.Connect(clipPlayable, 0, _baseAnimMixer, orphanAnimPort);
                _baseAnimMixer.SetInputWeight(orphanAnimPort, Mathf.Clamp01(animWeight));

                _activeOrphans.Add(new ActiveOrphanPlayable
                {
                    Playable = clipPlayable,
                    MixerPort = orphanAnimPort,
                    IsAnimation = true,
                    ExpiresAtClock = expiresAt,
                    SpawnedObject = optionalOwnedObject
                });
                injectedAny = true;
            }

            if (audioClip != null && _baseAudioMixer.IsValid() &&
                orphanAudioPort >= 0 && orphanAudioPort < _baseAudioMixer.GetInputCount())
            {
                ClearMixerInput(orphanAudioPort, _baseAudioMixer);
                var orphanAudio = AudioClipPlayable.Create(_graph, audioClip, looping: false);
                double seekTime = audioClip.length > 0.0001 ? Math.Min(elapsed, audioClip.length) : 0.0;
                orphanAudio.SetTime(seekTime);

                _graph.Connect(orphanAudio, 0, _baseAudioMixer, orphanAudioPort);
                _baseAudioMixer.SetInputWeight(orphanAudioPort, Mathf.Clamp01(audioWeight));

                _activeOrphans.Add(new ActiveOrphanPlayable
                {
                    Playable = orphanAudio,
                    MixerPort = orphanAudioPort,
                    IsAnimation = false,
                    ExpiresAtClock = expiresAt,
                    SpawnedObject = !injectedAny ? optionalOwnedObject : null
                });
                injectedAny = true;
            }

            if (!injectedAny && optionalOwnedObject != null)
            {
                Destroy(optionalOwnedObject);
                return false;
            }

            _graph.Evaluate(0f);
            return injectedAny;
        }

        /// <summary>
        /// Reaps expired orphan playables and any owned GameObjects.
        /// Called automatically in LateUpdate, or can be driven manually with an explicit clock.
        /// </summary>
        public void TickOrphanCleanup(double currentClockTime = -1.0)
        {
            if (_activeOrphans.Count == 0) return;

            double now = currentClockTime >= 0.0 ? currentClockTime : GetDefaultClock();

            for (int i = _activeOrphans.Count - 1; i >= 0; i--)
            {
                var item = _activeOrphans[i];
                if (now >= item.ExpiresAtClock)
                {
                    ReleaseOrphan(item);
                    _activeOrphans.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Immediately destroys all active orphan playables and owned objects.
        /// </summary>
        public void ClearAllOrphans()
        {
            for (int i = _activeOrphans.Count - 1; i >= 0; i--)
            {
                ReleaseOrphan(_activeOrphans[i]);
            }
            _activeOrphans.Clear();
        }

        private void ReleaseOrphan(ActiveOrphanPlayable item)
        {
            if (_graph.IsValid())
            {
                if (item.IsAnimation && _baseAnimMixer.IsValid() &&
                    item.MixerPort >= 0 && item.MixerPort < _baseAnimMixer.GetInputCount())
                {
                    if (_baseAnimMixer.GetInput(item.MixerPort).Equals(item.Playable))
                    {
                        _baseAnimMixer.SetInputWeight(item.MixerPort, 0f);
                        _graph.Disconnect(_baseAnimMixer, item.MixerPort);
                    }
                }
                else if (!item.IsAnimation && _baseAudioMixer.IsValid() &&
                         item.MixerPort >= 0 && item.MixerPort < _baseAudioMixer.GetInputCount())
                {
                    if (_baseAudioMixer.GetInput(item.MixerPort).Equals(item.Playable))
                    {
                        _baseAudioMixer.SetInputWeight(item.MixerPort, 0f);
                        _graph.Disconnect(_baseAudioMixer, item.MixerPort);
                    }
                }

                if (item.Playable.IsValid())
                {
                    _graph.DestroyPlayable(item.Playable);
                }
            }

            if (item.SpawnedObject != null)
            {
                Destroy(item.SpawnedObject);
            }
        }

        /// <summary>
        /// Transitions to or synchronizes a race phase using server/simulation timestamps.
        /// Safe to call both on live phase flips and when a client joins late.
        /// </summary>
        public void ApplyPhaseState(
            RacePhase newPhase,
            double phaseStartTime,
            double phaseDurationSeconds,
            double currentClockTime = -1.0)
        {
            if (!_graph.IsValid())
                InitializeGraph();

            double now = currentClockTime >= 0.0 ? currentClockTime : GetDefaultClock();
            double elapsed = Math.Max(0.0, now - phaseStartTime);

            _currentPhase = newPhase;
            _currentPhaseStartTime = phaseStartTime;
            _currentPhaseDuration = Math.Max(0.0, phaseDurationSeconds);

            _phaseLookup.TryGetValue(newPhase, out PhaseCinematicConfig config);

            ConfigurePhaseAnimations(config, elapsed);
            ConfigurePhaseAudio(config, elapsed);

            // Force immediate evaluation so late joiners see accurate state on frame 0
            _graph.Evaluate(0f);
        }

        private void ConfigurePhaseAnimations(PhaseCinematicConfig config, double elapsed)
        {
            if (!_baseAnimMixer.IsValid()) return;

            ClearMixerInput(0, _baseAnimMixer);
            ClearMixerInput(1, _baseAnimMixer);

            bool hasIntro = config.introAnimation != null;
            bool hasLoop = config.loopingAmbientAnimation != null;

            if (hasIntro)
            {
                double introDuration = config.introAnimation.length;
                var introPlayable = AnimationClipPlayable.Create(_graph, config.introAnimation);

                if (elapsed < introDuration)
                {
                    introPlayable.SetTime(elapsed);
                    _graph.Connect(introPlayable, 0, _baseAnimMixer, 0);
                    _baseAnimMixer.SetInputWeight(0, 1f);
                    _baseAnimMixer.SetInputWeight(1, 0f);
                }
                else
                {
                    if (config.snapIntroToEndWhenExpired)
                    {
                        introPlayable.SetTime(introDuration);
                        _graph.Connect(introPlayable, 0, _baseAnimMixer, 0);
                        _baseAnimMixer.SetInputWeight(0, hasLoop ? 0f : 1f);
                    }

                    if (hasLoop)
                    {
                        AttachLoopingAnimation(config.loopingAmbientAnimation, elapsed - introDuration);
                    }
                }
            }
            else if (hasLoop)
            {
                AttachLoopingAnimation(config.loopingAmbientAnimation, elapsed);
            }
        }

        private void AttachLoopingAnimation(AnimationClip clip, double elapsedInLoop)
        {
            if (clip == null || !_baseAnimMixer.IsValid()) return;

            var loopPlayable = AnimationClipPlayable.Create(_graph, clip);
            if (clip.length > 0.0001)
            {
                double wrappedTime = Math.Max(0.0, elapsedInLoop) % clip.length;
                loopPlayable.SetTime(wrappedTime);
            }

            _graph.Connect(loopPlayable, 0, _baseAnimMixer, 1);
            _baseAnimMixer.SetInputWeight(1, 1f);
        }

        private void ConfigurePhaseAudio(PhaseCinematicConfig config, double elapsed)
        {
            if (!_baseAudioMixer.IsValid()) return;

            ClearMixerInput(0, _baseAudioMixer);

            if (config.loopingAmbientAudio != null)
            {
                var audioPlayable = AudioClipPlayable.Create(_graph, config.loopingAmbientAudio, looping: true);
                if (config.loopingAmbientAudio.length > 0.0001)
                {
                    double wrappedOffset = elapsed % config.loopingAmbientAudio.length;
                    audioPlayable.SetTime(wrappedOffset);
                }

                _graph.Connect(audioPlayable, 0, _baseAudioMixer, 0);
                _baseAudioMixer.SetInputWeight(0, 1f);
            }
        }

        /// <summary>
        /// Dynamically injects a transient race/vehicle event (e.g., LapCross or OffTrack)
        /// synchronized to the event's start timestamp. Skips if already expired.
        /// </summary>
        
        
        public bool InjectTransientEvent(
            RaceDynamicEventType eventType,
            double eventStartTime,
            double currentClockTime = -1.0)
        {
            if (eventType == RaceDynamicEventType.None) return false;
            if (!_eventLookup.TryGetValue(eventType, out DynamicEventConfig cfg))
            {
                Debug.LogWarning($"[DynamicRaceGraphManager] No config found for event {eventType}.");
                return false;
            }

            double now = currentClockTime >= 0.0 ? currentClockTime : GetDefaultClock();
            double elapsed = Math.Max(0.0, now - eventStartTime);
            double duration = cfg.GetDuration();

            if (duration > 0.0 && elapsed >= duration)
            {
                Debug.Log($"[DynamicRaceGraphManager] Event {eventType} expired (elapsed {elapsed:F2}s >= {duration:F2}s). Skipping.");
                return false;
            }

            CleanupSpawnedEventDirector();

            if (cfg.eventDirectorPrefab != null)
            {
                _spawnedEventDirector = Instantiate(
                    cfg.eventDirectorPrefab,
                    dynamicEventSpawnRoot.position,
                    dynamicEventSpawnRoot.rotation,
                    dynamicEventSpawnRoot
                );
                _spawnedEventDirector.time = elapsed;
                _spawnedEventDirector.Evaluate();
                _spawnedEventDirector.Play();
                return true;
            }

            if (cfg.eventAnimationClip != null && _baseAnimMixer.IsValid())
            {
                ClearMixerInput(0, _baseAnimMixer);
                var clipPlayable = AnimationClipPlayable.Create(_graph, cfg.eventAnimationClip);
                clipPlayable.SetTime(Math.Min(elapsed, cfg.eventAnimationClip.length));
                _graph.Connect(clipPlayable, 0, _baseAnimMixer, 0);
                _baseAnimMixer.SetInputWeight(0, 1f);
                _graph.Evaluate(0f);
                return true;
            }

            if (cfg.eventAudioClip != null && _baseAudioMixer.IsValid())
            {
                int port = Math.Clamp(orphanAudioPort, 0, _baseAudioMixer.GetInputCount() - 1);
                ClearMixerInput(port, _baseAudioMixer);

                var audioPlayable = AudioClipPlayable.Create(_graph, cfg.eventAudioClip, looping: false);
                double seekTime = cfg.eventAudioClip.length > 0.0001
                    ? Math.Min(elapsed, cfg.eventAudioClip.length)
                    : 0.0;
                audioPlayable.SetTime(seekTime);

                _graph.Connect(audioPlayable, 0, _baseAudioMixer, port);
                _baseAudioMixer.SetInputWeight(port, 1f);
                _graph.Evaluate(0f);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Runs a time-synced material scrub (e.g., drawing a track spline over a dynamic duration)
        /// with late-join time-seeking.
        /// </summary>
        public void PlayMaterialScrub(
            float startValue,
            float endValue,
            double durationSeconds,
            double startTime,
            double currentClockTime = -1.0)
        {
            if (trackShaderRenderer == null) return;
            if (!_graph.IsValid()) InitializeGraph();

            double now = currentClockTime >= 0.0 ? currentClockTime : GetDefaultClock();
            double elapsed = Math.Max(0.0, now - startTime);

            var scrubOutput = ScriptPlayableOutput.Create(_graph, "MaterialScrubOutput");
            _shaderScrubPlayable = ScriptPlayable<MaterialFloatScrubBehaviour>.Create(_graph);

            var behaviour = _shaderScrubPlayable.GetBehaviour();
            behaviour.Initialize(trackShaderRenderer.material, drawAmountProperty, startValue, endValue);

            if (durationSeconds > 0.0 && elapsed >= durationSeconds)
            {
                behaviour.SnapToEnd();
                return;
            }

            _shaderScrubPlayable.SetDuration(Math.Max(0.01, durationSeconds));
            _shaderScrubPlayable.SetTime(elapsed);
            scrubOutput.SetSourcePlayable(_shaderScrubPlayable);
            _graph.Evaluate(0f);
        }

        /// <summary>
        /// Computes remaining time in the current phase for UI/countdown consumers.
        /// </summary>
        public double GetRemainingPhaseTime(double currentClockTime = -1.0)
        {
            if (_currentPhase == RacePhase.None || _currentPhaseDuration <= 0.0)
                return 0.0;

            double now = currentClockTime >= 0.0 ? currentClockTime : GetDefaultClock();
            double elapsed = Math.Max(0.0, now - _currentPhaseStartTime);
            return Math.Max(0.0, _currentPhaseDuration - elapsed);
        }

        private void CleanupSpawnedEventDirector()
        {
            if (_spawnedEventDirector != null)
            {
                Destroy(_spawnedEventDirector.gameObject);
                _spawnedEventDirector = null;
            }
        }

        private void ClearMixerInput(int port, Playable existingMixer)
        {
            if (!existingMixer.IsValid()) return;
            if (port < 0 || port >= existingMixer.GetInputCount()) return;

            Playable input = existingMixer.GetInput(port);
            if (input.IsValid())
            {
                _graph.Disconnect(existingMixer, port);
                input.Destroy();
            }
        }

        private double GetDefaultClock()
        {
            return useUnityTimeAsDefaultClock ? Time.timeAsDouble : Time.unscaledTimeAsDouble;
        }
    }
}