using System;
using System.Collections.Generic;
using System.Reflection;
using Assets.Scripts.Cars;
using Assets.Scripts.Managers;
using Assets.Scripts.Models;
using Fusion;
using Racing.Playables;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.UI;
using UnityEngine.XR;

namespace GRL.BroadcastCamera
{
    /// <summary>
    /// Client-side FOX NASCAR Broadcast Director for Pure Spectator mode with:
    /// - 12 Parametric NASCAR Shots classified by ShotCategory (Elevated, BarrierFlyBy, TrackingPan, Onboard, HeroClose)
    /// - 4 Selectable Broadcast Schemes (FOX_Sunday_Live, Crank_It_Up, Promo_Shorts_Reel, Tactical_PitWall)
    /// - Weighted-Random + Event-Driven Director Brain (3-shot non-repetition queue, Category Contrast,
    ///   3x RearBumperTailgate chase boost, 0.55m battle action interrupts with 1.2s cut lock, 30% chase-car targeting)
    /// - Full XR-Safe Spectator Comfort Adaptation for immersive WebXR VR and Meta Quest HMDs:
    ///   strictly locks out ALL Onboard, CableCam, MegalodonHero, FOV animation, rail-dolly, HMD rotation override,
    ///   and proximity shake; uses ONLY 4 stationary trackside Spectator Perches via Quest Inverse Snap on [Local_XR_Environment].
    /// Strictly client-side (!Runner.IsServer, non-headless).
    /// </summary>
    [DefaultExecutionOrder(250)]
    public class NascarBroadcastDirector : MonoBehaviour
    {
        public const int ShotCount = 12;

        public enum CameraMode
        {
            FreeOrbit = 0,
            ApexBlimpCrane = 1,
            FenceWhipFlyBy = 2,
            SaferWallRailDolly = 3,
            ApronGopherCam = 4,
            StartFinishSniper = 5,
            InfieldCornerPan = 6,
            RoofCam = 7,
            RearBumperTailgate = 8,
            SplitterNoseCam = 9,
            BackstretchCableCam = 10,
            SideBySideBattleZoom = 11,
            MegalodonHero = 12
        }

        public enum ShotCategory
        {
            Elevated = 0,
            BarrierFlyBy = 1,
            TrackingPan = 2,
            Onboard = 3,
            HeroClose = 4
        }

        public enum BroadcastScheme
        {
            FOX_Sunday_Live = 0,
            Crank_It_Up = 1,
            Promo_Shorts_Reel = 2,
            Tactical_PitWall = 3
        }

        public enum XrSpectatorPerch
        {
            StartFinishWallPerch = 0,
            TurnApexTowerPerch = 1,
            InfieldApronLowPerch = 2,
            BackstretchBarrierPerch = 3
        }

        [Serializable]
        public struct BroadcastSchemeProfile
        {
            public BroadcastScheme scheme;
            public string displayName;
            public string shortHudLabel;
            [Min(0.5f)] public float minHoldSeconds;
            [Min(0.8f)] public float maxHoldSeconds;
            [Min(0f)] public float shakeMultiplier;
            public bool autoHideHud;
            public bool verticalSafeFraming;
            [Range(0.5f, 1.0f)] public float verticalFovMultiplier;
            [Tooltip("Weights for Shots 1..12 (index 0 = ApexBlimpCrane .. index 11 = MegalodonHero).")]
            public float[] shotWeights;

            public float GetWeight(CameraMode mode)
            {
                int idx = (int)mode - 1;
                if (shotWeights == null || idx < 0 || idx >= shotWeights.Length) return 0f;
                return Mathf.Max(0f, shotWeights[idx]);
            }
        }

        private enum BroadcastPhase
        {
            PreRaceDefer,
            InProgress,
            Finished
        }

        private struct TrackSample
        {
            public Vector3 Position;
            public Vector3 Tangent;       // Normalized XZ along vertex index order
            public Vector3 OutwardNormal; // Normalized XZ pointing away from track interior
            public Vector3 InwardNormal;  // Normalized XZ pointing toward track interior
            public float ArcLength;
            public float Curvature;       // Smoothed radians/meter
        }

        private struct BroadcastStation
        {
            public CameraMode Mode;
            public ShotCategory Category;
            public string DisplayName;
            public string ShortLabel;
            public Vector3 BasePosition;
            public Vector3 Tangent;         // Aligned with driving direction
            public Vector3 OutwardNormal;
            public Vector3 AimTarget;
            public float FieldOfView;
            public float TrackArcS;
            public bool SupportsProximityShake;
            public Vector3 RailStart;       // Used by SaferWallRailDolly & BackstretchCableCam (2D only)
            public Vector3 RailEnd;         // Used by SaferWallRailDolly & BackstretchCableCam (2D only)
        }

        private struct SpectatorPerchData
        {
            public XrSpectatorPerch Perch;
            public string DisplayName;
            public string ShortLabel;
            public Vector3 EyeWorldPosition;
            public Vector3 LookDirectionXZ; // Normalized horizontal facing toward racing line
            public Vector3 Tangent;         // Aligned with driving direction
            public float TrackArcS;
        }

        private sealed class TrackedCar
        {
            public Transform Transform;
            public CarState CarState;
            public NetworkObject NetworkObject;
            public bool IsGhost;
            public Vector3 LastPosition;
            public Vector3 SmoothedVelocity;
            public Vector3 SmoothedForward;
            public float Speed;
            public float TrackArcS;
            public float LastSeenTime;
            public float LastShakeTriggerTime;
            public bool HasPreviousPosition;
        }

        public static NascarBroadcastDirector Instance { get; private set; }

        /// <summary>
        /// True whenever this director is actively driving the client camera / XR rig perch
        /// (causes TrackCameraFramer, DynamicRaceGraphManager, and DynamicCameraFollow to yield cleanly).
        /// </summary>
        public static bool IsControllingCamera => Instance != null && Instance._isActivelyControllingCamera;

        /// <summary>
        /// True whenever stereoscopic XR rendering (WebXR VR, Unity XR, or Quest OVRCameraRig / Local_XR_Environment) is active.
        /// </summary>
        public bool IsImmersiveXrActive => _isImmersiveXrActive;

        [Header("Scene References (Auto-Resolved if Empty)")]
        [SerializeField] private Camera targetCamera;
        [SerializeField] private GRLTrackVisualsManagerV2 trackVisualsManager;
        [SerializeField] private RaceAnimationController raceAnimationController;
        [SerializeField] private TrackCameraFramer trackCameraFramer;
        [SerializeField] private DynamicRaceGraphManager dynamicRaceGraphManager;
        [SerializeField] private Transform raceTrackShellTransform;

        [Header("Activation & Broadcast Scheme")]
        [Tooltip("Automatically engages during InProgress/Finished when GRLClientRole.IsSpectator is true.")]
        [SerializeField] private bool activateAutomaticallyInSpectatorMode = true;
        [Tooltip("Optional Inspector/QA toggle to force Spectator Broadcast Director ON even outside Pure Spectator mode.")]
        [SerializeField] private bool forceDirectorActive = false;
        [Tooltip("When true, automatically switches between broadcast stations (2D) or stationary perches (XR) during InProgress.")]
        [SerializeField] private bool autoTvEnabled = true;
        [Tooltip("Active 2D Broadcast Scheme controlling shot weights, hold durations, shake multiplier, and vertical safe framing.")]
        [SerializeField] private BroadcastScheme activeScheme = BroadcastScheme.FOX_Sunday_Live;
        [Tooltip("Editor-only override allowing Inspector scheme selection to supersede URL defaults.")]
        [SerializeField] private bool editorUseInspectorScheme = true;
        [Tooltip("Optional override to toggle 9:16 vertical safe framing (0.85x FOV + centered target) in Promo_Shorts_Reel.")]
        [SerializeField] private bool allowPromoVerticalSafeFraming = true;
        [Tooltip("In Promo_Shorts_Reel, showcase MegalodonHero slow orbit on a staged car during PreRace before FinalCountdown.")]
        [SerializeField] private bool promoPreRaceHeroBeat = true;

        [Header("Broadcast Scheme Presets (4 Configurable Profiles)")]
        [SerializeField] private BroadcastSchemeProfile[] schemeProfiles;

        [Header("Weighted-Random & Event-Driven Switcher Tuning")]
        [SerializeField, Min(0.2f)] private float leadAheadMinMeters = 1.2f;
        [SerializeField, Min(0.5f)] private float leadAheadMaxMeters = 2.2f;
        [SerializeField, Min(0.05f)] private float postPassCutDelaySeconds = 0.45f;
        [Tooltip("Minimum lock time (seconds) after any cut before an Action Interrupt can fire (prevents cut strobing).")]
        [SerializeField, Min(0.5f)] private float actionInterruptMinCutLockSeconds = 1.2f;
        [Tooltip("Proximity threshold (meters) between two cars to trigger a 65% SideBySideBattleZoom / RearBumperTailgate interrupt.")]
        [SerializeField, Min(0.1f)] private float closeBattleTriggerDistanceMeters = 0.55f;
        [Tooltip("Probability (0..1) of cutting immediately when a close battle (<0.55m) occurs.")]
        [SerializeField, Range(0f, 1f)] private float closeBattleInterruptChance = 0.65f;
        [Tooltip("Proximity behind lead car (meters) that boosts RearBumperTailgate selection weight by 3x.")]
        [SerializeField, Min(0.1f)] private float rearBumperBoostDistanceMeters = 0.85f;
        [Tooltip("Probability (0..1) of selecting a chasing car instead of P1 on standard cuts when multiple cars are active.")]
        [SerializeField, Range(0f, 1f)] private float chaseCarTargetChance = 0.30f;

        [Header("2D Station Tuning (Shots 1-6)")]
        [SerializeField, Min(0.1f)] private float apexBlimpHeightMeters = 1.35f;
        [SerializeField] private float apexBlimpFov = 50f;
        [SerializeField] private float fenceWhipOutsideOffsetMeters = 0.06f;
        [SerializeField] private float fenceWhipHeightMeters = 0.09f;
        [SerializeField] private float fenceWhipFov = 26f;
        [SerializeField] private float fenceWhipTriggerRadiusMeters = 0.15f;
        [SerializeField] private float railDollyOutsideOffsetMeters = 0.10f;
        [SerializeField] private float railDollyHeightMeters = 0.16f;
        [SerializeField] private float railDollyFov = 44f;
        [SerializeField] private float railDollyTravelMeters = 0.60f;
        [SerializeField] private float gopherInsideOffsetMeters = 0.03f;
        [SerializeField] private float gopherHeightMeters = 0.025f;
        [SerializeField] private float gopherFov = 72f;
        [SerializeField] private float gopherUpwardPitchDegrees = 10f;
        [SerializeField] private float startFinishOutsideOffsetMeters = 0.05f;
        [SerializeField] private float startFinishPastLineMeters = 0.35f;
        [SerializeField] private float startFinishHeightMeters = 0.11f;
        [SerializeField] private float startFinishFov = 28f;
        [SerializeField] private float infieldInsideOffsetMeters = 0.25f;
        [SerializeField] private float infieldHeightMeters = 0.14f;
        [SerializeField] private float infieldFov = 36f;

        [Header("2D Expanded Camera Bank Tuning (Shots 7-12)")]
        [SerializeField] private float roofCamHeightMeters = 0.085f;
        [SerializeField] private float roofCamDownPitchDegrees = 4f;
        [SerializeField] private float roofCamFov = 58f;
        [SerializeField] private Vector3 rearBumperLocalOffset = new Vector3(0f, 0.045f, -0.18f);
        [SerializeField] private float rearBumperFov = 62f;
        [SerializeField] private Vector3 splitterNoseLocalOffset = new Vector3(0f, 0.03f, 0.18f);
        [SerializeField] private float splitterNoseFov = 68f;
        [SerializeField] private float cableCamHeightMeters = 0.45f;
        [SerializeField] private float cableCamOutsideOffsetMeters = 0.30f;
        [SerializeField] private float cableCamSpeedMultiplier = 1.12f;
        [SerializeField] private float cableCamFov = 42f;
        [SerializeField] private float battleZoomHeightMeters = 0.22f;
        [SerializeField] private float battleZoomMinFov = 24f;
        [SerializeField] private float battleZoomMaxFov = 36f;
        [SerializeField] private float megalodonHeroHeightMeters = 0.12f;
        [SerializeField] private float megalodonHeroRadiusMeters = 0.45f;
        [SerializeField] private float megalodonHeroFov = 32f;
        [SerializeField] private float megalodonHeroOrbitSpeedDegPerSec = 24f;

        [Header("Crank It Up Proximity Shake (2D Screen-Mode Only)")]
        [SerializeField, Min(0.05f)] private float proximityShakeRadiusMeters = 0.30f;
        [SerializeField, Min(0f)] private float proximityShakeAmplitudeMeters = 0.005f;
        [SerializeField, Min(0.05f)] private float proximityShakeDecaySeconds = 0.25f;
        [SerializeField, Min(5f)] private float proximityShakeFrequencyHz = 44f;

        [Header("2D Post-Race Podium Orbit & Free Orbit")]
        [SerializeField, Min(0.5f)] private float finishSniperHoldSeconds = 2.5f;
        [SerializeField, Min(0.4f)] private float podiumOrbitRadiusMeters = 1.45f;
        [SerializeField, Min(0.3f)] private float podiumOrbitHeightMeters = 1.05f;
        [SerializeField] private float podiumOrbitSpeedDegPerSec = 18f;
        [SerializeField] private float podiumOrbitFov = 46f;
        [SerializeField] private float freeOrbitFov = 54f;

        [Header("XR Comfort Adaptation (WebXR VR & Meta Quest)")]
        [Tooltip("Optional explicit XR root container (auto-resolves [Local_XR_Environment] / Local_XR_Environment / OVRCameraRig / WebXRCameraSet if empty).")]
        [SerializeField] private Transform explicitXrRigRoot;
        [Tooltip("Optional explicit HMD eye anchor (auto-resolves CenterEyeAnchor / stereoscopic camera if empty).")]
        [SerializeField] private Transform explicitXrEyeAnchor;
        [Tooltip("Editor-only QA toggle to simulate immersive XR Perch mode without an attached HMD.")]
        [SerializeField] private bool editorSimulateImmersiveXr = false;
        [Tooltip("Editor-only QA toggle to force 2D Broadcast mode even if OVRCameraRig is present in Editor.")]
        [SerializeField] private bool editorForce2DPreview = false;
        [Tooltip("Minimum stationary perch hold duration in XR (seconds) to avoid rapid cuts.")]
        [SerializeField, Min(3.0f)] private float xrPerchMinHoldSeconds = 6.0f;
        [Tooltip("Maximum stationary perch hold duration in XR (seconds) before snapping to next perch.")]
        [SerializeField, Min(4.0f)] private float xrPerchMaxHoldSeconds = 8.0f;
        [Tooltip("Total duration of the optional comfort blink fade during XR perch snap-cuts (0.12s = 120ms).")]
        [SerializeField, Range(0f, 0.35f)] private float xrComfortFadeDurationSeconds = 0.12f;

        [Header("XR Perch Eye-Level Offsets (Meters Relative to Track Floor)")]
        [SerializeField, Min(0.2f)] private float xrStartFinishWallOutwardOffset = 0.40f;
        [SerializeField, Min(0.2f)] private float xrStartFinishWallEyeHeight = 0.65f;
        [SerializeField, Min(0.2f)] private float xrTurnApexTowerOutwardOffset = 0.45f;
        [SerializeField, Min(0.3f)] private float xrTurnApexTowerEyeHeight = 1.05f;
        [SerializeField, Min(0.05f)] private float xrInfieldApronInwardOffset = 0.22f;
        [SerializeField, Min(0.2f)] private float xrInfieldApronEyeHeight = 0.42f;
        [SerializeField, Min(0.2f)] private float xrBackstretchOutwardOffset = 0.38f;
        [SerializeField, Min(0.2f)] private float xrBackstretchEyeHeight = 0.58f;

        [Header("XR Spatial Panel Placement")]
        [SerializeField, Min(0.5f)] private float xrSpatialPanelDistanceMeters = 1.15f;
        [SerializeField] private float xrSpatialPanelVerticalOffsetMeters = -0.30f;
        [SerializeField] private float xrSpatialPanelUpwardTiltDegrees = 16f;

        [Header("2D Spectator Broadcast HUD References (Screen Space - Overlay)")]
        [SerializeField] private Canvas hudCanvas;
        [SerializeField] private GameObject hudPanelRoot;
        [SerializeField] private TextMeshProUGUI statusLabel;
        [SerializeField] private Button autoTvButton;
        [SerializeField] private Image autoTvButtonImage;
        [SerializeField] private TextMeshProUGUI autoTvButtonLabel;
        [SerializeField] private Button schemeButton;
        [SerializeField] private Image schemeButtonImage;
        [SerializeField] private TextMeshProUGUI schemeButtonLabel;
        [SerializeField] private Button rerollButton;
        [SerializeField] private Button[] cameraButtons = new Button[13]; // Index 0 = FreeOrbit, 1..12 = Shots 1..12
        [SerializeField] private Image[] cameraButtonImages = new Image[13];

        [Header("XR Comfort Fade & World-Space Spatial Panel (>= 56dp Targets)")]
        [SerializeField] private Canvas xrComfortFadeCanvas;
        [SerializeField] private CanvasGroup xrComfortFadeGroup;
        [SerializeField] private Canvas xrSpatialHudCanvas;
        [SerializeField] private GameObject xrSpatialPanelRoot;
        [SerializeField] private TextMeshProUGUI xrSpatialStatusLabel;
        [SerializeField] private Button xrSpatialAutoTvButton;
        [SerializeField] private Image xrSpatialAutoTvButtonImage;
        [SerializeField] private TextMeshProUGUI xrSpatialAutoTvButtonLabel;
        [SerializeField] private Button[] xrPerchButtons = new Button[4]; // Index 0..3 = XrSpectatorPerch
        [SerializeField] private Image[] xrPerchButtonImages = new Image[4];

        private static readonly Color HudBtnIdleColor = new Color(0.11f, 0.14f, 0.20f, 0.92f);
        private static readonly Color HudBtnActiveColor = new Color(0.07f, 0.56f, 0.74f, 0.98f);
        private static readonly Color HudAutoOnColor = new Color(0.76f, 0.14f, 0.18f, 0.98f);
        private static readonly Color HudAutoOffColor = new Color(0.18f, 0.22f, 0.30f, 0.92f);
        private static readonly Color HudSchemeFoxColor = new Color(0.12f, 0.34f, 0.64f, 0.96f);
        private static readonly Color HudSchemeCrankColor = new Color(0.84f, 0.32f, 0.10f, 0.96f);
        private static readonly Color HudSchemePromoColor = new Color(0.66f, 0.14f, 0.56f, 0.96f);
        private static readonly Color HudSchemeTacticalColor = new Color(0.14f, 0.46f, 0.38f, 0.96f);

        // Reflection cache for De-Panther WebXRManager & Meta Quest OVRCameraRig (zero hard assembly dependency)
        private static bool _xrReflectionInitialized;
        private static PropertyInfo _webXrInstanceProp;
        private static PropertyInfo _webXrStateProp;
        private static Type _ovrCameraRigType;

        private bool _isHeadless;
        private bool _isActivelyControllingCamera;
        private bool _hasSavedCameraDefaults;
        private float _defaultCameraFov = 60f;
        private float _defaultCameraNearClip = 0.03f;
        private bool _hudHiddenForCleanCapture;

        // Immersive XR runtime state
        private bool _isImmersiveXrActive;
        private bool _wasImmersiveXrActive;
        private Transform _resolvedXrRigRoot;
        private Transform _resolvedXrEyeAnchor;
        private XrSpectatorPerch _activeXrPerch = XrSpectatorPerch.StartFinishWallPerch;
        private bool _hasSnappedInitialXrPerch;
        private float _xrPerchHoldElapsed;
        private bool _xrPerchPassDetected;
        private float _xrPrevSignedAlongPerch;
        private bool _xrHasPrevSignedAlongPerch;

        // 120ms XR comfort blink fade state machine
        private bool _xrFadeActive;
        private bool _xrFadeSnapExecuted;
        private float _xrFadeElapsed;
        private XrSpectatorPerch _xrFadeTargetPerch;

        // Track geometry cache
        private bool _stationsBuilt;
        private TrackSample[] _outerSamples;
        private TrackSample[] _innerSamples;
        private float _outerPerimeter;
        private float _innerPerimeter;
        private Vector3 _trackCenterWorld;
        private Vector3 _innerCentroidWorld;
        private float _trackFloorY;
        private float _trackBoundingRadius = 2.0f;
        private Vector3 _startLineMidWorld;
        private Vector3 _startLineDirWorld = Vector3.right;
        private Vector3 _startLineForwardWorld = Vector3.forward;
        private float _startLineOuterArcS;
        private int _drivingSign = 1; // +1 or -1 along OuterBoundary vertex index order
        private float _drivingDirectionConfidence;
        private bool _drivingDirectionLockedFromCars;

        // 12 procedural 2D broadcast stations (index 0..11 correspond to CameraMode 1..12)
        private readonly BroadcastStation[] _stations = new BroadcastStation[ShotCount];
        // 4 stationary XR Spectator Perches (index 0..3 correspond to XrSpectatorPerch 0..3)
        private readonly SpectatorPerchData[] _xrPerches = new SpectatorPerchData[4];

        // Weighted-random & event-driven Director Brain state
        private readonly Queue<int> _recentShots = new Queue<int>(4);
        private readonly List<CameraMode> _candidateModesBuffer = new List<CameraMode>(ShotCount);
        private readonly List<float> _candidateWeightsBuffer = new List<float>(ShotCount);
        private float _currentShotTargetHold = 4.0f;
        private bool _wasCloseBattleActive;
        private float _nextBattleInterruptAllowedTime;

        // Dynamic car tracking
        private readonly List<TrackedCar> _trackedCars = new List<TrackedCar>(16);
        private readonly Dictionary<Transform, TrackedCar> _carLookup = new Dictionary<Transform, TrackedCar>(16);
        private readonly List<Transform> _seenBuffer = new List<Transform>(16);
        private readonly List<TrackedCar> _activeCarsBuffer = new List<TrackedCar>(16);
        private TrackedCar _leadCar;
        private TrackedCar _activeTargetCar;
        private TrackedCar _closestPairA;
        private TrackedCar _closestPairB;
        private float _closestPairDistance = float.MaxValue;
        private TrackedCar _closestChaserBehindLead;
        private float _closestChaserBehindLeadDist = float.MaxValue;
        private Vector3 _packCentroid;
        private int _activeCarCount;
        private float _nextSceneResolveTime;
        private float _nextCarScanTime;

        // Active 2D camera & switcher state
        private CameraMode _activeMode = CameraMode.ApexBlimpCrane;
        private BroadcastPhase _lastPhase = BroadcastPhase.PreRaceDefer;
        private float _shotElapsed;
        private bool _stationPassDetected;
        private float _postPassTimer;
        private float _prevSignedAlongStation;
        private bool _hasPrevSignedAlongStation;

        // Per-station dynamic motion state (2D mode only)
        private Quaternion _currentStationRot = Quaternion.identity;
        private bool _hasStationRot;
        private bool _fenceWhipTriggered;
        private float _railDollyProgress;
        private bool _railDollyLocked;
        private float _cableCamDistanceAlong;
        private bool _cableCamInitialized;
        private float _battleZoomCurrentFov = 30f;
        private float _megalodonOrbitAngleDeg;

        // Proximity aerodynamic buffeting shake (2D mode only)
        private float _shakeRemaining;
        private float _shakeSeedX;
        private float _shakeSeedY;
        private float _shakeSeedZ;

        // 2D Finished & Free Orbit state
        private float _finishedElapsed;
        private float _podiumOrbitAngleDeg;
        private float _freeOrbitYawDeg = 25f;
        private float _freeOrbitPitchDeg = 32f;
        private float _freeOrbitDistanceMeters = 3.2f;

        // Cached HUD refresh state
        private string _lastStatusText;
        private string _lastXrStatusText;

        public CameraMode ActiveMode => _activeMode;
        public BroadcastScheme ActiveScheme => activeScheme;
        public XrSpectatorPerch ActiveXrPerch => _activeXrPerch;
        public bool IsAutoTvEnabled => autoTvEnabled;
        public bool IsHudHiddenForCleanCapture => _hudHiddenForCleanCapture;
        public bool AreStationsBuilt => _stationsBuilt;
        public Transform ResolvedXrRigRoot => _resolvedXrRigRoot;
        public Transform ResolvedXrEyeAnchor => _resolvedXrEyeAnchor;

        private void Reset()
        {
            schemeProfiles = CreateDefaultSchemeProfiles();
        }

        private void Awake()
        {
            EnsureSchemeProfiles();

            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Application.isBatchMode;
            if (_isHeadless)
            {
                enabled = false;
                return;
            }

            if (Instance == null || Instance == this)
            {
                Instance = this;
            }

            _shakeSeedX = UnityEngine.Random.Range(1f, 97f);
            _shakeSeedY = UnityEngine.Random.Range(101f, 197f);
            _shakeSeedZ = UnityEngine.Random.Range(201f, 297f);

            ApplyUrlSchemeOverride();
            ApplySchemeSideEffects(activeScheme, resetHoldTimer: true);

            ResolveCameraReference();
            SyncXrCanvasCameras();
            SetComfortFadeAlpha(0f);
            BindHudButtons(true);
            RefreshHudVisibilityAndState(force: true);
        }

        private void OnEnable()
        {
            if (_isHeadless) return;
            EnsureSchemeProfiles();
            GRLClientRole.OnRoleChanged += HandleClientRoleChanged;
            BindHudButtons(true);
            RefreshHudVisibilityAndState(force: true);
        }

        private void OnDisable()
        {
            GRLClientRole.OnRoleChanged -= HandleClientRoleChanged;
            BindHudButtons(false);
            ReleaseCameraControl();
            SetComfortFadeAlpha(0f);
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
            ReleaseCameraControl();
        }

        private void Update()
        {
            if (_isHeadless || IsRunningOnAuthoritativeServer())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
                return;
            }

            if (!IsDirectorEligible())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
                return;
            }

            HandleHotkeys();
        }

        private void LateUpdate()
        {
            if (_isHeadless || IsRunningOnAuthoritativeServer())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
                return;
            }

            if (!IsDirectorEligible())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
                return;
            }

            ResolveCameraReference();
            if (targetCamera == null && _resolvedXrEyeAnchor == null)
            {
                ReleaseCameraControl();
                return;
            }

            if (Time.unscaledTime >= _nextSceneResolveTime)
            {
                _nextSceneResolveTime = Time.unscaledTime + 0.5f;
                ResolveSceneManagers();
            }

            // Build 12 parametric 2D stations + 4 stationary XR Spectator Perches once track geometry renders
            if (!_stationsBuilt)
            {
                TryBuildStationsFromTrackGeometry();
            }

            float dt = Mathf.Clamp(Time.deltaTime, 0.0001f, 0.1f);

            // Detect live immersive HMD state (2D browser <-> immersive WebXR VR / Meta Quest runtime transition)
            _isImmersiveXrActive = DetectImmersiveXrState(out _resolvedXrRigRoot, out _resolvedXrEyeAnchor);
            SyncXrCanvasCameras();

            if (_isImmersiveXrActive != _wasImmersiveXrActive)
            {
                HandleXrModeTransition(_wasImmersiveXrActive, _isImmersiveXrActive);
                _wasImmersiveXrActive = _isImmersiveXrActive;
            }

            // Refresh active cars and track lead car, pack centroid, closest battle pair, and trailing chaser
            if (Time.unscaledTime >= _nextCarScanTime)
            {
                _nextCarScanTime = Time.unscaledTime + 0.35f;
                RefreshTrackedCars();
            }
            UpdateTrackedCarKinematics(dt);

            BroadcastPhase phase = ResolveBroadcastPhase();
            if (phase != _lastPhase)
            {
                HandlePhaseChanged(_lastPhase, phase);
                _lastPhase = phase;
            }

            // During PreRace / AcceptingContestants / Countdown / FinalCountdown:
            // defer cleanly to start-line & start-lights framing, except optional MegalodonHero pre-beat in 2D Promo_Shorts_Reel.
            if (phase == BroadcastPhase.PreRaceDefer)
            {
                if (ShouldRunPromoPreRaceHeroBeat())
                {
                    _isActivelyControllingCamera = true;
                    SuppressCompetingCameraControllers();
                    ApplyMegalodonHeroBeat2D(dt);
                    RefreshHudVisibilityAndState(force: false);
                    return;
                }

                ReleaseCameraControl();
                CancelComfortFade();
                RefreshHudVisibilityAndState(force: false);
                return;
            }

            if (!_stationsBuilt)
            {
                ReleaseCameraControl();
                RefreshHudVisibilityAndState(force: false);
                return;
            }

            // Take camera / XR perch control cleanly (TrackCameraFramer, DynamicRaceGraphManager & DynamicCameraFollow yield)
            _isActivelyControllingCamera = true;
            SuppressCompetingCameraControllers();

            if (_isImmersiveXrActive)
            {
                // IMMERSIVE XR COMFORT MODE:
                // Strictly locks out ALL Onboard, CableCam, MegalodonHero, HMD rotation override, FOV animation, dolly & shake.
                _shakeRemaining = 0f;
                StepImmersiveXrBroadcast(phase, dt);
            }
            else
            {
                // 2D BROWSER / DESKTOP MODE:
                // Full 12-shot weighted-random & event-driven broadcast switcher with 4 Broadcast Schemes.
                CancelComfortFade();
                if (phase == BroadcastPhase.InProgress)
                {
                    StepInProgressBroadcast2D(dt);
                }
                else
                {
                    StepFinishedBroadcast2D(dt);
                }
            }

            RefreshHudVisibilityAndState(force: false);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Broadcast Scheme Profiles & Public Director Controls
        // ──────────────────────────────────────────────────────────────────────────

        public static BroadcastSchemeProfile[] CreateDefaultSchemeProfiles()
        {
            // Shot weight index mapping (0..11 => CameraMode 1..12):
            // [0] ApexBlimpCrane (Elevated)         [6]  RoofCam (Onboard)
            // [1] FenceWhipFlyBy (BarrierFlyBy)     [7]  RearBumperTailgate (Onboard)
            // [2] SaferWallRailDolly (BarrierFlyBy) [8]  SplitterNoseCam (Onboard)
            // [3] ApronGopherCam (BarrierFlyBy)     [9]  BackstretchCableCam (Elevated)
            // [4] StartFinishSniper (TrackingPan)   [10] SideBySideBattleZoom (TrackingPan)
            // [5] InfieldCornerPan (TrackingPan)    [11] MegalodonHero (HeroClose)
            return new[]
            {
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.FOX_Sunday_Live,
                    displayName = "FOX SUNDAY LIVE",
                    shortHudLabel = "FOX LIVE",
                    minHoldSeconds = 3.2f,
                    maxHoldSeconds = 5.8f,
                    shakeMultiplier = 1.0f,
                    autoHideHud = false,
                    verticalSafeFraming = false,
                    verticalFovMultiplier = 1.0f,
                    // Elevated+TrackingPan = 55%, BarrierFlyBy = 30%, Onboard = 15%, HeroClose = 0%
                    shotWeights = new[] { 14f, 12f, 10f, 8f, 8f, 12f, 6f, 5f, 4f, 13f, 8f, 0f }
                },
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.Crank_It_Up,
                    displayName = "CRANK IT UP",
                    shortHudLabel = "CRANK UP",
                    minHoldSeconds = 1.8f,
                    maxHoldSeconds = 3.4f,
                    shakeMultiplier = 1.4f,
                    autoHideHud = false,
                    verticalSafeFraming = false,
                    verticalFovMultiplier = 1.0f,
                    // Heavy BarrierFlyBy + ApronGopher + SplitterNose = 75% (22+13+20+20), contrast = 25%
                    shotWeights = new[] { 6f, 22f, 13f, 20f, 5f, 0f, 0f, 4f, 20f, 6f, 4f, 0f }
                },
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.Promo_Shorts_Reel,
                    displayName = "PROMO SHORTS REEL",
                    shortHudLabel = "PROMO 9:16",
                    minHoldSeconds = 1.1f,
                    maxHoldSeconds = 2.3f,
                    shakeMultiplier = 1.25f,
                    autoHideHud = true,
                    verticalSafeFraming = true,
                    verticalFovMultiplier = 0.85f,
                    // Aggressive SplitterNose, RearBumper, FenceWhip, SideBySide, MegalodonHero + elevated contrast
                    shotWeights = new[] { 6f, 18f, 0f, 0f, 0f, 0f, 0f, 18f, 20f, 8f, 18f, 12f }
                },
                new BroadcastSchemeProfile
                {
                    scheme = BroadcastScheme.Tactical_PitWall,
                    displayName = "TACTICAL PIT WALL",
                    shortHudLabel = "TACTICAL",
                    minHoldSeconds = 5.0f,
                    maxHoldSeconds = 8.0f,
                    shakeMultiplier = 0f,
                    autoHideHud = false,
                    verticalSafeFraming = false,
                    verticalFovMultiplier = 1.0f,
                    // Exclusively ApexBlimpCrane, BackstretchCableCam, InfieldCornerPan
                    shotWeights = new[] { 36f, 0f, 0f, 0f, 0f, 30f, 0f, 0f, 0f, 34f, 0f, 0f }
                }
            };
        }

        public static ShotCategory GetShotCategory(CameraMode mode)
        {
            switch (mode)
            {
                case CameraMode.ApexBlimpCrane:
                case CameraMode.BackstretchCableCam:
                    return ShotCategory.Elevated;
                case CameraMode.FenceWhipFlyBy:
                case CameraMode.SaferWallRailDolly:
                case CameraMode.ApronGopherCam:
                    return ShotCategory.BarrierFlyBy;
                case CameraMode.StartFinishSniper:
                case CameraMode.InfieldCornerPan:
                case CameraMode.SideBySideBattleZoom:
                    return ShotCategory.TrackingPan;
                case CameraMode.RoofCam:
                case CameraMode.RearBumperTailgate:
                case CameraMode.SplitterNoseCam:
                    return ShotCategory.Onboard;
                case CameraMode.MegalodonHero:
                    return ShotCategory.HeroClose;
                case CameraMode.FreeOrbit:
                default:
                    return ShotCategory.Elevated;
            }
        }

        /// <summary>
        /// XR Safety Guard: Strictly excludes Onboard, BackstretchCableCam, and MegalodonHero (and all 2D cameras)
        /// when stereoscopic XR head-tracking is active; XR uses ONLY stationary snap-cut Spectator Perches.
        /// </summary>
        public static bool IsShotAllowedInXr(CameraMode mode)
        {
            ShotCategory cat = GetShotCategory(mode);
            if (cat == ShotCategory.Onboard || cat == ShotCategory.HeroClose || mode == CameraMode.BackstretchCableCam)
            {
                return false;
            }
            return false; // All immersive XR viewing uses stationary XrSpectatorPerch snap-cuts only.
        }

        public static bool TryParseSchemeParameter(string rawValue, out BroadcastScheme parsed)
        {
            parsed = BroadcastScheme.FOX_Sunday_Live;
            if (string.IsNullOrWhiteSpace(rawValue)) return false;

            string token = rawValue.Trim().ToLowerInvariant();
            switch (token)
            {
                case "live":
                case "fox":
                case "fox_sunday_live":
                    parsed = BroadcastScheme.FOX_Sunday_Live;
                    return true;
                case "crank":
                case "crankitup":
                case "crank_it_up":
                    parsed = BroadcastScheme.Crank_It_Up;
                    return true;
                case "promo":
                case "shorts":
                case "promo_shorts_reel":
                    parsed = BroadcastScheme.Promo_Shorts_Reel;
                    return true;
                case "tactical":
                case "pitwall":
                case "tactical_pitwall":
                    parsed = BroadcastScheme.Tactical_PitWall;
                    return true;
                default:
                    return false;
            }
        }

        public static bool ViolatesCategoryContrast(CameraMode previousMode, CameraMode candidateMode)
        {
            if (previousMode == CameraMode.FreeOrbit || candidateMode == CameraMode.FreeOrbit) return false;

            ShotCategory prevCat = GetShotCategory(previousMode);
            ShotCategory candCat = GetShotCategory(candidateMode);

            // Never pick two Onboard cuts back-to-back
            if (prevCat == ShotCategory.Onboard && candCat == ShotCategory.Onboard)
            {
                return true;
            }

            // Never pick two ultra-low ApronGopherCam cuts back-to-back
            if (previousMode == CameraMode.ApronGopherCam && candidateMode == CameraMode.ApronGopherCam)
            {
                return true;
            }

            // Follow any intense close/onboard cut with an Elevated or TrackingPan breathing shot
            bool prevWasIntenseClose = prevCat == ShotCategory.Onboard
                || prevCat == ShotCategory.HeroClose
                || previousMode == CameraMode.ApronGopherCam;

            if (prevWasIntenseClose && candCat != ShotCategory.Elevated && candCat != ShotCategory.TrackingPan)
            {
                return true;
            }

            return false;
        }

        public BroadcastSchemeProfile GetActiveSchemeProfile()
        {
            EnsureSchemeProfiles();
            for (int i = 0; i < schemeProfiles.Length; i++)
            {
                if (schemeProfiles[i].scheme == activeScheme)
                {
                    return schemeProfiles[i];
                }
            }
            return schemeProfiles[0];
        }

        private void EnsureSchemeProfiles()
        {
            if (schemeProfiles != null && schemeProfiles.Length == 4)
            {
                bool allValid = true;
                for (int i = 0; i < schemeProfiles.Length; i++)
                {
                    if (schemeProfiles[i].shotWeights == null || schemeProfiles[i].shotWeights.Length != ShotCount)
                    {
                        allValid = false;
                        break;
                    }
                }
                if (allValid) return;
            }

            schemeProfiles = CreateDefaultSchemeProfiles();
        }

        private void ApplyUrlSchemeOverride()
        {
#if UNITY_EDITOR
            if (editorUseInspectorScheme) return;
#endif
            string schemeParam = GRLClientRole.GetWebGLQueryParameter("scheme");
            if (TryParseSchemeParameter(schemeParam, out BroadcastScheme parsed))
            {
                activeScheme = parsed;
                Debug.Log($"[NascarBroadcastDirector] Applied WebGL URL scheme override -> {activeScheme} (scheme={schemeParam}).");
            }
        }

        public void SetBroadcastScheme(BroadcastScheme nextScheme, bool triggerImmediateCut = true)
        {
            EnsureSchemeProfiles();
            activeScheme = nextScheme;
            ApplySchemeSideEffects(activeScheme, resetHoldTimer: true);

            if (triggerImmediateCut && _stationsBuilt && !_isImmersiveXrActive && autoTvEnabled)
            {
                CameraMode nextShot = SelectNextWeightedShot(excludeCurrent: false);
                HardCutToStation(nextShot, allowChaseTargetRoll: true);
            }

            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
            Debug.Log($"[NascarBroadcastDirector] Broadcast scheme -> {activeScheme} (HUD hidden={_hudHiddenForCleanCapture}).");
        }

        public void CycleBroadcastScheme()
        {
            int nextIdx = ((int)activeScheme + 1) % 4;
            SetBroadcastScheme((BroadcastScheme)nextIdx, triggerImmediateCut: true);
        }

        public void ToggleHudVisibility()
        {
            _hudHiddenForCleanCapture = !_hudHiddenForCleanCapture;
            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void RerollRandomCut()
        {
            if (!_stationsBuilt) return;

            if (_isImmersiveXrActive)
            {
                // XR comfort safety: re-roll snaps ONLY between the 4 stationary trackside perches
                int currentIdx = (int)_activeXrPerch;
                int offset = UnityEngine.Random.Range(1, _xrPerches.Length);
                XrSpectatorPerch nextPerch = (XrSpectatorPerch)((currentIdx + offset) % _xrPerches.Length);
                RequestXrPerchSnap(nextPerch, useComfortFade: true);
            }
            else
            {
                CameraMode nextShot = SelectNextWeightedShot(excludeCurrent: true);
                HardCutToStation(nextShot, allowChaseTargetRoll: true);
            }

            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void ToggleAutoTv()
        {
            SetAutoTv(!autoTvEnabled);
        }

        public void SetAutoTv(bool enabledState)
        {
            autoTvEnabled = enabledState;
            if (autoTvEnabled && _stationsBuilt)
            {
                if (_isImmersiveXrActive)
                {
                    RequestXrPerchSnap(SelectBestLeadAheadXrPerch(excludeCurrent: false), useComfortFade: true);
                }
                else if (_activeMode == CameraMode.FreeOrbit)
                {
                    HardCutToStation(SelectNextWeightedShot(excludeCurrent: false), allowChaseTargetRoll: true);
                }
            }
            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SelectCameraMode(CameraMode mode, bool disableAutoTv = true)
        {
            if (_isImmersiveXrActive)
            {
                // XR Safety Guard: route any manual mode selection to stationary XR Spectator Perch only
                SelectXrPerch(MapCameraModeToXrPerch(mode), disableAutoTv);
                return;
            }

            if (disableAutoTv)
            {
                autoTvEnabled = false;
            }

            if (mode == CameraMode.FreeOrbit)
            {
                _activeMode = CameraMode.FreeOrbit;
                _shotElapsed = 0f;
                _shakeRemaining = 0f;
            }
            else
            {
                HardCutToStation(mode, allowChaseTargetRoll: false);
            }

            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SelectCameraModeByIndex(int index)
        {
            int clamped = Mathf.Clamp(index, 0, ShotCount);
            SelectCameraMode((CameraMode)clamped, disableAutoTv: true);
        }

        public void SelectXrPerch(XrSpectatorPerch perch, bool disableAutoTv = true)
        {
            if (disableAutoTv)
            {
                autoTvEnabled = false;
            }

            _activeMode = MapXrPerchToCameraMode(perch);
            if (_stationsBuilt && _isImmersiveXrActive)
            {
                RequestXrPerchSnap(perch, useComfortFade: true);
            }
            else
            {
                _activeXrPerch = perch;
            }

            ClearUiSelection();
            RefreshHudVisibilityAndState(force: true);
        }

        public void SelectXrPerchByIndex(int perchIndex)
        {
            int clamped = Mathf.Clamp(perchIndex, 0, 3);
            SelectXrPerch((XrSpectatorPerch)clamped, disableAutoTv: true);
        }

        private void ApplySchemeSideEffects(BroadcastScheme scheme, bool resetHoldTimer)
        {
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            _hudHiddenForCleanCapture = profile.autoHideHud;
            if (resetHoldTimer)
            {
                _currentShotTargetHold = UnityEngine.Random.Range(profile.minHoldSeconds, profile.maxHoldSeconds);
            }
        }

        /// <summary>
        /// Pure math helper for the Quest / WebXR Inverse Snap Architecture:
        /// Computes the world position and pure Y-axis yaw rotation for [Local_XR_Environment] / rigRoot
        /// so that CenterEyeAnchor lands at desiredEyeWorldPos facing desiredLookXZ without ever
        /// altering CenterEyeAnchor localPosition/localRotation, FOV, or networked RaceTrackShell transforms.
        /// </summary>
        public static void ComputeInverseSnapRigPose(
            Transform rigRoot,
            Transform eyeTransform,
            Vector3 desiredEyeWorldPos,
            Vector3 desiredLookXZ,
            out Vector3 targetRigPos,
            out Quaternion targetRigRot)
        {
            Vector3 lookXZ = desiredLookXZ;
            lookXZ.y = 0f;
            if (lookXZ.sqrMagnitude < 0.0001f) lookXZ = Vector3.forward;
            lookXZ.Normalize();
            float desiredWorldYawDeg = Mathf.Atan2(lookXZ.x, lookXZ.z) * Mathf.Rad2Deg;

            if (rigRoot == null || eyeTransform == null || rigRoot == eyeTransform)
            {
                targetRigRot = Quaternion.Euler(0f, desiredWorldYawDeg, 0f);
                targetRigPos = desiredEyeWorldPos;
                return;
            }

            Vector3 eyeLocalPos = rigRoot.InverseTransformPoint(eyeTransform.position);
            Vector3 eyeLocalFwd = rigRoot.InverseTransformDirection(eyeTransform.forward);
            eyeLocalFwd.y = 0f;
            if (eyeLocalFwd.sqrMagnitude < 0.0001f)
            {
                eyeLocalFwd = rigRoot.InverseTransformDirection(eyeTransform.up);
                eyeLocalFwd.y = 0f;
                if (eyeLocalFwd.sqrMagnitude < 0.0001f) eyeLocalFwd = Vector3.forward;
            }
            eyeLocalFwd.Normalize();

            float eyeLocalYawDeg = Mathf.Atan2(eyeLocalFwd.x, eyeLocalFwd.z) * Mathf.Rad2Deg;
            float targetRigYawDeg = desiredWorldYawDeg - eyeLocalYawDeg;

            // Pure horizontal yaw only (0 pitch, 0 roll) to guarantee zero VR horizon tilt
            targetRigRot = Quaternion.Euler(0f, targetRigYawDeg, 0f);
            Vector3 scaledEyeLocal = Vector3.Scale(rigRoot.lossyScale, eyeLocalPos);
            targetRigPos = desiredEyeWorldPos - (targetRigRot * scaledEyeLocal);
        }

        /// <summary>
        /// Public weighted-random roulette evaluator used at runtime and by automated verification self-tests.
        /// </summary>
        public static CameraMode EvaluateWeightedShotSelection(
            BroadcastSchemeProfile profile,
            CameraMode previousMode,
            Queue<int> recentShots,
            bool excludeCurrent,
            bool chaseCarWithinTailgateBoost,
            Func<CameraMode, float> readinessProvider,
            List<CameraMode> modesBuffer,
            List<float> weightsBuffer)
        {
            // Pass 0: strict (exclude all recentShots up to 3 + strict Category Contrast)
            // Pass 1: relax recency to 2 (needed for 3-shot schemes like Tactical_PitWall) + Category Contrast
            // Pass 2: relax recency to 1 (never repeat current) + Category Contrast
            // Pass 3: relax Category Contrast, keep non-repeat of current
            // Pass 4: any shot with weight > 0
            int[] recentArray = recentShots != null && recentShots.Count > 0 ? recentShots.ToArray() : Array.Empty<int>();

            for (int pass = 0; pass < 5; pass++)
            {
                modesBuffer.Clear();
                weightsBuffer.Clear();
                float totalWeight = 0f;

                int recencyLimit = pass == 0 ? 3 : (pass == 1 ? 2 : (pass <= 3 ? 1 : 0));
                bool enforceContrast = pass <= 2;

                for (int shotNum = 1; shotNum <= ShotCount; shotNum++)
                {
                    CameraMode candidate = (CameraMode)shotNum;
                    float baseWeight = profile.GetWeight(candidate);
                    if (baseWeight <= 0f) continue;

                    if (excludeCurrent && pass < 4 && candidate == previousMode) continue;

                    if (recencyLimit > 0 && IsInMostRecent(recentArray, shotNum, recencyLimit)) continue;

                    if (enforceContrast && ViolatesCategoryContrast(previousMode, candidate)) continue;

                    if (candidate == CameraMode.RearBumperTailgate && chaseCarWithinTailgateBoost)
                    {
                        baseWeight *= 3.0f;
                    }

                    float readiness = readinessProvider != null ? Mathf.Max(0.1f, readinessProvider(candidate)) : 1.0f;
                    float jitter = UnityEngine.Random.Range(0.75f, 1.25f);
                    float score = baseWeight * readiness * jitter;

                    if (score > 0.0001f)
                    {
                        modesBuffer.Add(candidate);
                        weightsBuffer.Add(score);
                        totalWeight += score;
                    }
                }

                if (modesBuffer.Count > 0 && totalWeight > 0.0001f)
                {
                    float roll = UnityEngine.Random.Range(0f, totalWeight);
                    float accum = 0f;
                    for (int i = 0; i < modesBuffer.Count; i++)
                    {
                        accum += weightsBuffer[i];
                        if (roll <= accum)
                        {
                            return modesBuffer[i];
                        }
                    }
                    return modesBuffer[modesBuffer.Count - 1];
                }
            }

            return CameraMode.ApexBlimpCrane;
        }

        private static bool IsInMostRecent(int[] recentOldestToNewest, int shotNum, int checkNewestCount)
        {
            if (recentOldestToNewest == null || recentOldestToNewest.Length == 0 || checkNewestCount <= 0) return false;
            int start = Mathf.Max(0, recentOldestToNewest.Length - checkNewestCount);
            for (int i = start; i < recentOldestToNewest.Length; i++)
            {
                if (recentOldestToNewest[i] == shotNum) return true;
            }
            return false;
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Immersive HMD Detection & Runtime 2D <-> XR Transition
        // ──────────────────────────────────────────────────────────────────────────

        private bool DetectImmersiveXrState(out Transform rigRoot, out Transform eyeTransform)
        {
            rigRoot = null;
            eyeTransform = null;

#if UNITY_EDITOR
            if (editorForce2DPreview && !editorSimulateImmersiveXr)
            {
                return false;
            }
#endif

            bool hmdActive = XRSettings.isDeviceActive || IsWebXrImmersiveActive() || IsOvrCameraRigActive();

#if UNITY_EDITOR
            if (editorSimulateImmersiveXr)
            {
                hmdActive = true;
            }
#endif

            if (!hmdActive)
            {
                return false;
            }

            ResolveXrRigAndEye(out rigRoot, out eyeTransform);
            return true;
        }

        private static void EnsureXrReflectionInitialized()
        {
            if (_xrReflectionInitialized) return;
            _xrReflectionInitialized = true;

            Type webXrType = Type.GetType("WebXR.WebXRManager, WebXR")
                ?? Type.GetType("WebXR.WebXRManager, Assembly-CSharp");
            if (webXrType != null)
            {
                _webXrInstanceProp = webXrType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                _webXrStateProp = webXrType.GetProperty("XRState", BindingFlags.Public | BindingFlags.Instance);
            }

            _ovrCameraRigType = Type.GetType("OVRCameraRig, Oculus.VR")
                ?? Type.GetType("OVRCameraRig, Meta.XR.Core")
                ?? Type.GetType("OVRCameraRig, Assembly-CSharp");
        }

        private static bool IsWebXrImmersiveActive()
        {
            EnsureXrReflectionInitialized();
            if (_webXrInstanceProp == null || _webXrStateProp == null) return false;

            object instance = _webXrInstanceProp.GetValue(null);
            if (instance == null) return false;

            object stateVal = _webXrStateProp.GetValue(instance);
            return stateVal != null && !string.Equals(stateVal.ToString(), "NORMAL", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOvrCameraRigActive()
        {
            EnsureXrReflectionInitialized();
            if (_ovrCameraRigType != null)
            {
                UnityEngine.Object rigObj = FindAnyObjectByType(_ovrCameraRigType);
                if (rigObj is UnityEngine.Behaviour b && b.isActiveAndEnabled)
                {
                    return true;
                }
            }

            Transform questRoot = ResolveQuestEnvironmentRootTransform();
            if (questRoot != null && questRoot.gameObject.activeInHierarchy)
            {
                Transform centerEye = FindDeepChildByName(questRoot, "CenterEyeAnchor");
                if (centerEye != null && centerEye.gameObject.activeInHierarchy)
                {
                    return true;
                }
            }

            return false;
        }

        private static Transform ResolveQuestEnvironmentRootTransform()
        {
            if (LocalXRPersistence.Instance != null && LocalXRPersistence.Instance.gameObject.activeInHierarchy)
            {
                return LocalXRPersistence.Instance.transform;
            }

            GameObject questEnv = GameObject.Find("[Local_XR_Environment]") ?? GameObject.Find("Local_XR_Environment");
            if (questEnv != null && questEnv.activeInHierarchy)
            {
                return questEnv.transform;
            }

            return null;
        }

        private void ResolveXrRigAndEye(out Transform rigRoot, out Transform eyeTransform)
        {
            rigRoot = explicitXrRigRoot;
            eyeTransform = explicitXrEyeAnchor;

            if (rigRoot == null)
            {
                rigRoot = ResolveQuestEnvironmentRootTransform();
            }

            if (eyeTransform == null && rigRoot != null)
            {
                eyeTransform = FindDeepChildByName(rigRoot, "CenterEyeAnchor");
            }
            if (eyeTransform == null)
            {
                GameObject centerEyeGo = GameObject.Find("CenterEyeAnchor");
                if (centerEyeGo != null && centerEyeGo.activeInHierarchy)
                {
                    eyeTransform = centerEyeGo.transform;
                }
            }
            if (eyeTransform == null && targetCamera != null)
            {
                eyeTransform = targetCamera.transform;
            }

            if (rigRoot == null && eyeTransform != null)
            {
                Transform current = eyeTransform.parent;
                Transform highestRigCandidate = null;
                while (current != null)
                {
                    string n = current.name;
                    if (n.IndexOf("Local_XR_Environment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("OVRCameraRig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("WebXRCameraSet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("XR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("OVR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("CameraRig", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Origin", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        highestRigCandidate = current;
                    }
                    current = current.parent;
                }

                rigRoot = highestRigCandidate != null ? highestRigCandidate : eyeTransform.parent;
            }
        }

        private void HandleXrModeTransition(bool wasXr, bool nowXr)
        {
            _shakeRemaining = 0f;
            CancelComfortFade();

            if (nowXr)
            {
                RestoreCameraProjectionDefaults();
                _hasSnappedInitialXrPerch = false;
                _activeXrPerch = MapCameraModeToXrPerch(_activeMode);
                _xrPerchHoldElapsed = 0f;
                _xrPerchPassDetected = false;
                _xrHasPrevSignedAlongPerch = false;
                Debug.Log(
                    $"[NascarBroadcastDirector] Switched to IMMERSIVE XR COMFORT MODE " +
                    $"(rigRoot='{(_resolvedXrRigRoot != null ? _resolvedXrRigRoot.name : "none")}', " +
                    $"eye='{(_resolvedXrEyeAnchor != null ? _resolvedXrEyeAnchor.name : "none")}', perch={_activeXrPerch}).");
            }
            else
            {
                _activeMode = MapXrPerchToCameraMode(_activeXrPerch);
                HardCutToStation(_activeMode, allowChaseTargetRoll: false);
                Debug.Log($"[NascarBroadcastDirector] Switched to 2D BROADCAST MODE (scheme={activeScheme}, station={_activeMode}).");
            }

            RefreshHudVisibilityAndState(force: true);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Immersive XR Stationary Perch Director & Inverse Snap Architecture
        // ──────────────────────────────────────────────────────────────────────────

        private void StepImmersiveXrBroadcast(BroadcastPhase phase, float dt)
        {
            if (_xrFadeActive)
            {
                StepXrComfortFade(dt);
                return;
            }

            if (phase == BroadcastPhase.Finished)
            {
                if (autoTvEnabled && (!_hasSnappedInitialXrPerch || _activeXrPerch != XrSpectatorPerch.StartFinishWallPerch))
                {
                    RequestXrPerchSnap(XrSpectatorPerch.StartFinishWallPerch, useComfortFade: _hasSnappedInitialXrPerch);
                }
                return;
            }

            if (!_hasSnappedInitialXrPerch)
            {
                XrSpectatorPerch openingPerch = autoTvEnabled
                    ? (_leadCar != null && _leadCar.Speed > 0.25f ? SelectBestLeadAheadXrPerch(excludeCurrent: false) : XrSpectatorPerch.StartFinishWallPerch)
                    : _activeXrPerch;
                ExecuteInstantXrPerchSnap(openingPerch);
                return;
            }

            _xrPerchHoldElapsed += dt;

            if (!autoTvEnabled) return;

            int idx = (int)_activeXrPerch;
            if (idx < 0 || idx >= _xrPerches.Length) return;
            SpectatorPerchData currentPerch = _xrPerches[idx];

            if (_leadCar != null && _leadCar.Speed > 0.12f)
            {
                Vector3 toCar = _leadCar.Transform.position - currentPerch.EyeWorldPosition;
                toCar.y = 0f;
                float signedAlong = Vector3.Dot(toCar, currentPerch.Tangent);

                if (_xrHasPrevSignedAlongPerch && _xrPrevSignedAlongPerch <= 0.15f && signedAlong > 0.15f && toCar.magnitude < 2.5f)
                {
                    _xrPerchPassDetected = true;
                }
                _xrPrevSignedAlongPerch = signedAlong;
                _xrHasPrevSignedAlongPerch = true;
            }

            bool readyAfterMinHold = _xrPerchPassDetected && _xrPerchHoldElapsed >= xrPerchMinHoldSeconds;
            bool hitMaxHold = _xrPerchHoldElapsed >= xrPerchMaxHoldSeconds;

            if (readyAfterMinHold || hitMaxHold)
            {
                XrSpectatorPerch nextPerch = SelectBestLeadAheadXrPerch(excludeCurrent: true);
                RequestXrPerchSnap(nextPerch, useComfortFade: true);
            }
        }

        private void RequestXrPerchSnap(XrSpectatorPerch targetPerch, bool useComfortFade)
        {
            bool hasFadeUi = xrComfortFadeCanvas != null && xrComfortFadeGroup != null && xrComfortFadeDurationSeconds > 0.01f;
            if (!useComfortFade || !hasFadeUi)
            {
                ExecuteInstantXrPerchSnap(targetPerch);
                return;
            }

            SyncXrCanvasCameras();
            _xrFadeActive = true;
            _xrFadeSnapExecuted = false;
            _xrFadeElapsed = 0f;
            _xrFadeTargetPerch = targetPerch;
        }

        private void StepXrComfortFade(float dt)
        {
            float totalDuration = Mathf.Max(0.02f, xrComfortFadeDurationSeconds);
            float halfDuration = totalDuration * 0.5f;
            _xrFadeElapsed += dt;

            if (_xrFadeElapsed < halfDuration)
            {
                float t = Mathf.Clamp01(_xrFadeElapsed / halfDuration);
                SetComfortFadeAlpha(t);
                return;
            }

            if (!_xrFadeSnapExecuted)
            {
                _xrFadeSnapExecuted = true;
                SetComfortFadeAlpha(1f);
                ExecuteInstantXrPerchSnap(_xrFadeTargetPerch);
            }

            float outT = Mathf.Clamp01((_xrFadeElapsed - halfDuration) / halfDuration);
            SetComfortFadeAlpha(1f - outT);

            if (_xrFadeElapsed >= totalDuration)
            {
                _xrFadeActive = false;
                _xrFadeSnapExecuted = false;
                SetComfortFadeAlpha(0f);
            }
        }

        private void CancelComfortFade()
        {
            if (_xrFadeActive)
            {
                _xrFadeActive = false;
                _xrFadeSnapExecuted = false;
            }
            SetComfortFadeAlpha(0f);
        }

        private void SetComfortFadeAlpha(float alpha)
        {
            float clamped = Mathf.Clamp01(alpha);
            if (xrComfortFadeGroup != null)
            {
                xrComfortFadeGroup.alpha = clamped;
            }
            if (xrComfortFadeCanvas != null)
            {
                bool needCanvas = clamped > 0.001f;
                if (xrComfortFadeCanvas.enabled != needCanvas)
                {
                    xrComfortFadeCanvas.enabled = needCanvas;
                }
            }
        }

        private void ExecuteInstantXrPerchSnap(XrSpectatorPerch perch)
        {
            int idx = (int)perch;
            if (idx < 0 || idx >= _xrPerches.Length) return;

            SpectatorPerchData data = _xrPerches[idx];
            _activeXrPerch = perch;
            _activeMode = MapXrPerchToCameraMode(perch);
            _hasSnappedInitialXrPerch = true;
            _xrPerchHoldElapsed = 0f;
            _xrPerchPassDetected = false;
            _xrHasPrevSignedAlongPerch = false;

            Transform rigRoot = _resolvedXrRigRoot;
            Transform eyeTransform = _resolvedXrEyeAnchor;

            if (rigRoot != null && eyeTransform != null && rigRoot != eyeTransform)
            {
                ComputeInverseSnapRigPose(
                    rigRoot,
                    eyeTransform,
                    data.EyeWorldPosition,
                    data.LookDirectionXZ,
                    out Vector3 targetRigPos,
                    out Quaternion targetRigRot);

                rigRoot.SetPositionAndRotation(targetRigPos, targetRigRot);
            }
            else if (rigRoot != null)
            {
                ComputeInverseSnapRigPose(
                    null,
                    null,
                    data.EyeWorldPosition,
                    data.LookDirectionXZ,
                    out Vector3 targetRigPos,
                    out Quaternion targetRigRot);

                rigRoot.SetPositionAndRotation(targetRigPos, targetRigRot);
            }
            else if (editorSimulateImmersiveXr && targetCamera != null)
            {
                ComputeInverseSnapRigPose(
                    null,
                    null,
                    data.EyeWorldPosition,
                    data.LookDirectionXZ,
                    out Vector3 targetPos,
                    out Quaternion targetYawRot);

                targetCamera.transform.SetPositionAndRotation(targetPos, targetYawRot);
            }

            PositionXrSpatialPanelForPerch(data);
        }

        private void PositionXrSpatialPanelForPerch(SpectatorPerchData perch)
        {
            if (xrSpatialHudCanvas == null) return;

            Vector3 fwdXZ = perch.LookDirectionXZ;
            fwdXZ.y = 0f;
            if (fwdXZ.sqrMagnitude < 0.0001f) fwdXZ = Vector3.forward;
            fwdXZ.Normalize();

            Vector3 panelPos = perch.EyeWorldPosition
                + (fwdXZ * xrSpatialPanelDistanceMeters)
                + (Vector3.up * xrSpatialPanelVerticalOffsetMeters);
            panelPos.y = Mathf.Max(_trackFloorY + 0.18f, panelPos.y);

            Quaternion panelRot = Quaternion.LookRotation(fwdXZ, Vector3.up) * Quaternion.Euler(xrSpatialPanelUpwardTiltDegrees, 0f, 0f);
            xrSpatialHudCanvas.transform.SetPositionAndRotation(panelPos, panelRot);
        }

        private XrSpectatorPerch SelectBestLeadAheadXrPerch(bool excludeCurrent)
        {
            if (_leadCar == null || _outerPerimeter <= 0.01f)
            {
                int nextIdx = ((int)_activeXrPerch + 1) % _xrPerches.Length;
                return (XrSpectatorPerch)nextIdx;
            }

            float targetMid = Mathf.Max(1.8f, _outerPerimeter * 0.25f);
            XrSpectatorPerch best = XrSpectatorPerch.StartFinishWallPerch;
            float bestErr = float.MaxValue;

            for (int i = 0; i < _xrPerches.Length; i++)
            {
                XrSpectatorPerch candidate = _xrPerches[i].Perch;
                if (excludeCurrent && candidate == _activeXrPerch) continue;

                float aheadDist = ComputeForwardArcDistance(_leadCar.TrackArcS, _xrPerches[i].TrackArcS);
                float err = Mathf.Abs(aheadDist - targetMid);
                if (err < bestErr)
                {
                    bestErr = err;
                    best = candidate;
                }
            }

            return best;
        }

        private static XrSpectatorPerch MapCameraModeToXrPerch(CameraMode mode)
        {
            switch (mode)
            {
                case CameraMode.StartFinishSniper:
                case CameraMode.MegalodonHero:
                    return XrSpectatorPerch.StartFinishWallPerch;
                case CameraMode.ApexBlimpCrane:
                case CameraMode.SaferWallRailDolly:
                case CameraMode.RoofCam:
                    return XrSpectatorPerch.TurnApexTowerPerch;
                case CameraMode.ApronGopherCam:
                case CameraMode.InfieldCornerPan:
                case CameraMode.SideBySideBattleZoom:
                    return XrSpectatorPerch.InfieldApronLowPerch;
                case CameraMode.FenceWhipFlyBy:
                case CameraMode.RearBumperTailgate:
                case CameraMode.SplitterNoseCam:
                case CameraMode.BackstretchCableCam:
                case CameraMode.FreeOrbit:
                default:
                    return XrSpectatorPerch.BackstretchBarrierPerch;
            }
        }

        private static CameraMode MapXrPerchToCameraMode(XrSpectatorPerch perch)
        {
            switch (perch)
            {
                case XrSpectatorPerch.StartFinishWallPerch:
                    return CameraMode.StartFinishSniper;
                case XrSpectatorPerch.TurnApexTowerPerch:
                    return CameraMode.ApexBlimpCrane;
                case XrSpectatorPerch.InfieldApronLowPerch:
                    return CameraMode.ApronGopherCam;
                case XrSpectatorPerch.BackstretchBarrierPerch:
                default:
                    return CameraMode.FenceWhipFlyBy;
            }
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Phase Transitions & Weighted-Random + Event-Driven 2D Director Brain
        // ──────────────────────────────────────────────────────────────────────────

        private bool ShouldRunPromoPreRaceHeroBeat()
        {
            if (_isImmersiveXrActive || !promoPreRaceHeroBeat || activeScheme != BroadcastScheme.Promo_Shorts_Reel)
            {
                return false;
            }
            if (!_stationsBuilt || _leadCar == null || _leadCar.Transform == null)
            {
                return false;
            }
            // Defer during FinalCountdown so start-lights remain clearly visible
            if (raceAnimationController != null && raceAnimationController.Object != null && raceAnimationController.Object.IsValid)
            {
                if (raceAnimationController.AnimationStates.IsFinalCountdown)
                {
                    return false;
                }
            }
            return true;
        }

        private void HandlePhaseChanged(BroadcastPhase previous, BroadcastPhase next)
        {
            if (next == BroadcastPhase.PreRaceDefer)
            {
                ReleaseCameraControl();
                CancelComfortFade();
                _finishedElapsed = 0f;
                _hasSnappedInitialXrPerch = false;
                return;
            }

            if (next == BroadcastPhase.InProgress)
            {
                _finishedElapsed = 0f;
                _hasSnappedInitialXrPerch = false;
                _recentShots.Clear();
                if (_stationsBuilt && !_isImmersiveXrActive)
                {
                    CameraMode opening = autoTvEnabled
                        ? SelectNextWeightedShot(excludeCurrent: false)
                        : _activeMode;
                    HardCutToStation(opening, allowChaseTargetRoll: false);
                }
            }
            else if (next == BroadcastPhase.Finished)
            {
                _finishedElapsed = 0f;
                _podiumOrbitAngleDeg = 0f;
                _megalodonOrbitAngleDeg = 0f;
                if (_stationsBuilt && autoTvEnabled)
                {
                    if (_isImmersiveXrActive)
                    {
                        RequestXrPerchSnap(XrSpectatorPerch.StartFinishWallPerch, useComfortFade: _hasSnappedInitialXrPerch);
                    }
                    else if (activeScheme == BroadcastScheme.Promo_Shorts_Reel)
                    {
                        HardCutToStation(CameraMode.MegalodonHero, allowChaseTargetRoll: false);
                    }
                    else
                    {
                        HardCutToStation(CameraMode.StartFinishSniper, allowChaseTargetRoll: false);
                    }
                }
            }
        }

        private void StepInProgressBroadcast2D(float dt)
        {
            _shotElapsed += dt;

            if (autoTvEnabled && _activeMode != CameraMode.FreeOrbit)
            {
                EvaluateEventDrivenSwitcher2D(dt);
            }

            if (_activeMode == CameraMode.FreeOrbit)
            {
                ApplyFreeOrbitCamera2D(dt);
            }
            else
            {
                ApplyActiveStationCamera2D(dt);
            }
        }

        private void StepFinishedBroadcast2D(float dt)
        {
            _finishedElapsed += dt;

            if (!autoTvEnabled)
            {
                if (_activeMode == CameraMode.FreeOrbit)
                {
                    ApplyFreeOrbitCamera2D(dt);
                }
                else
                {
                    ApplyActiveStationCamera2D(dt);
                }
                return;
            }

            // In Promo_Shorts_Reel or after StartFinishSniper hold, showcase MegalodonHero slow gimbal orbit
            if (activeScheme == BroadcastScheme.Promo_Shorts_Reel)
            {
                if (_activeMode != CameraMode.MegalodonHero)
                {
                    HardCutToStation(CameraMode.MegalodonHero, allowChaseTargetRoll: false);
                }
                ApplyActiveStationCamera2D(dt);
                return;
            }

            if (_finishedElapsed < finishSniperHoldSeconds)
            {
                if (_activeMode != CameraMode.StartFinishSniper)
                {
                    HardCutToStation(CameraMode.StartFinishSniper, allowChaseTargetRoll: false);
                }
                ApplyActiveStationCamera2D(dt);
                return;
            }

            if (activeScheme != BroadcastScheme.Tactical_PitWall && _finishedElapsed < finishSniperHoldSeconds + 4.5f)
            {
                if (_activeMode != CameraMode.MegalodonHero)
                {
                    HardCutToStation(CameraMode.MegalodonHero, allowChaseTargetRoll: false);
                }
                ApplyActiveStationCamera2D(dt);
                return;
            }

            ApplyPostRacePodiumOrbit2D(dt);
        }

        private void EvaluateEventDrivenSwitcher2D(float dt)
        {
            int stationIdx = (int)_activeMode - 1;
            if (stationIdx < 0 || stationIdx >= _stations.Length)
            {
                HardCutToStation(SelectNextWeightedShot(excludeCurrent: false), allowChaseTargetRoll: true);
                return;
            }

            // 1. Action Interrupt: two active cars within 0.55m -> 65% chance to cut immediately to SideBySideBattleZoom or RearBumperTailgate
            if (TryTriggerCloseBattleInterrupt())
            {
                return;
            }

            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            BroadcastStation current = _stations[stationIdx];
            TrackedCar focusCar = ResolveTargetCarForShot(_activeMode);

            // 2. Post-pass detection for fixed trackside stations (1..6)
            if ((int)_activeMode >= 1 && (int)_activeMode <= 6 && focusCar != null && focusCar.Speed > 0.12f)
            {
                Vector3 toCar = focusCar.Transform.position - current.BasePosition;
                toCar.y = 0f;
                float signedAlong = Vector3.Dot(toCar, current.Tangent);
                float horizontalDist = toCar.magnitude;

                if (_hasPrevSignedAlongStation)
                {
                    if (_prevSignedAlongStation <= 0.10f && signedAlong > 0.10f && horizontalDist < 2.2f)
                    {
                        _stationPassDetected = true;
                    }
                }
                _prevSignedAlongStation = signedAlong;
                _hasPrevSignedAlongStation = true;

                if (!_stationPassDetected && _shotElapsed >= profile.minHoldSeconds * 0.65f)
                {
                    float aheadDist = ComputeForwardArcDistance(focusCar.TrackArcS, current.TrackArcS);
                    if (aheadDist > _outerPerimeter * 0.65f && horizontalDist > 0.45f)
                    {
                        _stationPassDetected = true;
                    }
                }
            }

            if (_stationPassDetected)
            {
                _postPassTimer += dt;
            }

            bool readyAfterPass = _stationPassDetected
                && _postPassTimer >= postPassCutDelaySeconds
                && _shotElapsed >= profile.minHoldSeconds;

            bool hitRandomizedHold = _shotElapsed >= _currentShotTargetHold;

            if (readyAfterPass || hitRandomizedHold)
            {
                CameraMode nextShot = SelectNextWeightedShot(excludeCurrent: true);
                HardCutToStation(nextShot, allowChaseTargetRoll: true);
            }
        }

        private bool TryTriggerCloseBattleInterrupt()
        {
            bool battleNow = _activeCarCount >= 2 && _closestPairDistance <= closeBattleTriggerDistanceMeters;
            bool battleEntered = battleNow && !_wasCloseBattleActive;
            if (!battleNow && _closestPairDistance > closeBattleTriggerDistanceMeters + 0.12f)
            {
                _wasCloseBattleActive = false;
            }

            if (!battleNow) return false;

            // Respect Tactical_PitWall's exclusive 3-camera constraint
            if (activeScheme == BroadcastScheme.Tactical_PitWall) return false;

            // Respect 1.2s minimum cut lock so cuts never strobe
            if (_shotElapsed < actionInterruptMinCutLockSeconds) return false;

            // Don't re-interrupt if already on one of the battle shots
            if (_activeMode == CameraMode.SideBySideBattleZoom || _activeMode == CameraMode.RearBumperTailgate)
            {
                _wasCloseBattleActive = true;
                return false;
            }

            float now = Time.unscaledTime;
            if (!battleEntered && now < _nextBattleInterruptAllowedTime)
            {
                return false;
            }

            _wasCloseBattleActive = true;
            _nextBattleInterruptAllowedTime = now + 1.5f;

            if (UnityEngine.Random.value >= closeBattleInterruptChance)
            {
                return false;
            }

            // Respect Category Contrast: if currently Onboard, always choose SideBySideBattleZoom (TrackingPan)
            bool prevIsOnboard = GetShotCategory(_activeMode) == ShotCategory.Onboard;
            CameraMode interruptShot = prevIsOnboard
                ? CameraMode.SideBySideBattleZoom
                : (UnityEngine.Random.value < 0.55f ? CameraMode.SideBySideBattleZoom : CameraMode.RearBumperTailgate);

            HardCutToStation(interruptShot, allowChaseTargetRoll: false);
            return true;
        }

        private CameraMode SelectNextWeightedShot(bool excludeCurrent)
        {
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            bool tailgateBoost = _closestChaserBehindLead != null && _closestChaserBehindLeadDist <= rearBumperBoostDistanceMeters;

            return EvaluateWeightedShotSelection(
                profile,
                _activeMode,
                _recentShots,
                excludeCurrent,
                tailgateBoost,
                ComputeShotReadinessScore,
                _candidateModesBuffer,
                _candidateWeightsBuffer);
        }

        private float ComputeShotReadinessScore(CameraMode candidate)
        {
            int idx = (int)candidate - 1;
            if (idx < 0 || idx >= _stations.Length) return 1f;

            TrackedCar refCar = _leadCar;
            switch (candidate)
            {
                case CameraMode.ApexBlimpCrane:
                case CameraMode.FenceWhipFlyBy:
                case CameraMode.SaferWallRailDolly:
                case CameraMode.ApronGopherCam:
                case CameraMode.StartFinishSniper:
                case CameraMode.InfieldCornerPan:
                {
                    if (refCar == null || _outerPerimeter <= 0.01f) return 1f;
                    float aheadDist = ComputeForwardArcDistance(refCar.TrackArcS, _stations[idx].TrackArcS);
                    float targetMid = 0.5f * (leadAheadMinMeters + leadAheadMaxMeters);
                    if (aheadDist >= leadAheadMinMeters && aheadDist <= leadAheadMaxMeters)
                    {
                        return 1.65f;
                    }
                    float normErr = Mathf.Clamp01(Mathf.Abs(aheadDist - targetMid) / Mathf.Max(0.5f, _outerPerimeter * 0.5f));
                    return Mathf.Lerp(1.25f, 0.50f, normErr);
                }

                case CameraMode.RoofCam:
                    return refCar != null && refCar.Speed > 0.15f ? 1.25f : 0.65f;

                case CameraMode.RearBumperTailgate:
                    if (_closestChaserBehindLead != null && _closestChaserBehindLeadDist <= rearBumperBoostDistanceMeters)
                    {
                        return 1.50f;
                    }
                    return _activeCarCount >= 2 ? 1.0f : 0.45f;

                case CameraMode.SplitterNoseCam:
                    return _activeCarCount >= 2 ? 1.40f : 0.70f;

                case CameraMode.BackstretchCableCam:
                {
                    if (refCar == null || _outerPerimeter <= 0.01f) return 1f;
                    float aheadDist = ComputeForwardArcDistance(refCar.TrackArcS, _stations[idx].TrackArcS);
                    return aheadDist <= _outerPerimeter * 0.35f ? 1.50f : 0.75f;
                }

                case CameraMode.SideBySideBattleZoom:
                    if (_activeCarCount >= 2 && _closestPairDistance <= 1.20f) return 1.85f;
                    return _activeCarCount >= 2 ? 1.0f : 0.40f;

                case CameraMode.MegalodonHero:
                    return activeScheme == BroadcastScheme.Promo_Shorts_Reel ? 1.20f : 0.70f;

                default:
                    return 1f;
            }
        }

        private void HardCutToStation(CameraMode mode, bool allowChaseTargetRoll)
        {
            if (mode == CameraMode.FreeOrbit)
            {
                _activeMode = CameraMode.FreeOrbit;
                return;
            }

            _activeMode = mode;
            _shotElapsed = 0f;
            _stationPassDetected = false;
            _postPassTimer = 0f;
            _hasPrevSignedAlongStation = false;
            _hasStationRot = false;
            _fenceWhipTriggered = false;
            _railDollyProgress = 0f;
            _railDollyLocked = false;
            _cableCamInitialized = false;
            _cableCamDistanceAlong = 0f;
            _battleZoomCurrentFov = 0.5f * (battleZoomMinFov + battleZoomMaxFov);
            _shakeRemaining = 0f;

            // Record in 3-shot non-repetition queue
            _recentShots.Enqueue((int)mode);
            while (_recentShots.Count > 3)
            {
                _recentShots.Dequeue();
            }

            // Randomized hold duration from active BroadcastScheme preset
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            _currentShotTargetHold = UnityEngine.Random.Range(profile.minHoldSeconds, profile.maxHoldSeconds);

            // Target car selection: 30% chance to spotlight a chasing car when multiple cars are active
            SelectTargetCarForCut(mode, allowChaseTargetRoll);
        }

        private void SelectTargetCarForCut(CameraMode mode, bool allowChaseTargetRoll)
        {
            if (_activeCarCount <= 1 || _leadCar == null)
            {
                _activeTargetCar = _leadCar;
                return;
            }

            if (mode == CameraMode.RearBumperTailgate)
            {
                _activeTargetCar = _leadCar;
                return;
            }

            if (mode == CameraMode.SplitterNoseCam)
            {
                // Prefer a chasing car looking forward at the car ahead
                _activeTargetCar = PickChasingCar() ?? _leadCar;
                return;
            }

            if (allowChaseTargetRoll && UnityEngine.Random.value < chaseCarTargetChance)
            {
                _activeTargetCar = PickChasingCar() ?? _leadCar;
                return;
            }

            _activeTargetCar = _leadCar;
        }

        private TrackedCar PickChasingCar()
        {
            if (_closestChaserBehindLead != null && _closestChaserBehindLead != _leadCar)
            {
                return _closestChaserBehindLead;
            }

            TrackedCar fallback = null;
            int chaserCount = 0;
            for (int i = 0; i < _activeCarsBuffer.Count; i++)
            {
                TrackedCar c = _activeCarsBuffer[i];
                if (c != null && c != _leadCar && c.Transform != null)
                {
                    chaserCount++;
                    if (fallback == null || UnityEngine.Random.Range(0, chaserCount) == 0)
                    {
                        fallback = c;
                    }
                }
            }
            return fallback;
        }

        private TrackedCar ResolveTargetCarForShot(CameraMode mode)
        {
            if (_activeTargetCar != null && _activeTargetCar.Transform != null && _activeTargetCar.Transform.gameObject.activeInHierarchy)
            {
                return _activeTargetCar;
            }
            _activeTargetCar = _leadCar;
            return _leadCar;
        }

        // ──────────────────────────────────────────────────────────────────────────
        // 2D Per-Station Camera Execution (Shots 1-12) & Proximity Shake
        // ──────────────────────────────────────────────────────────────────────────

        private void ApplyActiveStationCamera2D(float dt)
        {
            int idx = (int)_activeMode - 1;
            if (idx < 0 || idx >= _stations.Length) return;

            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            bool useVerticalSafe = allowPromoVerticalSafeFraming && profile.verticalSafeFraming;

            BroadcastStation station = _stations[idx];
            TrackedCar targetCar = ResolveTargetCarForShot(_activeMode);
            Vector3 camPos = station.BasePosition;
            Quaternion camRot;
            float desiredFov = station.FieldOfView;
            float desiredNearClip = _defaultCameraNearClip;

            // In verticalSafeFraming (9:16 Shorts), center tightly on target car rather than wide pack blend
            bool blendPack = !useVerticalSafe && (_activeMode == CameraMode.ApexBlimpCrane || _activeMode == CameraMode.InfieldCornerPan);
            Vector3 primaryFocus = GetPrimaryCarFocusPoint(targetCar, blendPack);

            switch (_activeMode)
            {
                case CameraMode.ApexBlimpCrane:
                {
                    Vector3 apexFocus = useVerticalSafe && targetCar != null
                        ? primaryFocus
                        : Vector3.Lerp(station.AimTarget, primaryFocus, _activeCarCount > 0 ? 0.42f : 0f);
                    Vector3 dir = apexFocus - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = Vector3.down - station.OutwardNormal;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);

                    Vector3 euler = targetRot.eulerAngles;
                    float pitch = NormalizePitch(euler.x);
                    euler.x = Mathf.Clamp(pitch, 45f, 72f);
                    euler.z = 0f;
                    targetRot = Quaternion.Euler(euler);

                    camRot = DampRotation(targetRot, 4.5f, dt);
                    break;
                }

                case CameraMode.FenceWhipFlyBy:
                {
                    Vector3 upstreamTarget = station.AimTarget;
                    if (targetCar != null)
                    {
                        Vector3 carPos = targetCar.Transform.position + Vector3.up * 0.05f;
                        float distToLens = Vector3.Distance(carPos, camPos);
                        float along = Vector3.Dot(carPos - camPos, station.Tangent);

                        if (!_fenceWhipTriggered && (distToLens <= fenceWhipTriggerRadiusMeters || (along > 0.02f && distToLens < 0.9f)))
                        {
                            _fenceWhipTriggered = true;
                        }

                        Vector3 aimPoint = (_fenceWhipTriggered || useVerticalSafe)
                            ? carPos
                            : Vector3.Lerp(upstreamTarget, carPos, 0.72f);

                        Vector3 dir = aimPoint - camPos;
                        if (dir.sqrMagnitude < 0.0001f) dir = -station.Tangent;
                        Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                        float sharpness = _fenceWhipTriggered ? 20f : 7f;
                        camRot = DampRotation(targetRot, sharpness, dt);
                    }
                    else
                    {
                        Vector3 dir = upstreamTarget - camPos;
                        camRot = dir.sqrMagnitude > 0.0001f
                            ? Quaternion.LookRotation(dir.normalized, Vector3.up)
                            : Quaternion.LookRotation(-station.Tangent, Vector3.up);
                        _currentStationRot = camRot;
                        _hasStationRot = true;
                    }
                    break;
                }

                case CameraMode.SaferWallRailDolly:
                {
                    if (targetCar != null && !_railDollyLocked)
                    {
                        Vector3 carPos = targetCar.Transform.position;
                        Vector3 railVec = station.RailEnd - station.RailStart;
                        float railLen = Mathf.Max(0.01f, railVec.magnitude);
                        float proj = Vector3.Dot(carPos - station.RailStart, railVec / railLen);
                        float normalizedAlongRail = Mathf.Clamp01((proj + 0.35f) / (railLen + 0.35f));

                        if (normalizedAlongRail > _railDollyProgress)
                        {
                            float alpha = 1f - Mathf.Exp(-7.5f * dt);
                            _railDollyProgress = Mathf.Lerp(_railDollyProgress, normalizedAlongRail, alpha);
                        }

                        if (_railDollyProgress >= 0.96f || proj > railLen + 0.05f)
                        {
                            _railDollyProgress = 1f;
                            _railDollyLocked = true;
                        }
                    }

                    camPos = Vector3.Lerp(station.RailStart, station.RailEnd, _railDollyProgress);

                    if (!_railDollyLocked || !_hasStationRot)
                    {
                        Vector3 aimTarget = targetCar != null
                            ? targetCar.Transform.position + Vector3.up * 0.05f
                            : station.AimTarget;
                        Vector3 dir = aimTarget - camPos;
                        if (dir.sqrMagnitude < 0.0001f) dir = station.Tangent;
                        Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                        camRot = DampRotation(targetRot, 9f, dt);
                    }
                    else
                    {
                        camRot = _currentStationRot;
                    }
                    break;
                }

                case CameraMode.ApronGopherCam:
                {
                    desiredNearClip = 0.01f;
                    Vector3 flatAcross = station.AimTarget - camPos;
                    flatAcross.y = 0f;
                    if (flatAcross.sqrMagnitude < 0.0001f) flatAcross = station.OutwardNormal;
                    Quaternion yawRot = Quaternion.LookRotation(flatAcross.normalized, Vector3.up);
                    camRot = yawRot * Quaternion.Euler(-gopherUpwardPitchDegrees, 0f, 0f);
                    _currentStationRot = camRot;
                    _hasStationRot = true;
                    break;
                }

                case CameraMode.StartFinishSniper:
                {
                    Vector3 aimPt = useVerticalSafe && targetCar != null ? primaryFocus : station.AimTarget;
                    Vector3 dir = aimPt - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = -station.Tangent;
                    camRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    _currentStationRot = camRot;
                    _hasStationRot = true;
                    break;
                }

                case CameraMode.InfieldCornerPan:
                {
                    Vector3 aimTarget = _activeCarCount > 0 ? primaryFocus : station.AimTarget;
                    Vector3 dir = aimTarget - camPos;
                    if (dir.sqrMagnitude < 0.0001f) dir = station.OutwardNormal;
                    Quaternion targetRot = Quaternion.LookRotation(dir.normalized, Vector3.up);
                    camRot = DampRotation(targetRot, 6.5f, dt);
                    break;
                }

                // ── Shot 7: RoofCam (Onboard)
                case CameraMode.RoofCam:
                {
                    desiredNearClip = 0.01f;
                    desiredFov = roofCamFov;
                    if (targetCar != null && targetCar.Transform != null)
                    {
                        Quaternion carBasis = GetCarHorizontalBasis(targetCar);
                        camPos = targetCar.Transform.position + (carBasis * new Vector3(0f, roofCamHeightMeters, 0f));
                        // Positive X pitch tilts camera downward by roofCamDownPitchDegrees (-4 deg elevation)
                        camRot = carBasis * Quaternion.Euler(roofCamDownPitchDegrees, 0f, 0f);
                    }
                    else
                    {
                        camPos = _startLineMidWorld + Vector3.up * 0.25f;
                        camRot = Quaternion.LookRotation(_startLineForwardWorld, Vector3.up);
                    }
                    _currentStationRot = camRot;
                    _hasStationRot = true;
                    break;
                }

                // ── Shot 8: RearBumperTailgate (Onboard)
                case CameraMode.RearBumperTailgate:
                {
                    desiredNearClip = 0.01f;
                    desiredFov = rearBumperFov;
                    TrackedCar hostCar = _leadCar ?? targetCar;
                    if (hostCar != null && hostCar.Transform != null)
                    {
                        Quaternion carBasis = GetCarHorizontalBasis(hostCar);
                        Vector3 carFwd = carBasis * Vector3.forward;
                        camPos = hostCar.Transform.position + (carBasis * rearBumperLocalOffset);
                        camRot = Quaternion.LookRotation(-carFwd, Vector3.up);
                    }
                    else
                    {
                        camPos = _startLineMidWorld + Vector3.up * 0.15f;
                        camRot = Quaternion.LookRotation(-_startLineForwardWorld, Vector3.up);
                    }
                    _currentStationRot = camRot;
                    _hasStationRot = true;
                    break;
                }

                // ── Shot 9: SplitterNoseCam (Onboard)
                case CameraMode.SplitterNoseCam:
                {
                    desiredNearClip = 0.01f;
                    desiredFov = splitterNoseFov;
                    TrackedCar chaseCar = targetCar ?? _leadCar;
                    if (chaseCar != null && chaseCar.Transform != null)
                    {
                        Quaternion carBasis = GetCarHorizontalBasis(chaseCar);
                        Vector3 carFwd = carBasis * Vector3.forward;
                        camPos = chaseCar.Transform.position + (carBasis * splitterNoseLocalOffset);

                        TrackedCar carAhead = FindCarAheadOf(chaseCar);
                        if (carAhead != null && carAhead.Transform != null)
                        {
                            Vector3 toAhead = (carAhead.Transform.position + Vector3.up * 0.04f) - camPos;
                            // Only angle toward car ahead if it is within forward hemisphere; otherwise look straight ahead
                            if (toAhead.sqrMagnitude > 0.001f && Vector3.Dot(toAhead.normalized, carFwd) > 0.45f)
                            {
                                camRot = DampRotation(Quaternion.LookRotation(toAhead.normalized, Vector3.up), 12f, dt);
                            }
                            else
                            {
                                camRot = Quaternion.LookRotation(carFwd, Vector3.up);
                            }
                        }
                        else
                        {
                            camRot = Quaternion.LookRotation(carFwd, Vector3.up);
                        }
                    }
                    else
                    {
                        camPos = _startLineMidWorld + Vector3.up * 0.12f;
                        camRot = Quaternion.LookRotation(_startLineForwardWorld, Vector3.up);
                    }
                    break;
                }

                // ── Shot 10: BackstretchCableCam (Elevated)
                case CameraMode.BackstretchCableCam:
                {
                    desiredFov = cableCamFov;
                    Vector3 railVec = station.RailEnd - station.RailStart;
                    float railLen = Mathf.Max(0.10f, railVec.magnitude);
                    Vector3 railDir = railVec / railLen;

                    if (!_cableCamInitialized)
                    {
                        _cableCamInitialized = true;
                        if (targetCar != null && targetCar.Transform != null)
                        {
                            float proj = Vector3.Dot(targetCar.Transform.position - station.RailStart, railDir);
                            _cableCamDistanceAlong = Mathf.Clamp(proj, 0f, railLen);
                        }
                        else
                        {
                            _cableCamDistanceAlong = 0f;
                        }
                    }
                    else
                    {
                        float carSpeed = targetCar != null ? Mathf.Max(0.35f, targetCar.Speed) : 0.85f;
                        float glideSpeed = carSpeed * cableCamSpeedMultiplier;
                        _cableCamDistanceAlong = Mathf.Clamp(_cableCamDistanceAlong + glideSpeed * dt, 0f, railLen);
                    }

                    camPos = station.RailStart + (railDir * _cableCamDistanceAlong);

                    Vector3 aimTarget = targetCar != null && targetCar.Transform != null
                        ? targetCar.Transform.position + Vector3.up * 0.05f
                        : station.AimTarget;
                    Vector3 lookDir = aimTarget - camPos;
                    if (lookDir.sqrMagnitude < 0.0001f) lookDir = -station.OutwardNormal;
                    camRot = DampRotation(Quaternion.LookRotation(lookDir.normalized, Vector3.up), 7.5f, dt);
                    break;
                }

                // ── Shot 11: SideBySideBattleZoom (TrackingPan)
                case CameraMode.SideBySideBattleZoom:
                {
                    camPos = _innerCentroidWorld + Vector3.up * battleZoomHeightMeters;
                    Vector3 aimPt;
                    float targetAutoFov = 0.5f * (battleZoomMinFov + battleZoomMaxFov);

                    if (_closestPairA != null && _closestPairB != null && _closestPairA.Transform != null && _closestPairB.Transform != null)
                    {
                        Vector3 posA = _closestPairA.Transform.position + Vector3.up * 0.05f;
                        Vector3 posB = _closestPairB.Transform.position + Vector3.up * 0.05f;
                        aimPt = (posA + posB) * 0.5f;

                        Vector3 dirA = (posA - camPos).normalized;
                        Vector3 dirB = (posB - camPos).normalized;
                        float angularSepDeg = Vector3.Angle(dirA, dirB);
                        // Add framing margin around both cars and clamp strictly within [24f, 36f]
                        targetAutoFov = Mathf.Clamp(angularSepDeg * 1.45f + 10f, battleZoomMinFov, battleZoomMaxFov);
                    }
                    else if (targetCar != null && targetCar.Transform != null)
                    {
                        aimPt = targetCar.Transform.position + Vector3.up * 0.05f;
                        targetAutoFov = battleZoomMinFov + 4f;
                    }
                    else
                    {
                        aimPt = station.AimTarget;
                    }

                    float fovAlpha = 1f - Mathf.Exp(-6f * dt);
                    _battleZoomCurrentFov = Mathf.Lerp(_battleZoomCurrentFov, targetAutoFov, fovAlpha);
                    desiredFov = Mathf.Clamp(_battleZoomCurrentFov, battleZoomMinFov, battleZoomMaxFov);

                    Vector3 lookDir = aimPt - camPos;
                    if (lookDir.sqrMagnitude < 0.0001f) lookDir = Vector3.forward;
                    camRot = DampRotation(Quaternion.LookRotation(lookDir.normalized, Vector3.up), 8.5f, dt);
                    break;
                }

                // ── Shot 12: MegalodonHero (HeroClose)
                case CameraMode.MegalodonHero:
                default:
                {
                    desiredNearClip = 0.01f;
                    desiredFov = megalodonHeroFov;
                    ComputeMegalodonHeroPose(targetCar ?? _leadCar, dt, out camPos, out camRot);
                    break;
                }
            }

            // Apply optional 9:16 verticalSafeFraming FOV tightening in Promo_Shorts_Reel (2D only, NEVER XR)
            if (useVerticalSafe)
            {
                float mult = Mathf.Clamp(profile.verticalFovMultiplier, 0.5f, 1.0f);
                desiredFov = Mathf.Clamp(desiredFov * mult, 16f, 95f);
            }

            Vector3 shakeOffset = Vector3.zero;
            if (station.SupportsProximityShake && profile.shakeMultiplier > 0.001f)
            {
                CheckProximityShakeTrigger(camPos);
                shakeOffset = EvaluateProximityShake(dt) * profile.shakeMultiplier;
            }
            else
            {
                _shakeRemaining = 0f;
            }

            Apply2DCameraPose(camPos + shakeOffset, camRot, desiredFov, desiredNearClip);
        }

        private void ApplyMegalodonHeroBeat2D(float dt)
        {
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            bool useVerticalSafe = allowPromoVerticalSafeFraming && profile.verticalSafeFraming;
            ComputeMegalodonHeroPose(_leadCar, dt, out Vector3 camPos, out Quaternion camRot);
            float fov = useVerticalSafe
                ? Mathf.Clamp(megalodonHeroFov * Mathf.Clamp(profile.verticalFovMultiplier, 0.5f, 1.0f), 16f, 95f)
                : megalodonHeroFov;
            Apply2DCameraPose(camPos, camRot, fov, 0.01f);
        }

        private void ComputeMegalodonHeroPose(TrackedCar car, float dt, out Vector3 camPos, out Quaternion camRot)
        {
            _megalodonOrbitAngleDeg = (_megalodonOrbitAngleDeg + megalodonHeroOrbitSpeedDegPerSec * dt) % 360f;
            Vector3 pivot = car != null && car.Transform != null
                ? car.Transform.position
                : _startLineMidWorld;

            float rad = _megalodonOrbitAngleDeg * Mathf.Deg2Rad;
            camPos = new Vector3(
                pivot.x + Mathf.Cos(rad) * megalodonHeroRadiusMeters,
                Mathf.Max(_trackFloorY, pivot.y) + megalodonHeroHeightMeters,
                pivot.z + Mathf.Sin(rad) * megalodonHeroRadiusMeters);

            Vector3 lookTarget = pivot + Vector3.up * 0.055f;
            Vector3 lookDir = lookTarget - camPos;
            camRot = lookDir.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(lookDir.normalized, Vector3.up)
                : Quaternion.identity;
        }

        private Quaternion GetCarHorizontalBasis(TrackedCar car)
        {
            Vector3 fwd = car.SmoothedForward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.0001f && car.Transform != null)
            {
                fwd = car.Transform.forward;
                fwd.y = 0f;
            }
            if (fwd.sqrMagnitude < 0.0001f) fwd = _startLineForwardWorld;
            return Quaternion.LookRotation(fwd.normalized, Vector3.up);
        }

        private TrackedCar FindCarAheadOf(TrackedCar sourceCar)
        {
            if (sourceCar == null || _activeCarsBuffer.Count < 2 || _outerPerimeter <= 0.01f) return null;

            TrackedCar bestAhead = null;
            float bestArcDist = float.MaxValue;
            for (int i = 0; i < _activeCarsBuffer.Count; i++)
            {
                TrackedCar candidate = _activeCarsBuffer[i];
                if (candidate == null || candidate == sourceCar || candidate.Transform == null) continue;

                float ahead = ComputeForwardArcDistance(sourceCar.TrackArcS, candidate.TrackArcS);
                if (ahead > 0.02f && ahead < bestArcDist)
                {
                    bestArcDist = ahead;
                    bestAhead = candidate;
                }
            }
            return bestAhead;
        }

        private void ApplyPostRacePodiumOrbit2D(float dt)
        {
            _podiumOrbitAngleDeg = (_podiumOrbitAngleDeg + podiumOrbitSpeedDegPerSec * dt) % 360f;
            Vector3 pivot = _leadCar != null
                ? Vector3.Lerp(_startLineMidWorld, _leadCar.Transform.position, 0.5f)
                : _startLineMidWorld;
            pivot.y = _trackFloorY + 0.08f;

            float rad = _podiumOrbitAngleDeg * Mathf.Deg2Rad;
            Vector3 camPos = new Vector3(
                pivot.x + Mathf.Cos(rad) * podiumOrbitRadiusMeters,
                _trackFloorY + podiumOrbitHeightMeters,
                pivot.z + Mathf.Sin(rad) * podiumOrbitRadiusMeters);

            Vector3 lookDir = pivot - camPos;
            Quaternion camRot = lookDir.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(lookDir.normalized, Vector3.up)
                : Quaternion.identity;

            Apply2DCameraPose(camPos, camRot, podiumOrbitFov, _defaultCameraNearClip);
        }

        private void ApplyFreeOrbitCamera2D(float dt)
        {
            bool pointerOverUi = EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();
            bool dragged = false;

            if (Mouse.current != null && !pointerOverUi)
            {
                if (Mouse.current.leftButton.isPressed || Mouse.current.rightButton.isPressed)
                {
                    Vector2 delta = Mouse.current.delta.ReadValue();
                    _freeOrbitYawDeg += delta.x * 0.28f;
                    _freeOrbitPitchDeg = Mathf.Clamp(_freeOrbitPitchDeg - delta.y * 0.22f, 8f, 82f);
                    dragged = true;
                }

                float scrollY = Mouse.current.scroll.ReadValue().y;
                if (Mathf.Abs(scrollY) > 0.01f)
                {
                    _freeOrbitDistanceMeters = Mathf.Clamp(
                        _freeOrbitDistanceMeters - scrollY * 0.0025f,
                        1.0f,
                        Mathf.Max(5.5f, _trackBoundingRadius * 3.2f));
                }
            }

            if (Keyboard.current != null && !IsTextInputFocused())
            {
                float yawInput = 0f;
                if (Keyboard.current.leftArrowKey.isPressed) yawInput -= 1f;
                if (Keyboard.current.rightArrowKey.isPressed) yawInput += 1f;
                if (Mathf.Abs(yawInput) > 0.01f)
                {
                    _freeOrbitYawDeg += yawInput * 55f * dt;
                    dragged = true;
                }
            }

            if (!dragged)
            {
                _freeOrbitYawDeg = (_freeOrbitYawDeg + 6f * dt) % 360f;
            }

            Vector3 pivot = _trackCenterWorld;
            pivot.y = _trackFloorY + 0.06f;

            Quaternion orbitRot = Quaternion.Euler(_freeOrbitPitchDeg, _freeOrbitYawDeg, 0f);
            Vector3 camPos = pivot - (orbitRot * Vector3.forward * _freeOrbitDistanceMeters);
            camPos.y = Mathf.Max(_trackFloorY + 0.15f, camPos.y);

            Vector3 lookDir = pivot - camPos;
            Quaternion camRot = lookDir.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(lookDir.normalized, Vector3.up)
                : orbitRot;

            Apply2DCameraPose(camPos, camRot, freeOrbitFov, _defaultCameraNearClip);
        }

        private void Apply2DCameraPose(Vector3 worldPos, Quaternion worldRot, float fov, float nearClip)
        {
            // Hard safety lock: NEVER execute 2D camera pose/FOV writes while immersive XR is active
            if (targetCamera == null || _isImmersiveXrActive) return;

            targetCamera.transform.position = worldPos;
            targetCamera.transform.rotation = worldRot;
            targetCamera.fieldOfView = fov;
            targetCamera.nearClipPlane = nearClip;
        }

        private Quaternion DampRotation(Quaternion targetRot, float sharpness, float dt)
        {
            if (!_hasStationRot)
            {
                _currentStationRot = targetRot;
                _hasStationRot = true;
                return targetRot;
            }

            float alpha = 1f - Mathf.Exp(-sharpness * dt);
            _currentStationRot = Quaternion.Slerp(_currentStationRot, targetRot, alpha);
            return _currentStationRot;
        }

        private void CheckProximityShakeTrigger(Vector3 lensWorldPos)
        {
            if (_isImmersiveXrActive) return;

            float now = Time.unscaledTime;
            float radiusSq = proximityShakeRadiusMeters * proximityShakeRadiusMeters;

            for (int i = 0; i < _trackedCars.Count; i++)
            {
                TrackedCar car = _trackedCars[i];
                if (car == null || car.Transform == null || car.Speed < 0.12f) continue;

                float distSq = (car.Transform.position - lensWorldPos).sqrMagnitude;
                if (distSq <= radiusSq && (now - car.LastShakeTriggerTime) > 0.55f)
                {
                    car.LastShakeTriggerTime = now;
                    _shakeRemaining = proximityShakeDecaySeconds;
                }
            }
        }

        private Vector3 EvaluateProximityShake(float dt)
        {
            if (_isImmersiveXrActive || _shakeRemaining <= 0f || proximityShakeAmplitudeMeters <= 0f)
            {
                _shakeRemaining = 0f;
                return Vector3.zero;
            }

            _shakeRemaining = Mathf.Max(0f, _shakeRemaining - dt);
            float normalized = proximityShakeDecaySeconds > 0.001f
                ? (_shakeRemaining / proximityShakeDecaySeconds)
                : 0f;
            float envelope = normalized * normalized;
            float t = Time.unscaledTime * proximityShakeFrequencyHz;

            float ox = (Mathf.PerlinNoise(_shakeSeedX, t) - 0.5f) * 2f;
            float oy = (Mathf.PerlinNoise(_shakeSeedY, t * 1.13f) - 0.5f) * 2f;
            float oz = (Mathf.PerlinNoise(_shakeSeedZ, t * 0.91f) - 0.5f) * 2f;

            return new Vector3(ox, oy, oz) * (proximityShakeAmplitudeMeters * envelope);
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Track Geometry Parsing: 12 2D Stations + 4 Stationary XR Spectator Perches
        // ──────────────────────────────────────────────────────────────────────────

        private void TryBuildStationsFromTrackGeometry()
        {
            if (trackVisualsManager == null || !trackVisualsManager.trackIsRendered)
            {
                return;
            }

            TrackDefinition def = trackVisualsManager.m_trackDefinition;
            if (def == null
                || def.OuterBoundary == null || def.OuterBoundary.Length < 3
                || def.InnerBoundary == null || def.InnerBoundary.Length < 3
                || def.StartLine == null || def.StartLine.Length < 2)
            {
                return;
            }

            Transform basis = ResolveTrackTransformBasis();
            if (basis == null) return;

            _outerSamples = BuildClosedLoopSamples(def.OuterBoundary, basis, out _outerPerimeter, out Vector3 outerCentroid);
            _innerSamples = BuildClosedLoopSamples(def.InnerBoundary, basis, out _innerPerimeter, out Vector3 innerCentroid);

            if (_outerSamples == null || _outerSamples.Length < 3 || _innerSamples == null || _innerSamples.Length < 3)
            {
                return;
            }

            _innerCentroidWorld = innerCentroid;
            _trackCenterWorld = (outerCentroid + innerCentroid) * 0.5f;
            _trackFloorY = _outerSamples[0].Position.y;
            _innerCentroidWorld.y = _trackFloorY;

            float maxRadiusSq = 0.25f;
            for (int i = 0; i < _outerSamples.Length; i++)
            {
                Vector3 d = _outerSamples[i].Position - _trackCenterWorld;
                d.y = 0f;
                if (d.sqrMagnitude > maxRadiusSq) maxRadiusSq = d.sqrMagnitude;
            }
            _trackBoundingRadius = Mathf.Sqrt(maxRadiusSq);
            _freeOrbitDistanceMeters = Mathf.Clamp(_trackBoundingRadius * 1.45f, 1.8f, 4.5f);

            Vector3 s0 = TransformTrackPoint2D(def.StartLine[0], basis);
            Vector3 s1 = TransformTrackPoint2D(def.StartLine[1], basis);
            _startLineMidWorld = (s0 + s1) * 0.5f;
            Vector3 slDir = s1 - s0;
            slDir.y = 0f;
            _startLineDirWorld = slDir.sqrMagnitude > 0.0001f ? slDir.normalized : Vector3.right;

            Vector3 slFwd = Vector3.Cross(Vector3.up, _startLineDirWorld);
            _startLineForwardWorld = slFwd.sqrMagnitude > 0.0001f ? slFwd.normalized : Vector3.forward;

            int startOuterIdx = FindNearestSampleIndex(_outerSamples, _startLineMidWorld);
            _startLineOuterArcS = _outerSamples[startOuterIdx].ArcLength;
            float alignDot = Vector3.Dot(_outerSamples[startOuterIdx].Tangent, _startLineForwardWorld);
            _drivingSign = alignDot >= 0f ? 1 : -1;

            RebuildBroadcastStationsAndXrPerches();
            _stationsBuilt = true;

            Debug.Log(
                $"[NascarBroadcastDirector] Built 12 2D NASCAR shots + 4 XR Spectator Perches " +
                $"(outerPts={_outerSamples.Length}, innerPts={_innerSamples.Length}, perimeter={_outerPerimeter:F2}m, drivingSign={_drivingSign}, scheme={activeScheme}).");
        }

        private void RebuildBroadcastStationsAndXrPerches()
        {
            if (_outerSamples == null || _innerSamples == null) return;

            float minSpacing = Mathf.Max(0.4f, _outerPerimeter * 0.14f);

            // ── Station 5: StartFinishSniper
            float sniperArcS = PositiveMod(_startLineOuterArcS + (_drivingSign * startFinishPastLineMeters), _outerPerimeter);
            TrackSample sniperSample = SampleLoopAtArcLength(_outerSamples, _outerPerimeter, sniperArcS);
            Vector3 sniperDriveTangent = sniperSample.Tangent * _drivingSign;
            Vector3 sniperPos = sniperSample.Position
                + (sniperSample.OutwardNormal * startFinishOutsideOffsetMeters)
                + (Vector3.up * startFinishHeightMeters);
            Vector3 sniperAim = _startLineMidWorld + (Vector3.up * 0.06f);

            // ── Station 1: ApexBlimpCrane
            int apexIdx = FindHighestCurvatureIndex(_outerSamples, avoidArcS: -1f, avoidRadius: 0f);
            TrackSample apexSample = _outerSamples[apexIdx];
            Vector3 apexPos = apexSample.Position + (Vector3.up * apexBlimpHeightMeters);
            Vector3 apexAim = Vector3.Lerp(apexSample.Position, _trackCenterWorld, 0.35f) + (Vector3.up * 0.04f);

            // ── Station 2: FenceWhipFlyBy (Backstretch straight)
            int straightIdx = FindBestStraightIndex(_outerSamples, _outerPerimeter, _startLineOuterArcS, minSpacing);
            TrackSample straightSample = _outerSamples[straightIdx];
            Vector3 straightDriveTangent = straightSample.Tangent * _drivingSign;
            Vector3 fencePos = straightSample.Position
                + (straightSample.OutwardNormal * fenceWhipOutsideOffsetMeters)
                + (Vector3.up * fenceWhipHeightMeters);
            Vector3 fenceUpstreamAim = straightSample.Position
                - (straightDriveTangent * 1.15f)
                + (straightSample.InwardNormal * 0.22f)
                + (Vector3.up * 0.05f);

            // ── Station 3: SaferWallRailDolly
            int turnCornerIdx = FindHighestCurvatureIndex(_outerSamples, avoidArcS: apexSample.ArcLength, avoidRadius: minSpacing);
            if (turnCornerIdx < 0) turnCornerIdx = apexIdx;
            float turnEntryArcS = PositiveMod(_outerSamples[turnCornerIdx].ArcLength - (_drivingSign * 0.45f), _outerPerimeter);
            TrackSample railSample = SampleLoopAtArcLength(_outerSamples, _outerPerimeter, turnEntryArcS);
            Vector3 railDriveTangent = railSample.Tangent * _drivingSign;
            Vector3 railCenter = railSample.Position
                + (railSample.OutwardNormal * railDollyOutsideOffsetMeters)
                + (Vector3.up * railDollyHeightMeters);
            float halfTravel = railDollyTravelMeters * 0.5f;
            Vector3 railStart = railCenter - (railDriveTangent * halfTravel);
            Vector3 railEnd = railCenter + (railDriveTangent * halfTravel);
            Vector3 railAim = railSample.Position + (railSample.InwardNormal * 0.25f) + (Vector3.up * 0.05f);

            // ── Station 6: InfieldCornerPan
            int infieldCornerIdx = FindHighestCurvatureIndex(_innerSamples, avoidArcS: -1f, avoidRadius: 0f);
            TrackSample infieldSample = _innerSamples[infieldCornerIdx];
            float distToCenter = Vector3.Distance(
                new Vector3(infieldSample.Position.x, 0f, infieldSample.Position.z),
                new Vector3(_trackCenterWorld.x, 0f, _trackCenterWorld.z));
            float safeInfieldOffset = Mathf.Min(infieldInsideOffsetMeters, Mathf.Max(0.08f, distToCenter * 0.85f));
            Vector3 infieldPos = infieldSample.Position
                + (infieldSample.InwardNormal * safeInfieldOffset)
                + (Vector3.up * infieldHeightMeters);
            int infieldOuterMatch = FindNearestSampleIndex(_outerSamples, infieldSample.Position);
            Vector3 infieldAim = Vector3.Lerp(infieldSample.Position, _outerSamples[infieldOuterMatch].Position, 0.5f) + (Vector3.up * 0.05f);

            // ── Station 4: ApronGopherCam
            int gopherIdx = FindWellSpacedInnerIndex(_innerSamples, _innerPerimeter, infieldSample.ArcLength, _outerSamples[straightIdx].Position);
            TrackSample gopherSample = _innerSamples[gopherIdx];
            Vector3 gopherPos = gopherSample.Position + (gopherSample.InwardNormal * gopherInsideOffsetMeters);
            gopherPos.y = _trackFloorY + gopherHeightMeters;
            int gopherOuterMatch = FindNearestSampleIndex(_outerSamples, gopherSample.Position);
            Vector3 gopherDriveTangent = _outerSamples[gopherOuterMatch].Tangent * _drivingSign;
            Vector3 gopherAcross = _outerSamples[gopherOuterMatch].Position - gopherSample.Position;
            gopherAcross.y = 0f;
            Vector3 gopherAcrossDir = gopherAcross.sqrMagnitude > 0.0001f ? gopherAcross.normalized : gopherSample.OutwardNormal;
            Vector3 gopherAim = gopherPos + (gopherAcrossDir * 0.65f) - (gopherDriveTangent * 0.35f);

            // ── Station 10: BackstretchCableCam (longest straight segment of OuterBoundary)
            FindLongestStraightSegment(
                _outerSamples,
                _outerPerimeter,
                _drivingSign,
                straightSample,
                out Vector3 cableStart,
                out Vector3 cableEnd,
                out Vector3 cableMid,
                out Vector3 cableDriveTangent,
                out Vector3 cableOutwardNormal,
                out float cableStartArcS);
            Vector3 cableAim = cableMid - (cableOutwardNormal * (cableCamOutsideOffsetMeters + 0.30f));
            cableAim.y = _trackFloorY + 0.05f;

            // Populate 12 2D broadcast shots (index 0..11 => CameraMode 1..12)
            _stations[0] = new BroadcastStation
            {
                Mode = CameraMode.ApexBlimpCrane,
                Category = ShotCategory.Elevated,
                DisplayName = "APEX BLIMP CRANE",
                ShortLabel = "[1] Blimp",
                BasePosition = apexPos,
                Tangent = apexSample.Tangent * _drivingSign,
                OutwardNormal = apexSample.OutwardNormal,
                AimTarget = apexAim,
                FieldOfView = apexBlimpFov,
                TrackArcS = apexSample.ArcLength,
                SupportsProximityShake = false
            };

            _stations[1] = new BroadcastStation
            {
                Mode = CameraMode.FenceWhipFlyBy,
                Category = ShotCategory.BarrierFlyBy,
                DisplayName = "FENCE WHIP FLY-BY",
                ShortLabel = "[2] Fence",
                BasePosition = fencePos,
                Tangent = straightDriveTangent,
                OutwardNormal = straightSample.OutwardNormal,
                AimTarget = fenceUpstreamAim,
                FieldOfView = fenceWhipFov,
                TrackArcS = straightSample.ArcLength,
                SupportsProximityShake = true
            };

            _stations[2] = new BroadcastStation
            {
                Mode = CameraMode.SaferWallRailDolly,
                Category = ShotCategory.BarrierFlyBy,
                DisplayName = "SAFER WALL RAIL DOLLY",
                ShortLabel = "[3] Rail",
                BasePosition = railCenter,
                Tangent = railDriveTangent,
                OutwardNormal = railSample.OutwardNormal,
                AimTarget = railAim,
                FieldOfView = railDollyFov,
                TrackArcS = railSample.ArcLength,
                SupportsProximityShake = false,
                RailStart = railStart,
                RailEnd = railEnd
            };

            _stations[3] = new BroadcastStation
            {
                Mode = CameraMode.ApronGopherCam,
                Category = ShotCategory.BarrierFlyBy,
                DisplayName = "APRON GOPHER CAM",
                ShortLabel = "[4] Gopher",
                BasePosition = gopherPos,
                Tangent = gopherDriveTangent,
                OutwardNormal = gopherAcrossDir,
                AimTarget = gopherAim,
                FieldOfView = gopherFov,
                TrackArcS = _outerSamples[gopherOuterMatch].ArcLength,
                SupportsProximityShake = true
            };

            _stations[4] = new BroadcastStation
            {
                Mode = CameraMode.StartFinishSniper,
                Category = ShotCategory.TrackingPan,
                DisplayName = "START/FINISH SNIPER",
                ShortLabel = "[5] Finish",
                BasePosition = sniperPos,
                Tangent = sniperDriveTangent,
                OutwardNormal = sniperSample.OutwardNormal,
                AimTarget = sniperAim,
                FieldOfView = startFinishFov,
                TrackArcS = sniperSample.ArcLength,
                SupportsProximityShake = true
            };

            _stations[5] = new BroadcastStation
            {
                Mode = CameraMode.InfieldCornerPan,
                Category = ShotCategory.TrackingPan,
                DisplayName = "INFIELD CORNER PAN",
                ShortLabel = "[6] Infield",
                BasePosition = infieldPos,
                Tangent = _outerSamples[infieldOuterMatch].Tangent * _drivingSign,
                OutwardNormal = infieldSample.OutwardNormal,
                AimTarget = infieldAim,
                FieldOfView = infieldFov,
                TrackArcS = _outerSamples[infieldOuterMatch].ArcLength,
                SupportsProximityShake = false
            };

            _stations[6] = new BroadcastStation
            {
                Mode = CameraMode.RoofCam,
                Category = ShotCategory.Onboard,
                DisplayName = "ROOF CAM ONBOARD",
                ShortLabel = "[7] Roof",
                BasePosition = _startLineMidWorld + Vector3.up * roofCamHeightMeters,
                Tangent = _startLineForwardWorld,
                OutwardNormal = Vector3.right,
                AimTarget = _startLineMidWorld + _startLineForwardWorld,
                FieldOfView = roofCamFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = false
            };

            _stations[7] = new BroadcastStation
            {
                Mode = CameraMode.RearBumperTailgate,
                Category = ShotCategory.Onboard,
                DisplayName = "REAR BUMPER TAILGATE",
                ShortLabel = "[8] Bumper",
                BasePosition = _startLineMidWorld + Vector3.up * rearBumperLocalOffset.y,
                Tangent = -_startLineForwardWorld,
                OutwardNormal = Vector3.right,
                AimTarget = _startLineMidWorld - _startLineForwardWorld,
                FieldOfView = rearBumperFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = false
            };

            _stations[8] = new BroadcastStation
            {
                Mode = CameraMode.SplitterNoseCam,
                Category = ShotCategory.Onboard,
                DisplayName = "SPLITTER NOSE CAM",
                ShortLabel = "[9] Nose",
                BasePosition = _startLineMidWorld + Vector3.up * splitterNoseLocalOffset.y,
                Tangent = _startLineForwardWorld,
                OutwardNormal = Vector3.right,
                AimTarget = _startLineMidWorld + _startLineForwardWorld,
                FieldOfView = splitterNoseFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = false
            };

            _stations[9] = new BroadcastStation
            {
                Mode = CameraMode.BackstretchCableCam,
                Category = ShotCategory.Elevated,
                DisplayName = "BACKSTRETCH CABLE CAM",
                ShortLabel = "[0] Cable",
                BasePosition = cableMid,
                Tangent = cableDriveTangent,
                OutwardNormal = cableOutwardNormal,
                AimTarget = cableAim,
                FieldOfView = cableCamFov,
                TrackArcS = cableStartArcS,
                SupportsProximityShake = false,
                RailStart = cableStart,
                RailEnd = cableEnd
            };

            _stations[10] = new BroadcastStation
            {
                Mode = CameraMode.SideBySideBattleZoom,
                Category = ShotCategory.TrackingPan,
                DisplayName = "SIDE-BY-SIDE BATTLE ZOOM",
                ShortLabel = "[-] Battle",
                BasePosition = _innerCentroidWorld + Vector3.up * battleZoomHeightMeters,
                Tangent = _startLineForwardWorld,
                OutwardNormal = Vector3.forward,
                AimTarget = _startLineMidWorld + Vector3.up * 0.05f,
                FieldOfView = 0.5f * (battleZoomMinFov + battleZoomMaxFov),
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = false
            };

            _stations[11] = new BroadcastStation
            {
                Mode = CameraMode.MegalodonHero,
                Category = ShotCategory.HeroClose,
                DisplayName = "MEGALODON HERO ORBIT",
                ShortLabel = "[=] Hero",
                BasePosition = _startLineMidWorld + Vector3.up * megalodonHeroHeightMeters,
                Tangent = _startLineForwardWorld,
                OutwardNormal = Vector3.right,
                AimTarget = _startLineMidWorld + Vector3.up * 0.05f,
                FieldOfView = megalodonHeroFov,
                TrackArcS = _startLineOuterArcS,
                SupportsProximityShake = false
            };

            // ── Populate 4 Stationary XR Spectator Perches (comfortable eye-level trackside vantage points)
            Vector3 sfPerchPos = sniperSample.Position + (sniperSample.OutwardNormal * xrStartFinishWallOutwardOffset);
            sfPerchPos.y = _trackFloorY + xrStartFinishWallEyeHeight;
            Vector3 sfPerchLook = FlatDirection(_startLineMidWorld - sfPerchPos, -sniperDriveTangent);

            Vector3 apexPerchPos = apexSample.Position + (apexSample.OutwardNormal * xrTurnApexTowerOutwardOffset);
            apexPerchPos.y = _trackFloorY + xrTurnApexTowerEyeHeight;
            Vector3 apexPerchLook = FlatDirection(apexAim - apexPerchPos, apexSample.InwardNormal);

            float safeApronOffset = Mathf.Min(xrInfieldApronInwardOffset, Mathf.Max(0.08f, distToCenter * 0.75f));
            Vector3 apronPerchPos = gopherSample.Position + (gopherSample.InwardNormal * safeApronOffset);
            apronPerchPos.y = _trackFloorY + xrInfieldApronEyeHeight;
            Vector3 apronPerchLook = FlatDirection(gopherAcrossDir - (gopherDriveTangent * 0.25f), gopherSample.OutwardNormal);

            Vector3 backPerchPos = straightSample.Position + (straightSample.OutwardNormal * xrBackstretchOutwardOffset);
            backPerchPos.y = _trackFloorY + xrBackstretchEyeHeight;
            Vector3 backPerchLook = FlatDirection((straightSample.InwardNormal * 0.80f) - (straightDriveTangent * 0.55f), straightSample.InwardNormal);

            _xrPerches[0] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.StartFinishWallPerch,
                DisplayName = "START/FINISH WALL PERCH",
                ShortLabel = "[1] START WALL",
                EyeWorldPosition = sfPerchPos,
                LookDirectionXZ = sfPerchLook,
                Tangent = sniperDriveTangent,
                TrackArcS = sniperSample.ArcLength
            };

            _xrPerches[1] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.TurnApexTowerPerch,
                DisplayName = "TURN APEX TOWER PERCH",
                ShortLabel = "[2] APEX TOWER",
                EyeWorldPosition = apexPerchPos,
                LookDirectionXZ = apexPerchLook,
                Tangent = apexSample.Tangent * _drivingSign,
                TrackArcS = apexSample.ArcLength
            };

            _xrPerches[2] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.InfieldApronLowPerch,
                DisplayName = "INFIELD APRON LOW PERCH",
                ShortLabel = "[3] APRON LOW",
                EyeWorldPosition = apronPerchPos,
                LookDirectionXZ = apronPerchLook,
                Tangent = gopherDriveTangent,
                TrackArcS = _outerSamples[gopherOuterMatch].ArcLength
            };

            _xrPerches[3] = new SpectatorPerchData
            {
                Perch = XrSpectatorPerch.BackstretchBarrierPerch,
                DisplayName = "BACKSTRETCH BARRIER PERCH",
                ShortLabel = "[4] BACKSTRETCH",
                EyeWorldPosition = backPerchPos,
                LookDirectionXZ = backPerchLook,
                Tangent = straightDriveTangent,
                TrackArcS = straightSample.ArcLength
            };
        }

        private void FindLongestStraightSegment(
            TrackSample[] samples,
            float perimeter,
            int drivingSign,
            TrackSample fallbackSample,
            out Vector3 cableStart,
            out Vector3 cableEnd,
            out Vector3 cableMid,
            out Vector3 driveTangent,
            out Vector3 outwardNormal,
            out float startArcS)
        {
            int n = samples.Length;
            float curvatureThreshold = 0.55f; // radians/meter for straight-ish segments
            int bestRunStart = -1;
            float bestRunLen = 0f;
            int bestRunSteps = 0;

            for (int start = 0; start < n; start++)
            {
                if (samples[start].Curvature > curvatureThreshold) continue;

                float runLen = 0f;
                int steps = 0;
                for (int k = 0; k < n - 1; k++)
                {
                    int idx = (start + k) % n;
                    if (samples[idx].Curvature > curvatureThreshold) break;
                    int next = (idx + 1) % n;
                    runLen += Vector3.Distance(samples[idx].Position, samples[next].Position);
                    steps++;
                }

                if (runLen > bestRunLen && steps >= 1)
                {
                    bestRunLen = runLen;
                    bestRunStart = start;
                    bestRunSteps = steps;
                }
            }

            if (bestRunStart >= 0 && bestRunLen >= 0.45f)
            {
                int endIdx = (bestRunStart + bestRunSteps) % n;
                int midIdx = (bestRunStart + (bestRunSteps / 2)) % n;

                Vector3 p0 = samples[bestRunStart].Position + (samples[bestRunStart].OutwardNormal * cableCamOutsideOffsetMeters) + (Vector3.up * cableCamHeightMeters);
                Vector3 p1 = samples[endIdx].Position + (samples[endIdx].OutwardNormal * cableCamOutsideOffsetMeters) + (Vector3.up * cableCamHeightMeters);

                Vector3 segDir = (p1 - p0);
                segDir.y = 0f;
                Vector3 segDirNorm = segDir.sqrMagnitude > 0.0001f ? segDir.normalized : (samples[midIdx].Tangent * drivingSign);
                bool alignedWithDriving = Vector3.Dot(segDirNorm, samples[midIdx].Tangent * drivingSign) >= 0f;

                cableStart = alignedWithDriving ? p0 : p1;
                cableEnd = alignedWithDriving ? p1 : p0;
                cableMid = (cableStart + cableEnd) * 0.5f;
                driveTangent = (cableEnd - cableStart);
                driveTangent.y = 0f;
                driveTangent = driveTangent.sqrMagnitude > 0.0001f ? driveTangent.normalized : (samples[midIdx].Tangent * drivingSign);
                outwardNormal = samples[midIdx].OutwardNormal;
                startArcS = alignedWithDriving ? samples[bestRunStart].ArcLength : samples[endIdx].ArcLength;
                return;
            }

            // Fallback: build a generous cable-cam span centered on the best straight sample
            driveTangent = fallbackSample.Tangent * drivingSign;
            outwardNormal = fallbackSample.OutwardNormal;
            float spanHalf = Mathf.Clamp(perimeter * 0.14f, 0.55f, 1.50f);
            cableMid = fallbackSample.Position + (outwardNormal * cableCamOutsideOffsetMeters) + (Vector3.up * cableCamHeightMeters);
            cableStart = cableMid - (driveTangent * spanHalf);
            cableEnd = cableMid + (driveTangent * spanHalf);
            startArcS = PositiveMod(fallbackSample.ArcLength - (drivingSign * spanHalf), perimeter);
        }

        private static Vector3 FlatDirection(Vector3 v, Vector3 fallback)
        {
            v.y = 0f;
            if (v.sqrMagnitude > 0.0001f) return v.normalized;
            fallback.y = 0f;
            return fallback.sqrMagnitude > 0.0001f ? fallback.normalized : Vector3.forward;
        }

        private static TrackSample[] BuildClosedLoopSamples(
            Vector2[] boundary2D,
            Transform basis,
            out float totalPerimeter,
            out Vector3 centroidWorld)
        {
            totalPerimeter = 0f;
            centroidWorld = Vector3.zero;

            var cleaned = new List<Vector3>(boundary2D.Length);
            for (int i = 0; i < boundary2D.Length; i++)
            {
                Vector3 wp = TransformTrackPoint2D(boundary2D[i], basis);
                if (cleaned.Count > 0 && (wp - cleaned[cleaned.Count - 1]).sqrMagnitude < 0.000025f)
                {
                    continue;
                }
                cleaned.Add(wp);
            }

            while (cleaned.Count > 3 && (cleaned[0] - cleaned[cleaned.Count - 1]).sqrMagnitude < 0.0001f)
            {
                cleaned.RemoveAt(cleaned.Count - 1);
            }

            int n = cleaned.Count;
            if (n < 3) return null;

            double signedArea2 = 0.0;
            Vector3 sum = Vector3.zero;
            for (int i = 0; i < n; i++)
            {
                Vector3 a = cleaned[i];
                Vector3 b = cleaned[(i + 1) % n];
                sum += a;
                signedArea2 += (double)a.x * b.z - (double)b.x * a.z;
            }
            centroidWorld = sum / n;
            bool isCcwInXZ = signedArea2 >= 0.0;

            TrackSample[] samples = new TrackSample[n];
            float runningS = 0f;

            for (int i = 0; i < n; i++)
            {
                Vector3 prev = cleaned[(i - 1 + n) % n];
                Vector3 curr = cleaned[i];
                Vector3 next = cleaned[(i + 1) % n];

                if (i > 0)
                {
                    runningS += Vector3.Distance(cleaned[i - 1], curr);
                }

                Vector3 segIn = curr - prev;
                segIn.y = 0f;
                Vector3 segOut = next - curr;
                segOut.y = 0f;

                float lenIn = segIn.magnitude;
                float lenOut = segOut.magnitude;
                Vector3 tIn = lenIn > 0.0001f ? segIn / lenIn : Vector3.forward;
                Vector3 tOut = lenOut > 0.0001f ? segOut / lenOut : tIn;

                Vector3 avgT = tIn + tOut;
                Vector3 tangent = avgT.sqrMagnitude > 0.0001f ? avgT.normalized : tOut;

                Vector3 leftNormal = new Vector3(-tangent.z, 0f, tangent.x);
                Vector3 inwardNormal = isCcwInXZ ? leftNormal : -leftNormal;
                Vector3 outwardNormal = -inwardNormal;

                float turnAngleRad = Vector3.Angle(tIn, tOut) * Mathf.Deg2Rad;
                float ds = Mathf.Max(0.02f, 0.5f * (lenIn + lenOut));
                float rawCurvature = turnAngleRad / ds;

                samples[i] = new TrackSample
                {
                    Position = curr,
                    Tangent = tangent,
                    OutwardNormal = outwardNormal,
                    InwardNormal = inwardNormal,
                    ArcLength = runningS,
                    Curvature = rawCurvature
                };
            }

            totalPerimeter = runningS + Vector3.Distance(cleaned[n - 1], cleaned[0]);

            float[] smoothed = new float[n];
            for (int i = 0; i < n; i++)
            {
                int prev = (i - 1 + n) % n;
                int next = (i + 1) % n;
                smoothed[i] = 0.25f * samples[prev].Curvature + 0.50f * samples[i].Curvature + 0.25f * samples[next].Curvature;
            }
            for (int i = 0; i < n; i++)
            {
                samples[i].Curvature = smoothed[i];
            }

            return samples;
        }

        private static Vector3 TransformTrackPoint2D(Vector2 pt, Transform basis)
        {
            return basis.TransformPoint(new Vector3(pt.x, 0f, pt.y));
        }

        private static int FindHighestCurvatureIndex(TrackSample[] samples, float avoidArcS, float avoidRadius)
        {
            int bestIdx = -1;
            float bestCurv = -1f;
            float perimeter = samples[samples.Length - 1].ArcLength +
                              Vector3.Distance(samples[samples.Length - 1].Position, samples[0].Position);

            for (int i = 0; i < samples.Length; i++)
            {
                if (avoidArcS >= 0f && avoidRadius > 0f)
                {
                    float arcDist = CircularArcDistance(samples[i].ArcLength, avoidArcS, perimeter);
                    if (arcDist < avoidRadius) continue;
                }

                if (samples[i].Curvature > bestCurv)
                {
                    bestCurv = samples[i].Curvature;
                    bestIdx = i;
                }
            }

            return bestIdx >= 0 ? bestIdx : 0;
        }

        private static int FindBestStraightIndex(TrackSample[] samples, float perimeter, float startArcS, float avoidStartRadius)
        {
            int n = samples.Length;
            int bestIdx = 0;
            float bestScore = float.MaxValue;

            for (int i = 0; i < n; i++)
            {
                int prev = (i - 1 + n) % n;
                int next = (i + 1) % n;
                float localWindowCurv = (samples[prev].Curvature + samples[i].Curvature + samples[next].Curvature) / 3f;

                float distFromStart = CircularArcDistance(samples[i].ArcLength, startArcS, perimeter);
                float startPenalty = distFromStart < avoidStartRadius ? 2.5f : 0f;

                float score = localWindowCurv + startPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        private static int FindWellSpacedInnerIndex(TrackSample[] innerSamples, float innerPerimeter, float infieldCornerArcS, Vector3 straightWorldPos)
        {
            int n = innerSamples.Length;
            int bestIdx = 0;
            float bestScore = float.MaxValue;
            float minCornerSep = Mathf.Max(0.35f, innerPerimeter * 0.20f);

            for (int i = 0; i < n; i++)
            {
                float sep = CircularArcDistance(innerSamples[i].ArcLength, infieldCornerArcS, innerPerimeter);
                float sepPenalty = sep < minCornerSep ? 5f : 0f;

                float distToStraight = Vector3.Distance(innerSamples[i].Position, straightWorldPos);
                float score = innerSamples[i].Curvature * 1.5f + distToStraight * 0.15f + sepPenalty;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        private static int FindNearestSampleIndex(TrackSample[] samples, Vector3 worldPos)
        {
            int bestIdx = 0;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < samples.Length; i++)
            {
                Vector3 d = samples[i].Position - worldPos;
                d.y = 0f;
                float sq = d.sqrMagnitude;
                if (sq < bestDistSq)
                {
                    bestDistSq = sq;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private static TrackSample SampleLoopAtArcLength(TrackSample[] samples, float perimeter, float targetArcS)
        {
            int n = samples.Length;
            float s = PositiveMod(targetArcS, perimeter);

            for (int i = 0; i < n; i++)
            {
                int next = (i + 1) % n;
                float s0 = samples[i].ArcLength;
                float s1 = next == 0 ? perimeter : samples[next].ArcLength;

                if (s >= s0 && s <= s1)
                {
                    float segLen = Mathf.Max(0.0001f, s1 - s0);
                    float t = Mathf.Clamp01((s - s0) / segLen);

                    Vector3 tangent = Vector3.Slerp(samples[i].Tangent, samples[next].Tangent, t);
                    tangent.y = 0f;
                    tangent = tangent.sqrMagnitude > 0.0001f ? tangent.normalized : samples[i].Tangent;

                    Vector3 outward = Vector3.Slerp(samples[i].OutwardNormal, samples[next].OutwardNormal, t);
                    outward.y = 0f;
                    outward = outward.sqrMagnitude > 0.0001f ? outward.normalized : samples[i].OutwardNormal;

                    return new TrackSample
                    {
                        Position = Vector3.Lerp(samples[i].Position, samples[next].Position, t),
                        Tangent = tangent,
                        OutwardNormal = outward,
                        InwardNormal = -outward,
                        ArcLength = s,
                        Curvature = Mathf.Lerp(samples[i].Curvature, samples[next].Curvature, t)
                    };
                }
            }

            return samples[0];
        }

        private float ComputeForwardArcDistance(float fromArcS, float toArcS)
        {
            if (_outerPerimeter <= 0.001f) return 0f;
            float rawDelta = (toArcS - fromArcS) * _drivingSign;
            return PositiveMod(rawDelta, _outerPerimeter);
        }

        private static float CircularArcDistance(float a, float b, float perimeter)
        {
            if (perimeter <= 0.001f) return Mathf.Abs(a - b);
            float diff = Mathf.Abs(a - b) % perimeter;
            return Mathf.Min(diff, perimeter - diff);
        }

        private static float PositiveMod(float value, float modulus)
        {
            if (modulus <= 0.0001f) return 0f;
            float r = value % modulus;
            return r < 0f ? r + modulus : r;
        }

        private static float NormalizePitch(float eulerX)
        {
            return eulerX > 180f ? eulerX - 360f : eulerX;
        }

        private static Transform FindDeepChildByName(Transform parent, string targetName)
        {
            if (parent == null) return null;
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (child.name == targetName) return child;
                Transform found = FindDeepChildByName(child, targetName);
                if (found != null) return found;
            }
            return null;
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Dynamic Networked Race Car Discovery & Kinematics
        // ──────────────────────────────────────────────────────────────────────────

        private void RefreshTrackedCars()
        {
            _seenBuffer.Clear();
            float now = Time.unscaledTime;

            CarState[] carStates = FindObjectsByType<CarState>(FindObjectsInactive.Exclude);
            for (int i = 0; i < carStates.Length; i++)
            {
                CarState cs = carStates[i];
                if (!IsCarStateActive(cs)) continue;

                bool isGhost = cs.GetComponent<GhostCarSpawnManager>() != null
                    || cs.name.IndexOf("Ghost", StringComparison.OrdinalIgnoreCase) >= 0;
                RegisterOrTouchCar(cs.transform, cs, cs.Object, isGhost, now);
            }

            if (_seenBuffer.Count == 0)
            {
                LiveCarSpawnManager[] liveCars = FindObjectsByType<LiveCarSpawnManager>(FindObjectsInactive.Exclude);
                for (int i = 0; i < liveCars.Length; i++)
                {
                    if (liveCars[i] != null && liveCars[i].gameObject.activeInHierarchy)
                    {
                        RegisterOrTouchCar(liveCars[i].transform, null, liveCars[i].Object, isGhost: false, now);
                    }
                }

                SimulatedCarSpawnManager[] simCars = FindObjectsByType<SimulatedCarSpawnManager>(FindObjectsInactive.Exclude);
                for (int i = 0; i < simCars.Length; i++)
                {
                    if (simCars[i] != null && simCars[i].gameObject.activeInHierarchy)
                    {
                        RegisterOrTouchCar(simCars[i].transform, null, simCars[i].Object, isGhost: false, now);
                    }
                }

                GhostCarSpawnManager[] ghostCars = FindObjectsByType<GhostCarSpawnManager>(FindObjectsInactive.Exclude);
                for (int i = 0; i < ghostCars.Length; i++)
                {
                    if (ghostCars[i] != null && ghostCars[i].gameObject.activeInHierarchy)
                    {
                        RegisterOrTouchCar(ghostCars[i].transform, null, ghostCars[i].Object, isGhost: true, now);
                    }
                }
            }

            for (int i = _trackedCars.Count - 1; i >= 0; i--)
            {
                TrackedCar tc = _trackedCars[i];
                if (tc == null || tc.Transform == null || !tc.Transform.gameObject.activeInHierarchy || tc.LastSeenTime < now - 0.05f)
                {
                    if (tc != null && tc.Transform != null)
                    {
                        _carLookup.Remove(tc.Transform);
                    }
                    _trackedCars.RemoveAt(i);
                }
            }
        }

        private void RegisterOrTouchCar(Transform tf, CarState carState, NetworkObject netObj, bool isGhost, float now)
        {
            if (tf == null) return;
            _seenBuffer.Add(tf);

            if (!_carLookup.TryGetValue(tf, out TrackedCar tracked))
            {
                Vector3 initFwd = tf.forward;
                initFwd.y = 0f;
                if (initFwd.sqrMagnitude < 0.0001f) initFwd = Vector3.forward;

                tracked = new TrackedCar
                {
                    Transform = tf,
                    CarState = carState,
                    NetworkObject = netObj,
                    IsGhost = isGhost,
                    LastPosition = tf.position,
                    SmoothedForward = initFwd.normalized,
                    HasPreviousPosition = true,
                    LastSeenTime = now,
                    LastShakeTriggerTime = -10f
                };
                _carLookup[tf] = tracked;
                _trackedCars.Add(tracked);
            }
            else
            {
                tracked.CarState = carState;
                tracked.NetworkObject = netObj;
                tracked.IsGhost = isGhost;
                tracked.LastSeenTime = now;
            }
        }

        private void UpdateTrackedCarKinematics(float dt)
        {
            _leadCar = null;
            _activeCarCount = 0;
            _activeCarsBuffer.Clear();
            _closestPairA = null;
            _closestPairB = null;
            _closestPairDistance = float.MaxValue;
            _closestChaserBehindLead = null;
            _closestChaserBehindLeadDist = float.MaxValue;

            Vector3 centroidAccum = Vector3.zero;
            TrackedCar bestNonGhost = null;
            float bestNonGhostScore = -1f;
            TrackedCar bestGhost = null;
            float bestGhostScore = -1f;

            float invDt = 1f / Mathf.Max(0.0001f, dt);
            float velAlpha = 1f - Mathf.Exp(-10f * dt);
            float fwdAlpha = 1f - Mathf.Exp(-12f * dt);

            for (int i = _trackedCars.Count - 1; i >= 0; i--)
            {
                TrackedCar car = _trackedCars[i];
                if (car == null || car.Transform == null || !car.Transform.gameObject.activeInHierarchy)
                {
                    if (car != null && car.Transform != null) _carLookup.Remove(car.Transform);
                    _trackedCars.RemoveAt(i);
                    continue;
                }

                if (car.CarState != null && !IsCarStateActive(car.CarState))
                {
                    continue;
                }

                Vector3 pos = car.Transform.position;
                if (car.HasPreviousPosition)
                {
                    Vector3 instantVel = (pos - car.LastPosition) * invDt;
                    instantVel.y = 0f;
                    if (instantVel.sqrMagnitude < 324f)
                    {
                        car.SmoothedVelocity = Vector3.Lerp(car.SmoothedVelocity, instantVel, velAlpha);
                    }
                }

                car.LastPosition = pos;
                car.HasPreviousPosition = true;
                car.Speed = car.SmoothedVelocity.magnitude;

                Vector3 rawFwd = car.Speed > 0.18f ? (car.SmoothedVelocity / car.Speed) : car.Transform.forward;
                rawFwd.y = 0f;
                if (rawFwd.sqrMagnitude > 0.0001f)
                {
                    car.SmoothedForward = Vector3.Slerp(car.SmoothedForward, rawFwd.normalized, fwdAlpha);
                    car.SmoothedForward.y = 0f;
                    if (car.SmoothedForward.sqrMagnitude > 0.0001f) car.SmoothedForward.Normalize();
                }

                if (_outerSamples != null && _outerSamples.Length >= 3)
                {
                    int nearestIdx = FindNearestSampleIndex(_outerSamples, pos);
                    car.TrackArcS = _outerSamples[nearestIdx].ArcLength;

                    if (!_drivingDirectionLockedFromCars && car.Speed > 0.20f)
                    {
                        float dot = Vector3.Dot(car.SmoothedVelocity / car.Speed, _outerSamples[nearestIdx].Tangent);
                        if (Mathf.Abs(dot) > 0.45f)
                        {
                            _drivingDirectionConfidence += Mathf.Sign(dot) * dt;
                            if (Mathf.Abs(_drivingDirectionConfidence) >= 0.45f)
                            {
                                int detectedSign = _drivingDirectionConfidence >= 0f ? 1 : -1;
                                _drivingDirectionLockedFromCars = true;
                                if (detectedSign != _drivingSign)
                                {
                                    _drivingSign = detectedSign;
                                    RebuildBroadcastStationsAndXrPerches();
                                    Debug.Log($"[NascarBroadcastDirector] Auto-aligned driving direction from car velocity -> drivingSign={_drivingSign}.");
                                }
                            }
                        }
                    }
                }

                _activeCarsBuffer.Add(car);
                _activeCarCount++;
                centroidAccum += pos;

                float score = car.Speed + (car.Speed > 0.10f ? 2.0f : 0f);
                if (!car.IsGhost)
                {
                    if (score > bestNonGhostScore)
                    {
                        bestNonGhostScore = score;
                        bestNonGhost = car;
                    }
                }
                else if (score > bestGhostScore)
                {
                    bestGhostScore = score;
                    bestGhost = car;
                }
            }

            _leadCar = bestNonGhost ?? bestGhost;
            _packCentroid = _activeCarCount > 0 ? (centroidAccum / _activeCarCount) : _trackCenterWorld;

            // Compute closest active car pair (for SideBySideBattleZoom & 0.55m Battle Action Interrupt)
            for (int i = 0; i < _activeCarsBuffer.Count; i++)
            {
                TrackedCar a = _activeCarsBuffer[i];
                for (int j = i + 1; j < _activeCarsBuffer.Count; j++)
                {
                    TrackedCar b = _activeCarsBuffer[j];
                    float d = Vector3.Distance(a.Transform.position, b.Transform.position);
                    if (d < _closestPairDistance)
                    {
                        _closestPairDistance = d;
                        _closestPairA = a;
                        _closestPairB = b;
                    }
                }
            }

            // Compute closest chasing car behind the lead car (for 3x RearBumperTailgate weight boost within 0.85m)
            if (_leadCar != null && _leadCar.Transform != null && _activeCarsBuffer.Count >= 2)
            {
                Vector3 leadPos = _leadCar.Transform.position;
                Vector3 leadFwd = _leadCar.SmoothedForward;
                for (int i = 0; i < _activeCarsBuffer.Count; i++)
                {
                    TrackedCar other = _activeCarsBuffer[i];
                    if (other == _leadCar || other.Transform == null) continue;

                    Vector3 delta = other.Transform.position - leadPos;
                    delta.y = 0f;
                    float dist = delta.magnitude;
                    // Confirm chasing car is behind or side-by-side trailing the lead car
                    if (Vector3.Dot(delta, leadFwd) <= 0.15f && dist < _closestChaserBehindLeadDist)
                    {
                        _closestChaserBehindLeadDist = dist;
                        _closestChaserBehindLead = other;
                    }
                }
            }
        }

        private Vector3 GetPrimaryCarFocusPoint(TrackedCar car, bool blendPack)
        {
            if (car == null || car.Transform == null)
            {
                return _trackCenterWorld + Vector3.up * 0.05f;
            }

            Vector3 carPos = car.Transform.position;
            Vector3 focus = blendPack && _activeCarCount > 1
                ? Vector3.Lerp(carPos, _packCentroid, 0.35f)
                : carPos;
            focus.y += 0.05f;
            return focus;
        }

        private static bool IsCarStateActive(CarState cs)
        {
            if (cs == null || !cs.gameObject.activeInHierarchy) return false;
            if (cs.Object != null && cs.Object.IsValid)
            {
                return cs.IsActive;
            }
            return true;
        }

        // ──────────────────────────────────────────────────────────────────────────
        // Scene / Runner / Phase / HUD Resolution
        // ──────────────────────────────────────────────────────────────────────────

        private bool IsDirectorEligible()
        {
            return forceDirectorActive || (activateAutomaticallyInSpectatorMode && GRLClientRole.IsSpectator);
        }

        private bool IsRunningOnAuthoritativeServer()
        {
            if (trackVisualsManager != null && trackVisualsManager.Runner != null && trackVisualsManager.Runner.IsServer)
            {
                return true;
            }
            if (raceAnimationController != null && raceAnimationController.Runner != null && raceAnimationController.Runner.IsServer)
            {
                return true;
            }
            return false;
        }

        private BroadcastPhase ResolveBroadcastPhase()
        {
            if (raceAnimationController != null && raceAnimationController.Object != null && raceAnimationController.Object.IsValid)
            {
                RaceAnimationController.RaceStateBools states = raceAnimationController.AnimationStates;
                if (states.IsFinished) return BroadcastPhase.Finished;
                if (states.IsInProgress) return BroadcastPhase.InProgress;
                if (states.IsPreRace || states.IsAcceptingContestants || states.IsCountdown || states.IsFinalCountdown || states.IsScheduled)
                {
                    return BroadcastPhase.PreRaceDefer;
                }
            }

            return (_stationsBuilt && _leadCar != null && _leadCar.Speed > 0.25f)
                ? BroadcastPhase.InProgress
                : BroadcastPhase.PreRaceDefer;
        }

        private void ResolveCameraReference()
        {
            if (targetCamera == null || !targetCamera.isActiveAndEnabled)
            {
                targetCamera = GetComponent<Camera>();
                if (targetCamera == null || !targetCamera.isActiveAndEnabled)
                {
                    targetCamera = TrackCameraFramer.ResolveActiveCamera(LocalXRPersistence.Instance != null ? LocalXRPersistence.Instance.transform : null);
                }
                if (targetCamera == null || !targetCamera.isActiveAndEnabled)
                {
                    targetCamera = Camera.main ?? FindAnyObjectByType<Camera>();
                }
            }

            if (targetCamera != null && !_hasSavedCameraDefaults)
            {
                _defaultCameraFov = targetCamera.fieldOfView;
                _defaultCameraNearClip = targetCamera.nearClipPlane;
                _hasSavedCameraDefaults = true;
            }
        }

        private void SyncXrCanvasCameras()
        {
            Camera eyeCam = null;
            if (_resolvedXrEyeAnchor != null)
            {
                eyeCam = _resolvedXrEyeAnchor.GetComponent<Camera>();
            }
            if (eyeCam == null)
            {
                eyeCam = targetCamera;
            }
            if (eyeCam == null) return;

            if (xrComfortFadeCanvas != null)
            {
                if (xrComfortFadeCanvas.worldCamera != eyeCam)
                {
                    xrComfortFadeCanvas.worldCamera = eyeCam;
                }

                float safePlaneDist = Mathf.Max(0.15f, eyeCam.nearClipPlane + 0.05f);
                if (Mathf.Abs(xrComfortFadeCanvas.planeDistance - safePlaneDist) > 0.001f)
                {
                    xrComfortFadeCanvas.planeDistance = safePlaneDist;
                }
            }

            if (xrSpatialHudCanvas != null && xrSpatialHudCanvas.worldCamera != eyeCam)
            {
                xrSpatialHudCanvas.worldCamera = eyeCam;
            }
        }

        private void ResolveSceneManagers()
        {
            if (trackVisualsManager == null)
            {
                trackVisualsManager = FindAnyObjectByType<GRLTrackVisualsManagerV2>(FindObjectsInactive.Include);
            }

            if (raceAnimationController == null)
            {
                raceAnimationController = FindAnyObjectByType<RaceAnimationController>(FindObjectsInactive.Include);
            }

            if (trackCameraFramer == null)
            {
                trackCameraFramer = LocalXRPersistence.Instance != null
                    ? LocalXRPersistence.Instance.GetComponent<TrackCameraFramer>()
                    : FindAnyObjectByType<TrackCameraFramer>(FindObjectsInactive.Include);
            }

            if (dynamicRaceGraphManager == null)
            {
                dynamicRaceGraphManager = FindAnyObjectByType<DynamicRaceGraphManager>(FindObjectsInactive.Include);
            }

            if (raceTrackShellTransform == null && trackVisualsManager != null)
            {
                raceTrackShellTransform = trackVisualsManager.transform;
            }
        }

        private void SuppressCompetingCameraControllers()
        {
            if (trackCameraFramer != null)
            {
                if (trackCameraFramer.IsFollowingCars)
                {
                    trackCameraFramer.StopCarFollow();
                }
                if (trackCameraFramer.IsTransitioning)
                {
                    trackCameraFramer.CancelCameraTransition();
                }
            }

            if (dynamicRaceGraphManager != null)
            {
                dynamicRaceGraphManager.StopInProgressCarFollowCamera();
            }
        }

        private Transform ResolveTrackTransformBasis()
        {
            Transform shell = raceTrackShellTransform != null
                ? raceTrackShellTransform
                : (trackVisualsManager != null ? trackVisualsManager.transform : null);

            if (shell == null) return null;

            Transform visualsRoot = shell.Find("TrackVisualsRoot");
            return visualsRoot != null ? visualsRoot : shell;
        }

        private void RestoreCameraProjectionDefaults()
        {
            if (targetCamera != null && _hasSavedCameraDefaults && !XRSettings.isDeviceActive && !IsWebXrImmersiveActive())
            {
                targetCamera.fieldOfView = _defaultCameraFov;
                targetCamera.nearClipPlane = _defaultCameraNearClip;
            }
        }

        private void ReleaseCameraControl()
        {
            if (!_isActivelyControllingCamera) return;
            _isActivelyControllingCamera = false;
            _shakeRemaining = 0f;
            RestoreCameraProjectionDefaults();
        }

        private void HandleClientRoleChanged(GRLClientRole.Role _)
        {
            if (!IsDirectorEligible())
            {
                ReleaseCameraControl();
                SetAllHudsHidden();
            }
            else
            {
                RefreshHudVisibilityAndState(force: true);
            }
        }

        private void HandleHotkeys()
        {
            if (Keyboard.current == null || IsTextInputFocused()) return;

            // Global Spectator Broadcast hotkeys
            if (Keyboard.current.tabKey.wasPressedThisFrame)
            {
                CycleBroadcastScheme();
                return;
            }

            if (Keyboard.current.hKey.wasPressedThisFrame)
            {
                ToggleHudVisibility();
                return;
            }

            if (Keyboard.current.rKey.wasPressedThisFrame)
            {
                RerollRandomCut();
                return;
            }

            if (_isImmersiveXrActive)
            {
                if (Keyboard.current.digit1Key.wasPressedThisFrame || Keyboard.current.numpad1Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.StartFinishWallPerch, disableAutoTv: true);
                else if (Keyboard.current.digit2Key.wasPressedThisFrame || Keyboard.current.numpad2Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.TurnApexTowerPerch, disableAutoTv: true);
                else if (Keyboard.current.digit3Key.wasPressedThisFrame || Keyboard.current.numpad3Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.InfieldApronLowPerch, disableAutoTv: true);
                else if (Keyboard.current.digit4Key.wasPressedThisFrame || Keyboard.current.numpad4Key.wasPressedThisFrame)
                    SelectXrPerch(XrSpectatorPerch.BackstretchBarrierPerch, disableAutoTv: true);
                return;
            }

            // 2D Manual Override for all 12 parametric shots: [1]-[9], [0], [-], [=] + [Backquote] for FreeOrbit
            if (Keyboard.current.digit1Key.wasPressedThisFrame || Keyboard.current.numpad1Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.ApexBlimpCrane, disableAutoTv: true);
            else if (Keyboard.current.digit2Key.wasPressedThisFrame || Keyboard.current.numpad2Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.FenceWhipFlyBy, disableAutoTv: true);
            else if (Keyboard.current.digit3Key.wasPressedThisFrame || Keyboard.current.numpad3Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.SaferWallRailDolly, disableAutoTv: true);
            else if (Keyboard.current.digit4Key.wasPressedThisFrame || Keyboard.current.numpad4Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.ApronGopherCam, disableAutoTv: true);
            else if (Keyboard.current.digit5Key.wasPressedThisFrame || Keyboard.current.numpad5Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.StartFinishSniper, disableAutoTv: true);
            else if (Keyboard.current.digit6Key.wasPressedThisFrame || Keyboard.current.numpad6Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.InfieldCornerPan, disableAutoTv: true);
            else if (Keyboard.current.digit7Key.wasPressedThisFrame || Keyboard.current.numpad7Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.RoofCam, disableAutoTv: true);
            else if (Keyboard.current.digit8Key.wasPressedThisFrame || Keyboard.current.numpad8Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.RearBumperTailgate, disableAutoTv: true);
            else if (Keyboard.current.digit9Key.wasPressedThisFrame || Keyboard.current.numpad9Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.SplitterNoseCam, disableAutoTv: true);
            else if (Keyboard.current.digit0Key.wasPressedThisFrame || Keyboard.current.numpad0Key.wasPressedThisFrame)
                SelectCameraMode(CameraMode.BackstretchCableCam, disableAutoTv: true);
            else if (Keyboard.current.minusKey.wasPressedThisFrame || Keyboard.current.numpadMinusKey.wasPressedThisFrame)
                SelectCameraMode(CameraMode.SideBySideBattleZoom, disableAutoTv: true);
            else if (Keyboard.current.equalsKey.wasPressedThisFrame || Keyboard.current.numpadPlusKey.wasPressedThisFrame)
                SelectCameraMode(CameraMode.MegalodonHero, disableAutoTv: true);
            else if (Keyboard.current.backquoteKey.wasPressedThisFrame)
                SelectCameraMode(CameraMode.FreeOrbit, disableAutoTv: true);
        }

        private void BindHudButtons(bool subscribe)
        {
            if (autoTvButton != null)
            {
                autoTvButton.onClick.RemoveListener(ToggleAutoTv);
                if (subscribe) autoTvButton.onClick.AddListener(ToggleAutoTv);
            }

            if (schemeButton != null)
            {
                schemeButton.onClick.RemoveListener(CycleBroadcastScheme);
                if (subscribe) schemeButton.onClick.AddListener(CycleBroadcastScheme);
            }

            if (rerollButton != null)
            {
                rerollButton.onClick.RemoveListener(RerollRandomCut);
                if (subscribe) rerollButton.onClick.AddListener(RerollRandomCut);
            }

            if (cameraButtons != null)
            {
                for (int i = 0; i < cameraButtons.Length; i++)
                {
                    Button btn = cameraButtons[i];
                    if (btn == null) continue;
                    int capturedIndex = i;
                    btn.onClick.RemoveAllListeners();
                    if (subscribe)
                    {
                        btn.onClick.AddListener(() => SelectCameraModeByIndex(capturedIndex));
                    }
                }
            }

            if (xrSpatialAutoTvButton != null)
            {
                xrSpatialAutoTvButton.onClick.RemoveListener(ToggleAutoTv);
                if (subscribe) xrSpatialAutoTvButton.onClick.AddListener(ToggleAutoTv);
            }

            if (xrPerchButtons != null)
            {
                for (int i = 0; i < xrPerchButtons.Length; i++)
                {
                    Button btn = xrPerchButtons[i];
                    if (btn == null) continue;
                    int capturedPerch = i;
                    btn.onClick.RemoveAllListeners();
                    if (subscribe)
                    {
                        btn.onClick.AddListener(() => SelectXrPerchByIndex(capturedPerch));
                    }
                }
            }
        }

        private void SetAllHudsHidden()
        {
            Set2DHudVisible(false);
            SetXrSpatialHudVisible(false);
            CancelComfortFade();
        }

        private void Set2DHudVisible(bool visible)
        {
            if (hudPanelRoot != null && hudPanelRoot.activeSelf != visible)
            {
                hudPanelRoot.SetActive(visible);
            }
            if (hudCanvas != null && hudCanvas.enabled != visible)
            {
                hudCanvas.enabled = visible;
            }
        }

        private void SetXrSpatialHudVisible(bool visible)
        {
            if (xrSpatialPanelRoot != null && xrSpatialPanelRoot.activeSelf != visible)
            {
                xrSpatialPanelRoot.SetActive(visible);
            }
            if (xrSpatialHudCanvas != null && xrSpatialHudCanvas.enabled != visible)
            {
                xrSpatialHudCanvas.enabled = visible;
            }
        }

        private void RefreshHudVisibilityAndState(bool force)
        {
            bool eligible = IsDirectorEligible();
            if (!eligible)
            {
                SetAllHudsHidden();
                return;
            }

            bool show2D = !_isImmersiveXrActive && !_hudHiddenForCleanCapture;
            bool showXrSpatial = _isImmersiveXrActive && _isActivelyControllingCamera && _stationsBuilt && !_hudHiddenForCleanCapture;

            Set2DHudVisible(show2D);
            SetXrSpatialHudVisible(showXrSpatial);

            if (show2D)
            {
                BroadcastSchemeProfile profile = GetActiveSchemeProfile();
                if (autoTvButtonImage != null)
                {
                    autoTvButtonImage.color = autoTvEnabled ? HudAutoOnColor : HudAutoOffColor;
                }
                if (autoTvButtonLabel != null)
                {
                    autoTvButtonLabel.text = autoTvEnabled ? "AUTO: ON" : "AUTO: OFF";
                }
                if (schemeButtonImage != null)
                {
                    schemeButtonImage.color = GetSchemeBadgeColor(activeScheme);
                }
                if (schemeButtonLabel != null)
                {
                    schemeButtonLabel.text = string.IsNullOrEmpty(profile.shortHudLabel) ? activeScheme.ToString() : profile.shortHudLabel;
                }
                if (cameraButtonImages != null)
                {
                    for (int i = 0; i < cameraButtonImages.Length; i++)
                    {
                        if (cameraButtonImages[i] == null) continue;
                        bool isSelected = _isActivelyControllingCamera && (int)_activeMode == i;
                        cameraButtonImages[i].color = isSelected ? HudBtnActiveColor : HudBtnIdleColor;
                    }
                }
                if (statusLabel != null)
                {
                    string nextStatus = Build2DStatusText();
                    if (force || nextStatus != _lastStatusText)
                    {
                        _lastStatusText = nextStatus;
                        statusLabel.text = nextStatus;
                    }
                }
            }

            if (showXrSpatial)
            {
                if (xrSpatialAutoTvButtonImage != null)
                {
                    xrSpatialAutoTvButtonImage.color = autoTvEnabled ? HudAutoOnColor : HudAutoOffColor;
                }
                if (xrSpatialAutoTvButtonLabel != null)
                {
                    xrSpatialAutoTvButtonLabel.text = autoTvEnabled ? "AUTO TV\nON" : "AUTO TV\nOFF";
                }
                if (xrPerchButtonImages != null)
                {
                    for (int i = 0; i < xrPerchButtonImages.Length; i++)
                    {
                        if (xrPerchButtonImages[i] == null) continue;
                        bool isSelected = (int)_activeXrPerch == i;
                        xrPerchButtonImages[i].color = isSelected ? HudBtnActiveColor : HudBtnIdleColor;
                    }
                }
                if (xrSpatialStatusLabel != null)
                {
                    string nextXrStatus = BuildXrStatusText();
                    if (force || nextXrStatus != _lastXrStatusText)
                    {
                        _lastXrStatusText = nextXrStatus;
                        xrSpatialStatusLabel.text = nextXrStatus;
                    }
                }
            }
        }

        private static Color GetSchemeBadgeColor(BroadcastScheme scheme)
        {
            switch (scheme)
            {
                case BroadcastScheme.Crank_It_Up: return HudSchemeCrankColor;
                case BroadcastScheme.Promo_Shorts_Reel: return HudSchemePromoColor;
                case BroadcastScheme.Tactical_PitWall: return HudSchemeTacticalColor;
                case BroadcastScheme.FOX_Sunday_Live:
                default:
                    return HudSchemeFoxColor;
            }
        }

        private string Build2DStatusText()
        {
            BroadcastSchemeProfile profile = GetActiveSchemeProfile();
            string schemeTag = string.IsNullOrEmpty(profile.displayName) ? activeScheme.ToString() : profile.displayName;

            if (_lastPhase == BroadcastPhase.PreRaceDefer)
            {
                if (ShouldRunPromoPreRaceHeroBeat())
                {
                    return $"{schemeTag}  •  PRE-RACE HERO BEAT (MEGALODON)  •  [TAB] Scheme  [H] Hide";
                }
                return $"{schemeTag}  •  PRE-RACE / START LIGHTS  •  [TAB] Scheme  [H] Hide";
            }

            if (_lastPhase == BroadcastPhase.Finished && autoTvEnabled && _finishedElapsed >= finishSniperHoldSeconds && _activeMode != CameraMode.MegalodonHero)
            {
                return $"{schemeTag}  •  POST-RACE PODIUM ORBIT  •  [TAB] Scheme  [H] Hide";
            }

            string prefix = autoTvEnabled ? $"LIVE {schemeTag}" : $"MANUAL ({schemeTag})";
            if (_activeMode == CameraMode.FreeOrbit)
            {
                return $"{prefix}  •  FREE ORBIT  •  [TAB] Scheme  [R] Reroll  [H] Hide";
            }

            int idx = (int)_activeMode - 1;
            if (idx >= 0 && idx < _stations.Length && !string.IsNullOrEmpty(_stations[idx].DisplayName))
            {
                string keyTag = GetShotKeyLabel(_activeMode);
                return $"{prefix}  •  {keyTag} {_stations[idx].DisplayName}  •  [TAB] Scheme  [R] Reroll  [H] Hide";
            }

            return $"{prefix}  •  WAITING FOR TRACK";
        }

        private static string GetShotKeyLabel(CameraMode mode)
        {
            int n = (int)mode;
            if (n >= 1 && n <= 9) return $"[{n}]";
            if (n == 10) return "[0]";
            if (n == 11) return "[-]";
            if (n == 12) return "[=]";
            return "[`]";
        }

        private string BuildXrStatusText()
        {
            string prefix = autoTvEnabled ? "XR AUTO PERCH" : "XR MANUAL PERCH";
            int idx = (int)_activeXrPerch;
            if (idx >= 0 && idx < _xrPerches.Length && !string.IsNullOrEmpty(_xrPerches[idx].DisplayName))
            {
                return $"{prefix}  •  {_xrPerches[idx].DisplayName}";
            }
            return $"{prefix}  •  TRACKSIDE";
        }

        private static bool IsTextInputFocused()
        {
            if (EventSystem.current == null || EventSystem.current.currentSelectedGameObject == null)
            {
                return false;
            }
            return EventSystem.current.currentSelectedGameObject.GetComponent<TMP_InputField>() != null
                || EventSystem.current.currentSelectedGameObject.GetComponent<InputField>() != null;
        }

        private static void ClearUiSelection()
        {
            if (EventSystem.current != null)
            {
                EventSystem.current.SetSelectedGameObject(null);
            }
        }
    }
}
