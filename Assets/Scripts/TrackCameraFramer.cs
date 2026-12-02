using System.Collections;
using System.Collections.Generic;
using Assets.Scripts.Cars;
using Fusion;
using UnityEngine;

public class TrackCameraFramer : MonoBehaviour
{
    [Tooltip("Assign the RaceTrackShell permanently located at 0,0,0")]
    public Transform trackTarget;

    [Header("Post-Draw Track-Center Framing (Track-Local Units)")]
    [Tooltip("Camera height above track surface (in track-local meters) when framing the start line & ~2x start lights.")]
    [SerializeField, Min(0.2f)] private float centerCameraHeightLocal = 0.72f;

    [Tooltip("Look-target height above start line surface (in track-local meters) to frame both start line/cars and raised ~2x start lights.")]
    [SerializeField, Min(0.05f)] private float startLineLookHeightLocal = 0.24f;

    [Tooltip("Minimum horizontal distance from start line (in track-local meters) so the ~2x start lights and spawning cars fit cleanly in view.")]
    [SerializeField, Min(0.4f)] private float minDistanceFromStartLineLocal = 0.95f;

    [Tooltip("Maximum horizontal distance from start line (in track-local meters) so the start line and lights stay prominent.")]
    [SerializeField, Min(0.8f)] private float maxDistanceFromStartLineLocal = 2.20f;

    [Tooltip("Default smooth transition duration in seconds after track drawing finishes.")]
    [SerializeField, Min(0.1f)] private float defaultTransitionDurationSeconds = 2.0f;

    [Header("IN_PROGRESS Dynamic Car-Following Perspective (Track-Local Units)")]
    [Tooltip("Trailing distance behind active car(s) for an elevated tactical chase / god's-eye view.")]
    [SerializeField, Min(0.4f)] private float followDistanceLocal = 1.15f;

    [Tooltip("Elevated height above active car(s) to provide a clear god's-eye chase view without ground rush.")]
    [SerializeField, Min(0.4f)] private float followHeightLocal = 1.05f;

    [Tooltip("Forward look-ahead distance ahead of the car(s) so upcoming corners stay framed.")]
    [SerializeField, Min(0f)] private float followLookAheadLocal = 0.35f;

    [Tooltip("Blend duration when shifting from the start-line view into dynamic car-follow on IN_PROGRESS.")]
    [SerializeField, Min(0.1f)] private float followBlendDurationSeconds = 1.0f;

    [Tooltip("Position smoothing speed for WebXR/non-VR follow camera.")]
    [SerializeField, Min(0.5f)] private float followPositionSmoothing = 5.0f;

    [Tooltip("Rotation smoothing speed for WebXR/non-VR follow camera.")]
    [SerializeField, Min(0.5f)] private float followRotationSmoothing = 5.5f;

    [Tooltip("Heading smoothing speed so rapid car telemetry jitter never shakes the chase angle.")]
    [SerializeField, Min(0.5f)] private float followHeadingSmoothing = 3.0f;

    [Tooltip("Comfort-capped XZ rig translation speed for Quest/XR follow mode (never fights HMD rotation).")]
    [SerializeField, Min(0.5f)] private float xrFollowPositionSmoothing = 2.5f;

    [Tooltip("Deadzone angle (degrees) before gently yaw-aligning the XR rig toward the active car(s).")]
    [SerializeField, Range(10f, 90f)] private float xrFollowYawDeadzoneDegrees = 35f;

    [Tooltip("Max gentle XR rig yaw rate (degrees/sec) when cars move far outside the headset forward cone.")]
    [SerializeField, Min(0f)] private float xrFollowMaxYawDegPerSec = 28f;

    /// <summary>
    /// Reusable LateUpdate-driven state for smooth car-following across both TrackCameraFramer
    /// and standalone DynamicRaceGraphManager fallback (runs strictly after physics, telemetry,
    /// Fusion Render() interpolation, and OVRCameraRig updates).
    /// </summary>
    public sealed class CarFollowState
    {
        public bool IsActive;
        public Transform TrackRoot;
        public Transform XrEnvironmentRoot;
        public Vector3 SmoothedHeading = Vector3.forward;
        public Vector3 PrevCentroid;
        public bool HasPrevCentroid;
        public Vector3 BlendStartPos;
        public Quaternion BlendStartRot = Quaternion.identity;
        public float BlendElapsed;
        public float BlendDuration = 1.0f;
        public bool SnapNextFrame;
        public readonly List<Transform> ActiveCars = new List<Transform>(8);

        public void Begin(
            Camera activeCam,
            Transform xrRoot,
            Transform trackRoot,
            float blendDuration,
            bool snapImmediate)
        {
            TrackRoot = trackRoot;
            XrEnvironmentRoot = xrRoot;
            SmoothedHeading = trackRoot != null ? trackRoot.forward : Vector3.forward;
            PrevCentroid = Vector3.zero;
            HasPrevCentroid = false;
            BlendStartPos = activeCam != null ? activeCam.transform.position : Vector3.zero;
            BlendStartRot = activeCam != null ? activeCam.transform.rotation : Quaternion.identity;
            BlendDuration = Mathf.Max(0.05f, blendDuration);
            BlendElapsed = snapImmediate ? BlendDuration : 0f;
            SnapNextFrame = snapImmediate;
            IsActive = true;
        }

        public void Stop()
        {
            IsActive = false;
            HasPrevCentroid = false;
            ActiveCars.Clear();
        }
    }

    private Coroutine _transitionCoroutine;
    private readonly CarFollowState _followState = new CarFollowState();

    public bool IsTransitioning => _transitionCoroutine != null;
    public bool IsFollowingCars => _followState.IsActive;

    private void LateUpdate()
    {
        if (!_followState.IsActive) return;
        if (GRL.BroadcastCamera.NascarBroadcastDirector.IsControllingCamera) return;

        Camera activeCam = ResolveActiveCamera(transform);
        if (activeCam == null) return;

        // Safely re-acquire trackTarget if it was reloaded/reassigned
        if (_followState.TrackRoot == null && trackTarget != null)
        {
            _followState.TrackRoot = trackTarget;
        }
        if (_followState.TrackRoot == null) return;

        StepCarFollowLateUpdate(
            _followState,
            activeCam,
            Time.deltaTime,
            followDistanceLocal,
            followHeightLocal,
            followLookAheadLocal,
            followPositionSmoothing,
            followRotationSmoothing,
            followHeadingSmoothing,
            xrFollowPositionSmoothing,
            xrFollowYawDeadzoneDegrees,
            xrFollowMaxYawDegPerSec);
    }

    public static Camera ResolveActiveCamera(Transform fallbackSearchRoot = null)
    {
        if (Camera.main != null && Camera.main.isActiveAndEnabled)
        {
            return Camera.main;
        }

        if (fallbackSearchRoot != null)
        {
            Camera[] cams = fallbackSearchRoot.root.GetComponentsInChildren<Camera>(false);
            for (int i = 0; i < cams.Length; i++)
            {
                if (cams[i] != null && cams[i].isActiveAndEnabled)
                {
                    return cams[i];
                }
            }
        }

        return Camera.main;
    }

    public void FrameTrackView()
    {
        CancelCameraTransition();
        StopCarFollow();

        Camera activeCam = ResolveActiveCamera(transform);
        if (activeCam == null)
        {
            Debug.LogError("[Camera Framer] No camera tagged 'MainCamera' found in the scene.");
            return;
        }

        if (UnityEngine.XR.XRSettings.enabled)
        {
            Transform environmentRoot = transform.root;
            if (trackTarget == null) return;

            Vector3 directionToTrack = trackTarget.position - activeCam.transform.position;
            directionToTrack.y = 0;

            Vector3 currentGaze = activeCam.transform.forward;
            currentGaze.y = 0;

            float angleOffset = Vector3.SignedAngle(currentGaze, directionToTrack, Vector3.up);
            environmentRoot.RotateAround(activeCam.transform.position, Vector3.up, angleOffset);

            Debug.Log("[Camera Framer] VR gaze aligned to track.");
        }
        else
        {
            activeCam.transform.position = new Vector3(
                -0.5f,
                0.31999945640563967f,
                0.005000114440917969f
            );

            activeCam.transform.rotation = new Quaternion(
                0.23928776383399964f,
                0.6618271470069885f,
                -0.23638209700584413f,
                0.6699625253677368f
            );

            activeCam.transform.localScale = Vector3.one;

            Debug.Log("[Camera Framer] Camera snapped to exact CenterEyeAnchor JSON transform.");
        }
    }

    /// <summary>
    /// Smoothly transitions the camera into the center of the track looking toward/down at the start line
    /// and the ~2x scaled start lights right after track drawing finishes (before the start lights lift).
    /// </summary>
    public void MoveToTrackCenterFramingStartLineAndLights(
        Transform trackRoot,
        Transform startLightRig = null,
        LineRenderer startLineRenderer = null,
        LineRenderer outerBoundaryRenderer = null,
        float durationSeconds = -1f,
        bool snapImmediate = false)
    {
        if (trackRoot != null)
        {
            trackTarget = trackRoot;
        }

        if (trackTarget == null)
        {
            Debug.LogWarning("[Camera Framer] Cannot move to track center: trackTarget is null.");
            return;
        }

        Camera activeCam = ResolveActiveCamera(transform);
        if (activeCam == null)
        {
            Debug.LogWarning("[Camera Framer] Cannot move to track center: no active camera found.");
            return;
        }

        ComputeTrackCenterFramingPose(
            trackTarget,
            startLightRig,
            startLineRenderer,
            outerBoundaryRenderer,
            centerCameraHeightLocal,
            startLineLookHeightLocal,
            minDistanceFromStartLineLocal,
            maxDistanceFromStartLineLocal,
            out Vector3 targetCamWorldPos,
            out Vector3 lookTargetWorldPos);

        CancelCameraTransition();
        StopCarFollow();

        float effectiveDuration = durationSeconds > 0f ? durationSeconds : defaultTransitionDurationSeconds;
        if (snapImmediate || effectiveDuration <= 0.01f)
        {
            ApplyImmediateFraming(activeCam, transform.root, targetCamWorldPos, lookTargetWorldPos);
            return;
        }

        _transitionCoroutine = StartCoroutine(TransitionFramingCoroutine(
            activeCam,
            transform.root,
            targetCamWorldPos,
            lookTargetWorldPos,
            effectiveDuration));
    }

    /// <summary>
    /// Switches into LateUpdate-driven dynamic car-following chase perspective on IN_PROGRESS.
    /// - WebXR / Non-VR: smoothly trails behind & looks down at the active car(s).
    /// - Quest / XR: smoothly translates [Local_XR_Environment] in XZ around the user without fighting HMD rotation.
    /// </summary>
    public void StartCarFollow(Transform trackRoot, bool snapImmediate = false)
    {
        if (GRL.BroadcastCamera.NascarBroadcastDirector.IsControllingCamera) return;

        if (trackRoot != null)
        {
            trackTarget = trackRoot;
        }

        if (trackTarget == null)
        {
            Debug.LogWarning("[Camera Framer] Cannot start car follow: trackTarget is null.");
            return;
        }

        Camera activeCam = ResolveActiveCamera(transform);
        if (activeCam == null)
        {
            Debug.LogWarning("[Camera Framer] Cannot start car follow: no active camera found.");
            return;
        }

        CancelCameraTransition();

        Transform xrRoot = LocalXRPersistence.Instance != null
            ? LocalXRPersistence.Instance.transform
            : transform.root;

        _followState.Begin(activeCam, xrRoot, trackTarget, followBlendDurationSeconds, snapImmediate);
        Debug.Log($"[Camera Framer] Started LateUpdate IN_PROGRESS dynamic car-follow (track='{trackTarget.name}', XR={UnityEngine.XR.XRSettings.enabled}, snap={snapImmediate}).");
    }

    public void StopCarFollow()
    {
        _followState.Stop();
    }

    public void CancelCameraTransition()
    {
        if (_transitionCoroutine != null)
        {
            StopCoroutine(_transitionCoroutine);
            _transitionCoroutine = null;
        }
    }

    /// <summary>
    /// Resolves active car transforms scoped to the given trackRoot's scene/hierarchy.
    /// Priority:
    ///   1) Local player's InputAuthority car (if active)
    ///   2) Active LiveCar / SimCar targets
    ///   3) Active GhostCar targets if no live/sim car is active
    /// Also detects dynamically spawned or active-visual cars even if CarState isn't present.
    /// </summary>
    public static int ResolveActiveCarTargets(Transform trackRoot, List<Transform> results)
    {
        results.Clear();
        if (trackRoot == null) return 0;

        Transform localPlayerCar = null;
        List<Transform> priorityCars = null;
        List<Transform> ghostCars = null;

        // 1. Scan trackRoot hierarchy (including BakedVehiclePool)
        CollectCarsUnderRoot(trackRoot, ref localPlayerCar, ref priorityCars, ref ghostCars);

        // 2. Also scan the same Unity scene for any dynamically spawned CarState/CarDataNetwork outside trackRoot
        var scene = trackRoot.gameObject.scene;
        if (scene.IsValid() && scene.isLoaded)
        {
            foreach (GameObject rootObj in scene.GetRootGameObjects())
            {
                if (rootObj == null || rootObj.transform == trackRoot) continue;
                CollectCarsUnderRoot(rootObj.transform, ref localPlayerCar, ref priorityCars, ref ghostCars);
            }
        }

        if (localPlayerCar != null)
        {
            results.Add(localPlayerCar);
            return 1;
        }

        if (priorityCars != null && priorityCars.Count > 0)
        {
            results.AddRange(priorityCars);
            return results.Count;
        }

        if (ghostCars != null && ghostCars.Count > 0)
        {
            results.AddRange(ghostCars);
            return results.Count;
        }

        return 0;
    }

    private static void CollectCarsUnderRoot(
        Transform searchRoot,
        ref Transform localPlayerCar,
        ref List<Transform> priorityCars,
        ref List<Transform> ghostCars)
    {
        if (searchRoot == null) return;

        CarState[] states = searchRoot.GetComponentsInChildren<CarState>(true);
        for (int i = 0; i < states.Length; i++)
        {
            CarState state = states[i];
            if (state == null || !state.gameObject.activeInHierarchy) continue;

            bool isActive = state.IsActive || HasAnyActiveVisualMesh(state);
            if (!isActive) continue;

            // Prefer the local player's controlled simulated car if present
            if (state.Object != null && state.Object.IsValid && state.Object.HasInputAuthority)
            {
                localPlayerCar = state.transform;
            }

            bool isGhost = state.name.StartsWith("GhostCar", System.StringComparison.OrdinalIgnoreCase);
            if (!isGhost)
            {
                priorityCars ??= new List<Transform>(4);
                if (!priorityCars.Contains(state.transform)) priorityCars.Add(state.transform);
            }
            else
            {
                ghostCars ??= new List<Transform>(2);
                if (!ghostCars.Contains(state.transform)) ghostCars.Add(state.transform);
            }
        }

        // Fallback for dynamically spawned cars with CarDataNetwork but no CarState
        if (states.Length == 0)
        {
            CarDataNetwork[] dataCars = searchRoot.GetComponentsInChildren<CarDataNetwork>(false);
            for (int i = 0; i < dataCars.Length; i++)
            {
                CarDataNetwork data = dataCars[i];
                if (data == null || !data.gameObject.activeInHierarchy) continue;
                if (data.GetComponent<CarState>() != null) continue;

                bool isGhost = data.name.IndexOf("ghost", System.StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isGhost)
                {
                    priorityCars ??= new List<Transform>(4);
                    if (!priorityCars.Contains(data.transform)) priorityCars.Add(data.transform);
                }
                else
                {
                    ghostCars ??= new List<Transform>(2);
                    if (!ghostCars.Contains(data.transform)) ghostCars.Add(data.transform);
                }
            }
        }
    }

    private static bool HasAnyActiveVisualMesh(CarState state)
    {
        if (state == null || state.VisualMeshes == null) return false;
        for (int i = 0; i < state.VisualMeshes.Length; i++)
        {
            GameObject go = state.VisualMeshes[i];
            if (go != null && go != state.gameObject && go.activeInHierarchy)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Advances dynamic car-following by one frame inside LateUpdate (after physics, Fusion Render(),
    /// and OVRCameraRig pose updates). Shared by TrackCameraFramer and DynamicRaceGraphManager fallback.
    /// </summary>
    public static void StepCarFollowLateUpdate(
        CarFollowState state,
        Camera activeCam,
        float dt,
        float followDistLocal = 1.15f,
        float followHeightLocal = 1.05f,
        float lookAheadLocal = 0.35f,
        float posSmooth = 5.0f,
        float rotSmooth = 5.5f,
        float headingSmooth = 3.0f,
        float xrPosSmooth = 2.5f,
        float xrYawDeadzoneDeg = 35f,
        float xrMaxYawDegPerSec = 28f)
    {
        if (state == null || !state.IsActive || activeCam == null || state.TrackRoot == null) return;
        if (dt <= 0.00001f) return;

        Transform trackRoot = state.TrackRoot;
        float trackScale = Mathf.Max(0.1f, Mathf.Abs(trackRoot.lossyScale.x));
        int count = ResolveActiveCarTargets(trackRoot, state.ActiveCars);

        Vector3 focusPos;
        float spreadRadius = 0f;

        if (count > 0)
        {
            Vector3 sumPos = Vector3.zero;
            Vector3 sumFwd = Vector3.zero;
            int validCount = 0;

            for (int i = 0; i < count; i++)
            {
                Transform carTf = state.ActiveCars[i];
                if (carTf == null) continue;
                sumPos += carTf.position;
                validCount++;

                Vector3 f = carTf.forward;
                f.y = 0f;
                if (f.sqrMagnitude > 0.0001f) sumFwd += f.normalized;
            }

            if (validCount > 0)
            {
                focusPos = sumPos / validCount;

                if (validCount > 1)
                {
                    for (int i = 0; i < count; i++)
                    {
                        Transform carTf = state.ActiveCars[i];
                        if (carTf == null) continue;
                        float d = Vector3.Distance(focusPos, carTf.position);
                        if (d > spreadRadius) spreadRadius = d;
                    }
                }

                Vector3 rawHeading = sumFwd.sqrMagnitude > 0.0001f ? sumFwd.normalized : state.SmoothedHeading;
                if (state.HasPrevCentroid)
                {
                    Vector3 moveDelta = focusPos - state.PrevCentroid;
                    moveDelta.y = 0f;
                    float speed = moveDelta.magnitude / dt;
                    if (speed > 0.06f * trackScale)
                    {
                        rawHeading = Vector3.Slerp(rawHeading, moveDelta.normalized, 0.7f);
                    }
                }

                state.PrevCentroid = focusPos;
                state.HasPrevCentroid = true;

                rawHeading.y = 0f;
                if (rawHeading.sqrMagnitude > 0.0001f)
                {
                    float hLerp = 1f - Mathf.Exp(-headingSmooth * dt);
                    state.SmoothedHeading = Vector3.Slerp(state.SmoothedHeading, rawHeading.normalized, hLerp);
                    state.SmoothedHeading.y = 0f;
                    if (state.SmoothedHeading.sqrMagnitude > 0.0001f) state.SmoothedHeading.Normalize();
                }
            }
            else
            {
                focusPos = trackRoot.position;
                state.HasPrevCentroid = false;
            }
        }
        else
        {
            // Graceful overlook fallback if cars haven't spawned/activated yet or were despawned
            focusPos = trackRoot.position;
            state.HasPrevCentroid = false;
        }

        float dynamicDist = (followDistLocal * trackScale) + (spreadRadius * 0.65f);
        float dynamicHeight = (followHeightLocal * trackScale) + (spreadRadius * 0.45f);
        float dynamicLookAhead = (count > 0 ? lookAheadLocal : 0f) * trackScale;

        Vector3 desiredCamPos = focusPos
            - (state.SmoothedHeading * dynamicDist)
            + (Vector3.up * dynamicHeight);

        Vector3 desiredLookPos = focusPos
            + (state.SmoothedHeading * dynamicLookAhead)
            + (Vector3.up * (0.06f * trackScale));

        if (!UnityEngine.XR.XRSettings.enabled)
        {
            // WEBXR / NON-VR / SPECTATOR: smoothly lerp position & look rotation directly in LateUpdate
            Vector3 lookDir = desiredLookPos - desiredCamPos;
            Quaternion desiredRot = lookDir.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(lookDir.normalized, Vector3.up)
                : activeCam.transform.rotation;

            if (state.SnapNextFrame)
            {
                activeCam.transform.position = desiredCamPos;
                activeCam.transform.rotation = desiredRot;
                state.SnapNextFrame = false;
                state.BlendElapsed = state.BlendDuration;
            }
            else if (state.BlendElapsed < state.BlendDuration)
            {
                state.BlendElapsed += dt;
                float u = Mathf.Clamp01(state.BlendElapsed / state.BlendDuration);
                float s = u * u * (3f - 2f * u);
                activeCam.transform.position = Vector3.Lerp(state.BlendStartPos, desiredCamPos, s);
                activeCam.transform.rotation = Quaternion.Slerp(state.BlendStartRot, desiredRot, s);
            }
            else
            {
                float pAlpha = 1f - Mathf.Exp(-posSmooth * dt);
                float rAlpha = 1f - Mathf.Exp(-rotSmooth * dt);
                activeCam.transform.position = Vector3.Lerp(activeCam.transform.position, desiredCamPos, pAlpha);
                activeCam.transform.rotation = Quaternion.Slerp(activeCam.transform.rotation, desiredRot, rAlpha);
            }
        }
        else
        {
            // QUEST / XR HEADSET: smoothly translate local XR environment/tracking root in XZ around the user
            // without ever writing activeCam.transform.rotation or fighting HMD head-tracking.
            Transform envRoot = state.XrEnvironmentRoot != null ? state.XrEnvironmentRoot : activeCam.transform.root;
            if (envRoot == null) return;

            Vector3 headPos = activeCam.transform.position;
            Vector3 deltaXZ = new Vector3(desiredCamPos.x - headPos.x, 0f, desiredCamPos.z - headPos.z);

            if (state.SnapNextFrame)
            {
                envRoot.position += deltaXZ;
                Vector3 snapDir = desiredLookPos - activeCam.transform.position;
                snapDir.y = 0f;
                Vector3 snapGaze = activeCam.transform.forward;
                snapGaze.y = 0f;
                if (snapDir.sqrMagnitude > 0.0001f && snapGaze.sqrMagnitude > 0.0001f)
                {
                    float snapYaw = Vector3.SignedAngle(snapGaze, snapDir, Vector3.up);
                    envRoot.RotateAround(activeCam.transform.position, Vector3.up, snapYaw);
                }
                state.SnapNextFrame = false;
            }
            else
            {
                float xrAlpha = 1f - Mathf.Exp(-xrPosSmooth * dt);
                envRoot.position += deltaXZ * xrAlpha;

                // Gentle deadzoned comfort-capped yaw assist ONLY when car(s) move far outside forward cone
                if (xrMaxYawDegPerSec > 0.1f)
                {
                    Vector3 updatedHead = activeCam.transform.position;
                    Vector3 toFocus = desiredLookPos - updatedHead;
                    toFocus.y = 0f;
                    Vector3 gaze = activeCam.transform.forward;
                    gaze.y = 0f;

                    if (toFocus.sqrMagnitude > 0.001f && gaze.sqrMagnitude > 0.001f)
                    {
                        float yawErr = Vector3.SignedAngle(gaze, toFocus, Vector3.up);
                        if (Mathf.Abs(yawErr) > xrYawDeadzoneDeg)
                        {
                            float excess = Mathf.Sign(yawErr) * (Mathf.Abs(yawErr) - xrYawDeadzoneDeg);
                            float maxStep = xrMaxYawDegPerSec * dt;
                            float stepYaw = Mathf.Clamp(excess * 1.5f * dt, -maxStep, maxStep);
                            envRoot.RotateAround(updatedHead, Vector3.up, stepYaw);
                        }
                    }
                }
            }
        }
    }

    public static void ComputeTrackCenterFramingPose(
        Transform trackRoot,
        Transform startLightRig,
        LineRenderer startLineRenderer,
        LineRenderer outerBoundaryRenderer,
        float camHeightLocal,
        float lookHeightLocal,
        float minDistLocal,
        float maxDistLocal,
        out Vector3 targetCamWorldPos,
        out Vector3 lookTargetWorldPos)
    {
        Vector3 trackCenterLocal = Vector3.zero;
        if (TryGetRendererLocalCenter(trackRoot, outerBoundaryRenderer, out Vector3 computedCenter))
        {
            trackCenterLocal = new Vector3(computedCenter.x, 0f, computedCenter.z);
        }

        Vector3 startLineLocal = new Vector3(1.55f, 0.005f, 0f);
        if (TryGetRendererLocalCenter(trackRoot, startLineRenderer, out Vector3 slCenter))
        {
            startLineLocal = new Vector3(slCenter.x, 0.005f, slCenter.z);
        }
        else if (startLightRig != null)
        {
            Vector3 rigLocal = trackRoot.InverseTransformPoint(startLightRig.position);
            startLineLocal = new Vector3(rigLocal.x, 0.005f, rigLocal.z);
        }

        Vector3 fromStartToCenter = trackCenterLocal - startLineLocal;
        fromStartToCenter.y = 0f;
        float horizDist = fromStartToCenter.magnitude;
        Vector3 backDir;

        if (horizDist > 0.05f)
        {
            backDir = fromStartToCenter / horizDist;
        }
        else if (startLightRig != null)
        {
            Vector3 rigFwdLocal = trackRoot.InverseTransformDirection(startLightRig.forward);
            rigFwdLocal.y = 0f;
            backDir = rigFwdLocal.sqrMagnitude > 0.001f ? -rigFwdLocal.normalized : Vector3.left;
            horizDist = Mathf.Clamp(1.45f, minDistLocal, maxDistLocal);
        }
        else
        {
            backDir = Vector3.left;
            horizDist = Mathf.Clamp(1.45f, minDistLocal, maxDistLocal);
        }

        float clampedDist = Mathf.Clamp(horizDist, minDistLocal, maxDistLocal);
        Vector3 camLocalPos = new Vector3(
            startLineLocal.x + backDir.x * clampedDist,
            Mathf.Max(0.2f, camHeightLocal),
            startLineLocal.z + backDir.z * clampedDist);

        Vector3 lookLocalPos = new Vector3(
            startLineLocal.x,
            Mathf.Max(0.05f, lookHeightLocal),
            startLineLocal.z);

        targetCamWorldPos = trackRoot.TransformPoint(camLocalPos);
        lookTargetWorldPos = trackRoot.TransformPoint(lookLocalPos);
    }

    public static void ApplyImmediateFraming(
        Camera activeCam,
        Transform xrEnvironmentRoot,
        Vector3 targetCamWorldPos,
        Vector3 lookTargetWorldPos)
    {
        if (activeCam == null) return;

        if (UnityEngine.XR.XRSettings.enabled)
        {
            Transform envRoot = xrEnvironmentRoot != null ? xrEnvironmentRoot : activeCam.transform.root;
            if (envRoot == null) return;

            Vector3 headPos = activeCam.transform.position;
            Vector3 deltaXZ = new Vector3(targetCamWorldPos.x - headPos.x, 0f, targetCamWorldPos.z - headPos.z);
            envRoot.position += deltaXZ;

            Vector3 updatedHeadPos = activeCam.transform.position;
            Vector3 desiredDir = lookTargetWorldPos - updatedHeadPos;
            desiredDir.y = 0f;
            Vector3 currentGaze = activeCam.transform.forward;
            currentGaze.y = 0f;

            if (desiredDir.sqrMagnitude > 0.0001f && currentGaze.sqrMagnitude > 0.0001f)
            {
                float yawAngle = Vector3.SignedAngle(currentGaze, desiredDir, Vector3.up);
                envRoot.RotateAround(updatedHeadPos, Vector3.up, yawAngle);
            }
        }
        else
        {
            activeCam.transform.position = targetCamWorldPos;
            Vector3 lookDir = lookTargetWorldPos - targetCamWorldPos;
            if (lookDir.sqrMagnitude > 0.0001f)
            {
                activeCam.transform.rotation = Quaternion.LookRotation(lookDir.normalized, Vector3.up);
            }
        }
    }

    public static IEnumerator TransitionFramingCoroutine(
        Camera activeCam,
        Transform xrEnvironmentRoot,
        Vector3 targetCamWorldPos,
        Vector3 lookTargetWorldPos,
        float durationSeconds)
    {
        if (activeCam == null) yield break;

        bool isXr = UnityEngine.XR.XRSettings.enabled;
        float duration = Mathf.Max(0.05f, durationSeconds);

        if (!isXr)
        {
            Vector3 startPos = activeCam.transform.position;
            Quaternion startRot = activeCam.transform.rotation;
            Vector3 finalLookDir = lookTargetWorldPos - targetCamWorldPos;
            Quaternion targetRot = finalLookDir.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(finalLookDir.normalized, Vector3.up)
                : startRot;

            float elapsed = 0f;
            while (elapsed < duration)
            {
                if (activeCam == null) yield break;
                elapsed += Time.deltaTime;
                float u = Mathf.Clamp01(elapsed / duration);
                float s = u * u * (3f - 2f * u);

                activeCam.transform.position = Vector3.Lerp(startPos, targetCamWorldPos, s);
                activeCam.transform.rotation = Quaternion.Slerp(startRot, targetRot, s);
                yield return null;
            }

            if (activeCam != null)
            {
                activeCam.transform.position = targetCamWorldPos;
                activeCam.transform.rotation = targetRot;
            }
        }
        else
        {
            Transform envRoot = xrEnvironmentRoot != null ? xrEnvironmentRoot : activeCam.transform.root;
            if (envRoot == null) yield break;

            Vector3 startHeadPos = activeCam.transform.position;
            Vector3 totalDeltaXZ = new Vector3(
                targetCamWorldPos.x - startHeadPos.x,
                0f,
                targetCamWorldPos.z - startHeadPos.z);

            Vector3 desiredFinalDir = lookTargetWorldPos - targetCamWorldPos;
            desiredFinalDir.y = 0f;
            Vector3 startGaze = activeCam.transform.forward;
            startGaze.y = 0f;

            float totalYawDeg = (desiredFinalDir.sqrMagnitude > 0.0001f && startGaze.sqrMagnitude > 0.0001f)
                ? Vector3.SignedAngle(startGaze, desiredFinalDir, Vector3.up)
                : 0f;

            float prevSmooth = 0f;
            float elapsed = 0f;
            while (elapsed < duration)
            {
                if (activeCam == null || envRoot == null) yield break;
                elapsed += Time.deltaTime;
                float u = Mathf.Clamp01(elapsed / duration);
                float s = u * u * (3f - 2f * u);
                float step = s - prevSmooth;
                prevSmooth = s;

                envRoot.position += totalDeltaXZ * step;
                if (Mathf.Abs(totalYawDeg * step) > 0.0001f)
                {
                    envRoot.RotateAround(activeCam.transform.position, Vector3.up, totalYawDeg * step);
                }
                yield return null;
            }
        }
    }

    private static bool TryGetRendererLocalCenter(Transform trackRoot, LineRenderer lineRenderer, out Vector3 localCenter)
    {
        localCenter = Vector3.zero;
        if (trackRoot == null || lineRenderer == null || lineRenderer.positionCount < 2)
            return false;

        int count = lineRenderer.positionCount;
        Vector3[] positions = new Vector3[count];
        int retrieved = lineRenderer.GetPositions(positions);
        if (retrieved < 2)
            return false;

        Vector3 min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        Vector3 max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

        for (int i = 0; i < retrieved; i++)
        {
            Vector3 worldPt = lineRenderer.useWorldSpace
                ? positions[i]
                : lineRenderer.transform.TransformPoint(positions[i]);
            Vector3 localPt = trackRoot.InverseTransformPoint(worldPt);
            min = Vector3.Min(min, localPt);
            max = Vector3.Max(max, localPt);
        }

        localCenter = (min + max) * 0.5f;
        return true;
    }
}
