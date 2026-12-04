using Assets.GRL.Scripts.Player;
using Fusion;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    public class CarInputManagerLive : NetworkBehaviour
    {
        private const float AiWheelbaseMeters = 0.17f;
        private const float AiMaxSteerRadians = 0.5f;
        private const float AiMaxSpeedMps = 1.5f;

        private float steeringInput;
        private float throttleInput;

        // Kinematic / planar velocity state (server-authoritative)
        private float currentVelocity;
        private float currentSteering;
        private float aiRawSteer;
        private float aiTargetSpeedMps;
        private float aiSmoothedSteerRad;
        private float aiYawRad;
        private bool aiYawInitialized;

        private float currentVelX;
        private float currentVelZ;
        private bool hasPlanarVelocity;

        // Grid staging hold pose (managed on server between turns while MotionLocked == true)
        private Vector3 _gridLocalPos;
        private Quaternion _gridLocalRot = Quaternion.identity;
        private bool _hasGridPose;
        private bool _pinToGridWhileLocked;

        [SerializeField] public CarControlDataLivePublisher _carControlPublisher;

        // THE MOTION GATE: Flag to detach MQTT and use Unity physics for Simulation Cars (SimCar)
        [Networked] public NetworkBool IsSimulated { get; set; }

        // Post-run driving lock: set on server when the SimCar finishes its final target lap
        // so the vehicle stops racing immediately while clients enter "How I Get Better" replay.
        [Networked] public NetworkBool IsDrivingLocked { get; set; }

        // Multi-Turn RL-First Race Flow:
        // - IsAIControlled == true on Turn 0 (ppo_grl_racer_1_5ms.zip driving 17cm bicycle model)
        // - MotionLocked == true during any race state other than IN_PROGRESS
        [Networked] public NetworkBool IsAIControlled { get; set; }
        [Networked] public NetworkBool MotionLocked { get; set; }

        public float CurrentSteeringInput => steeringInput;
        public float CurrentThrottleInput => throttleInput;
        public float CurrentVelocity => currentVelocity;
        public float CurrentSteering => currentSteering;
        public float CurrentVelX => currentVelX;
        public float CurrentVelZ => currentVelZ;
        public bool HasPlanarVelocity => hasPlanarVelocity;

        // Adjust these to make the simulated car feel right in the browser
        public float MoveSpeed = 15f;
        public float TurnSpeed = 100f;

        private CarState _carState;
        private NetworkTransform _networkTransform;
        private SimulatedCarLocalizer _localizer;
        private SimulatedCarTelemetryPublisher _telemetryPublisher;
        private RaceAnimationController _raceAnimationController;
        private string _lastLoggedRacePhase = string.Empty;
        private bool _hasLoggedGateForActiveRun;

        public override void Spawned()
        {
            CacheComponents();
            aiYawRad = transform.localRotation.eulerAngles.y * Mathf.Deg2Rad;
            aiYawInitialized = true;
            _lastLoggedRacePhase = string.Empty;
            _hasLoggedGateForActiveRun = false;
        }

        private void CacheComponents()
        {
            if (_carState == null) _carState = GetComponent<CarState>();
            if (_networkTransform == null) _networkTransform = GetComponent<NetworkTransform>();
            if (_localizer == null) _localizer = GetComponent<SimulatedCarLocalizer>();
            if (_telemetryPublisher == null) _telemetryPublisher = GetComponent<SimulatedCarTelemetryPublisher>();
        }

        private RaceAnimationController ResolveRaceAnimationController()
        {
            if (_raceAnimationController != null
                && (Runner == null || _raceAnimationController.Runner == Runner || _raceAnimationController.Runner == null))
            {
                return _raceAnimationController;
            }
            _raceAnimationController = null;

            if (gameObject.scene.IsValid() && gameObject.scene.isLoaded)
            {
                foreach (GameObject rootObj in gameObject.scene.GetRootGameObjects())
                {
                    if (rootObj == null) continue;
                    var controllers = rootObj.GetComponentsInChildren<RaceAnimationController>(true);
                    for (int i = 0; i < controllers.Length; i++)
                    {
                        var candidate = controllers[i];
                        if (candidate != null && (Runner == null || candidate.Runner == Runner || candidate.Runner == null))
                        {
                            _raceAnimationController = candidate;
                            return _raceAnimationController;
                        }
                    }
                }
            }

            // Multi-scene Runner fallback: match exact NetworkRunner across loaded scenes
            if (Runner != null)
            {
                int sceneCount = UnityEngine.SceneManagement.SceneManager.sceneCount;
                for (int s = 0; s < sceneCount; s++)
                {
                    var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                    if (!scene.IsValid() || !scene.isLoaded || scene == gameObject.scene) continue;
                    foreach (GameObject rootObj in scene.GetRootGameObjects())
                    {
                        if (rootObj == null) continue;
                        var controllers = rootObj.GetComponentsInChildren<RaceAnimationController>(true);
                        for (int i = 0; i < controllers.Length; i++)
                        {
                            var candidate = controllers[i];
                            if (candidate != null && candidate.Runner == Runner)
                            {
                                _raceAnimationController = candidate;
                                return _raceAnimationController;
                            }
                        }
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Server-side entry point called by GameManager when car/command/ai/{SessionName}/# arrives.
        /// Keeps this script 100% free of M2Mqtt types for clean WebGL parity.
        /// </summary>
        public void SetAICommand(float rawSteer, float targetSpeedMps)
        {
            if (Runner != null && !Runner.IsServer) return;

            aiRawSteer = Mathf.Clamp(rawSteer, -1f, 1f);
            aiTargetSpeedMps = Mathf.Clamp(targetSpeedMps, 0f, AiMaxSpeedMps);
        }

        /// <summary>
        /// Server-side motion gate updated by GameManager on race/{SessionName}/state transitions.
        /// </summary>
        public void SetMotionLocked(bool locked)
        {
            if (Runner != null && !Runner.IsServer) return;

            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                MotionLocked = locked;
            }

            if (locked)
            {
                ZeroKinematics();
            }
            else
            {
                // Entering IN_PROGRESS: release grid pinning & post-run driving lock so the turn can launch cleanly
                _pinToGridWhileLocked = false;
                if (Object != null && Object.IsValid && HasStateAuthority)
                {
                    IsDrivingLocked = false;
                }
                CacheComponents();
                if (_carState != null)
                {
                    _carState.ReleaseStartLineHold();
                }
                aiYawRad = transform.localRotation.eulerAngles.y * Mathf.Deg2Rad;
                aiYawInitialized = true;
            }
        }

        /// <summary>
        /// Server-side grid staging reset between turns:
        /// zeroes currentVelocity & currentSteering, resets SimulatedCarLocalizer lap state,
        /// and snaps NetworkTransform cleanly to the assigned start-line grid slot.
        /// </summary>
        public void ResetToGridPose(Vector3 localPos, Quaternion localRot)
        {
            if (Runner != null && !Runner.IsServer) return;

            CacheComponents();
            ZeroKinematics();
            aiRawSteer = 0f;
            aiTargetSpeedMps = 0f;

            _gridLocalPos = localPos;
            _gridLocalRot = localRot;
            _hasGridPose = true;
            _pinToGridWhileLocked = true;
            aiYawRad = localRot.eulerAngles.y * Mathf.Deg2Rad;
            aiYawInitialized = true;

            ApplyLocalPoseAndTeleport(localPos, localRot);

            if (_carState != null)
            {
                _carState.SyncStagedPoseFromGridReset(localPos, localRot);
            }

            if (_localizer != null)
            {
                _localizer.ResetLapState();
            }

            if (_telemetryPublisher != null)
            {
                _telemetryPublisher.ResetVelocityTracking();
            }
        }

        public void LockDrivingForPostRun()
        {
            ZeroKinematics();
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsDrivingLocked = true;
            }
        }

        public void UnlockDrivingForRun()
        {
            ZeroKinematics();
            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsDrivingLocked = false;
            }
        }

        public void ResetTurnControlState()
        {
            ZeroKinematics();
            aiRawSteer = 0f;
            aiTargetSpeedMps = 0f;
            _hasGridPose = false;
            _pinToGridWhileLocked = false;
            hasPlanarVelocity = false;

            if (Object != null && Object.IsValid && HasStateAuthority)
            {
                IsAIControlled = false;
                MotionLocked = false;
                IsDrivingLocked = false;
            }
        }

        private void ZeroKinematics()
        {
            steeringInput = 0f;
            throttleInput = 0f;
            currentVelocity = 0f;
            currentSteering = 0f;
            aiSmoothedSteerRad = 0f;
            currentVelX = 0f;
            currentVelZ = 0f;
            hasPlanarVelocity = true;
        }

        private void ApplyLocalPoseAndTeleport(Vector3 localPos, Quaternion localRot)
        {
            transform.localPosition = localPos;
            transform.localRotation = localRot;

            if (_networkTransform != null && Object != null && Object.IsValid && HasStateAuthority)
            {
                Vector3 worldPos = transform.parent != null
                    ? transform.parent.TransformPoint(localPos)
                    : localPos;
                Quaternion worldRot = transform.parent != null
                    ? transform.parent.rotation * localRot
                    : localRot;
                _networkTransform.Teleport(worldPos, worldRot);
            }
        }

        public override void FixedUpdateNetwork()
        {
            CacheComponents();

            // Ignore input while pooled/inactive
            if (_carState != null && !_carState.IsActive)
            {
                _hasLoggedGateForActiveRun = false;
                ZeroKinematics();
                return;
            }

            // Server-authoritative motion gate driven directly from RaceAnimationController.AnimationStates.IsInProgress
            // (defaulting MotionLocked = false ONLY when no RaceAnimationController exists in this scene).
            if (Runner != null && Runner.IsServer && IsSimulated && Object != null && Object.IsValid && HasStateAuthority)
            {
                RaceAnimationController rac = ResolveRaceAnimationController();
                bool desiredMotionLocked = rac != null ? !rac.AnimationStates.IsInProgress : false;
                string currentPhase = rac != null ? rac.CurrentPhaseName : "NO_CONTROLLER";

                if ((bool)MotionLocked != desiredMotionLocked)
                {
                    SetMotionLocked(desiredMotionLocked);
                }

                if (!_hasLoggedGateForActiveRun || !string.Equals(currentPhase, _lastLoggedRacePhase, System.StringComparison.Ordinal))
                {
                    _hasLoggedGateForActiveRun = true;
                    _lastLoggedRacePhase = currentPhase;
                    bool isActive = _carState == null || (bool)_carState.IsActive;
                    Debug.Log($"[SimCar Gate] IsActive={isActive} IsSimulated={(bool)IsSimulated} IsAI={(bool)IsAIControlled} MotionLocked={(bool)MotionLocked} InputAuth={Object.InputAuthority} (Phase={currentPhase})");
                }
            }

            // Motion Gate: while MotionLocked == true (any state other than IN_PROGRESS),
            // hold velocity at 0f and keep SimCar_0 pinned to its start-line grid pose.
            if (MotionLocked)
            {
                ZeroKinematics();
                if (Runner != null && Runner.IsServer && IsSimulated && _hasGridPose && _pinToGridWhileLocked)
                {
                    if ((transform.localPosition - _gridLocalPos).sqrMagnitude > 0.000001f
                        || Quaternion.Angle(transform.localRotation, _gridLocalRot) > 0.05f)
                    {
                        ApplyLocalPoseAndTeleport(_gridLocalPos, _gridLocalRot);
                    }

                    if (_localizer != null)
                    {
                        _localizer.SyncPositionToTransform();
                    }
                }
                return;
            }

            // Once unlocked into IN_PROGRESS, release grid pinning
            if (_pinToGridWhileLocked)
            {
                _pinToGridWhileLocked = false;
                aiYawRad = transform.localRotation.eulerAngles.y * Mathf.Deg2Rad;
                aiYawInitialized = true;
            }

            // Legacy start-line hold or post-run driving lock guard
            if ((_carState != null && _carState.IsHoldingAtStartLine) || IsDrivingLocked)
            {
                ZeroKinematics();
                return;
            }

            // TURN 0 (RL_AI): Exact 17cm (0.17m) kinematic bicycle model matching grl_racing_env.py
            if (Runner != null && Runner.IsServer && IsSimulated && !MotionLocked && IsAIControlled)
            {
                StepAIBicyclePhysics(Runner.DeltaTime);
                return;
            }

            // AI turns never consume human input on clients or server
            if (IsAIControlled)
            {
                return;
            }

            // TURN 1..N (HUMAN): Standard Fusion input for the assigned human PlayerRef
            if (GetInput<PlayerInputProvider.CarInput>(out var input) == false)
            {
                if (Runner != null && Runner.IsServer && IsSimulated)
                {
                    currentVelX = 0f;
                    currentVelZ = 0f;
                    currentVelocity = 0f;
                    hasPlanarVelocity = true;
                }
                return;
            }

            throttleInput = input.carControlValue.y;
            steeringInput = input.carControlValue.x;
            currentSteering = steeringInput;

            if (IsSimulated)
            {
                // WEBXR / QUEST SIMULATOR LOGIC: Server moves the NetworkTransform directly
                if (Runner != null && Runner.IsServer)
                {
                    if (_networkTransform != null)
                    {
                        float dt = Runner.DeltaTime;
                        Vector3 prevLocalPos = transform.localPosition;

                        Vector3 moveVector = _networkTransform.transform.forward * throttleInput * MoveSpeed * dt;
                        _networkTransform.transform.position += moveVector;
                        _networkTransform.transform.Rotate(0f, steeringInput * TurnSpeed * dt, 0f);

                        if (dt > 0.0001f)
                        {
                            Vector3 localDelta = transform.localPosition - prevLocalPos;
                            currentVelX = localDelta.x / dt;
                            currentVelZ = localDelta.z / dt;
                            currentVelocity = Mathf.Sqrt(currentVelX * currentVelX + currentVelZ * currentVelZ);
                            hasPlanarVelocity = true;
                        }
                    }
                }
            }
            else
            {
                // PHYSICAL CAR LOGIC: Route directly to MQTT
                if (_carControlPublisher != null)
                {
                    _carControlPublisher.setControl(steeringInput, throttleInput);
                }
            }
        }

        private void StepAIBicyclePhysics(float dt)
        {
            if (dt <= 0f) return;

            if (!aiYawInitialized)
            {
                aiYawRad = transform.localRotation.eulerAngles.y * Mathf.Deg2Rad;
                aiYawInitialized = true;
            }

            float targetSteerRad = Mathf.Clamp(aiRawSteer, -1f, 1f) * AiMaxSteerRadians;
            float targetSpeedMps = Mathf.Clamp(aiTargetSpeedMps, 0f, AiMaxSpeedMps);

            float steerAlpha = 1f - Mathf.Pow(0.8f, dt * 30f);
            float velAlpha = 1f - Mathf.Pow(0.9f, dt * 30f);

            aiSmoothedSteerRad = Mathf.Lerp(aiSmoothedSteerRad, targetSteerRad, steerAlpha);
            currentVelocity = Mathf.Lerp(currentVelocity, targetSpeedMps, velAlpha);
            currentSteering = aiSmoothedSteerRad / AiMaxSteerRadians;
            steeringInput = currentSteering;
            throttleInput = (currentVelocity / AiMaxSpeedMps) * 2f - 1f;

            float yawRate = (currentVelocity / AiWheelbaseMeters) * Mathf.Tan(aiSmoothedSteerRad);
            aiYawRad += yawRate * dt;

            float vx = currentVelocity * Mathf.Sin(aiYawRad);
            float vz = currentVelocity * Mathf.Cos(aiYawRad);
            currentVelX = vx;
            currentVelZ = vz;
            hasPlanarVelocity = true;

            Vector3 localPos = transform.localPosition;
            localPos.x += vx * dt;
            localPos.z += vz * dt;
            transform.localPosition = localPos;
            transform.localRotation = Quaternion.Euler(0f, aiYawRad * Mathf.Rad2Deg, 0f);
        }
    }
}