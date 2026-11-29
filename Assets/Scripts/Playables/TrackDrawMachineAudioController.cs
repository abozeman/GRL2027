using System;
using UnityEngine;
using UnityEngine.Audio;

namespace Assets.Scripts.Playables
{
    /// <summary>
    /// Client-side (WebGL/WebXR + Quest headset) controller that synchronizes the 10-second track-draw
    /// machine whirring/whizzing AudioSource with TrackOrbDraw_10s / TrackDrawPlayableController
    /// and balances MachineSFX cleanly above BackgroundMusic without clipping.
    ///
    /// Cross-client design:
    /// - Play On Awake is always forced false on the machine AudioSource.
    /// - Uses AudioMixer exposed parameters ("MachineSFXVolume", "BackgroundMusicVolume") when an
    ///   AudioMixer is assigned on non-WebGL targets (Quest/Desktop/Editor), and smoothly balances
    ///   AudioSource.volume directly on WebGL/WebXR (where Unity does not support AudioMixer DSP).
    /// - Zero references to XR rigs, MRUK, MQTT, Fusion networking, or server-only code.
    /// </summary>
    public class TrackDrawMachineAudioController : MonoBehaviour
    {
        [Header("Machine Audio Source & Clip")]
        [SerializeField] private AudioSource machineAudioSource;
        [SerializeField] private AudioClip machineWhirClip;
        [SerializeField, Min(0.1f)] private double drawDurationSeconds = 10.0;
        [SerializeField, Min(0.05f)] private float endFadeOutSeconds = 0.85f;

        [Header("Animator Sync (Optional Auto-Sync to TrackOrbDraw_10s)")]
        [SerializeField] private Animator orbAnimator;
        [SerializeField] private string drawStateName = "TrackOrbDraw_10s";
        [SerializeField] private bool syncWithOrbAnimator = true;

        [Header("Mixer & Volume Balance (Machine Slightly Louder Than Music)")]
        [Tooltip("Optional AudioMixer with MachineSFX (+1 dB) & BackgroundMusic (-4.5 dB / -6 dB ducked) groups (used on Quest/Desktop; bypassed automatically on WebGL).")]
        [SerializeField] private AudioMixer audioMixer;
        [SerializeField] private string machineMixerVolumeParam = "MachineSFXVolume";
        [SerializeField] private string musicMixerVolumeParam = "BackgroundMusicVolume";

        [Tooltip("Target machine level in dB relative to 0 dB unity (WAV mastered to -1.8 dBFS for clipping headroom).")]
        [SerializeField, Range(-12f, 3f)] private float machineTargetDb = 1.0f;

        [Tooltip("Baseline background music level in dB when track draw is idle.")]
        [SerializeField, Range(-24f, 0f)] private float backgroundMusicNormalDb = -4.0f;

        [Tooltip("Attenuated background music level in dB during active 10s track drawing so machine whir reads clearly above music.")]
        [SerializeField, Range(-24f, 0f)] private float backgroundMusicDuckDb = -6.0f;

        [SerializeField, Min(0.05f)] private float musicDuckFadeSeconds = 0.35f;
        [SerializeField, Min(0.05f)] private float musicRestoreFadeSeconds = 0.65f;

        [Header("Background Music Sources (Auto-resolved if empty)")]
        [SerializeField] private AudioSource[] backgroundMusicSources;

        private bool _isPlayingDraw;
        private double _drawElapsed;
        private double _activeDuration = 10.0;
        private float _currentMusicDb;
        private bool _animatorWasInDrawState;
        private float _externalMusicDuckDb;
        private float _externalMachineDuckDb;

        public bool IsPlayingDraw => _isPlayingDraw;
        public float MachineTargetDb => machineTargetDb;
        public float BackgroundMusicNormalDb => backgroundMusicNormalDb;
        public float BackgroundMusicDuckDb => backgroundMusicDuckDb;

        /// <summary>
        /// Cooperative ducking hook used by RaceAnnouncerClientPlayer while announcer commentary is active
        /// (e.g., -8 dB on BackgroundMusic and -3 dB on MachineSFX) without fighting or resetting PlayableGraph.
        /// </summary>
        public void SetExternalAnnouncerDucking(float musicDuckDbOffset, float machineDuckDbOffset)
        {
            _externalMusicDuckDb = Mathf.Min(0f, musicDuckDbOffset);
            _externalMachineDuckDb = Mathf.Min(0f, machineDuckDbOffset);
            ApplyAudioBalance(_currentMusicDb, _isPlayingDraw ? 1f : 0f);
        }

        private void Awake()
        {
            ResolveReferences();
            ConfigureMachineAudioSource();
            _currentMusicDb = backgroundMusicNormalDb;
            ApplyAudioBalance(_currentMusicDb, machineGainScale: 1f);
        }

        private void OnDisable()
        {
            StopAndReset();
        }

        private void Update()
        {
            if (syncWithOrbAnimator && orbAnimator != null && orbAnimator.isActiveAndEnabled && orbAnimator.runtimeAnimatorController != null)
            {
                SyncToAnimatorState();
            }

            if (_isPlayingDraw)
            {
                _drawElapsed += Time.deltaTime;
                double remaining = _activeDuration - _drawElapsed;

                float fadeScale = 1f;
                if (endFadeOutSeconds > 0.01f && remaining < endFadeOutSeconds)
                {
                    fadeScale = Mathf.Clamp01((float)(remaining / endFadeOutSeconds));
                }

                StepMusicDucking(backgroundMusicDuckDb, musicDuckFadeSeconds, fadeScale);

                if (_drawElapsed >= _activeDuration || (machineAudioSource != null && !machineAudioSource.isPlaying && _drawElapsed > 0.2))
                {
                    FinishDrawAudio();
                }
            }
            else
            {
                StepMusicDucking(backgroundMusicNormalDb, musicRestoreFadeSeconds, machineGainScale: 0f);
            }
        }

        public void ResolveReferences()
        {
            if (machineAudioSource == null)
            {
                machineAudioSource = GetComponent<AudioSource>();
            }

            if (orbAnimator == null)
            {
                orbAnimator = GetComponent<Animator>();
            }

            if (backgroundMusicSources == null || backgroundMusicSources.Length == 0)
            {
                // Auto-discover parent RaceTrackShell music AudioSource without touching any XR/MQTT/server scripts.
                AudioSource parentSource = transform.parent != null
                    ? transform.parent.GetComponentInParent<AudioSource>()
                    : null;

                if (parentSource != null && parentSource != machineAudioSource)
                {
                    backgroundMusicSources = new[] { parentSource };
                }
            }
        }

        private void ConfigureMachineAudioSource()
        {
            if (machineAudioSource == null) return;

            // Enforce Play On Awake disabled so playback is always driven by the draw sequence.
            machineAudioSource.playOnAwake = false;
            machineAudioSource.loop = false;
            machineAudioSource.spatialBlend = 0f;

            if (machineWhirClip != null && machineAudioSource.clip != machineWhirClip)
            {
                machineAudioSource.clip = machineWhirClip;
            }
        }

        /// <summary>
        /// Starts or time-seeks the synchronized track-draw machine whirring audio for the draw sequence.
        /// Late joiners past duration immediately finish cleanly without playing stale audio.
        /// </summary>
        public void PlayOrSeekDrawAudio(double elapsedSeconds, double? durationOverride = null)
        {
            ResolveReferences();
            ConfigureMachineAudioSource();

            _activeDuration = Math.Max(0.1, durationOverride ?? drawDurationSeconds);
            _drawElapsed = Math.Max(0.0, elapsedSeconds);

            if (_drawElapsed >= _activeDuration)
            {
                FinishDrawAudio();
                return;
            }

            if (machineAudioSource == null || machineAudioSource.clip == null)
            {
                _isPlayingDraw = false;
                return;
            }

            _isPlayingDraw = true;
            ApplyAudioBalance(backgroundMusicDuckDb, machineGainScale: 1f);

            float seekTime = Mathf.Clamp((float)_drawElapsed, 0f, Mathf.Max(0f, machineAudioSource.clip.length - 0.02f));
            machineAudioSource.time = seekTime;
            if (!machineAudioSource.isPlaying)
            {
                machineAudioSource.Play();
            }
        }

        /// <summary>
        /// Immediately stops the machine draw audio and restores baseline background music level.
        /// </summary>
        public void StopAndReset()
        {
            _isPlayingDraw = false;
            _drawElapsed = 0.0;
            _animatorWasInDrawState = false;

            if (machineAudioSource != null && machineAudioSource.isPlaying)
            {
                machineAudioSource.Stop();
            }

            _currentMusicDb = backgroundMusicNormalDb;
            ApplyAudioBalance(_currentMusicDb, machineGainScale: 0f);
        }

        private void FinishDrawAudio()
        {
            _isPlayingDraw = false;
            if (machineAudioSource != null && machineAudioSource.isPlaying)
            {
                machineAudioSource.Stop();
            }
        }

        private void SyncToAnimatorState()
        {
            AnimatorStateInfo state = orbAnimator.GetCurrentAnimatorStateInfo(0);
            bool inDrawState = !string.IsNullOrEmpty(drawStateName) && state.IsName(drawStateName);

            if (inDrawState)
            {
                float clipLen = state.length > 0.05f ? state.length : (float)drawDurationSeconds;
                double stateElapsed = state.normalizedTime * clipLen;

                if (!_animatorWasInDrawState && stateElapsed < clipLen - 0.05)
                {
                    PlayOrSeekDrawAudio(stateElapsed, clipLen);
                }
                else if (_isPlayingDraw && machineAudioSource != null && machineAudioSource.isPlaying && machineAudioSource.clip != null)
                {
                    // Keep audio tightly locked if timeline/animator was scrubbed (> 0.15s drift)
                    double drift = Math.Abs(machineAudioSource.time - stateElapsed);
                    if (drift > 0.15 && stateElapsed < machineAudioSource.clip.length - 0.05)
                    {
                        machineAudioSource.time = (float)stateElapsed;
                        _drawElapsed = stateElapsed;
                    }
                }
            }
            else if (_animatorWasInDrawState && _isPlayingDraw)
            {
                FinishDrawAudio();
            }

            _animatorWasInDrawState = inDrawState;
        }

        private void StepMusicDucking(float targetDb, float fadeSeconds, float machineGainScale)
        {
            float maxDelta = (Mathf.Abs(backgroundMusicNormalDb - backgroundMusicDuckDb) / Mathf.Max(0.05f, fadeSeconds)) * Time.deltaTime;
            _currentMusicDb = Mathf.MoveTowards(_currentMusicDb, targetDb, Mathf.Max(maxDelta, 0.01f));
            ApplyAudioBalance(_currentMusicDb, machineGainScale);
        }

        private void ApplyAudioBalance(float musicDb, float machineGainScale)
        {
            float effectiveMusicDb = musicDb + _externalMusicDuckDb;
            float effectiveMachineDb = machineTargetDb + _externalMachineDuckDb;

            bool useMixer = false;
#if !UNITY_WEBGL || UNITY_EDITOR
            useMixer = audioMixer != null;
#endif
            if (useMixer)
            {
                if (!string.IsNullOrEmpty(machineMixerVolumeParam))
                {
                    audioMixer.SetFloat(machineMixerVolumeParam, effectiveMachineDb);
                }

                if (!string.IsNullOrEmpty(musicMixerVolumeParam))
                {
                    audioMixer.SetFloat(musicMixerVolumeParam, effectiveMusicDb);
                }

                if (machineAudioSource != null)
                {
                    machineAudioSource.volume = Mathf.Clamp01(machineGainScale);
                }
            }
            else
            {
                // WebGL/WebXR-safe direct linear gain balance (AudioMixer DSP is unsupported in WebGL).
                // Map machineTargetDb (+1 dB -> capped cleanly at 0.95 linear = -0.45 dB) vs musicDb (-4 dB -> 0.631, ducked -6 dB -> 0.501, announcer -8 dB extra).
                if (machineAudioSource != null)
                {
                    float machineLinear = Mathf.Clamp(DbToLinear(effectiveMachineDb - 1.45f), 0f, 0.95f);
                    machineAudioSource.volume = machineLinear * Mathf.Clamp01(machineGainScale);
                }

                if (backgroundMusicSources != null)
                {
                    float musicLinear = Mathf.Clamp01(DbToLinear(effectiveMusicDb));
                    for (int i = 0; i < backgroundMusicSources.Length; i++)
                    {
                        AudioSource src = backgroundMusicSources[i];
                        if (src != null && src != machineAudioSource)
                        {
                            src.volume = musicLinear;
                        }
                    }
                }
            }
        }

        public static float DbToLinear(float db)
        {
            if (db <= -80f) return 0f;
            return Mathf.Pow(10f, db / 20f);
        }
    }
}
