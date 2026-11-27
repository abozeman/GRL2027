using Assets.GRL.Scripts.Managers;
using Fusion;
using System.Collections.Generic;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// Controls active/pooled state for baked Fusion vehicle Scene Objects without
    /// calling GameObject.SetActive(false) on the NetworkObject root.
    /// </summary>
    public class CarState : NetworkBehaviour
    {
        [Header("Pooled Visuals & Colliders")]
        [SerializeField] public GameObject[] VisualMeshes;
        [SerializeField] public Collider[] CarColliders;

        [Networked, OnChangedRender(nameof(OnActiveStateChanged))]
        public NetworkBool IsActive { get; set; }

        private bool _hasAppliedInitialState;
        private bool _lastAppliedActive;
        private MasterTelemetrySubscriber _telemetrySubscriber;
        private string _registeredVid;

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
        /// Server/StateAuthority entry point to configure car data, input/localizer state,
        /// telemetry registration, and activate the baked pooled vehicle.
        /// </summary>
        public void ConfigureAndActivate(
            int trackLevelId,
            string vid,
            bool isSimulated,
            Vector2[] outerBoundary = null,
            Vector2[] innerBoundary = null,
            Vector2[] startLine = null)
        {
            if (Object != null && Object.IsValid && !HasStateAuthority)
            {
                Debug.LogWarning($"[CarState] ConfigureAndActivate called without StateAuthority on '{name}'.");
                return;
            }

            // 1. Update networked car metadata
            var carData = GetComponent<CarDataNetwork>();
            if (carData != null)
            {
                carData.LevelId = trackLevelId;
                carData.Vid = vid ?? string.Empty;
            }

            // 2. Configure input manager mode
            var inputManager = GetComponent<CarInputManagerLive>();
            if (inputManager != null)
            {
                inputManager.IsSimulated = isSimulated;
            }

            // 3. Populate track boundaries / start line on SimulatedCarLocalizer if present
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

                string raceId = (Runner != null && Runner.SessionInfo.IsValid)
                    ? Runner.SessionInfo.Name.ToLower()
                    : localizer.RaceId;
                localizer.ResetForActivation(raceId, vid);
            }

            // 4. Register with MasterTelemetrySubscriber when a non-empty vid is provided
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
            }

            // 5. Activate pooled car (root NetworkObject GameObject stays activeSelf == true)
            SetActiveState(true);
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
            }

            SetActiveState(false);

            transform.localPosition = Vector3.zero;
            transform.localRotation = Quaternion.identity;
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
            if (_telemetrySubscriber != null) return _telemetrySubscriber;

            // Scope lookup to this object's scene first
            if (gameObject.scene.IsValid() && gameObject.scene.isLoaded)
            {
                foreach (GameObject rootObj in gameObject.scene.GetRootGameObjects())
                {
                    var found = rootObj.GetComponentInChildren<MasterTelemetrySubscriber>(true);
                    if (found != null)
                    {
                        _telemetrySubscriber = found;
                        return _telemetrySubscriber;
                    }
                }
            }

            // Fallback to FindAnyObjectByType if in a different loaded scene
            _telemetrySubscriber = FindAnyObjectByType<MasterTelemetrySubscriber>(FindObjectsInactive.Include);
            return _telemetrySubscriber;
        }
    }
}
