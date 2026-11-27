using System;
using UnityEngine;
using UnityEngine.Animations;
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

            int count = Math.Min(_inputCount, targets.Length);
            for (int i = 0; i < _inputCount; i++)
            {
                float currentWeight = _mixer.GetInputWeight(i);
                _startWeights[i] = currentWeight;
                _targetWeights[i] = i < count ? Mathf.Clamp01(targets[i]) : currentWeight;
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

            _fadeElapsed += Math.Max(0.0, info.deltaTime);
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
}
