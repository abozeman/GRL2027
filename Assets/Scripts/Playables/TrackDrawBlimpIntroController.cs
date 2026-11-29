using UnityEngine;

namespace Assets.Scripts.Playables
{
    /// <summary>
    /// Cross-client (WebGL/WebXR + Quest headset) controller orchestrating the blimp intro
    /// and transition into the 10-second ~0.75m horizontal blimp track-drawing sequence:
    ///   1) Pull-up at ~10x blimp scale (0.80, 1.40, 0.80) with tiled icon.png on LogoScreenPanel
    ///      (URP Unlit, double-sided _Cull = 0, Repeat wrap, no VideoPlayer / RenderTexture dependencies).
    ///   2) After the intro showcase duration, smoothly hides LogoScreenPanel, shrinks the blimp
    ///      from 10x -> 1x (0.08, 0.14, 0.08), and transitions into TrackOrbDraw_10s (~0.75m
    ///      horizontal blimp + beam + synchronized machine whir audio).
    /// Zero references to VideoPlayer, RenderTexture, XR rigs, MRUK, MQTT, Fusion, or editor-only APIs.
    /// </summary>
    public class TrackDrawBlimpIntroController : MonoBehaviour
    {
        public enum IntroPhase
        {
            Idle,
            ShowingIntroPanel,
            ShrinkingToTrackScale,
            DrawingTrack,
            Completed
        }

        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int CullId = Shader.PropertyToID("_Cull");

        [Header("Blimp Side Panel Texture & Tiling")]
        [SerializeField] private Texture2D blimpIconTexture;
        [SerializeField] private Vector2 iconTiling = new Vector2(3f, 2f);
        [SerializeField] private Vector2 iconOffset = Vector2.zero;

        [Header("Rig References")]
        [SerializeField] private GameObject logoScreenPanel;
        [SerializeField] private Transform drawOrbCapsule;
        [SerializeField] private GameObject lightBeamObject;
        [SerializeField] private Animator orbAnimator;
        [SerializeField] private TrackDrawMachineAudioController machineAudioController;

        [Header("Scale & Transition Settings (10x Intro -> 1x Draw)")]
        [SerializeField] private Vector3 introBlimpScale = new Vector3(0.80f, 1.40f, 0.80f);
        [SerializeField] private Vector3 drawBlimpScale = new Vector3(0.08f, 0.14f, 0.08f);
        [SerializeField] private Vector3 introHoverLocalPosition = new Vector3(0f, 1.35f, 0f);
        [SerializeField] private Vector3 drawStartLocalPosition = new Vector3(1.55f, 0.75f, 0f);
        [SerializeField, Min(0.5f)] private float introDisplayDurationSeconds = 10.0f;
        [SerializeField, Min(0.2f)] private float shrinkTransitionSeconds = 1.2f;
        [SerializeField] private bool faceMainCameraDuringIntro = true;

        [Header("Animator State & Trigger Names")]
        [SerializeField] private string introStateName = "BlimpLogoIntro";
        [SerializeField] private string drawStateName = "TrackOrbDraw_10s";
        [SerializeField] private string playIntroTrigger = "PlayBlimpIntro";
        [SerializeField] private string startDrawTrigger = "StartTrackDraw";
        [SerializeField] private bool autoStartWhenIntroStatePlays = true;

        private IntroPhase _phase = IntroPhase.Idle;
        private float _phaseElapsed;
        private bool _animatorWasInIntro;
        private Renderer _logoScreenRenderer;
        private Material _logoScreenMaterialInstance;
        private Vector3 _shrinkStartPos;
        private Vector3 _shrinkStartScale;
        private Quaternion _shrinkStartRot;

        public IntroPhase CurrentPhase => _phase;

        private void Awake()
        {
            ResolveReferences();
            ApplyTiledIconMaterial();
        }

        private void OnEnable()
        {
            ResolveReferences();
            ApplyTiledIconMaterial();
        }

        private void Start()
        {
            CheckAnimatorIntroAutoStart();
        }

        private void OnDisable()
        {
            _phase = IntroPhase.Idle;
            _phaseElapsed = 0f;
            _animatorWasInIntro = false;
        }

        private void OnDestroy()
        {
            if (_logoScreenMaterialInstance != null)
            {
                Destroy(_logoScreenMaterialInstance);
                _logoScreenMaterialInstance = null;
            }
        }

        private void OnValidate()
        {
            iconTiling.x = Mathf.Max(0.1f, iconTiling.x);
            iconTiling.y = Mathf.Max(0.1f, iconTiling.y);
            ResolveReferences();
            ApplyTiledIconMaterial();
        }

        private void Update()
        {
            CheckAnimatorIntroAutoStart();

            if (_phase == IntroPhase.ShowingIntroPanel)
            {
                _phaseElapsed += Time.deltaTime;
                if (_phaseElapsed >= introDisplayDurationSeconds)
                {
                    BeginShrinkToTrackDraw();
                }
            }
            else if (_phase == IntroPhase.ShrinkingToTrackScale)
            {
                _phaseElapsed += Time.deltaTime;
                float u = shrinkTransitionSeconds > 0.01f
                    ? Mathf.Clamp01(_phaseElapsed / shrinkTransitionSeconds)
                    : 1f;
                float s = u * u * (3f - 2f * u);

                if (drawOrbCapsule != null)
                {
                    drawOrbCapsule.localScale = Vector3.Lerp(_shrinkStartScale, drawBlimpScale, s);
                    drawOrbCapsule.localPosition = Vector3.Lerp(_shrinkStartPos, drawStartLocalPosition, s);
                    drawOrbCapsule.localRotation = Quaternion.Slerp(_shrinkStartRot, Quaternion.Euler(90f, 0f, 0f), s);
                }

                if (u >= 1f)
                {
                    EnterTrackDrawPhase();
                }
            }
        }

        private void LateUpdate()
        {
            // Keep the LogoScreenPanel oriented cleanly toward the active viewer camera
            // during the 10x intro showcase on both WebXR and Quest without touching any XR rig.
            if (!faceMainCameraDuringIntro || _phase != IntroPhase.ShowingIntroPanel || drawOrbCapsule == null)
                return;

            if (logoScreenPanel == null || !logoScreenPanel.activeInHierarchy)
                return;

            Camera cam = Camera.main;
            if (cam == null) return;

            Vector3 camLocal = transform.InverseTransformPoint(cam.transform.position);
            Vector3 toCam = camLocal - drawOrbCapsule.localPosition;
            toCam.y = 0f;
            if (toCam.sqrMagnitude < 0.001f) return;

            float targetYawDeg = Mathf.Atan2(-toCam.z, toCam.x) * Mathf.Rad2Deg;
            drawOrbCapsule.localRotation = Quaternion.Euler(90f, targetYawDeg, 0f);
        }

        private void CheckAnimatorIntroAutoStart()
        {
            if (!autoStartWhenIntroStatePlays || orbAnimator == null || !orbAnimator.isActiveAndEnabled || orbAnimator.runtimeAnimatorController == null)
                return;

            AnimatorStateInfo state = orbAnimator.GetCurrentAnimatorStateInfo(0);
            bool inIntro = !string.IsNullOrEmpty(introStateName) && state.IsName(introStateName);
            bool inDraw = !string.IsNullOrEmpty(drawStateName) && state.IsName(drawStateName);

            if (inIntro && !_animatorWasInIntro && _phase == IntroPhase.Idle)
            {
                StartIntroPanelDisplay();
            }
            else if (inDraw && _phase == IntroPhase.ShowingIntroPanel)
            {
                HideScreenPanel();
                _phase = IntroPhase.DrawingTrack;
            }

            _animatorWasInIntro = inIntro;
        }

        public void ResolveReferences()
        {
            if (orbAnimator == null) orbAnimator = GetComponent<Animator>();
            if (machineAudioController == null) machineAudioController = GetComponent<TrackDrawMachineAudioController>();
            if (drawOrbCapsule == null) drawOrbCapsule = transform.Find("DrawOrbCapsule");
            if (lightBeamObject == null)
            {
                Transform beamT = transform.Find("LightBeam");
                if (beamT != null) lightBeamObject = beamT.gameObject;
            }
            if (logoScreenPanel == null && drawOrbCapsule != null)
            {
                Transform screenT = drawOrbCapsule.Find("LogoScreenPanel");
                if (screenT != null) logoScreenPanel = screenT.gameObject;
            }
            if (_logoScreenRenderer == null && logoScreenPanel != null)
            {
                _logoScreenRenderer = logoScreenPanel.GetComponent<Renderer>();
            }
        }

        /// <summary>
        /// Ensures the blimp side display panel uses the tiled icon.png texture with Repeat wrap
        /// and double-sided rendering (_Cull = 0) so it is always visible without video dependencies.
        /// </summary>
        public void ApplyTiledIconMaterial()
        {
            if (_logoScreenRenderer == null) return;

            Material mat;
            if (Application.isPlaying)
            {
                if (_logoScreenMaterialInstance == null)
                {
                    _logoScreenMaterialInstance = _logoScreenRenderer.material;
                }
                mat = _logoScreenMaterialInstance;
            }
            else
            {
                mat = _logoScreenRenderer.sharedMaterial;
            }

            if (mat == null) return;

            if (blimpIconTexture != null)
            {
                blimpIconTexture.wrapMode = TextureWrapMode.Repeat;
                if (mat.HasProperty(BaseMapId)) mat.SetTexture(BaseMapId, blimpIconTexture);
                if (mat.HasProperty(MainTexId)) mat.SetTexture(MainTexId, blimpIconTexture);
                mat.mainTexture = blimpIconTexture;
            }

            if (mat.HasProperty(BaseMapId))
            {
                mat.SetTextureScale(BaseMapId, iconTiling);
                mat.SetTextureOffset(BaseMapId, iconOffset);
            }
            if (mat.HasProperty(MainTexId))
            {
                mat.SetTextureScale(MainTexId, iconTiling);
                mat.SetTextureOffset(MainTexId, iconOffset);
            }
            mat.mainTextureScale = iconTiling;
            mat.mainTextureOffset = iconOffset;

            if (mat.HasProperty(BaseColorId)) mat.SetColor(BaseColorId, Color.white);
            if (mat.HasProperty(ColorId)) mat.SetColor(ColorId, Color.white);
            if (mat.HasProperty(CullId)) mat.SetFloat(CullId, 0f);
        }

        /// <summary>
        /// Launches the complete sequence: 10x blimp pull-up with tiled icon.png -> shrink to 1x -> 10s track draw.
        /// </summary>
        public void BeginIntroAndDrawSequence()
        {
            ResolveReferences();
            ApplyTiledIconMaterial();

            if (machineAudioController != null)
            {
                machineAudioController.StopAndReset();
            }

            if (lightBeamObject != null)
            {
                lightBeamObject.SetActive(false);
            }

            if (drawOrbCapsule != null)
            {
                drawOrbCapsule.localScale = introBlimpScale;
                drawOrbCapsule.localPosition = introHoverLocalPosition;
                drawOrbCapsule.localRotation = Quaternion.Euler(90f, 180f, 0f);
            }

            if (orbAnimator != null && orbAnimator.runtimeAnimatorController != null && !string.IsNullOrEmpty(playIntroTrigger))
            {
                orbAnimator.SetTrigger(playIntroTrigger);
            }

            StartIntroPanelDisplay();
        }

        private void StartIntroPanelDisplay()
        {
            ResolveReferences();
            ApplyTiledIconMaterial();

            _phase = IntroPhase.ShowingIntroPanel;
            _phaseElapsed = 0f;

            if (logoScreenPanel != null)
            {
                logoScreenPanel.SetActive(true);
            }
        }

        public void StopAndReset()
        {
            HideScreenPanel();
            _phase = IntroPhase.Idle;
            _phaseElapsed = 0f;
            _animatorWasInIntro = false;

            if (machineAudioController != null)
            {
                machineAudioController.StopAndReset();
            }
        }

        private void HideScreenPanel()
        {
            if (logoScreenPanel != null)
            {
                logoScreenPanel.SetActive(false);
            }
        }

        private void BeginShrinkToTrackDraw()
        {
            HideScreenPanel();

            if (orbAnimator != null && orbAnimator.isActiveAndEnabled && orbAnimator.runtimeAnimatorController != null)
            {
                AnimatorStateInfo state = orbAnimator.GetCurrentAnimatorStateInfo(0);
                if (!string.IsNullOrEmpty(introStateName) && state.IsName(introStateName))
                {
                    _phase = IntroPhase.DrawingTrack;
                    return;
                }
            }

            _phase = IntroPhase.ShrinkingToTrackScale;
            _phaseElapsed = 0f;
            _shrinkStartPos = drawOrbCapsule != null ? drawOrbCapsule.localPosition : introHoverLocalPosition;
            _shrinkStartScale = drawOrbCapsule != null ? drawOrbCapsule.localScale : introBlimpScale;
            _shrinkStartRot = drawOrbCapsule != null ? drawOrbCapsule.localRotation : Quaternion.Euler(90f, 180f, 0f);
        }

        private void EnterTrackDrawPhase()
        {
            _phase = IntroPhase.DrawingTrack;
            _phaseElapsed = 0f;

            if (orbAnimator != null && orbAnimator.runtimeAnimatorController != null && !string.IsNullOrEmpty(startDrawTrigger))
            {
                orbAnimator.SetTrigger(startDrawTrigger);
            }

            if (machineAudioController != null)
            {
                machineAudioController.PlayOrSeekDrawAudio(0.0, 10.0);
            }
        }
    }
}
