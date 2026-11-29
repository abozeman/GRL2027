using System;
using Fusion;
using TMPro;
using UnityEngine;

namespace Assets.Scripts.Cars
{
    /// <summary>
    /// Client-only (!Runner.IsServer) lap-crossing feedback controller for Live, SIM, and Ghost cars.
    /// Detects start-line crossings during IN_PROGRESS using the scene's replicated TrackDefinitionManager
    /// StartLine segment (and also supports direct TriggerLapCross invocations), differentiating:
    ///   - First crossing (launching into Lap 1): "LAP 1 START" + formatted launch/elapsed time.
    ///   - Subsequent crossings (completing Lap 1, 2, ...): "+1 LAP · LAP {N}" + formatted lap/split time.
    /// Spawns a self-cleaning rising billboard popup above the car roof (WebXR Main Camera & Quest CenterEyeAnchor)
    /// and plays a crisp confirmation chime with per-car cooldown and late-joiner timestamp guards.
    /// Leaves the Driver Skill Index prefab and headless server scripts untouched.
    /// </summary>
    public class CarLapCrossFeedback : MonoBehaviour
    {
        private const string DefaultChimeResourcePath = "Audio/LapCrossChime";

        [Header("Audio Confirmation Tone")]
        [Tooltip("Optional override clip; auto-loads Resources/Audio/LapCrossChime if unassigned.")]
        [SerializeField] private AudioClip lapCrossChimeClip;
        [SerializeField, Range(0f, 1f)] private float chimeVolume = 0.85f;
        [SerializeField, Range(0.5f, 1.5f)] private float firstCrossPitch = 1.0f;
        [SerializeField, Range(0.5f, 1.5f)] private float subsequentLapPitch = 1.08f;

        [Header("Rising Popup Timing & Sizing (Track-Local Meters)")]
        [SerializeField, Min(0.5f)] private float popupDurationSeconds = 1.4f;
        [SerializeField, Min(0.05f)] private float roofStartHeightLocal = 0.16f;
        [SerializeField, Min(0.1f)] private float popupRiseDistanceLocal = 0.45f;
        [SerializeField, Min(0.2f)] private float popupBaseScale = 1.0f;

        [Header("Cooldown & Late-Joiner Guards")]
        [Tooltip("Minimum seconds between lap-cross triggers on the same car to prevent double-triggers.")]
        [SerializeField, Min(0.1f)] private float perCarCooldownSeconds = 0.55f;

        [Tooltip("Maximum age (seconds) for an event timestamp relative to Runner.SimulationTime before being treated as stale on late join.")]
        [SerializeField, Min(0.25f)] private float lateJoinMaxStaleAgeSeconds = 1.5f;

        [Tooltip("Ignore single-frame local XZ jumps larger than this (meters) so teleports/resets never false-trigger.")]
        [SerializeField, Min(0.2f)] private float maxValidStepDistanceMeters = 0.85f;

        private CarState _carState;
        private TrackDefinitionManager _trackDefinitionManager;
        private RaceAnimationController _raceAnimationController;
        private AudioSource _chimeAudioSource;
        private AudioClip _resolvedChimeClip;
        private AudioClip _proceduralFallbackClip;

        private bool _hasSeededPosition;
        private Vector2 _prevLocalXZ;
        private int _crossingCount;
        private double _lastLapCrossSimTime = -999.0;
        private double _lastTriggerRealtime = -999.0;
        private bool _wasInProgress;
        private bool _lateJoinedMidRace;

        private void Awake()
        {
            _carState = GetComponent<CarState>();
            EnsureAudioSource();
        }

        private void OnDestroy()
        {
            if (_proceduralFallbackClip != null)
            {
                Destroy(_proceduralFallbackClip);
                _proceduralFallbackClip = null;
            }
        }

        private void LateUpdate()
        {
            // Strictly client-only visual/audio feedback
            if (Application.isBatchMode) return;

            if (_carState == null) _carState = GetComponent<CarState>();
            if (_carState == null || _carState.Runner == null || _carState.Runner.IsServer) return;

            if (!_carState.IsActive)
            {
                ResetTrackingState();
                return;
            }

            ResolveSceneManagers();
            if (_raceAnimationController == null) return;

            bool isInProgress = _raceAnimationController.AnimationStates.IsInProgress;
            if (!isInProgress)
            {
                if (_wasInProgress || _crossingCount > 0)
                {
                    ResetTrackingState();
                }
                _wasInProgress = false;
                return;
            }

            double nowSimTime = _carState.Runner.SimulationTime;
            double raceStartSimTime = _raceAnimationController.StateStartTime;
            Vector2 currLocalXZ = new Vector2(transform.localPosition.x, transform.localPosition.z);

            // Transition into IN_PROGRESS (or first frame after late join)
            if (!_wasInProgress)
            {
                _wasInProgress = true;
                _crossingCount = 0;
                _lateJoinedMidRace = (nowSimTime - raceStartSimTime) > lateJoinMaxStaleAgeSeconds;
                _lastLapCrossSimTime = _lateJoinedMidRace ? nowSimTime : raceStartSimTime;
                _prevLocalXZ = currLocalXZ;
                _hasSeededPosition = true;
                return;
            }

            if (!_hasSeededPosition)
            {
                _prevLocalXZ = currLocalXZ;
                _hasSeededPosition = true;
                return;
            }

            // Reject teleport / pooling reset jumps
            float sqrStep = (currLocalXZ - _prevLocalXZ).sqrMagnitude;
            if (sqrStep > maxValidStepDistanceMeters * maxValidStepDistanceMeters)
            {
                _prevLocalXZ = currLocalXZ;
                return;
            }

            if (sqrStep < 0.000004f)
            {
                return;
            }

            if (_trackDefinitionManager != null && _trackDefinitionManager.StartlineCoordinatesLength >= 2)
            {
                Vector2 p0 = _trackDefinitionManager.StartlineCoordinates[0];
                Vector2 p1 = _trackDefinitionManager.StartlineCoordinates[1];

                if (LineIntersects(_prevLocalXZ, currLocalXZ, p0, p1))
                {
                    HandleDetectedCrossing(nowSimTime, raceStartSimTime);
                }
            }

            _prevLocalXZ = currLocalXZ;
        }

        /// <summary>
        /// Public hook to trigger lap-cross rising popup + audio chime from replicated lap events or
        /// client-side crossing detection. Enforces client-only execution, per-car cooldown, and late-joiner timestamp guard.
        /// </summary>
        public void TriggerLapCross(int crossingNumber, double eventSimTime, double formattedTimeSeconds)
        {
            if (Application.isBatchMode) return;
            if (_carState != null && _carState.Runner != null && _carState.Runner.IsServer) return;

            // Late-joiner guard: drop stale historical crossing events
            if (_carState != null && _carState.Runner != null && eventSimTime > 0.0)
            {
                double age = _carState.Runner.SimulationTime - eventSimTime;
                if (age > lateJoinMaxStaleAgeSeconds)
                {
                    return;
                }
            }

            // Per-car cooldown guard against double-triggers
            double nowRealtime = Time.unscaledTimeAsDouble;
            if (nowRealtime - _lastTriggerRealtime < perCarCooldownSeconds)
            {
                return;
            }
            _lastTriggerRealtime = nowRealtime;

            bool isFirstCrossing = crossingNumber <= 1;
            string headline;
            string subline;
            Color accentColor;

            if (isFirstCrossing)
            {
                headline = "LAP 1 START";
                subline = FormatRaceTime(formattedTimeSeconds);
                accentColor = new Color(0.22f, 0.97f, 0.77f, 1f); // Bright cyan-emerald
            }
            else
            {
                int nextLap = crossingNumber;
                headline = $"+1 LAP  •  LAP {nextLap}";
                subline = FormatRaceTime(formattedTimeSeconds);
                accentColor = new Color(1.0f, 0.84f, 0.31f, 1f); // Bright gold-amber
            }

            SpawnRisingPopup(headline, subline, accentColor);
            PlayConfirmationChime(isFirstCrossing);
        }

        private void HandleDetectedCrossing(double nowSimTime, double raceStartSimTime)
        {
            double nowRealtime = Time.unscaledTimeAsDouble;
            if (nowRealtime - _lastTriggerRealtime < perCarCooldownSeconds)
            {
                return;
            }

            _crossingCount++;

            bool treatAsFirstLaunchCross = (_crossingCount == 1) && !_lateJoinedMidRace;
            double displaySeconds;
            int displayCrossingNumber;

            if (treatAsFirstLaunchCross)
            {
                // First crossing: launching into Lap 1 -> show formatted elapsed launch time since IN_PROGRESS
                displaySeconds = Math.Max(0.0, nowSimTime - raceStartSimTime);
                displayCrossingNumber = 1;
            }
            else
            {
                // Subsequent crossings (or crossings observed after late-joining mid-race): show lap/split time
                displaySeconds = Math.Max(0.0, nowSimTime - _lastLapCrossSimTime);
                displayCrossingNumber = _lateJoinedMidRace ? (_crossingCount + 1) : _crossingCount;
            }

            _lastLapCrossSimTime = nowSimTime;
            TriggerLapCross(displayCrossingNumber, nowSimTime, displaySeconds);
        }

        private void SpawnRisingPopup(string headline, string subline, Color accentColor)
        {
            float trackScale = transform.parent != null
                ? Mathf.Max(0.15f, Mathf.Abs(transform.parent.lossyScale.x))
                : 1f;

            Vector3 startWorldPos = ComputeRoofAnchorWorldPosition(trackScale);

            GameObject popupGo = new GameObject($"LapCrossPopup_{name}_{_crossingCount}");
            popupGo.transform.position = startWorldPos;
            popupGo.transform.rotation = Quaternion.identity;

            var popup = popupGo.AddComponent<LapCrossRisingPopup>();
            popup.Initialize(
                headline: headline,
                subline: subline,
                accentColor: accentColor,
                durationSeconds: popupDurationSeconds,
                riseDistanceWorld: popupRiseDistanceLocal * trackScale,
                baseScaleWorld: popupBaseScale * trackScale);
        }

        private Vector3 ComputeRoofAnchorWorldPosition(float trackScale)
        {
            // Place cleanly just above the car's active visual roof bounds (fallback to local Y offset)
            Renderer[] renderers = GetComponentsInChildren<Renderer>(false);
            bool hasBounds = false;
            Bounds combined = default;

            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled) continue;
                if (!hasBounds)
                {
                    combined = r.bounds;
                    hasBounds = true;
                }
                else
                {
                    combined.Encapsulate(r.bounds);
                }
            }

            if (hasBounds)
            {
                return new Vector3(combined.center.x, combined.max.y + (0.08f * trackScale), combined.center.z);
            }

            return transform.position + Vector3.up * (roofStartHeightLocal * trackScale);
        }

        private void PlayConfirmationChime(bool isFirstCrossing)
        {
            EnsureAudioSource();
            if (_chimeAudioSource == null) return;

            AudioClip clip = ResolveChimeClip();
            if (clip == null) return;

            _chimeAudioSource.pitch = isFirstCrossing ? firstCrossPitch : subsequentLapPitch;
            _chimeAudioSource.PlayOneShot(clip, chimeVolume);
        }

        private void EnsureAudioSource()
        {
            if (_chimeAudioSource != null) return;

            // Create a dedicated child AudioSource so Play On Awake is strictly disabled and never collides with car audio
            Transform existing = transform.Find("LapCrossAudio");
            GameObject audioGo;
            if (existing != null)
            {
                audioGo = existing.gameObject;
                _chimeAudioSource = audioGo.GetComponent<AudioSource>();
            }
            else
            {
                audioGo = new GameObject("LapCrossAudio");
                audioGo.transform.SetParent(transform, false);
                audioGo.transform.localPosition = Vector3.zero;
            }

            if (_chimeAudioSource == null)
            {
                _chimeAudioSource = audioGo.AddComponent<AudioSource>();
            }

            _chimeAudioSource.playOnAwake = false;
            _chimeAudioSource.loop = false;
            _chimeAudioSource.spatialBlend = 0.25f;
            _chimeAudioSource.minDistance = 2f;
            _chimeAudioSource.maxDistance = 30f;
            _chimeAudioSource.dopplerLevel = 0f;
            _chimeAudioSource.volume = 1f;
        }

        private AudioClip ResolveChimeClip()
        {
            if (lapCrossChimeClip != null) return lapCrossChimeClip;
            if (_resolvedChimeClip != null) return _resolvedChimeClip;

            _resolvedChimeClip = Resources.Load<AudioClip>(DefaultChimeResourcePath);
            if (_resolvedChimeClip != null) return _resolvedChimeClip;

            // Runtime procedural fallback if Resources/Audio/LapCrossChime.wav is ever absent
            if (_proceduralFallbackClip == null)
            {
                _proceduralFallbackClip = CreateRuntimeFallbackChime();
            }
            return _proceduralFallbackClip;
        }

        private static AudioClip CreateRuntimeFallbackChime()
        {
            const int sr = 44100;
            const float dur = 0.35f;
            int samples = Mathf.CeilToInt(sr * dur);
            float[] data = new float[samples];

            for (int i = 0; i < samples; i++)
            {
                float t = i / (float)sr;
                float s = 0f;
                if (t < 0.22f)
                {
                    float e1 = Mathf.Min(1f, t / 0.008f) * Mathf.Exp(-t * 14f);
                    s += e1 * 0.55f * Mathf.Sin(2f * Mathf.PI * 880f * t);
                }
                float t2 = t - 0.075f;
                if (t2 >= 0f)
                {
                    float e2 = Mathf.Min(1f, t2 / 0.007f) * Mathf.Exp(-t2 * 10.5f);
                    s += e2 * 0.65f * Mathf.Sin(2f * Mathf.PI * 1318.51f * t2);
                }
                data[i] = Mathf.Clamp(s, -0.95f, 0.95f);
            }

            AudioClip clip = AudioClip.Create("LapCrossChime_Fallback", samples, 1, sr, false);
            clip.SetData(data, 0);
            return clip;
        }

        private void ResetTrackingState()
        {
            _hasSeededPosition = false;
            _crossingCount = 0;
            _lastLapCrossSimTime = -999.0;
            _wasInProgress = false;
            _lateJoinedMidRace = false;
        }

        private void ResolveSceneManagers()
        {
            if (_trackDefinitionManager == null || _trackDefinitionManager.gameObject.scene != gameObject.scene)
            {
                _trackDefinitionManager = GetComponentInParent<TrackDefinitionManager>()
                    ?? FindInOwnScene<TrackDefinitionManager>();
            }

            if (_raceAnimationController == null || _raceAnimationController.gameObject.scene != gameObject.scene)
            {
                _raceAnimationController = FindInOwnScene<RaceAnimationController>();
            }
        }

        private T FindInOwnScene<T>() where T : Component
        {
            if (!gameObject.scene.IsValid() || !gameObject.scene.isLoaded) return null;
            foreach (GameObject rootObj in gameObject.scene.GetRootGameObjects())
            {
                if (rootObj == null) continue;
                T found = rootObj.GetComponentInChildren<T>(true);
                if (found != null) return found;
            }
            return null;
        }

        private static string FormatRaceTime(double seconds)
        {
            double clamped = Math.Max(0.0, seconds);
            int mins = (int)(clamped / 60.0);
            double rem = clamped - (mins * 60.0);
            return mins > 0
                ? $"{mins:00}:{rem:00.00}"
                : $"00:{rem:00.00}";
        }

        private static bool LineIntersects(Vector2 p1, Vector2 p2, Vector2 p3, Vector2 p4)
        {
            float denom = ((p1.x - p2.x) * (p3.y - p4.y)) - ((p1.y - p2.y) * (p3.x - p4.x));
            if (Mathf.Abs(denom) < 0.0001f) return false;

            float t = (((p1.x - p3.x) * (p3.y - p4.y)) - ((p1.y - p3.y) * (p3.x - p4.x))) / denom;
            float u = -(((p1.x - p2.x) * (p1.y - p3.y)) - ((p1.y - p2.y) * (p1.x - p3.x))) / denom;

            return t >= 0f && t <= 1f && u >= 0f && u <= 1f;
        }
    }

    /// <summary>
    /// Self-cleaning transient world-space rising lap-cross indicator.
    /// Rises smoothly upward over ~1.4s with punch-in scale and fade-out while billboarding toward
    /// the active client camera (WebXR Main Camera or Quest CenterEyeAnchor).
    /// </summary>
    public class LapCrossRisingPopup : MonoBehaviour
    {
        private Vector3 _startWorldPos;
        private float _riseDistanceWorld = 0.45f;
        private float _duration = 1.4f;
        private float _elapsed;
        private Vector3 _baseLocalScale = Vector3.one;
        private Color _baseColor = Color.white;

        private TextMeshPro _tmpText;
        private TextMesh _fallbackTextMesh;

        public void Initialize(
            string headline,
            string subline,
            Color accentColor,
            float durationSeconds,
            float riseDistanceWorld,
            float baseScaleWorld)
        {
            _startWorldPos = transform.position;
            _duration = Mathf.Max(0.5f, durationSeconds);
            _riseDistanceWorld = Mathf.Max(0.05f, riseDistanceWorld);
            _baseColor = accentColor;
            _elapsed = 0f;

            string hexAccent = ColorUtility.ToHtmlStringRGB(accentColor);
            string formatted = $"<color=#{hexAccent}><b>{headline}</b></color>\n<size=78%><color=#FFFFFF>{subline}</color></size>";

            _tmpText = gameObject.AddComponent<TextMeshPro>();
            if (_tmpText != null && _tmpText.font != null)
            {
                _tmpText.text = formatted;
                _tmpText.fontSize = 1.35f;
                _tmpText.alignment = TextAlignmentOptions.Center;
                _tmpText.textWrappingMode = TextWrappingModes.NoWrap;
                _tmpText.color = Color.white;
                _tmpText.outlineWidth = 0.18f;
                _tmpText.outlineColor = new Color32(10, 14, 24, 230);
                _tmpText.sortingOrder = 50;

                RectTransform rt = _tmpText.rectTransform;
                if (rt != null)
                {
                    rt.sizeDelta = new Vector2(4f, 1.5f);
                }

                _baseLocalScale = Vector3.one * (0.28f * Mathf.Max(0.15f, baseScaleWorld));
            }
            else
            {
                if (_tmpText != null) Destroy(_tmpText);
                _tmpText = null;

                _fallbackTextMesh = gameObject.AddComponent<TextMesh>();
                _fallbackTextMesh.text = $"{headline}\n{subline}";
                _fallbackTextMesh.alignment = TextAlignment.Center;
                _fallbackTextMesh.anchor = TextAnchor.MiddleCenter;
                _fallbackTextMesh.fontSize = 48;
                _fallbackTextMesh.characterSize = 0.04f;
                _fallbackTextMesh.color = accentColor;
                _baseLocalScale = Vector3.one * Mathf.Max(0.15f, baseScaleWorld);
            }

            transform.localScale = _baseLocalScale * 0.65f;
            OrientTowardActiveCamera();
        }

        private void LateUpdate()
        {
            _elapsed += Time.deltaTime;
            float u = Mathf.Clamp01(_elapsed / _duration);

            // Smooth cubic ease-out rise upward from above the car roof
            float easeOut = 1f - Mathf.Pow(1f - u, 3f);
            transform.position = _startWorldPos + Vector3.up * (_riseDistanceWorld * easeOut);

            // Crisp punch-in scale (0.65 -> 1.08 -> 1.0) over first 20%, slight settle at end
            float scaleMult;
            if (u < 0.16f)
            {
                float k = u / 0.16f;
                scaleMult = Mathf.Lerp(0.65f, 1.08f, k * k * (3f - 2f * k));
            }
            else if (u < 0.30f)
            {
                float k = (u - 0.16f) / 0.14f;
                scaleMult = Mathf.Lerp(1.08f, 1.0f, k);
            }
            else
            {
                scaleMult = Mathf.Lerp(1.0f, 0.92f, (u - 0.30f) / 0.70f);
            }
            transform.localScale = _baseLocalScale * scaleMult;

            // Hold full opacity through 60%, then smooth fade-out over the final 40%
            float alpha = u < 0.60f
                ? 1f
                : 1f - Mathf.SmoothStep(0f, 1f, (u - 0.60f) / 0.40f);

            if (_tmpText != null)
            {
                Color c = _tmpText.color;
                c.a = alpha;
                _tmpText.color = c;
            }
            else if (_fallbackTextMesh != null)
            {
                Color c = _baseColor;
                c.a = alpha;
                _fallbackTextMesh.color = c;
            }

            OrientTowardActiveCamera();

            if (_elapsed >= _duration)
            {
                Destroy(gameObject);
            }
        }

        private void OrientTowardActiveCamera()
        {
            Camera cam = TrackCameraFramer.ResolveActiveCamera();
            if (cam == null) return;

            Vector3 awayFromCam = transform.position - cam.transform.position;
            if (awayFromCam.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(awayFromCam.normalized, Vector3.up);
            }
        }
    }
}
