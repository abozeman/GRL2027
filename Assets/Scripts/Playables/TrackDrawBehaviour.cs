using System;
using UnityEngine;
using UnityEngine.Playables;

namespace Racing.Playables
{
    /// <summary>
    /// Evaluates normalized draw progress (0..1) over a dynamic duration
    /// and drives _Draw_Amount across assigned track renderers.
    /// </summary>
    public class TrackDrawBehaviour : PlayableBehaviour
    {
        private static readonly int DrawAmountId = Shader.PropertyToID("_Draw_Amount");

        private Renderer[] _renderers;
        private MaterialPropertyBlock _propertyBlock;
        private double _duration;
        private double _elapsed;
        private bool _isPlaying;
        private float _currentAmount;

        public float CurrentDrawAmount => _currentAmount;

        public void Initialize(Renderer[] renderers, double durationSeconds)
        {
            _renderers = renderers;
            _propertyBlock ??= new MaterialPropertyBlock();
            SetDuration(durationSeconds);
            SetDrawAmount(0f);
            _isPlaying = false;
        }

        public void SetRenderers(Renderer[] renderers)
        {
            _renderers = renderers;
            ApplyDrawAmount(_currentAmount);
        }

        public void SetDuration(double durationSeconds)
        {
            _duration = Math.Max(0.01, durationSeconds);
        }

        public void SeekAndPlay(double elapsedSeconds, double durationSeconds)
        {
            SetDuration(durationSeconds);
            _elapsed = Math.Max(0.0, elapsedSeconds);

            if (_elapsed >= _duration)
            {
                _elapsed = _duration;
                _isPlaying = false;
                SetDrawAmount(1f);
                return;
            }

            _isPlaying = true;
            float normalized = Mathf.Clamp01((float)(_elapsed / _duration));
            SetDrawAmount(normalized);
        }

        public void SnapToEnd()
        {
            _elapsed = _duration;
            _isPlaying = false;
            SetDrawAmount(1f);
        }

        public void ResetDraw()
        {
            _elapsed = 0.0;
            _isPlaying = false;
            SetDrawAmount(0f);
        }

        public override void PrepareFrame(Playable playable, FrameData info)
        {
            if (!_isPlaying) return;

            _elapsed += Math.Max(0.0, info.deltaTime);
            float normalized = Mathf.Clamp01((float)(_elapsed / _duration));
            SetDrawAmount(normalized);

            if (_elapsed >= _duration)
            {
                _isPlaying = false;
            }
        }

        public void SetDrawAmount(float amount)
        {
            _currentAmount = Mathf.Clamp01(amount);
            ApplyDrawAmount(_currentAmount);
        }

        private void ApplyDrawAmount(float amount)
        {
            if (_renderers == null || _renderers.Length == 0) return;

            _propertyBlock ??= new MaterialPropertyBlock();

            for (int i = 0; i < _renderers.Length; i++)
            {
                Renderer r = _renderers[i];
                if (r == null) continue;

                r.GetPropertyBlock(_propertyBlock);
                _propertyBlock.SetFloat(DrawAmountId, amount);
                r.SetPropertyBlock(_propertyBlock);
            }
        }
    }

    public class TrackDrawController : MonoBehaviour
    {
        [Header("Track Renderers")]
        [SerializeField] private Renderer[] trackRenderers;

        [Header("Timing")]
        [SerializeField] private double defaultDrawDurationSeconds = 3.0;

        private PlayableGraph _graph;
        private ScriptPlayable<TrackDrawBehaviour> _drawPlayable;
        private ScriptPlayableOutput _output;

        private void Awake()
        {
            EnsureGraph();
        }

        private void OnDestroy()
        {
            if (_graph.IsValid())
            {
                _graph.Destroy();
            }
        }

        public void EnsureGraph()
        {
            if (_graph.IsValid()) return;

            _graph = PlayableGraph.Create("TrackDrawGraph");
            _output = ScriptPlayableOutput.Create(_graph, "TrackDrawOutput");
            _drawPlayable = ScriptPlayable<TrackDrawBehaviour>.Create(_graph);
            _output.SetSourcePlayable(_drawPlayable);

            var behaviour = _drawPlayable.GetBehaviour();
            behaviour.Initialize(trackRenderers, defaultDrawDurationSeconds);

            _graph.Play();
        }

        public void SetTrackRenderers(params Renderer[] renderers)
        {
            trackRenderers = renderers;
            EnsureGraph();
            _drawPlayable.GetBehaviour().SetRenderers(trackRenderers);
        }

        public void PlayOrSeekTrackDraw(
            double drawStartTime,
            double currentClockTime,
            double? durationOverride = null)
        {
            EnsureGraph();

            double duration = durationOverride.HasValue && durationOverride.Value > 0.01
                ? durationOverride.Value
                : defaultDrawDurationSeconds;

            double elapsed = PlayableTimeMath.ComputeElapsed(drawStartTime, currentClockTime);
            _drawPlayable.GetBehaviour().SeekAndPlay(elapsed, duration);

            // Evaluate immediately so late joiners and snaps apply on the exact frame received
            _graph.Evaluate(0f);
        }

        public void SnapCompleted()
        {
            EnsureGraph();
            _drawPlayable.GetBehaviour().SnapToEnd();
            _graph.Evaluate(0f);
        }

        public void ResetTrackDraw()
        {
            EnsureGraph();
            _drawPlayable.GetBehaviour().ResetDraw();
            _graph.Evaluate(0f);
        }
    }
}