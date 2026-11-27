using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Audio;
using UnityEngine.Playables;
using UnityEngine.Serialization;

namespace Racing.Playables
{
    [RequireComponent(typeof(AudioSource))]
    public class RaceMusicController : MonoBehaviour
    {
        [Header("Music Clips")]
        [Tooltip("Lead-up music started once track draw completes and played continuously through PreRace, AcceptingContestants, and Countdown.")]
        [SerializeField] private AudioClip stagingLoopClip;

        [FormerlySerializedAs("activeRaceLoopClip")]
        [Tooltip("Dedicated InProgress race music clip. Leave empty to seamlessly continue using the lead-up music clip as fallback.")]
        [SerializeField] private AudioClip inProgressMusicClip;

        [Tooltip("Optional one-shot stinger clip played on configured race dynamic events.")]
        [SerializeField] private AudioClip defaultStingerClip;

        [Header("Crossfade & End-of-Race Settings")]
        [SerializeField, Min(0f)] private double defaultFadeSeconds = 1.25;
        [SerializeField, Range(0f, 1f)] private float finishedMusicVolume = 0.25f;

        private PlayableGraph _graph;
        private AudioMixerPlayable _musicMixer;
        private ScriptPlayable<RaceMusicBehaviour> _musicBehaviourPlayable;
        private AudioClipPlayable _stagingPlayable;
        private AudioClipPlayable _inProgressPlayable;

        private RacePhase _currentPhase = RacePhase.None;
        private bool _isLeadUpMusicActive;
        private bool _isInProgressTrackActive;
        private bool _usingFallbackForInProgress;

        public AudioClip StagingLoopClip
        {
            get => stagingLoopClip;
            set => stagingLoopClip = value;
        }

        public AudioClip InProgressMusicClip
        {
            get => inProgressMusicClip;
            set => inProgressMusicClip = value;
        }

        public bool HasDedicatedInProgressClip => inProgressMusicClip != null && inProgressMusicClip != stagingLoopClip;
        public bool IsLeadUpMusicActive => _isLeadUpMusicActive;
        public bool IsInProgressTrackActive => _isInProgressTrackActive;
        public bool UsingFallbackForInProgress => _usingFallbackForInProgress;
        public RacePhase CurrentPhase => _currentPhase;

        private void Awake()
        {
            BuildGraph();
        }

        private void OnDisable()
        {
            if (_graph.IsValid())
            {
                _graph.Stop();
            }
        }

        private void OnDestroy()
        {
            if (_graph.IsValid())
            {
                _graph.Destroy();
            }
        }

        public void BuildGraph()
        {
            if (_graph.IsValid())
            {
                _graph.Destroy();
            }

            var audioSource = GetComponent<AudioSource>();
            audioSource.playOnAwake = false;

            _graph = PlayableGraph.Create($"RaceMusicGraph_{gameObject.name}");
#if UNITY_WEBGL && !UNITY_EDITOR
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
#else
            _graph.SetTimeUpdateMode(DirectorUpdateMode.DSPClock);
#endif

            var output = AudioPlayableOutput.Create(_graph, "RaceMusicOutput", audioSource);

            // Port 0: Lead-up loop | Port 1: Dedicated InProgress loop | Port 2: One-shot stinger
            _musicMixer = AudioMixerPlayable.Create(_graph, 3);
            output.SetSourcePlayable(_musicMixer);

            _musicBehaviourPlayable = ScriptPlayable<RaceMusicBehaviour>.Create(_graph);
            _musicBehaviourPlayable.GetBehaviour().Initialize(_musicMixer);

            // Drive weight interpolation via a dedicated ScriptPlayableOutput so port 2 remains free for stingers
            var logicOutput = ScriptPlayableOutput.Create(_graph, "RaceMusicLogicOutput");
            logicOutput.SetSourcePlayable(_musicBehaviourPlayable);

            // Start silent until StartLeadUpMusic / ApplyRacePhase activates music after track draw completes
            _stagingPlayable = ConnectLoop(stagingLoopClip, 0, initialWeight: 0f);
            _inProgressPlayable = HasDedicatedInProgressClip
                ? ConnectLoop(inProgressMusicClip, 1, initialWeight: 0f)
                : default;
            _musicMixer.SetInputWeight(2, 0f);

            _currentPhase = RacePhase.None;
            _isLeadUpMusicActive = false;
            _isInProgressTrackActive = false;
            _usingFallbackForInProgress = false;

            _graph.Play();
            _graph.Evaluate(0f);
        }

        private AudioClipPlayable ConnectLoop(AudioClip clip, int port, float initialWeight)
        {
            if (clip == null) return default;

            var clipPlayable = AudioClipPlayable.Create(_graph, clip, looping: true);
            _graph.Connect(clipPlayable, 0, _musicMixer, port);
            _musicMixer.SetInputWeight(port, initialWeight);
            return clipPlayable;
        }

        private void EnsureGraphReady()
        {
            if (!_graph.IsValid() || !_musicMixer.IsValid())
            {
                BuildGraph();
                return;
            }

            // Reconnect clips if assigned at runtime after BuildGraph
            if (stagingLoopClip != null && !_stagingPlayable.IsValid())
            {
                _stagingPlayable = ConnectLoop(stagingLoopClip, 0, initialWeight: 0f);
            }

            if (HasDedicatedInProgressClip && !_inProgressPlayable.IsValid())
            {
                _inProgressPlayable = ConnectLoop(inProgressMusicClip, 1, initialWeight: 0f);
            }

            if (!_graph.IsPlaying())
            {
                _graph.Play();
            }
        }

        /// <summary>
        /// Starts or continues the lead-up music (PreRace -> AcceptingContestants -> Countdown).
        /// Does NOT restart/re-seek when already playing continuously across staging phases unless snapImmediate is requested.
        /// </summary>
        public void StartLeadUpMusic(double elapsedSinceMusicStart = 0.0, bool snapImmediate = false)
        {
            EnsureGraphReady();

            if (!_isLeadUpMusicActive || snapImmediate)
            {
                SeekLoop(_stagingPlayable, stagingLoopClip, elapsedSinceMusicStart);
            }

            double fadeDuration = snapImmediate ? 0.0 : defaultFadeSeconds;
            SetMusicWeights(stagingWeight: 1f, inProgressWeight: 0f, fadeDuration: fadeDuration, evaluateNow: snapImmediate);

            _isLeadUpMusicActive = stagingLoopClip != null;
            _isInProgressTrackActive = false;
            _usingFallbackForInProgress = false;
        }

        /// <summary>
        /// Transitions music for InProgress.
        /// Uses dedicated inProgressMusicClip if assigned; otherwise seamlessly keeps lead-up music playing as fallback.
        /// </summary>
        public void TransitionToInProgressMusic(double elapsedInPhase = 0.0, bool snapImmediate = false)
        {
            EnsureGraphReady();

            double fadeDuration = snapImmediate ? 0.0 : defaultFadeSeconds;
            _currentPhase = RacePhase.InProgress;

            if (HasDedicatedInProgressClip && _inProgressPlayable.IsValid())
            {
                if (!_isInProgressTrackActive || snapImmediate)
                {
                    SeekLoop(_inProgressPlayable, inProgressMusicClip, elapsedInPhase);
                }

                SetMusicWeights(stagingWeight: 0f, inProgressWeight: 1f, fadeDuration: fadeDuration, evaluateNow: snapImmediate);
                _isLeadUpMusicActive = false;
                _isInProgressTrackActive = true;
                _usingFallbackForInProgress = false;
                Debug.Log($"[RaceMusicController] Transitioned to dedicated InProgress music '{inProgressMusicClip.name}' (snap={snapImmediate}).");
            }
            else
            {
                // Fallback: keep lead-up music playing continuously without interruption
                if (!_isLeadUpMusicActive || snapImmediate)
                {
                    SeekLoop(_stagingPlayable, stagingLoopClip, elapsedInPhase);
                }

                SetMusicWeights(stagingWeight: 1f, inProgressWeight: 0f, fadeDuration: fadeDuration, evaluateNow: snapImmediate);
                _isLeadUpMusicActive = stagingLoopClip != null;
                _isInProgressTrackActive = false;
                _usingFallbackForInProgress = true;
                Debug.Log($"[RaceMusicController] InProgress music transition using lead-up clip fallback (inProgressMusicClip unassigned, snap={snapImmediate}).");
            }
        }

        /// <summary>
        /// Handles end-of-race music ducking/fade cleanly while keeping the graph ready for reset/re-run.
        /// </summary>
        public void TransitionToFinishedMusic(bool snapImmediate = false)
        {
            EnsureGraphReady();

            _currentPhase = RacePhase.Finished;
            double fadeDuration = snapImmediate ? 0.0 : defaultFadeSeconds;
            float endVol = Mathf.Clamp01(finishedMusicVolume);

            if (_isInProgressTrackActive && HasDedicatedInProgressClip && _inProgressPlayable.IsValid())
            {
                if (_stagingPlayable.IsValid())
                {
                    SetMusicWeights(stagingWeight: endVol, inProgressWeight: 0f, fadeDuration: fadeDuration, evaluateNow: snapImmediate);
                    _isLeadUpMusicActive = endVol > 0.001f;
                    _isInProgressTrackActive = false;
                }
                else
                {
                    SetMusicWeights(stagingWeight: 0f, inProgressWeight: endVol, fadeDuration: fadeDuration, evaluateNow: snapImmediate);
                }
            }
            else
            {
                SetMusicWeights(stagingWeight: endVol, inProgressWeight: 0f, fadeDuration: fadeDuration, evaluateNow: snapImmediate);
                _isLeadUpMusicActive = endVol > 0.001f && stagingLoopClip != null;
                _isInProgressTrackActive = false;
            }

            _usingFallbackForInProgress = false;
        }

        /// <summary>
        /// Resets music weights, stingers, and loop playback positions cleanly for a new race cycle.
        /// </summary>
        public void ResetMusicForNewCycle(bool immediate = true)
        {
            EnsureGraphReady();

            if (_musicMixer.GetInput(2).IsValid())
            {
                _graph.Disconnect(_musicMixer, 2);
            }
            _musicMixer.SetInputWeight(2, 0f);

            SeekLoop(_stagingPlayable, stagingLoopClip, 0.0);
            SeekLoop(_inProgressPlayable, inProgressMusicClip, 0.0);

            double fadeDuration = immediate ? 0.0 : defaultFadeSeconds;
            SetMusicWeights(stagingWeight: 0f, inProgressWeight: 0f, fadeDuration: fadeDuration, evaluateNow: immediate);

            _currentPhase = RacePhase.None;
            _isLeadUpMusicActive = false;
            _isInProgressTrackActive = false;
            _usingFallbackForInProgress = false;
        }

        public void ApplyRacePhase(RacePhase phase, double elapsedInPhase = 0.0, bool snapImmediate = false)
        {
            EnsureGraphReady();
            _currentPhase = phase;

            switch (phase)
            {
                case RacePhase.None:
                case RacePhase.Scheduled:
                    ResetMusicForNewCycle(immediate: snapImmediate);
                    break;

                case RacePhase.PreRace:
                case RacePhase.AcceptingContestants:
                case RacePhase.Countdown:
                    StartLeadUpMusic(elapsedInPhase, snapImmediate);
                    break;

                case RacePhase.InProgress:
                    TransitionToInProgressMusic(elapsedInPhase, snapImmediate);
                    break;

                case RacePhase.Finished:
                    TransitionToFinishedMusic(snapImmediate);
                    break;
            }
        }

        public void PlayStinger(AudioClip overrideClip = null)
        {
            AudioClip clip = overrideClip != null ? overrideClip : defaultStingerClip;
            if (clip == null) return;

            EnsureGraphReady();
            if (!_graph.IsValid() || !_musicMixer.IsValid()) return;

            if (_musicMixer.GetInput(2).IsValid())
            {
                _graph.Disconnect(_musicMixer, 2);
            }

            var stingerPlayable = AudioClipPlayable.Create(_graph, clip, looping: false);
            _graph.Connect(stingerPlayable, 0, _musicMixer, 2);
            _musicMixer.SetInputWeight(2, 1f);
        }

        public float GetPortWeight(int port)
        {
            if (!_musicMixer.IsValid() || port < 0 || port >= _musicMixer.GetInputCount()) return 0f;
            return _musicMixer.GetInputWeight(port);
        }

        private void SetMusicWeights(float stagingWeight, float inProgressWeight, double fadeDuration, bool evaluateNow)
        {
            float[] targetWeights = { Mathf.Clamp01(stagingWeight), Mathf.Clamp01(inProgressWeight) };
            if (_musicBehaviourPlayable.IsValid())
            {
                _musicBehaviourPlayable.GetBehaviour().SetTargetWeights(targetWeights, fadeDuration);
            }

            if (evaluateNow && _graph.IsValid())
            {
                _graph.Evaluate(0f);
            }
        }

        private void SeekLoop(AudioClipPlayable playable, AudioClip clip, double elapsedSeconds)
        {
            if (!playable.IsValid() || clip == null || clip.length <= 0.0001) return;
            double wrappedTime = PlayableTimeMath.WrapLoopTime(elapsedSeconds, clip.length);
            playable.SetTime(wrappedTime);
        }
    }
}
