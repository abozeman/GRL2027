using UnityEngine;

namespace Assets.Scripts.Playables
{
    /// <summary>
    /// Portable, runtime-safe bridge on TrackDrawOrbRig (no XR, MRUK, MQTT, or editor-only APIs).
    /// 1) Applies animated 0..1 draw progress floats (outerDrawAmount, innerDrawAmount, startlineDrawAmount)
    ///    independently to sibling TrackExterior, TrackInterior, and TrackStartline LineRenderers via MaterialPropertyBlock.
    /// 2) When track LineRenderers have populated geometry at runtime, computes the exact active leading-edge point
    ///    on the track surface and aligns LightBeam cleanly from the horizontal blimp DrawOrbCapsule (~0.75m above track)
    ///    down to that leading edge without shear or ground-flattened artifacts.
    /// </summary>
    [ExecuteAlways]
    public class TrackDrawOrbShaderBridge : MonoBehaviour
    {
        [Header("Animated Draw Progress (0..1)")]
        [Range(0f, 1f)] public float outerDrawAmount = 1f;
        [Range(0f, 1f)] public float innerDrawAmount = 1f;
        [Range(0f, 1f)] public float startlineDrawAmount = 1f;

        [Header("Track Renderers (Auto-resolved from parent TrackVisualsRoot if blank)")]
        [SerializeField] private Renderer outerBorderRenderer;
        [SerializeField] private Renderer innerBorderRenderer;
        [SerializeField] private Renderer startlineRenderer;

        [Header("Horizontal Blimp (~0.75m) & Leading-Edge Beam")]
        [SerializeField] private Transform drawOrbCapsule;
        [SerializeField] private Transform lightBeam;
        [SerializeField] private bool trackLineRendererLeadingEdge = true;
        [SerializeField, Min(0.1f)] private float targetHeightAboveTrack = 0.75f;
        [Tooltip("Vertical radius from horizontal capsule center down to its bottom hull (0.08 * 0.5 = 0.04m).")]
        [SerializeField, Min(0.005f)] private float blimpBellyOffset = 0.04f;
        [SerializeField, Min(0.002f)] private float defaultBeamDiameter = 0.02f;

        [Header("Shader Property")]
        [SerializeField] private string drawAmountProperty = "_Draw_Amount";

        private MaterialPropertyBlock _mpb;
        private int _propertyId;
        private float _lastOuter = -1f;
        private float _lastInner = -1f;
        private float _lastStartline = -1f;
        private Vector3[] _lineBuffer = new Vector3[64];

        private void OnEnable()
        {
            ResolveReferences();
            CachePropertyId();
            ApplyAll(force: true);
            UpdateLeadingEdgeBeam();
        }

        private void OnValidate()
        {
            targetHeightAboveTrack = Mathf.Max(0.1f, targetHeightAboveTrack);
            ResolveReferences();
            CachePropertyId();
            ApplyAll(force: true);
            UpdateLeadingEdgeBeam();
        }

        private void OnDidApplyAnimationProperties()
        {
            ApplyAll(force: false);
            UpdateLeadingEdgeBeam();
        }

        private void LateUpdate()
        {
            ApplyAll(force: false);
            UpdateLeadingEdgeBeam();
        }

        public void ResolveReferences()
        {
            if (drawOrbCapsule == null)
            {
                drawOrbCapsule = transform.Find("DrawOrbCapsule");
            }

            if (lightBeam == null)
            {
                lightBeam = transform.Find("LightBeam");
            }

            Transform root = transform.parent;
            if (root == null) return;

            if (outerBorderRenderer == null)
            {
                Transform t = root.Find("TrackExterior");
                if (t != null) outerBorderRenderer = t.GetComponent<Renderer>();
            }

            if (innerBorderRenderer == null)
            {
                Transform t = root.Find("TrackInterior");
                if (t != null) innerBorderRenderer = t.GetComponent<Renderer>();
            }

            if (startlineRenderer == null)
            {
                Transform t = root.Find("TrackStartline");
                if (t != null) startlineRenderer = t.GetComponent<Renderer>();
            }
        }

        private void CachePropertyId()
        {
            _propertyId = string.IsNullOrEmpty(drawAmountProperty)
                ? Shader.PropertyToID("_Draw_Amount")
                : Shader.PropertyToID(drawAmountProperty);
        }

        public void ApplyAll(bool force)
        {
            if (_propertyId == 0) CachePropertyId();

            float outer = Mathf.Clamp01(outerDrawAmount);
            float inner = Mathf.Clamp01(innerDrawAmount);
            float startline = Mathf.Clamp01(startlineDrawAmount);

            if (!force
                && Mathf.Approximately(outer, _lastOuter)
                && Mathf.Approximately(inner, _lastInner)
                && Mathf.Approximately(startline, _lastStartline))
            {
                return;
            }

            if (outerBorderRenderer == null || innerBorderRenderer == null || startlineRenderer == null)
            {
                ResolveReferences();
            }

            ApplyToRenderer(outerBorderRenderer, outer);
            ApplyToRenderer(innerBorderRenderer, inner);
            ApplyToRenderer(startlineRenderer, startline);

            _lastOuter = outer;
            _lastInner = inner;
            _lastStartline = startline;
        }

        private void ApplyToRenderer(Renderer target, float value)
        {
            if (target == null) return;

            _mpb ??= new MaterialPropertyBlock();
            target.GetPropertyBlock(_mpb);
            _mpb.SetFloat(_propertyId, value);
            target.SetPropertyBlock(_mpb);
        }

        /// <summary>
        /// When the active track LineRenderer has populated vertices, aims LightBeam cleanly from the
        /// horizontal blimp belly (~0.75m above track) down to the exact active leading-edge point.
        /// Falls back to the AnimationClip's baked LightBeam transform when no runtime LineRenderer points exist.
        /// </summary>
        private void UpdateLeadingEdgeBeam()
        {
            if (!trackLineRendererLeadingEdge || drawOrbCapsule == null || lightBeam == null)
                return;

            if (!lightBeam.gameObject.activeInHierarchy)
                return;

            if (!TryGetActiveLeadingEdgeLocal(out Vector3 leadingEdgeLocal))
                return;

            Vector3 orbLocal = drawOrbCapsule.localPosition;
            float minSafeY = leadingEdgeLocal.y + Mathf.Max(0.25f, targetHeightAboveTrack * 0.85f);
            if (orbLocal.y < minSafeY)
            {
                orbLocal.y = leadingEdgeLocal.y + targetHeightAboveTrack;
                drawOrbCapsule.localPosition = orbLocal;
            }

            Vector3 beamStartLocal = orbLocal - Vector3.up * blimpBellyOffset;
            Vector3 delta = leadingEdgeLocal - beamStartLocal;
            float distance = delta.magnitude;
            if (distance < 0.001f)
                return;

            Vector3 currentScale = lightBeam.localScale;
            float diameter = currentScale.x > 0.0005f ? currentScale.x : defaultBeamDiameter;

            lightBeam.localPosition = (beamStartLocal + leadingEdgeLocal) * 0.5f;
            lightBeam.localRotation = Quaternion.FromToRotation(Vector3.up, delta / distance);
            lightBeam.localScale = new Vector3(diameter, distance * 0.5f, diameter);
        }

        private bool TryGetActiveLeadingEdgeLocal(out Vector3 leadingEdgeLocal)
        {
            leadingEdgeLocal = Vector3.zero;

            LineRenderer activeLine = null;
            float activeProgress = 0f;

            if (outerDrawAmount > 0.0001f && outerDrawAmount < 0.9999f)
            {
                activeLine = outerBorderRenderer as LineRenderer;
                activeProgress = outerDrawAmount;
            }
            else if (innerDrawAmount > 0.0001f && innerDrawAmount < 0.9999f)
            {
                activeLine = innerBorderRenderer as LineRenderer;
                activeProgress = innerDrawAmount;
            }
            else if (startlineDrawAmount > 0.0001f && startlineDrawAmount < 0.9999f)
            {
                activeLine = startlineRenderer as LineRenderer;
                activeProgress = startlineDrawAmount;
            }

            if (activeLine == null || !activeLine.gameObject.activeInHierarchy)
                return false;

            int count = activeLine.positionCount;
            if (count < 2)
                return false;

            if (_lineBuffer.Length < count)
            {
                _lineBuffer = new Vector3[count];
            }

            int retrieved = activeLine.GetPositions(_lineBuffer);
            if (retrieved < 2)
                return false;

            bool isLoop = activeLine.loop;
            int segmentCount = isLoop ? retrieved : retrieved - 1;
            float totalLength = 0f;

            for (int i = 0; i < segmentCount; i++)
            {
                Vector3 a = _lineBuffer[i];
                Vector3 b = _lineBuffer[(i + 1) % retrieved];
                totalLength += Vector3.Distance(a, b);
            }

            if (totalLength < 0.0001f)
                return false;

            float targetDist = Mathf.Clamp01(activeProgress) * totalLength;
            float accum = 0f;
            Vector3 sampledPos = _lineBuffer[0];

            for (int i = 0; i < segmentCount; i++)
            {
                Vector3 a = _lineBuffer[i];
                Vector3 b = _lineBuffer[(i + 1) % retrieved];
                float segLen = Vector3.Distance(a, b);
                if (accum + segLen >= targetDist || i == segmentCount - 1)
                {
                    float u = segLen > 0.00001f ? Mathf.Clamp01((targetDist - accum) / segLen) : 0f;
                    sampledPos = Vector3.Lerp(a, b, u);
                    break;
                }
                accum += segLen;
            }

            Vector3 worldPos = activeLine.useWorldSpace
                ? sampledPos
                : activeLine.transform.TransformPoint(sampledPos);

            leadingEdgeLocal = transform.InverseTransformPoint(worldPos);
            return true;
        }
    }
}
