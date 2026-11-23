using Assets.Scripts.Playables;
using System;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Playables;

namespace Racing.Playables
{
    /// <summary>
    /// Smoothly fades AudioMixerPlayable input weights over time inside the PlayableGraph.
    /// </summary>
    public class RaceMusicBehaviour : PlayableBehaviour
    {
        private AudioMixerPlayable _mixer;
        private int _inputCount;
        private float[] _startWeights;
        private float[] _targetWeights;
        private double _fadeDuration;
        private double _fadeElapsed;
        private bool _isFading;

        public void Initialize(AudioMixerPlayable mixer)
        {
            _mixer = mixer;
            _inputCount = _mixer.IsValid() ? _mixer.GetInputCount() : 0;

            int size = Math.Max(1, _inputCount);
            _startWeights = new float[size];
            _targetWeights = new float[size];

            if (_mixer.IsValid())
            {
                for (int i = 0; i < _inputCount; i++)
                {
                    float w = _mixer.GetInputWeight(i);
                    _startWeights[i] = w;
                    _targetWeights[i] = w;
                }
            }
        }

        public void SetTargetWeights(float[] targets, double fadeSeconds)
        {
            if (!_mixer.IsValid() || targets == null) return;

            for (int i = 0; i < _inputCount; i++)
            {
                _startWeights[i] = _mixer.GetInputWeight(i);
                _targetWeights[i] = i < targets.Length ? Mathf.Clamp01(targets[i]) : 0f;
            }

            if (fadeSeconds <= 0.001)
            {
                _fadeDuration = 0.0;
                _fadeElapsed = 0.0;
                _isFading = false;
                ApplyNormalizedProgress(1f);
            }
            else
            {
                _fadeDuration = fadeSeconds;
                _fadeElapsed = 0.0;
                _isFading = true;
            }
        }

        public override void PrepareFrame(Playable playable, FrameData info)
        {
            if (!_isFading || !_mixer.IsValid()) return;

            _fadeElapsed += info.deltaTime;
            float t = _fadeDuration > 0.0
                ? Mathf.Clamp01((float)(_fadeElapsed / _fadeDuration))
                : 1f;

            ApplyNormalizedProgress(t);

            if (t >= 1f)
            {
                _isFading = false;
            }
        }

        private void ApplyNormalizedProgress(float t)
        {
            for (int i = 0; i < _inputCount; i++)
            {
                float weight = Mathf.Lerp(_startWeights[i], _targetWeights[i], t);
                _mixer.SetInputWeight(i, weight);
            }
        }
    }

    [RequireComponent(typeof(AudioSource))]
    public class RaceMusicController : MonoBehaviour
    {
        [Header("Music Clips")]
        [SerializeField] private AudioClip stagingLoopClip;
        [SerializeField] private AudioClip activeRaceLoopClip;
        [SerializeField] private AudioClip defaultStingerClip;

        [Header("Crossfade Settings")]
        [SerializeField] private double defaultFadeSeconds = 1.25;

        private PlayableGraph _graph;
        private AudioMixerPlayable _musicMixer;
        private ScriptPlayable<RaceMusicBehaviour> _musicBehaviourPlayable;
        private AudioClipPlayable _stagingPlayable;
        private AudioClipPlayable _activePlayable;

        private void Awake()
        {
            BuildGraph();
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

            _graph = PlayableGraph.Create("RaceMusicGraph");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.DSPClock);

            var output = AudioPlayableOutput.Create(_graph, "RaceMusicOutput", audioSource);

            // Port 0: Staging loop | Port 1: Active race loop | Port 2: One-shot stinger
            _musicMixer = AudioMixerPlayable.Create(_graph, 3);
            output.SetSourcePlayable(_musicMixer);

            _musicBehaviourPlayable = ScriptPlayable<RaceMusicBehaviour>.Create(_graph);
            _musicBehaviourPlayable.GetBehaviour().Initialize(_musicMixer);

            // Drive weight interpolation alongside the graph without occupying an active audible port
            _graph.Connect(_musicBehaviourPlayable, 0, _musicMixer, 2);
            _musicMixer.SetInputWeight(2, 0f);

            _stagingPlayable = ConnectLoop(stagingLoopClip, 0, initialWeight: 1f);
            _activePlayable = ConnectLoop(activeRaceLoopClip, 1, initialWeight: 0f);

            _graph.Play();
        }

        private AudioClipPlayable ConnectLoop(AudioClip clip, int port, float initialWeight)
        {
            if (clip == null) return default;

            var clipPlayable = AudioClipPlayable.Create(_graph, clip, looping: true);
            _graph.Connect(clipPlayable, 0, _musicMixer, port);
            _musicMixer.SetInputWeight(port, initialWeight);
            return clipPlayable;
        }

        public void ApplyRacePhase(RacePhase phase, double elapsedInPhase = 0.0, bool snapImmediate = false)
        {
            if (!_graph.IsValid())
            {
                BuildGraph();
            }

            SeekLoop(_stagingPlayable, stagingLoopClip, elapsedInPhase);
            SeekLoop(_activePlayable, activeRaceLoopClip, elapsedInPhase);

            float[] targetWeights = phase switch
            {
                RacePhase.Scheduled or
                RacePhase.PreRace or
                RacePhase.AcceptingContestants or
                RacePhase.Countdown => new[] { 1f, 0f, 0f },

                RacePhase.InProgress => new[] { 0f, 1f, 0f },

                RacePhase.Finished => new[] { 0.3f, 0f, 0f },

                _ => new[] { 0f, 0f, 0f }
            };

            double fadeDuration = snapImmediate ? 0.0 : defaultFadeSeconds;
            _musicBehaviourPlayable.GetBehaviour().SetTargetWeights(targetWeights, fadeDuration);

            if (snapImmediate)
            {
                _graph.Evaluate(0f);
            }
        }

        public void PlayStinger(AudioClip overrideClip = null)
        {
            AudioClip clip = overrideClip != null ? overrideClip : defaultStingerClip;
            if (clip == null || !_musicMixer.IsValid()) return;

            if (_musicMixer.GetInput(2).IsValid())
            {
                _graph.Disconnect(_musicMixer, 2);
            }

            var stingerPlayable = AudioClipPlayable.Create(_graph, clip, looping: false);
            _graph.Connect(stingerPlayable, 0, _musicMixer, 2);
            _musicMixer.SetInputWeight(2, 1f);
        }

        private void SeekLoop(AudioClipPlayable playable, AudioClip clip, double elapsedSeconds)
        {
            if (!playable.IsValid() || clip == null || clip.length <= 0.0001) return;
            double wrappedTime = Math.Max(0.0, elapsedSeconds) % clip.length;
            playable.SetTime(wrappedTime);
        }
    }
}