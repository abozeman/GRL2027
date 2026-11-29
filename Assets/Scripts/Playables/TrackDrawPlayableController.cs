using System;
using System.Collections.Generic;
using Racing.Playables;
using UnityEngine;
using UnityEngine.Playables;

namespace Assets.Scripts.Playables
{
    /// <summary>
    /// PlayableBehaviour that scrubs a float shader property (such as _Draw_Amount)
    /// across one or more track renderers over the playable's duration.
    /// </summary>
    public sealed class TrackDrawScrubBehaviour : PlayableBehaviour
    {
        private Renderer[] _renderers;
        private int _propertyId;
        private float _startValue;
        private float _endValue;
        private bool _useMaterialInstance;

        public void Configure(
            Renderer[] renderers,
            string propertyName,
            float startValue,
            float endValue,
            bool useMaterialInstance = true)
        {
            _renderers = renderers;
            _propertyId = string.IsNullOrEmpty(propertyName) ? 0 : Shader.PropertyToID(propertyName);
            _startValue = startValue;
            _endValue = endValue;
            _useMaterialInstance = useMaterialInstance;
        }

        public override void ProcessFrame(Playable playable, FrameData info, object playerData)
        {
            if (_propertyId == 0 || _renderers == null || _renderers.Length == 0)
                return;

            double duration = playable.GetDuration();
            float normalized = duration > 0.0001
                ? Mathf.Clamp01((float)(playable.GetTime() / duration))
                : 1f;

            ApplyValue(Mathf.Lerp(_startValue, _endValue, normalized));
        }

        public void ApplyValue(float value)
        {
            if (_propertyId == 0 || _renderers == null)
                return;

            for (int i = 0; i < _renderers.Length; i++)
            {
                Renderer rend = _renderers[i];
                if (rend == null) continue;

                Material mat = _useMaterialInstance ? rend.material : rend.sharedMaterial;
                if (mat != null && mat.HasProperty(_propertyId))
                {
                    mat.SetFloat(_propertyId, value);
                }
            }
        }
    }

    /// <summary>
    /// Manages a dedicated PlayableGraph for drawing track LineRenderers via _Draw_Amount,
    /// including late-join time-seeking and instant end-state snapping.
    /// </summary>
    public class TrackDrawPlayableController : MonoBehaviour
    {
        [SerializeField] private string drawAmountProperty = "_Draw_Amount";
        [SerializeField] private float defaultDrawDuration = 3.0f;
        [SerializeField] private bool useMaterialInstance = true;
        [SerializeField] private TrackDrawMachineAudioController machineAudioController;

        private PlayableGraph _graph;
        private ScriptPlayable<TrackDrawScrubBehaviour> _scrubPlayable;
        private TrackDrawScrubBehaviour _behaviour;
        private Renderer[] _targetRenderers = Array.Empty<Renderer>();

        public void SetTrackRenderers(params GameObject[] trackObjects)
        {
            var list = new List<Renderer>();
            if (trackObjects != null)
            {
                for (int i = 0; i < trackObjects.Length; i++)
                {
                    GameObject go = trackObjects[i];
                    if (go == null || !go.activeInHierarchy) continue;

                    Renderer rend = go.GetComponent<Renderer>();
                    if (rend != null)
                    {
                        list.Add(rend);
                    }
                }
            }

            _targetRenderers = list.ToArray();
        }

        /// <summary>
        /// Starts or seeks the track draw animation relative to drawStartTime.
        /// If elapsed >= duration, snaps immediately to 1f for late joiners.
        /// </summary>
        public void PlayOrSeekTrackDraw(
            double drawStartTime,
            double currentClockTime,
            double? durationOverride = null)
        {
            if (_targetRenderers == null || _targetRenderers.Length == 0)
                return;

            double duration = Math.Max(0.01, durationOverride ?? defaultDrawDuration);
            double elapsed = PlayableTimeMath.ComputeElapsed(drawStartTime, currentClockTime);

            EnsureGraph();
            if (!_scrubPlayable.IsValid() || _behaviour == null)
                return;

            _behaviour.Configure(
                _targetRenderers,
                drawAmountProperty,
                startValue: 0f,
                endValue: 1f,
                useMaterialInstance: useMaterialInstance
            );

            // Late-joiner / already-finished case: snap straight to fully drawn
            if (elapsed >= duration)
            {
                _graph.Stop();
                _behaviour.ApplyValue(1f);
                ResolveMachineAudioController();
                if (machineAudioController != null)
                {
                    machineAudioController.StopAndReset();
                }
                return;
            }

            // Active or mid-progress case: seek to elapsed time and play
            _scrubPlayable.SetDuration(duration);
            _scrubPlayable.SetTime(elapsed);
            _graph.Play();
            _graph.Evaluate(0f);

            ResolveMachineAudioController();
            if (machineAudioController != null)
            {
                machineAudioController.PlayOrSeekDrawAudio(elapsed, duration);
            }
        }

        /// <summary>
        /// Immediately sets _Draw_Amount (useful for hiding before draw or snapping to finished).
        /// </summary>
        public void SetDrawAmountImmediate(float amount)
        {
            ResolveMachineAudioController();
            if (machineAudioController != null && (amount <= 0.001f || amount >= 0.999f))
            {
                machineAudioController.StopAndReset();
            }

            if (_targetRenderers == null || _targetRenderers.Length == 0)
                return;

            EnsureGraph();
            if (!_scrubPlayable.IsValid() || _behaviour == null)
                return;
            _behaviour.Configure(
                _targetRenderers,
                drawAmountProperty,
                startValue: 0f,
                endValue: 1f,
                useMaterialInstance: useMaterialInstance
            );
            _behaviour.ApplyValue(Mathf.Clamp01(amount));
        }

        private void EnsureGraph()
        {
            if (_graph.IsValid())
                return;

            _graph = PlayableGraph.Create($"TrackDrawGraph_{gameObject.name}");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);

            var output = ScriptPlayableOutput.Create(_graph, "TrackDrawOutput");
            _scrubPlayable = ScriptPlayable<TrackDrawScrubBehaviour>.Create(_graph);
            _behaviour = _scrubPlayable.GetBehaviour();

            output.SetSourcePlayable(_scrubPlayable);
        }

        private void ResolveMachineAudioController()
        {
            if (machineAudioController == null)
            {
                machineAudioController = GetComponentInChildren<TrackDrawMachineAudioController>(true);
            }
        }

        private void OnDestroy()
        {
            if (_graph.IsValid())
            {
                _graph.Destroy();
            }
        }
    }
}