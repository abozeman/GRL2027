using System;
using System.Collections;
using System.Collections.Generic;
using Assets.Scripts.Playables;
using Racing.Playables;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Events;
using UnityEngine.Networking;

namespace GRL.Audio
{
    /// <summary>
    /// Client-only (!Runner.IsServer) HTTP WAV/MP3 FIFO queue player with cooperative AudioMixer ducking
    /// and subtitle UnityEvent. Zero MQTT and zero Meta/MRUK/OpenXR dependencies so it works identically
    /// on both Quest headset (GRL2027) and WebXR (GRL2027WebXR).
    /// </summary>
    public class RaceAnnouncerClientPlayer : MonoBehaviour
    {
        [Serializable]
        public class SubtitleUpdatedEvent : UnityEvent<string, string> { }

        public readonly struct AnnouncementItem
        {
            public readonly string Lang;
            public readonly string EventType;
            public readonly string AudioUrl;
            public readonly string SubtitleText;
            public readonly double UnixTimestamp;

            public AnnouncementItem(string lang, string eventType, string audioUrl, string subtitleText, double unixTimestamp)
            {
                Lang = lang ?? string.Empty;
                EventType = eventType ?? string.Empty;
                AudioUrl = audioUrl ?? string.Empty;
                SubtitleText = subtitleText ?? string.Empty;
                UnixTimestamp = unixTimestamp;
            }
        }

        [Header("Fusion Relay Binding (No Client MQTT)")]
        [Tooltip("Sibling or same-scene NetworkAnnouncerRelay. Auto-resolved if blank.")]
        [SerializeField] private NetworkAnnouncerRelay announcerRelay;

        [Header("Language, Freshness & Queue Settings")]
        [SerializeField] private string userLanguage = "en";
        [SerializeField, Min(1f)] private double staleThresholdSeconds = 8.0;
        [SerializeField, Min(0f)] private float interClipGap = 0.12f;
        [SerializeField, Min(1)] private int maxQueueCapacity = 12;
        [SerializeField, Min(1f)] private float clipLoadTimeoutSeconds = 3.0f;
        [SerializeField, Min(2)] private int downloadTimeoutSeconds = 10;

        [Header("2D Race-Radio AudioSource")]
        [SerializeField] private AudioSource announcerAudioSource;
        [SerializeField, Range(0f, 1f)] private float announcerVolume = 1.0f;

        [Header("AudioMixer & Ducking (PlayableGraph-Safe)")]
        [Tooltip("Optional AudioMixer containing AnnouncerVoice (0 dB), BackgroundMusic, and MachineSFX groups.")]
        [SerializeField] private AudioMixer targetMixer;
        [SerializeField] private AudioMixerGroup announcerVoiceGroup;
        [SerializeField] private string announcerGroupName = "AnnouncerVoice";
        [SerializeField] private string announcerVolumeExposedParam = "AnnouncerVoiceVolume";
        [SerializeField] private string musicVolumeExposedParam = "BackgroundMusicVolume";
        [SerializeField] private string machineVolumeExposedParam = "MachineSFXVolume";
        [SerializeField, Range(-6f, 3f)] private float announcerVoiceTargetDb = 0.0f;
        [SerializeField, Range(-24f, 0f)] private float backgroundMusicDuckDb = -8.0f;
        [SerializeField, Range(-12f, 0f)] private float machineSfxDuckDb = -3.0f;
        [SerializeField, Min(0.05f)] private float duckFadeInSeconds = 0.15f;
        [SerializeField, Min(0.05f)] private float duckRestoreSeconds = 0.25f;

        [Header("Subtitle Callback (eventType, subtitleText)")]
        public SubtitleUpdatedEvent OnSubtitleUpdated = new SubtitleUpdatedEvent();

        private readonly Queue<AnnouncementItem> _queue = new Queue<AnnouncementItem>();
        private Coroutine _queueCoroutine;
        private bool _isPlaying;
        private float _duckBlend; // 0 = restored, 1 = fully ducked

        private TrackDrawMachineAudioController _machineAudioController;
        private AudioSource _fallbackMusicSource;
        private float _fallbackMusicBaselineVolume = -1f;
        private float _mixerMusicBaselineDb;
        private bool _hasCapturedMixerMusicBaseline;
        private float _mixerMachineBaselineDb;
        private bool _hasCapturedMixerMachineBaseline;

        public string UserLanguage
        {
            get => userLanguage;
            set => userLanguage = string.IsNullOrWhiteSpace(value) ? "en" : value.Trim().ToLowerInvariant();
        }

        public bool IsPlaying => _isPlaying;
        public int QueuedCount => _queue.Count;

        private void Awake()
        {
            ResolveReferences();
            ConfigureAnnouncerAudioSource();
            ConfigureMixerGroupRouting();
        }

        private void OnEnable()
        {
            ResolveReferences();
            ConfigureAnnouncerAudioSource();
            ConfigureMixerGroupRouting();
            SubscribeToRelay();
        }

        private void OnDisable()
        {
            UnsubscribeFromRelay();
            StopAndClearPlayback();
            ResetDuckingImmediate();
        }

        private void Update()
        {
            float targetBlend = _isPlaying ? 1f : 0f;
            float fadeSeconds = _isPlaying ? duckFadeInSeconds : duckRestoreSeconds;
            float step = fadeSeconds > 0.001f ? Time.unscaledDeltaTime / fadeSeconds : 1f;

            if (!Mathf.Approximately(_duckBlend, targetBlend))
            {
                _duckBlend = Mathf.MoveTowards(_duckBlend, targetBlend, step);
                ApplyDucking(_duckBlend);
            }
            else if (_duckBlend > 0.0001f)
            {
                ApplyDucking(_duckBlend);
            }
        }

        private void ResolveReferences()
        {
            if (announcerRelay == null)
            {
                announcerRelay = GetComponent<NetworkAnnouncerRelay>()
                    ?? FindInOwnScene<NetworkAnnouncerRelay>();
            }

            if (_machineAudioController == null || _machineAudioController.gameObject.scene != gameObject.scene)
            {
                _machineAudioController = GetComponentInChildren<TrackDrawMachineAudioController>(true)
                    ?? FindInOwnScene<TrackDrawMachineAudioController>();
            }

            if (_fallbackMusicSource == null || _fallbackMusicSource.gameObject.scene != gameObject.scene)
            {
                RaceMusicController musicController = GetComponent<RaceMusicController>()
                    ?? FindInOwnScene<RaceMusicController>();
                if (musicController != null)
                {
                    _fallbackMusicSource = musicController.GetComponent<AudioSource>();
                }
            }
        }

        private void ConfigureAnnouncerAudioSource()
        {
            if (announcerAudioSource == null)
            {
                Transform existing = transform.Find("AnnouncerVoiceAudio");
                GameObject audioGo;
                if (existing != null)
                {
                    audioGo = existing.gameObject;
                    announcerAudioSource = audioGo.GetComponent<AudioSource>();
                }
                else
                {
                    audioGo = new GameObject("AnnouncerVoiceAudio");
                    audioGo.transform.SetParent(transform, false);
                    audioGo.transform.localPosition = Vector3.zero;
                }

                if (announcerAudioSource == null)
                {
                    announcerAudioSource = audioGo.AddComponent<AudioSource>();
                }
            }

            // Crisp 2D race-radio audio regardless of physical MRUK room walk position
            announcerAudioSource.playOnAwake = false;
            announcerAudioSource.loop = false;
            announcerAudioSource.spatialBlend = 0.0f;
            announcerAudioSource.dopplerLevel = 0.0f;
            announcerAudioSource.volume = Mathf.Clamp01(announcerVolume);
        }

        private void ConfigureMixerGroupRouting()
        {
            if (targetMixer == null || announcerAudioSource == null) return;

            if (announcerVoiceGroup == null && !string.IsNullOrEmpty(announcerGroupName))
            {
                AudioMixerGroup[] matches = targetMixer.FindMatchingGroups(announcerGroupName);
                if (matches != null && matches.Length > 0)
                {
                    announcerVoiceGroup = matches[0];
                }
            }

            if (announcerVoiceGroup != null)
            {
                announcerAudioSource.outputAudioMixerGroup = announcerVoiceGroup;
            }

#if !UNITY_WEBGL || UNITY_EDITOR
            if (!string.IsNullOrEmpty(announcerVolumeExposedParam))
            {
                targetMixer.SetFloat(announcerVolumeExposedParam, announcerVoiceTargetDb);
            }
#endif
        }

        private void SubscribeToRelay()
        {
            if (announcerRelay != null)
            {
                announcerRelay.OnAnnouncementReceived -= HandleAnnouncement;
                announcerRelay.OnAnnouncementReceived += HandleAnnouncement;
            }
            else
            {
                NetworkAnnouncerRelay.OnAnyAnnouncementReceived -= HandleAnyAnnouncement;
                NetworkAnnouncerRelay.OnAnyAnnouncementReceived += HandleAnyAnnouncement;
            }
        }

        private void UnsubscribeFromRelay()
        {
            if (announcerRelay != null)
            {
                announcerRelay.OnAnnouncementReceived -= HandleAnnouncement;
            }

            NetworkAnnouncerRelay.OnAnyAnnouncementReceived -= HandleAnyAnnouncement;
        }

        private void HandleAnyAnnouncement(
            NetworkAnnouncerRelay sourceRelay,
            string lang,
            string eventType,
            string audioUrl,
            string subtitleText,
            double unixTimestamp)
        {
            if (sourceRelay != null && sourceRelay.gameObject.scene != gameObject.scene)
            {
                return;
            }

            HandleAnnouncement(lang, eventType, audioUrl, subtitleText, unixTimestamp);
        }

        private void HandleAnnouncement(
            string lang,
            string eventType,
            string audioUrl,
            string subtitleText,
            double unixTimestamp)
        {
            // Strict client-only guard: never download or play audio on headless/server instances
            if (Application.isBatchMode) return;
            if (announcerRelay != null && announcerRelay.Runner != null && announcerRelay.Runner.IsServer) return;

            if (string.IsNullOrWhiteSpace(audioUrl))
            {
                return;
            }

            // 1. Language filter (lang == userLanguage, case-insensitive + locale prefix safe)
            if (!MatchesUserLanguage(lang))
            {
                return;
            }

            // 2. Stale event guard against DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            if (unixTimestamp > 0.0)
            {
                double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                double ageSeconds = nowUnix - unixTimestamp;
                if (ageSeconds > staleThresholdSeconds)
                {
                    Debug.Log($"[RaceAnnouncerClientPlayer] Skipped stale announcement (age={ageSeconds:F1}s > {staleThresholdSeconds:F1}s | event={eventType}).");
                    return;
                }
            }

            // 3. Enqueue into FIFO queue
            while (_queue.Count >= maxQueueCapacity)
            {
                _queue.Dequeue();
            }

            _queue.Enqueue(new AnnouncementItem(lang, eventType, audioUrl, subtitleText, unixTimestamp));

            if (_queueCoroutine == null && isActiveAndEnabled)
            {
                _queueCoroutine = StartCoroutine(ProcessQueueCoroutine());
            }
        }

        private bool MatchesUserLanguage(string incomingLang)
        {
            if (string.IsNullOrWhiteSpace(incomingLang)) return true;

            string preferred = string.IsNullOrWhiteSpace(userLanguage)
                ? "en"
                : userLanguage.Trim().ToLowerInvariant();
            string candidate = incomingLang.Trim().ToLowerInvariant();

            if (string.Equals(candidate, preferred, StringComparison.Ordinal))
            {
                return true;
            }

            int dashIdx = candidate.IndexOf('-');
            if (dashIdx > 0 && string.Equals(candidate.Substring(0, dashIdx), preferred, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private IEnumerator ProcessQueueCoroutine()
        {
            while (_queue.Count > 0)
            {
                AnnouncementItem item = _queue.Dequeue();
                AudioType audioType = ResolveAudioType(item.AudioUrl);
                AudioClip downloadedClip = null;

                using (UnityWebRequest request = UnityWebRequestMultimedia.GetAudioClip(item.AudioUrl, audioType))
                {
                    request.timeout = downloadTimeoutSeconds;
                    yield return request.SendWebRequest();

                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        Debug.LogWarning($"[RaceAnnouncerClientPlayer] Download failed for '{item.AudioUrl}' ({audioType}): {request.error}");
                        continue;
                    }

                    downloadedClip = DownloadHandlerAudioClip.GetContent(request);
                }

                if (downloadedClip == null)
                {
                    Debug.LogWarning($"[RaceAnnouncerClientPlayer] DownloadHandlerAudioClip returned null for '{item.AudioUrl}'.");
                    continue;
                }

                try
                {
                    // Wait until clip.loadState == AudioDataLoadState.Loaded (with 3s timeout guard)
                    float loadWait = 0f;
                    while (downloadedClip.loadState == AudioDataLoadState.Loading && loadWait < clipLoadTimeoutSeconds)
                    {
                        loadWait += Time.unscaledDeltaTime;
                        yield return null;
                    }

                    if (downloadedClip.loadState != AudioDataLoadState.Loaded)
                    {
                        Debug.LogWarning($"[RaceAnnouncerClientPlayer] AudioClip did not reach Loaded state within {clipLoadTimeoutSeconds:F1}s (state={downloadedClip.loadState}) for '{item.AudioUrl}'.");
                        continue;
                    }

                    ConfigureAnnouncerAudioSource();
                    ConfigureMixerGroupRouting();

                    _isPlaying = true;
                    OnSubtitleUpdated?.Invoke(item.EventType, item.SubtitleText);

                    announcerAudioSource.clip = downloadedClip;
                    announcerAudioSource.volume = Mathf.Clamp01(announcerVolume);
                    announcerAudioSource.Play();

                    Debug.Log($"[RaceAnnouncerClientPlayer] Playing [{item.Lang}] {item.EventType} ({downloadedClip.length:F2}s): \"{item.SubtitleText}\"");

                    float targetWait = Mathf.Max(downloadedClip.length, 0.15f) + Mathf.Max(0f, interClipGap);
                    float safetyMaxWait = targetWait + 2.0f;
                    float elapsed = 0f;

                    while (elapsed < targetWait && elapsed < safetyMaxWait)
                    {
                        elapsed += Time.unscaledDeltaTime;
                        yield return null;
                    }
                }
                finally
                {
                    if (announcerAudioSource != null)
                    {
                        if (announcerAudioSource.isPlaying)
                        {
                            announcerAudioSource.Stop();
                        }
                        if (announcerAudioSource.clip == downloadedClip)
                        {
                            announcerAudioSource.clip = null;
                        }
                    }

                    // Always destroy downloaded AudioClip after playback so Quest/WebGL RAM never leaks
                    if (downloadedClip != null)
                    {
                        Destroy(downloadedClip);
                    }
                }
            }

            _isPlaying = false;
            _queueCoroutine = null;
        }

        private static AudioType ResolveAudioType(string audioUrl)
        {
            if (!string.IsNullOrWhiteSpace(audioUrl))
            {
                string pathOnly = audioUrl;
                int qIdx = pathOnly.IndexOf('?');
                if (qIdx >= 0) pathOnly = pathOnly.Substring(0, qIdx);

                if (pathOnly.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                {
                    return AudioType.MPEG;
                }
            }

            return AudioType.WAV;
        }

        private void ApplyDucking(float blend)
        {
            float clamped = Mathf.Clamp01(blend);
            float musicDuckOffsetDb = backgroundMusicDuckDb * clamped; // -8 dB at full duck
            float machineDuckOffsetDb = machineSfxDuckDb * clamped;    // -3 dB at full duck

            ResolveReferences();

            // 1. Cooperative ducking via TrackDrawMachineAudioController (handles both AudioMixer & direct fallback
            //    without ever fighting TrackDrawMachineAudioController or touching RaceMusicController PlayableGraph)
            if (_machineAudioController != null)
            {
                _machineAudioController.SetExternalAnnouncerDucking(musicDuckOffsetDb, machineDuckOffsetDb);
                return;
            }

            // 2. Direct targetMixer exposed parameter fallback
            bool usedMixer = false;
#if !UNITY_WEBGL || UNITY_EDITOR
            if (targetMixer != null)
            {
                if (!string.IsNullOrEmpty(musicVolumeExposedParam))
                {
                    if (!_hasCapturedMixerMusicBaseline && targetMixer.GetFloat(musicVolumeExposedParam, out float curMusicDb))
                    {
                        _mixerMusicBaselineDb = curMusicDb;
                        _hasCapturedMixerMusicBaseline = true;
                    }
                    if (_hasCapturedMixerMusicBaseline)
                    {
                        targetMixer.SetFloat(musicVolumeExposedParam, _mixerMusicBaselineDb + musicDuckOffsetDb);
                        usedMixer = true;
                    }
                }

                if (!string.IsNullOrEmpty(machineVolumeExposedParam))
                {
                    if (!_hasCapturedMixerMachineBaseline && targetMixer.GetFloat(machineVolumeExposedParam, out float curMachineDb))
                    {
                        _mixerMachineBaselineDb = curMachineDb;
                        _hasCapturedMixerMachineBaseline = true;
                    }
                    if (_hasCapturedMixerMachineBaseline)
                    {
                        targetMixer.SetFloat(machineVolumeExposedParam, _mixerMachineBaselineDb + machineDuckOffsetDb);
                    }
                }
            }
#endif
            if (usedMixer) return;

            // 3. Direct AudioSource.volume fallback on RaceMusicController's AudioSource (PlayableGraph untouched)
            if (_fallbackMusicSource != null)
            {
                if (_fallbackMusicBaselineVolume < 0f)
                {
                    _fallbackMusicBaselineVolume = _fallbackMusicSource.volume;
                }

                float gainMult = Mathf.Pow(10f, musicDuckOffsetDb / 20f);
                _fallbackMusicSource.volume = Mathf.Clamp01(_fallbackMusicBaselineVolume * gainMult);
            }
        }

        private void ResetDuckingImmediate()
        {
            _duckBlend = 0f;

            if (_machineAudioController != null)
            {
                _machineAudioController.SetExternalAnnouncerDucking(0f, 0f);
            }
            else
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                if (targetMixer != null)
                {
                    if (_hasCapturedMixerMusicBaseline && !string.IsNullOrEmpty(musicVolumeExposedParam))
                    {
                        targetMixer.SetFloat(musicVolumeExposedParam, _mixerMusicBaselineDb);
                    }
                    if (_hasCapturedMixerMachineBaseline && !string.IsNullOrEmpty(machineVolumeExposedParam))
                    {
                        targetMixer.SetFloat(machineVolumeExposedParam, _mixerMachineBaselineDb);
                    }
                }
#endif
                if (_fallbackMusicSource != null && _fallbackMusicBaselineVolume >= 0f)
                {
                    _fallbackMusicSource.volume = _fallbackMusicBaselineVolume;
                }
            }
        }

        public void StopAndClearPlayback()
        {
            _queue.Clear();

            if (_queueCoroutine != null)
            {
                StopCoroutine(_queueCoroutine);
                _queueCoroutine = null;
            }

            if (announcerAudioSource != null)
            {
                AudioClip activeClip = announcerAudioSource.clip;
                if (announcerAudioSource.isPlaying)
                {
                    announcerAudioSource.Stop();
                }
                announcerAudioSource.clip = null;
                if (activeClip != null)
                {
                    Destroy(activeClip);
                }
            }

            _isPlaying = false;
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
    }
}
