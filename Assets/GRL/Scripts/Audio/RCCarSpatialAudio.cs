using Fusion;
using UnityEngine;
using UnityEngine.Audio;

namespace GRL.Audio
{
    /// <summary>
    /// Client-only multi-car 3D spatial + explicit radial Doppler audio controller for 1/18-scale RC race cars.
    /// Drives two seamless mono AudioSources (drivetrain gear-mesh/motor whine + EVA foam tire scrub)
    /// from smoothed kinematic velocity and yaw rate.
    ///
    /// Strictly client-safe & cross-platform:
    /// - Zero XR, MRUK, or MQTT dependencies so this script compiles identically in Quest (GRL2027) and WebXR (GRL2027WebXR).
    /// - Headless server guard: immediately disables audio and early-returns when Application.isBatchMode is true
    ///   or when attached to a Fusion NetworkObject whose Runner is a dedicated server (Runner.IsServer && !Runner.IsPlayer).
    /// - Computes radial Doppler explicitly in C# (AudioSource.dopplerLevel = 0) for identical WebGL + Quest behavior.
    /// </summary>
    public class RCCarSpatialAudio : MonoBehaviour
    {
        [Header("Audio Clips (4.0s Seamless Mono Loops)")]
        [SerializeField] private AudioClip drivetrainClip;
        [SerializeField] private AudioClip tireScrubClip;

        [Header("Dual 3D AudioSources (Auto-Created as Children if Unassigned)")]
        [SerializeField] private AudioSource drivetrainSource;
        [SerializeField] private AudioSource tireScrubSource;

        [Header("Mixer Routing (Optional)")]
        [Tooltip("Optional project/scene AudioMixer containing the MachineSFX group.")]
        [SerializeField] private AudioMixer audioMixer;
        [Tooltip("Direct MachineSFX AudioMixerGroup override. Auto-resolved from audioMixer if blank.")]
        [SerializeField] private AudioMixerGroup machineSfxMixerGroup;
        [SerializeField] private string machineSfxGroupName = "MachineSFX";

        [Header("3D Spatial Attenuation (3.7m x 4.3m Arena Tuned)")]
        [SerializeField, Min(0.05f)] private float minDistance = 0.35f;
        [SerializeField, Min(0.5f)] private float maxDistance = 6.5f;
        [SerializeField] private bool useCustomRolloff = true;

        [Header("1/18-Scale Kinematic Envelope")]
        [Tooltip("Reference top speed (m/s) corresponding to normalized speed01 = 1.0.")]
        [SerializeField, Min(0.1f)] private float topSpeedMetersPerSec = 1.45f;
        [Tooltip("Instantaneous speeds above this threshold are treated as grid-snap/spawn teleports and clamped to 0.")]
        [SerializeField, Min(1.0f)] private float teleportSpeedClampMetersPerSec = 4.0f;
        [Tooltip("Speeds below this threshold smoothly silence both loops (e.g., parked on grid during COUNTDOWN/FINISHED).")]
        [SerializeField, Min(0.001f)] private float idleSpeedThreshold = 0.03f;
        [SerializeField, Min(1f)] private float velocitySmoothing = 14.0f;
        [SerializeField, Min(1f)] private float yawRateSmoothing = 12.0f;
        [SerializeField, Min(1f)] private float volumeSmoothing = 14.0f;
        [SerializeField, Min(1f)] private float pitchSmoothing = 16.0f;

        [Header("Explicit Radial Doppler (Cross-Platform WebGL + Quest)")]
        [Tooltip("Amplified 1/18-scale broadcast speed-of-sound constant (m/s). 18 m/s yields ~15% pitch drop at 1.4 m/s fly-by.")]
        [SerializeField, Min(4.0f)] private float effectiveSoundSpeed = 18.0f;
        [SerializeField, Range(0f, 2f)] private float dopplerIntensity = 1.0f;
        [SerializeField, Range(0.5f, 1.0f)] private float minDopplerFactor = 0.72f;
        [SerializeField, Range(1.0f, 1.75f)] private float maxDopplerFactor = 1.38f;
        [SerializeField, Min(0.01f)] private float minDopplerDistance = 0.05f;
        [SerializeField, Min(1f)] private float dopplerSmoothing = 18.0f;

        [Header("Drivetrain Layer Tuning")]
        [SerializeField, Range(0f, 1f)] private float drivetrainMinVolume = 0.18f;
        [SerializeField, Range(0f, 1f)] private float drivetrainMaxVolume = 0.85f;
        [SerializeField, Range(0.25f, 2f)] private float drivetrainMinPitch = 0.68f;
        [SerializeField, Range(0.5f, 3f)] private float drivetrainMaxPitch = 1.48f;
        [SerializeField, Range(0f, 0.3f)] private float cornerLoadPitchDip = 0.06f;

        [Header("Foam Tire Scrub Layer Tuning")]
        [SerializeField, Min(10f)] private float scrubYawReferenceDegPerSec = 180.0f;
        [SerializeField, Min(0.05f)] private float scrubMinSpeedReference = 0.4f;
        [SerializeField, Range(0f, 1f)] private float tireStraightVolumeWeight = 0.28f;
        [SerializeField, Range(0f, 1f)] private float tireScrubVolumeWeight = 0.55f;
        [SerializeField, Range(0.25f, 2f)] private float tireMinPitch = 0.80f;
        [SerializeField, Range(0.5f, 3f)] private float tireMaxPitch = 1.30f;

        private const string DrivetrainChildName = "RC_DrivetrainAudio";
        private const string TireScrubChildName = "RC_FoamTireScrubAudio";
        private const float ListenerRefreshIntervalSeconds = 0.5f;
        private const float StopWhenSilentThreshold = 0.0005f;

        private NetworkObject _networkObject;
        private AudioListener _cachedListener;
        private float _nextListenerRefreshTime;

        private bool _disabledForHeadless;
        private bool _sourcesInitialized;
        private bool _drivetrainOffsetRandomized;
        private bool _tireOffsetRandomized;

        private bool _hasPrevPose;
        private Vector3 _prevPos;
        private float _prevYaw;

        private Vector3 _smoothedVelocity;
        private float _smoothedSpeed;
        private float _smoothedYawRate;
        private float _smoothedDoppler = 1.0f;

        private float _currentDrivetrainVolume;
        private float _currentTireVolume;
        private float _currentDrivetrainPitch = 1.0f;
        private float _currentTirePitch = 1.0f;

        public AudioClip DrivetrainClip => drivetrainClip;
        public AudioClip TireScrubClip => tireScrubClip;
        public AudioMixerGroup MachineSfxMixerGroup => machineSfxMixerGroup;
        public float SmoothedSpeed => _smoothedSpeed;
        public float CurrentDopplerFactor => _smoothedDoppler;
        public bool IsDisabledForHeadless => _disabledForHeadless;

        private void Awake()
        {
            _networkObject = GetComponentInParent<NetworkObject>();
            if (EnforceHeadlessGuard())
            {
                return;
            }

            EnsureAudioSources();
        }

        private void Start()
        {
            if (EnforceHeadlessGuard())
            {
                return;
            }

            EnsureAudioSources();
            ResetKinematicHistory();
        }

        private void OnEnable()
        {
            if (EnforceHeadlessGuard())
            {
                return;
            }

            ResetKinematicHistory();
        }

        private void OnDisable()
        {
            StopSourcesImmediate();
        }

        private void Update()
        {
            if (EnforceHeadlessGuard())
            {
                return;
            }

            if (!_sourcesInitialized)
            {
                EnsureAudioSources();
            }
        }

        private void LateUpdate()
        {
            if (EnforceHeadlessGuard())
            {
                return;
            }

            if (!_sourcesInitialized)
            {
                EnsureAudioSources();
            }

            float dt = Time.deltaTime;
            if (dt <= 0.00001f)
            {
                return;
            }

            Vector3 currentPos = transform.position;
            float currentYaw = transform.eulerAngles.y;

            if (!_hasPrevPose)
            {
                _prevPos = currentPos;
                _prevYaw = currentYaw;
                _hasPrevPose = true;
                return;
            }

            Vector3 rawVel = (currentPos - _prevPos) / dt;
            float rawSpeed = rawVel.magnitude;
            float rawYawRate = Mathf.Abs(Mathf.DeltaAngle(_prevYaw, currentYaw)) / dt;

            _prevPos = currentPos;
            _prevYaw = currentYaw;

            // Clamp grid-snap / spawn teleports cleanly to 0 m/s
            if (rawSpeed > teleportSpeedClampMetersPerSec)
            {
                rawVel = Vector3.zero;
                rawSpeed = 0f;
                rawYawRate = 0f;
                _smoothedVelocity = Vector3.zero;
                _smoothedSpeed = 0f;
                _smoothedYawRate = 0f;
            }
            else
            {
                float velAlpha = 1f - Mathf.Exp(-velocitySmoothing * dt);
                float yawAlpha = 1f - Mathf.Exp(-yawRateSmoothing * dt);
                _smoothedVelocity = Vector3.Lerp(_smoothedVelocity, rawVel, velAlpha);
                _smoothedSpeed = _smoothedVelocity.magnitude;
                _smoothedYawRate = Mathf.Lerp(_smoothedYawRate, rawYawRate, yawAlpha);
            }

            // Normalized speed [0..1] and cornering lateral scrub [0..1]
            float speed01 = Mathf.Clamp01(_smoothedSpeed / Mathf.Max(0.01f, topSpeedMetersPerSec));
            float scrub01 = Mathf.Clamp01(
                (_smoothedYawRate / Mathf.Max(1f, scrubYawReferenceDegPerSec)) *
                Mathf.Clamp01(_smoothedSpeed / Mathf.Max(0.01f, scrubMinSpeedReference)));

            // Explicit radial Doppler shift relative to active AudioListener (fallback: Camera.main)
            float targetDoppler = 1.0f;
            if (TryGetListenerPosition(out Vector3 listenerPos))
            {
                targetDoppler = ComputeDopplerFactor(
                    _smoothedVelocity,
                    currentPos,
                    listenerPos,
                    effectiveSoundSpeed,
                    dopplerIntensity,
                    minDopplerDistance,
                    minDopplerFactor,
                    maxDopplerFactor);
            }

            float dopplerAlpha = 1f - Mathf.Exp(-dopplerSmoothing * dt);
            _smoothedDoppler = Mathf.Lerp(_smoothedDoppler, targetDoppler, dopplerAlpha);

            bool isMoving = _smoothedSpeed >= idleSpeedThreshold;

            // Target drivetrain volume & pitch (silenced smoothly when parked during COUNTDOWN/FINISHED)
            float targetDrivetrainVol = isMoving
                ? Mathf.Lerp(drivetrainMinVolume, drivetrainMaxVolume, speed01)
                : 0f;
            float targetDrivetrainPitch =
                (Mathf.Lerp(drivetrainMinPitch, drivetrainMaxPitch, speed01) - (scrub01 * cornerLoadPitchDip)) *
                _smoothedDoppler;

            // Target EVA foam tire scrub volume & pitch
            float targetTireVol = isMoving
                ? Mathf.Clamp01((speed01 * tireStraightVolumeWeight) + (scrub01 * tireScrubVolumeWeight))
                : 0f;
            float targetTirePitch =
                Mathf.Lerp(tireMinPitch, tireMaxPitch, speed01) * _smoothedDoppler;

            float volAlpha = 1f - Mathf.Exp(-volumeSmoothing * dt);
            float pitchAlpha = 1f - Mathf.Exp(-pitchSmoothing * dt);

            _currentDrivetrainVolume = Mathf.Lerp(_currentDrivetrainVolume, targetDrivetrainVol, volAlpha);
            _currentTireVolume = Mathf.Lerp(_currentTireVolume, targetTireVol, volAlpha);
            _currentDrivetrainPitch = Mathf.Lerp(_currentDrivetrainPitch, targetDrivetrainPitch, pitchAlpha);
            _currentTirePitch = Mathf.Lerp(_currentTirePitch, targetTirePitch, pitchAlpha);

            if (!isMoving && _currentDrivetrainVolume < StopWhenSilentThreshold)
            {
                _currentDrivetrainVolume = 0f;
            }
            if (!isMoving && _currentTireVolume < StopWhenSilentThreshold)
            {
                _currentTireVolume = 0f;
            }

            // Apply to both AudioSources with WebGL autoplay resilience
            UpdateSourceState(
                drivetrainSource,
                drivetrainClip,
                _currentDrivetrainVolume,
                _currentDrivetrainPitch,
                isMoving,
                ref _drivetrainOffsetRandomized);

            UpdateSourceState(
                tireScrubSource,
                tireScrubClip,
                _currentTireVolume,
                _currentTirePitch,
                isMoving,
                ref _tireOffsetRandomized);
        }

        /// <summary>
        /// Pure static radial Doppler calculation for cross-platform WebGL + Quest parity and unit verification.
        /// </summary>
        public static float ComputeDopplerFactor(
            Vector3 worldVelocity,
            Vector3 emitterPosition,
            Vector3 listenerPosition,
            float effectiveSoundSpeedMetersPerSec = 18.0f,
            float dopplerScale = 1.0f,
            float minDistanceMeters = 0.05f,
            float minFactor = 0.72f,
            float maxFactor = 1.38f)
        {
            Vector3 toListener = listenerPosition - emitterPosition;
            float dist = toListener.magnitude;
            if (dist <= minDistanceMeters)
            {
                return 1.0f;
            }

            float vRadial = Vector3.Dot(worldVelocity, toListener / dist);
            float c = Mathf.Max(4.0f, effectiveSoundSpeedMetersPerSec);
            float denom = Mathf.Max(4.0f, c - (vRadial * dopplerScale));
            return Mathf.Clamp(c / denom, minFactor, maxFactor);
        }

        /// <summary>
        /// Builds the normalized [0..1] custom distance rolloff curve tuned for close wall fly-by cameras
        /// (0.05m-0.20m) roaring loudly while far-side arena cars (3.7m x 4.3m) drop naturally without vanishing.
        /// </summary>
        public static AnimationCurve BuildCustomRolloffCurve(float minDist, float maxDist)
        {
            float safeMax = Mathf.Max(0.5f, maxDist);
            float minNorm = Mathf.Clamp(minDist / safeMax, 0.01f, 0.5f);

            float d1 = Mathf.Clamp(1.0f / safeMax, minNorm + 0.02f, 0.90f);
            float d2 = Mathf.Clamp(2.2f / safeMax, d1 + 0.02f, 0.94f);
            float d3 = Mathf.Clamp(4.0f / safeMax, d2 + 0.02f, 0.97f);

            AnimationCurve curve = new AnimationCurve(
                new Keyframe(0.0f, 1.0f, 0f, 0f),
                new Keyframe(minNorm, 1.0f, 0f, -1.8f),
                new Keyframe(d1, 0.62f),
                new Keyframe(d2, 0.38f),
                new Keyframe(d3, 0.22f),
                new Keyframe(1.0f, 0.08f, -0.15f, 0f));

            return curve;
        }

        private bool EnforceHeadlessGuard()
        {
            if (_disabledForHeadless)
            {
                return true;
            }

            if (IsHeadlessOrDedicatedServer())
            {
                _disabledForHeadless = true;
                DisableAudioSourcesForHeadless();
                enabled = false;
                return true;
            }

            return false;
        }

        private bool IsHeadlessOrDedicatedServer()
        {
            if (Application.isBatchMode)
            {
                return true;
            }

            if (_networkObject == null)
            {
                _networkObject = GetComponentInParent<NetworkObject>();
            }

            if (_networkObject != null && _networkObject.Runner != null)
            {
                NetworkRunner runner = _networkObject.Runner;
                // Dedicated server (GameMode.Server) has IsServer == true and IsPlayer == false.
                // Host/Shared clients have IsPlayer == true and keep local audio enabled.
                if (runner.IsServer && !runner.IsPlayer)
                {
                    return true;
                }
            }

            return false;
        }

        private void DisableAudioSourcesForHeadless()
        {
            if (drivetrainSource != null)
            {
                if (drivetrainSource.isPlaying) drivetrainSource.Stop();
                drivetrainSource.volume = 0f;
                drivetrainSource.enabled = false;
            }

            if (tireScrubSource != null)
            {
                if (tireScrubSource.isPlaying) tireScrubSource.Stop();
                tireScrubSource.volume = 0f;
                tireScrubSource.enabled = false;
            }
        }

        private void EnsureAudioSources()
        {
            if (_disabledForHeadless)
            {
                return;
            }

            ResolveMixerGroup();

            if (drivetrainSource == null)
            {
                drivetrainSource = GetOrCreateChildAudioSource(DrivetrainChildName);
            }

            if (tireScrubSource == null)
            {
                tireScrubSource = GetOrCreateChildAudioSource(TireScrubChildName);
            }

            ConfigureSpatialSource(drivetrainSource, drivetrainClip, drivetrainMinPitch);
            ConfigureSpatialSource(tireScrubSource, tireScrubClip, tireMinPitch);

            _sourcesInitialized = true;
        }

        private AudioSource GetOrCreateChildAudioSource(string childName)
        {
            Transform existing = transform.Find(childName);
            GameObject childGo;
            if (existing != null)
            {
                childGo = existing.gameObject;
            }
            else
            {
                childGo = new GameObject(childName);
                childGo.transform.SetParent(transform, false);
                childGo.transform.localPosition = Vector3.zero;
                childGo.transform.localRotation = Quaternion.identity;
            }

            AudioSource src = childGo.GetComponent<AudioSource>();
            if (src == null)
            {
                src = childGo.AddComponent<AudioSource>();
            }

            return src;
        }

        private void ConfigureSpatialSource(AudioSource src, AudioClip clip, float initialPitch)
        {
            if (src == null)
            {
                return;
            }

            src.playOnAwake = false;
            src.loop = true;
            src.spatialBlend = 1.0f;
            src.dopplerLevel = 0.0f; // Explicit C# radial Doppler for WebGL + Quest parity
            src.minDistance = Mathf.Max(0.05f, minDistance);
            src.maxDistance = Mathf.Max(src.minDistance + 0.1f, maxDistance);
            src.spread = 20f;
            src.volume = 0f;
            src.pitch = initialPitch;

            if (useCustomRolloff)
            {
                src.rolloffMode = AudioRolloffMode.Custom;
                src.SetCustomCurve(
                    AudioSourceCurveType.CustomRolloff,
                    BuildCustomRolloffCurve(src.minDistance, src.maxDistance));
            }
            else
            {
                src.rolloffMode = AudioRolloffMode.Logarithmic;
            }

            if (machineSfxMixerGroup != null)
            {
                src.outputAudioMixerGroup = machineSfxMixerGroup;
            }

            if (clip != null && src.clip != clip)
            {
                src.clip = clip;
            }
        }

        private void ResolveMixerGroup()
        {
            if (machineSfxMixerGroup != null)
            {
                return;
            }

            if (audioMixer != null && !string.IsNullOrEmpty(machineSfxGroupName))
            {
                AudioMixerGroup[] matches = audioMixer.FindMatchingGroups(machineSfxGroupName);
                if (matches != null && matches.Length > 0)
                {
                    machineSfxMixerGroup = matches[0];
                }
            }
        }

        private void UpdateSourceState(
            AudioSource src,
            AudioClip clip,
            float volume,
            float pitch,
            bool isMoving,
            ref bool offsetRandomized)
        {
            if (src == null || !src.enabled)
            {
                return;
            }

            if (clip != null && src.clip != clip)
            {
                src.clip = clip;
                offsetRandomized = false;
            }

            if (src.clip == null)
            {
                return;
            }

            src.pitch = Mathf.Clamp(pitch, 0.25f, 3.0f);
            src.volume = Mathf.Clamp01(volume);

            if (isMoving)
            {
                // WebGL autoplay resilience: start cleanly once AudioListener is unpaused
                if (!src.isPlaying && !AudioListener.pause)
                {
                    if (!offsetRandomized && src.clip.length > 0.05f)
                    {
                        src.time = Random.Range(0f, src.clip.length - 0.01f);
                        offsetRandomized = true;
                    }
                    src.Play();
                }
            }
            else if (volume <= StopWhenSilentThreshold && src.isPlaying)
            {
                // Release active audio voices for parked/pooled cars once smoothly faded to 0
                src.Stop();
                offsetRandomized = false;
            }
        }

        private bool TryGetListenerPosition(out Vector3 listenerPos)
        {
            if (_cachedListener == null || !_cachedListener.isActiveAndEnabled)
            {
                if (Time.unscaledTime >= _nextListenerRefreshTime)
                {
                    _nextListenerRefreshTime = Time.unscaledTime + ListenerRefreshIntervalSeconds;
                    _cachedListener = FindAnyObjectByType<AudioListener>(FindObjectsInactive.Exclude);
                }
            }

            if (_cachedListener != null && _cachedListener.isActiveAndEnabled)
            {
                listenerPos = _cachedListener.transform.position;
                return true;
            }

            Camera mainCam = Camera.main;
            if (mainCam != null && mainCam.isActiveAndEnabled)
            {
                listenerPos = mainCam.transform.position;
                return true;
            }

            listenerPos = Vector3.zero;
            return false;
        }

        private void ResetKinematicHistory()
        {
            _hasPrevPose = false;
            _smoothedVelocity = Vector3.zero;
            _smoothedSpeed = 0f;
            _smoothedYawRate = 0f;
            _smoothedDoppler = 1.0f;
            _currentDrivetrainVolume = 0f;
            _currentTireVolume = 0f;
            _currentDrivetrainPitch = drivetrainMinPitch;
            _currentTirePitch = tireMinPitch;
        }

        private void StopSourcesImmediate()
        {
            if (drivetrainSource != null && drivetrainSource.isPlaying)
            {
                drivetrainSource.Stop();
                drivetrainSource.volume = 0f;
            }

            if (tireScrubSource != null && tireScrubSource.isPlaying)
            {
                tireScrubSource.Stop();
                tireScrubSource.volume = 0f;
            }

            _drivetrainOffsetRandomized = false;
            _tireOffsetRandomized = false;
            _currentDrivetrainVolume = 0f;
            _currentTireVolume = 0f;
        }
    }
}
