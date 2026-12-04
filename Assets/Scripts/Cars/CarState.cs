using Assets.GRL.Scripts.Managers;
using Fusion;
using System.Collections.Generic;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// Controls active/pooled state, start-line staging hold (for Live & SIM cars prior to IN_PROGRESS),
    /// and visibility for baked Fusion vehicle Scene Objects without calling GameObject.SetActive(false)
    /// on the NetworkObject root.
    /// </summary>
    public class CarState : NetworkBehaviour
    {
        [Header("Pooled Visuals & Colliders")]
        [SerializeField] public GameObject[] VisualMeshes;
        [SerializeField] public Collider[] CarColliders;

        [Networked, OnChangedRender(nameof(OnActiveStateChanged))]
        public NetworkBool IsActive { get; set; }

        [Networked]
        public NetworkBool IsHoldingAtStartLine { get; set; }

        private bool _hasAppliedInitialState;
        private bool _lastAppliedActive;
        private MasterTelemetrySubscriber _telemetrySubscriber;
        private RaceAnimationController _raceAnimationController;
        private string _registeredVid;

        private bool _hasStagingPose;
        private Vector3 _stagedLocalPosition;
        private Quaternion _stagedLocalRotation = Quaternion.identity;

        private void Awake()
        {
            EnsureComponentArrays();
            // Hide pooled visuals/colliders on scene load while keeping root GameObject active for Fusion baking.
            ToggleVisibility(false);
        }

        public override void Spawned()
        {
            EnsureComponentArrays();
            // Apply initial snapshot state on both server and clients (including late joiners).
            ToggleVisibility(IsActive);

            // Wire client-only (!Runner.IsServer) Lap Cross rising popup & chime on every car
            if (Runner != null && !Runner.IsServer && !Application.isBatchMode)
            {
                if (GetComponent<CarLapCrossFeedback>() == null)
                {
                    gameObject.AddComponent<CarLapCrossFeedback>();
                }
            }
        }

        public override void FixedUpdateNetwork()
        {
            if (Object == null || !Object.IsValid || !HasStateAuthority) return;
            if (!IsActive || !_hasStagingPose) return;

            if (IsRaceInProgress())
            {
                // Release hold cleanly as soon as the race enters IN_PROGRESS
                _hasStagingPose = false;
                IsHoldingAtStartLine = false;
                return;
            }

            // Hold staged Live/SIM cars cleanly at the start-line pose during PRE_RACE / COUNTDOWN
            IsHoldingAtStartLine = true;
            if ((transform.localPosition - _stagedLocalPosition).sqrMagnitude > 0.000001f
                || Quaternion.Angle(transform.localRotation, _stagedLocalRotation) > 0.05f)
            {
                ApplyLocalPoseAndSyncNetworkTransform(_stagedLocalPosition, _stagedLocalRotation);
            }

            var localizer = GetComponent<SimulatedCarLocalizer>();
            if (localizer != null)
            {
                localizer.SyncPositionToTransform();
            }
        }

        public override void Render()
        {
            bool current = IsActive;
            if (!_hasAppliedInitialState || _lastAppliedActive != current)
            {
                ToggleVisibility(current);
            }
        }

        private void OnActiveStateChanged()
        {
            ToggleVisibility(IsActive);
        }

        /// <summary>
        /// Hub Node Ghost Car rule: returns true if vehicleType == 2, or vid starts with "ghost"
        /// or contains "echoghost" (case-insensitive), or the scene object is named "GhostCar*".
        /// </summary>
        public static bool IsGhostVehicle(string vid, int vehicleType = 1, string objectName = null)
        {
            if (vehicleType == 2) return true;

            if (!string.IsNullOrWhiteSpace(vid))
            {
                string trimmed = vid.Trim();
                if (trimmed.StartsWith("ghost", System.StringComparison.OrdinalIgnoreCase)
                    || trimmed.IndexOf("echoghost", System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(objectName)
                && objectName.StartsWith("GhostCar", System.StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Returns true when this pooled vehicle is an active, non-ghost Simulation Car (SimCar).
        /// </summary>
        public bool IsActiveContestantSimCar(out string resolvedVid)
        {
            resolvedVid = string.Empty;
            if (!IsActive) return false;

            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager == null || !inputManager.IsSimulated) return false;

            var carData = GetComponent<CarDataNetwork>();
            string vid = carData != null ? carData.Vid : string.Empty;
            if (string.IsNullOrWhiteSpace(vid))
            {
                var pub = GetComponent<SimulatedCarTelemetryPublisher>();
                if (pub != null) vid = pub.Vid;
            }

            if (IsGhostVehicle(vid, vehicleType: 1, objectName: name))
            {
                return false;
            }

            resolvedVid = string.IsNullOrWhiteSpace(vid) ? name.ToLowerInvariant() : vid.Trim();
            return true;
        }

        /// <summary>
        /// Server/StateAuthority hook called immediately when the active SimCar finishes its final target lap:
        /// locks/releases active driving input so the car stops racing cleanly while clients enter
        /// the "How I Get Better" post-run replay before session teardown.
        /// </summary>
        public void LockForPostRun()
        {
            if (Object != null && Object.IsValid && !HasStateAuthority) return;

            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager != null)
            {
                inputManager.LockDrivingForPostRun();
            }

            if (Object != null && Object.IsValid && Object.InputAuthority != PlayerRef.None)
            {
                Object.RemoveInputAuthority();
            }
        }

        /// <summary>
        /// Server/StateAuthority entry point to configure car data, optional start-line staging pose,
        /// input/localizer state, telemetry registration, and activate the baked pooled vehicle.
        /// </summary>
        public void ConfigureAndActivate(
            int trackLevelId,
            string vid,
            bool isSimulated,
            Vector2[] outerBoundary = null,
            Vector2[] innerBoundary = null,
            Vector2[] startLine = null,
            Vector3? stagedLocalPosition = null,
            Quaternion? stagedLocalRotation = null,
            bool holdAtStagingUntilInProgress = false)
        {
            if (Object != null && Object.IsValid && !HasStateAuthority)
            {
                Debug.LogWarning($"[CarState] ConfigureAndActivate called without StateAuthority on '{name}'.");
                return;
            }

            // 1. Apply staged start-line pose BEFORE localizer reset so Lap 1 isn't falsely triggered
            if (stagedLocalPosition.HasValue && stagedLocalRotation.HasValue)
            {
                ApplyStagingPose(stagedLocalPosition.Value, stagedLocalRotation.Value, holdAtStagingUntilInProgress);
            }
            else
            {
                _hasStagingPose = false;
                if (Object != null && Object.IsValid && HasStateAuthority)
                {
                    IsHoldingAtStartLine = false;
                }
            }

            // 2. Update networked car metadata
            var carData = GetComponent<CarDataNetwork>();
            if (carData != null)
            {
                carData.LevelId = trackLevelId;
                carData.Vid = vid ?? string.Empty;
            }

            // 3. Configure input manager mode & unlock driving for the new run
            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager != null)
            {
                inputManager.IsSimulated = isSimulated;
                inputManager.UnlockDrivingForRun();
            }

            // 4. Populate track boundaries / start line on SimulatedCarLocalizer & configure 30 Hz SimCar telemetry publisher
            string activeSessionName = (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid
                && !string.IsNullOrWhiteSpace(Runner.SessionInfo.Name))
                ? Runner.SessionInfo.Name.Trim().ToLowerInvariant()
                : string.Empty;

            var telemetryPublisher = GetComponent<SimulatedCarTelemetryPublisher>();
            if (telemetryPublisher != null)
            {
                telemetryPublisher.ConfigureForActivation(activeSessionName, vid, isSimulated);
            }

            var localizer = GetComponent<SimulatedCarLocalizer>();
            if (localizer != null)
            {
                if (outerBoundary != null && outerBoundary.Length > 0)
                {
                    localizer.OuterBoundary = outerBoundary;
                }

                if (innerBoundary != null && innerBoundary.Length > 0)
                {
                    localizer.InnerBoundary = innerBoundary;
                }

                if (startLine != null && startLine.Length > 0)
                {
                    localizer.StartLine = startLine;
                }

                string raceId = !string.IsNullOrEmpty(activeSessionName) ? activeSessionName : localizer.RaceId;
                localizer.ResetForActivation(raceId, vid);
            }

            // 5. Register with the runner/scene-scoped MasterTelemetrySubscriber when a non-empty vid is provided
            if (!string.IsNullOrEmpty(vid))
            {
                var subscriber = ResolveTelemetrySubscriber();
                if (subscriber != null)
                {
                    if (!string.IsNullOrEmpty(_registeredVid) && _registeredVid != vid)
                    {
                        subscriber.RemoveCar(_registeredVid);
                    }

                    subscriber.AddCar(vid, gameObject);
                    _registeredVid = vid;
                }
                else
                {
                    string sessionName = (Runner != null && Runner.SessionInfo != null && Runner.SessionInfo.IsValid)
                        ? Runner.SessionInfo.Name
                        : "(unknown)";
                    Debug.LogError($"[CarState] No matching MasterTelemetrySubscriber found for car '{name}' (vid='{vid}', session='{sessionName}', scene='{gameObject.scene.name}'). Telemetry registration skipped.");
                }
            }

            // 6. Activate pooled car (root NetworkObject GameObject stays activeSelf == true)
            SetActiveState(true);
        }

        /// <summary>
        /// Positions this car at the specified local staging pose, snaps NetworkTransform cleanly
        /// so all clients immediately see the exact pose without interpolation smear, and optionally
        /// holds the pose during PRE_RACE / COUNTDOWN until IN_PROGRESS begins.
        /// </summary>
        public void ApplyStagingPose(Vector3 localPos, Quaternion localRot, bool holdUntilInProgress)
        {
            if (Object != null && Object.IsValid && !HasStateAuthority) return;

            _stagedLocalPosition = localPos;
            _stagedLocalRotation = localRot;

            ApplyLocalPoseAndSyncNetworkTransform(localPos, localRot);

            bool shouldHold = holdUntilInProgress && !IsRaceInProgress();
            _hasStagingPose = shouldHold;
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsHoldingAtStartLine = shouldHold;
            }

            var localizer = GetComponent<SimulatedCarLocalizer>();
            if (localizer != null)
            {
                localizer.SyncPositionToTransform();
            }
        }

        public void SyncStagedPoseFromGridReset(Vector3 localPos, Quaternion localRot)
        {
            if (Object != null && Object.IsValid && !HasStateAuthority) return;

            _stagedLocalPosition = localPos;
            _stagedLocalRotation = localRot;
            // CarInputManagerLive.MotionLocked now owns grid pinning between turns
            _hasStagingPose = false;
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsHoldingAtStartLine = false;
            }
        }

        public void ReleaseStartLineHold()
        {
            if (Object != null && Object.IsValid && !HasStateAuthority) return;

            _hasStagingPose = false;
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsHoldingAtStartLine = false;
            }
        }

        private void ApplyLocalPoseAndSyncNetworkTransform(Vector3 localPos, Quaternion localRot)
        {
            transform.localPosition = localPos;
            transform.localRotation = localRot;

            var netTransform = GetComponent<NetworkTransform>();
            if (netTransform != null && Object != null && Object.IsValid && HasStateAuthority)
            {
                Vector3 worldPos = transform.parent != null
                    ? transform.parent.TransformPoint(localPos)
                    : localPos;
                Quaternion worldRot = transform.parent != null
                    ? transform.parent.rotation * localRot
                    : localRot;
                netTransform.Teleport(worldPos, worldRot);
            }
        }

        private bool IsRaceInProgress()
        {
            if (_raceAnimationController == null || _raceAnimationController.gameObject.scene != gameObject.scene)
            {
                _raceAnimationController = FindRaceAnimationControllerInOwnScene();
            }

            return _raceAnimationController != null && _raceAnimationController.AnimationStates.IsInProgress;
        }

        private RaceAnimationController FindRaceAnimationControllerInOwnScene()
        {
            if (!gameObject.scene.IsValid() || !gameObject.scene.isLoaded) return null;
            foreach (GameObject rootObj in gameObject.scene.GetRootGameObjects())
            {
                if (rootObj == null) continue;
                var found = rootObj.GetComponentInChildren<RaceAnimationController>(true);
                if (found != null && (Runner == null || found.Runner == Runner || found.Runner == null))
                {
                    return found;
                }
            }
            return null;
        }

        /// <summary>
        /// Server/StateAuthority entry point to deactivate and cleanly clear active/simulated state
        /// without calling SetActive(false) on the baked root NetworkObject GameObject.
        /// </summary>
        public void DeactivateCar()
        {
            if (Object != null && Object.IsValid && !HasStateAuthority)
            {
                Debug.LogWarning($"[CarState] DeactivateCar called without StateAuthority on '{name}'.");
                return;
            }

            _hasStagingPose = false;
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsHoldingAtStartLine = false;
            }

            string vidToRemove = _registeredVid;
            if (string.IsNullOrEmpty(vidToRemove))
            {
                var carData = GetComponent<CarDataNetwork>();
                if (carData != null) vidToRemove = carData.Vid;
            }

            if (!string.IsNullOrEmpty(vidToRemove))
            {
                var subscriber = ResolveTelemetrySubscriber();
                if (subscriber != null)
                {
                    subscriber.RemoveCar(vidToRemove);
                }
            }
            _registeredVid = null;

            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager != null)
            {
                inputManager.IsSimulated = false;
                inputManager.ResetTurnControlState();
            }

            var telemetryPublisher = GetComponent<SimulatedCarTelemetryPublisher>();
            if (telemetryPublisher != null)
            {
                telemetryPublisher.ResetForDeactivation();
            }

            SetActiveState(false);

            ApplyLocalPoseAndSyncNetworkTransform(Vector3.zero, Quaternion.identity);
        }

        /// <summary>
        /// Sets networked IsActive (when StateAuthority) and updates local visual/collider visibility.
        /// </summary>
        public void SetActiveState(bool active)
        {
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsActive = active;
            }

            ToggleVisibility(active);
        }

        /// <summary>
        /// Toggles VisualMeshes (SetActive) and CarColliders (enabled) without ever disabling the root GameObject.
        /// </summary>
        public void ToggleVisibility(bool state)
        {
            EnsureComponentArrays();

            if (VisualMeshes != null)
            {
                for (int i = 0; i < VisualMeshes.Length; i++)
                {
                    GameObject visualGo = VisualMeshes[i];
                    if (visualGo != null && visualGo != gameObject)
                    {
                        visualGo.SetActive(state);
                    }
                }
            }

            if (CarColliders != null)
            {
                for (int i = 0; i < CarColliders.Length; i++)
                {
                    if (CarColliders[i] != null)
                    {
                        CarColliders[i].enabled = state;
                    }
                }
            }

            _hasAppliedInitialState = true;
            _lastAppliedActive = state;
        }

        private void EnsureComponentArrays()
        {
            if (VisualMeshes == null || VisualMeshes.Length == 0)
            {
                Transform visualsChild = transform.Find("Visuals");
                if (visualsChild != null)
                {
                    VisualMeshes = new[] { visualsChild.gameObject };
                }
                else
                {
                    var renderers = GetComponentsInChildren<Renderer>(true);
                    var visualList = new List<GameObject>(renderers.Length);
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        if (renderers[i] != null && renderers[i].gameObject != gameObject && !visualList.Contains(renderers[i].gameObject))
                        {
                            visualList.Add(renderers[i].gameObject);
                        }
                    }
                    VisualMeshes = visualList.ToArray();
                }
            }

            if (CarColliders == null || CarColliders.Length == 0)
            {
                CarColliders = GetComponentsInChildren<Collider>(true);
            }
        }

        private MasterTelemetrySubscriber ResolveTelemetrySubscriber()
        {
            if (_telemetrySubscriber != null)
            {
                // Verify cached subscriber still belongs to this car's Runner (if Runner is known)
                if (Runner == null || _telemetrySubscriber.Runner == Runner || _telemetrySubscriber.Runner == null)
                {
                    return _telemetrySubscriber;
                }

                _telemetrySubscriber = null;
            }

            // Strictly scoped to this car's NetworkRunner / Unity scene (never an unscoped global search).
            _telemetrySubscriber = MasterTelemetrySubscriber.FindScoped(Runner, gameObject.scene);
            return _telemetrySubscriber;
        }
    }
}
