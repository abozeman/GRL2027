using Assets.Scripts.Models;
using Assets.Scripts.Playables;
using Fusion;
using Racing.Playables;
using System.Collections;
using UnityEngine;

namespace Assets.Scripts.Managers
{
    public class GRLTrackVisualsManagerV2 : NetworkBehaviour, ITrackDefinitionManager
    {
        public GameObject TrackExterior;
        public GameObject TrackInterior;
        public GameObject TrackStartline;
        public GameObject TrackSurface;

        private GameObject m_TrackSurface;
        private GameObject m_TrackExterior;
        private GameObject m_TrackInterior;
        private GameObject m_TrackStartline;

        public bool trackIsRendered = false;
        private LineRenderer m_exteriorLineRenderer;
        private LineRenderer m_interiorLineRenderer;
        private LineRenderer m_startLineRenderer;

        public TrackDefinition m_trackDefinition { get; set; }
        private TrackDefinitionManager _trackDefinitionManager;
        private Coroutine _renderCoroutine;

        [Header("Track Dimensions")]
        public float tapeWidthMeters = 0.0508f; // 5.1 cm / 2 inches
        public Vector2 trackSurfaceSizeMeters = new Vector2(3.67f, 4.27f);

        [Header("Playables Track Draw & Race Graph")]
        [SerializeField] private TrackDrawPlayableController trackDrawController;
        [SerializeField] private DynamicRaceGraphManager dynamicRaceGraphManager;
        [SerializeField] private double trackDrawDurationSeconds = 3.0;

        [Header("Start Lights Rig")]
        [SerializeField] private Transform startLightRig;
        [SerializeField] private StartLightLiftController startLightLiftController;
        [SerializeField] private Vector3 startLightLocalOffset = Vector3.zero;
        [SerializeField] private double postDrawCameraMoveDurationSeconds = 2.0;
        [SerializeField] private double startLightLiftDelayAfterCameraMoveSeconds = 0.25;
        [SerializeField] private double startLightLiftDurationSeconds = 3.0;
        private Coroutine _standalonePostDrawCoroutine;

        public override void Spawned()
        {
            if (!Runner.IsServer)
            {
                _trackDefinitionManager = GetComponent<TrackDefinitionManager>();
                if (_trackDefinitionManager == null)
                {
                    Debug.LogError("[GRLTrackVisualsManagerV2] TrackDefinitionManager component is missing on RaceTrackShell.");
                    return;
                }

                _trackDefinitionManager.RegisterTrackDefinitionReadyListener(this);

                trackIsRendered = false;
                _renderCoroutine = null;

                EnsureTrackVisualContainers();

                // LATE-JOINER CATCH: Use our reliable NetworkBool without blocking coroutines
                if (_trackDefinitionManager.IsTrackLoaded)
                {
                    m_trackDefinition = _trackDefinitionManager.GetTrackDefinition();
                    if (m_trackDefinition != null)
                    {
                        _renderCoroutine = StartCoroutine(RenderTrackCoroutine(m_trackDefinition));
                    }
                }
            }
        }

        private void EnsureTrackVisualContainers()
        {
            Transform visualsRoot = transform.Find("TrackVisualsRoot");
            Transform containerParent = visualsRoot != null ? visualsRoot : transform;

            if (m_TrackSurface == null)
            {
                Transform existingSurface = visualsRoot != null ? visualsRoot.Find("TrackSurface") : null;
                if (existingSurface != null)
                {
                    m_TrackSurface = existingSurface.gameObject;
                }
                else if (TrackSurface != null)
                {
                    m_TrackSurface = Instantiate(TrackSurface, containerParent);
                }
            }

            if (m_TrackSurface != null)
            {
                m_TrackSurface.transform.localPosition = new Vector3(0f, -0.005f, 0f);
                m_TrackSurface.transform.localRotation = Quaternion.identity;
                m_TrackSurface.transform.localScale = new Vector3(trackSurfaceSizeMeters.x, 0.01f, trackSurfaceSizeMeters.y);
            }

            m_TrackExterior = EnsureLineContainer(m_TrackExterior, visualsRoot, "TrackExterior", TrackExterior, containerParent, 0.003f);
            m_TrackInterior = EnsureLineContainer(m_TrackInterior, visualsRoot, "TrackInterior", TrackInterior, containerParent, 0.003f);
            m_TrackStartline = EnsureLineContainer(m_TrackStartline, visualsRoot, "TrackStartline", TrackStartline, containerParent, 0.005f);

            if (startLightRig == null && visualsRoot != null)
            {
                startLightRig = visualsRoot.Find("StartLightRig");
            }

            if (startLightLiftController == null && startLightRig != null)
            {
                startLightLiftController = startLightRig.GetComponent<StartLightLiftController>();
            }

            if (dynamicRaceGraphManager == null)
            {
                dynamicRaceGraphManager = GetComponent<DynamicRaceGraphManager>()
                    ?? FindAnyObjectByType<DynamicRaceGraphManager>(FindObjectsInactive.Include);
            }
        }

        private GameObject EnsureLineContainer(
            GameObject currentInstance,
            Transform visualsRoot,
            string childName,
            GameObject prefab,
            Transform parent,
            float localY)
        {
            if (currentInstance == null)
            {
                Transform existing = visualsRoot != null ? visualsRoot.Find(childName) : null;
                if (existing != null)
                {
                    currentInstance = existing.gameObject;
                }
                else if (prefab != null)
                {
                    currentInstance = Instantiate(prefab, parent);
                }
            }

            if (currentInstance != null)
            {
                currentInstance.transform.localPosition = new Vector3(0f, localY, 0f);
                currentInstance.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
                currentInstance.transform.localScale = Vector3.one;
            }

            return currentInstance;
        }

        // ACTIVE CLIENT CATCH: Called by TrackDefinitionManager when IsTrackLoaded flips to true mid-session
        void ITrackDefinitionManager.OnTrackDefinitionReady(int trackLevelId)
        {
            if (trackIsRendered || _renderCoroutine != null || _trackDefinitionManager == null) return;

            m_trackDefinition = _trackDefinitionManager.GetTrackDefinition();
            if (m_trackDefinition != null)
            {
                _renderCoroutine = StartCoroutine(RenderTrackCoroutine(m_trackDefinition));
            }
        }

        private IEnumerator RenderTrackCoroutine(TrackDefinition trackDefinition)
        {
            if (trackDefinition == null)
            {
                _renderCoroutine = null;
                yield break;
            }

            EnsureTrackVisualContainers();

            m_exteriorLineRenderer = m_TrackExterior != null ? m_TrackExterior.GetComponent<LineRenderer>() : null;
            m_interiorLineRenderer = m_TrackInterior != null ? m_TrackInterior.GetComponent<LineRenderer>() : null;
            m_startLineRenderer = m_TrackStartline != null ? m_TrackStartline.GetComponent<LineRenderer>() : null;

            if (m_exteriorLineRenderer == null || m_interiorLineRenderer == null || m_startLineRenderer == null)
            {
                Debug.LogWarning("[GRLTrackVisualsManagerV2] Missing LineRenderer on one or more track visual objects; aborting render.");
                _renderCoroutine = null;
                yield break;
            }

            // 1. Exterior LineRenderer
            if (trackDefinition.OuterBoundary != null && trackDefinition.OuterBoundary.Length > 0)
            {
                ConfigureLineRenderer(m_exteriorLineRenderer, loop: true);
                m_exteriorLineRenderer.positionCount = trackDefinition.OuterBoundary.Length;

                for (var i = 0; i < trackDefinition.OuterBoundary.Length; i++)
                {
                    Vector2 point = trackDefinition.OuterBoundary[i];
                    m_exteriorLineRenderer.SetPosition(i, new Vector3(point.x, point.y, 0f));
                }
            }

            // 2. Interior LineRenderer
            if (trackDefinition.InnerBoundary != null && trackDefinition.InnerBoundary.Length > 0)
            {
                ConfigureLineRenderer(m_interiorLineRenderer, loop: true);
                m_interiorLineRenderer.positionCount = trackDefinition.InnerBoundary.Length;

                for (var i = 0; i < trackDefinition.InnerBoundary.Length; i++)
                {
                    Vector2 point = trackDefinition.InnerBoundary[i];
                    m_interiorLineRenderer.SetPosition(i, new Vector3(point.x, point.y, 0f));
                }
            }

            // 3. Startline LineRenderer
            if (trackDefinition.StartLine == null || trackDefinition.StartLine.Length < 2)
            {
                m_TrackStartline.SetActive(false);
            }
            else
            {
                m_TrackStartline.SetActive(true);
                ConfigureLineRenderer(m_startLineRenderer, loop: trackDefinition.StartLine.Length >= 4);
                m_startLineRenderer.positionCount = trackDefinition.StartLine.Length;

                for (var i = 0; i < trackDefinition.StartLine.Length; i++)
                {
                    Vector2 point = trackDefinition.StartLine[i];
                    m_startLineRenderer.SetPosition(i, new Vector3(point.x, point.y, 0f));
                }
            }

            AlignStartLightRigToStartLine(trackDefinition);

            trackIsRendered = true;
            _renderCoroutine = null;
            Debug.Log("[GRLTrackVisualsManagerV2] Track successfully rendered on Client.");

            TriggerTrackDrawPlayable();
            yield break;
        }

        private void AlignStartLightRigToStartLine(TrackDefinition trackDefinition)
        {
            if (startLightRig == null) return;

            Transform visualsRoot = transform.Find("TrackVisualsRoot");
            if (visualsRoot != null && startLightRig.parent != visualsRoot)
            {
                startLightRig.SetParent(visualsRoot, worldPositionStays: false);
            }

            if (trackDefinition?.StartLine != null && trackDefinition.StartLine.Length >= 2)
            {
                Vector2 p0 = trackDefinition.StartLine[0];
                Vector2 p1 = trackDefinition.StartLine[1];
                Vector2 mid = (p0 + p1) * 0.5f;

                // TrackStartline is rotated (90, 0, 0), so 2D track (x, y) maps to TrackVisualsRoot local (x, 0, y)
                Vector3 localCenter = new Vector3(mid.x, 0f, mid.y);
                Vector3 lineDir = new Vector3(p1.x - p0.x, 0f, p1.y - p0.y);
                Quaternion localRot = Quaternion.identity;

                if (lineDir.sqrMagnitude > 0.0001f)
                {
                    Vector3 forward = Vector3.Cross(Vector3.up, lineDir.normalized).normalized;
                    if (forward.sqrMagnitude > 0.0001f)
                    {
                        localRot = Quaternion.LookRotation(forward, Vector3.up);
                    }
                }

                startLightRig.localPosition = localCenter + (localRot * startLightLocalOffset);
                startLightRig.localRotation = localRot;
                startLightRig.localScale = Vector3.one;
            }
            else
            {
                startLightRig.localPosition = startLightLocalOffset;
                startLightRig.localRotation = Quaternion.identity;
                startLightRig.localScale = Vector3.one;
            }
        }

        private void ConfigureLineRenderer(LineRenderer lineRenderer, bool loop)
        {
            lineRenderer.useWorldSpace = false;
            lineRenderer.alignment = LineAlignment.TransformZ;
            lineRenderer.textureMode = LineTextureMode.Stretch;
            lineRenderer.startWidth = tapeWidthMeters;
            lineRenderer.endWidth = tapeWidthMeters;
            lineRenderer.loop = loop;
            lineRenderer.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        }

        private void TriggerTrackDrawPlayable()
        {
            if (trackDrawController == null)
            {
                trackDrawController = GetComponent<TrackDrawPlayableController>();
            }
            if (trackDrawController == null) return;

            trackDrawController.SetTrackRenderers(
                m_TrackExterior,
                m_TrackInterior,
                m_TrackStartline
            );

            // When DynamicRaceGraphManager is present, let it own the exact 3-step PreRace sequence
            // (Step 1: Track Draw -> Step 2: Lead-up Music -> Step 3: Start Lights Lift).
            if (dynamicRaceGraphManager == null)
            {
                dynamicRaceGraphManager = GetComponent<DynamicRaceGraphManager>()
                    ?? FindAnyObjectByType<DynamicRaceGraphManager>(FindObjectsInactive.Include);
            }

            if (dynamicRaceGraphManager != null)
            {
                dynamicRaceGraphManager.NotifyTrackRenderersReady(trackDrawController, startLightLiftController);
                return;
            }

            // Standalone fallback when no DynamicRaceGraphManager is in the scene:
            // Step 1: Track Draw -> Step 2: Camera move to track center -> Step 3: Lift ~2x Start Lights
            double drawStartTime = Time.timeAsDouble;
            double currentTime = Time.timeAsDouble;

            trackDrawController.PlayOrSeekTrackDraw(
                drawStartTime: drawStartTime,
                currentClockTime: currentTime,
                durationOverride: trackDrawDurationSeconds
            );

            if (_standalonePostDrawCoroutine != null)
            {
                StopCoroutine(_standalonePostDrawCoroutine);
            }
            _standalonePostDrawCoroutine = StartCoroutine(StandalonePostDrawCameraAndLightsCoroutine());
        }

        private IEnumerator StandalonePostDrawCameraAndLightsCoroutine()
        {
            if (startLightLiftController != null)
            {
                startLightLiftController.ResetToLowered();
            }

            if (trackDrawDurationSeconds > 0.01)
            {
                yield return new WaitForSeconds((float)trackDrawDurationSeconds);
            }

            float camDuration = (float)System.Math.Max(0.1, postDrawCameraMoveDurationSeconds);
            if (!Application.isBatchMode)
            {
                var framer = FindAnyObjectByType<TrackCameraFramer>(FindObjectsInactive.Include);
                if (framer != null)
                {
                    framer.MoveToTrackCenterFramingStartLineAndLights(
                        trackRoot: transform,
                        startLightRig: startLightRig,
                        startLineRenderer: m_startLineRenderer,
                        outerBoundaryRenderer: m_exteriorLineRenderer,
                        durationSeconds: camDuration,
                        snapImmediate: false);
                }
                else if (Camera.main != null)
                {
                    TrackCameraFramer.ComputeTrackCenterFramingPose(
                        trackRoot: transform,
                        startLightRig: startLightRig,
                        startLineRenderer: m_startLineRenderer,
                        outerBoundaryRenderer: m_exteriorLineRenderer,
                        camHeightLocal: 0.72f,
                        lookHeightLocal: 0.24f,
                        minDistLocal: 0.95f,
                        maxDistLocal: 2.20f,
                        out Vector3 targetCamWorldPos,
                        out Vector3 lookTargetWorldPos);

                    StartCoroutine(TrackCameraFramer.TransitionFramingCoroutine(
                        Camera.main,
                        Camera.main.transform.root,
                        targetCamWorldPos,
                        lookTargetWorldPos,
                        camDuration));
                }
            }

            float waitForLights = camDuration + (float)System.Math.Max(0.0, startLightLiftDelayAfterCameraMoveSeconds);
            if (waitForLights > 0.01f)
            {
                yield return new WaitForSeconds(waitForLights);
            }

            if (startLightLiftController != null)
            {
                double liftNow = Time.timeAsDouble;
                startLightLiftController.PlayOrSeekLift(
                    liftStartTime: liftNow,
                    currentClockTime: liftNow,
                    durationOverride: startLightLiftDurationSeconds
                );
                startLightLiftController.SetBulbStateTrigger("PreRace");
            }

            _standalonePostDrawCoroutine = null;
        }
    }
}