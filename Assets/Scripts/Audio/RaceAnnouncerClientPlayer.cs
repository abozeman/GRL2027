using System;
using System.Collections;
using System.Collections.Generic;
using Racing.Playables;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Events;
using UnityEngine.Networking;
using UnityEngine.Rendering;

namespace Assets.Scripts.Audio
{
    /// <summary>
    /// Client-only (!Runner.IsServer) live race announcer audio player for Quest headset & WebXR/WebGL clients.
    /// Architecture rules:
    ///   - NEVER connects to MQTT; receives announcer events strictly via Photon Fusion (NetworkAnnouncerRelay).
    ///   - Filters incoming broadcasts by userLanguage ("en" or "es", supporting WebGL ?lang=xx URL query override)
    ///     and rejects stale events older than 8s so late-joining clients skip old callouts.
    ///   - Queues valid callouts in a FIFO Queue and downloads/plays clips sequentially via a dedicated 2D
    ///     AudioSource (spatialBlend = 0, playOnAwake = false), destroying each AudioClip after playback so
    ///     Quest RAM / browser WebAssembly heap memory never grows.
    ///   - Handles WebGL AudioContext unlock & autoplay-blocked guards cleanly so the FIFO queue never hangs
    ///     and OnSubtitleUpdated still displays live commentary for muted/autoplay-blocked spectators.
    ///   - Smoothly ducks BackgroundMusic (~-8 dB) and MachineSFX (~-3 dB when track-draw blimp is active)
    ///     via AudioMixer / cooperative TrackDrawMachineAudioController without interrupting PlayableGraph.
    /// </summary>
    public class RaceAnnouncerClientPlayer : MonoBehaviour
    {
        [Serializable]
        public class SubtitleUpdatedEvent : UnityEvent<string> { }

        public readonly struct AnnouncementItem
        {
            public readonly string RaceId;
            public readonly string RoomName;
            public readonly string EventType;
            public readonly string Lang;
            public readonly string SubtitleText;
            public readonly string AudioUrl;
            public readonly string Format;
            public readonly double ServerTimestamp;

            public AnnouncementItem(AnnouncerBroadcast broadcast)
            {
                RaceId = broadcast.RaceId;
                RoomName = broadcast.RoomName;
                EventType = broadcast.EventType;
                Lang = broadcast.Lang;
                SubtitleText = broadcast.SubtitleText;
                AudioUrl = broadcast.AudioUrl;
                Format = broadcast.Format;
                ServerTimestamp = broadcast.ServerTimestamp;
            }
        }

        [Header("Fusion Relay Binding (No Client MQTT)")]
        [Tooltip("Sibling or same-scene NetworkAnnouncerRelay. Auto-resolved if left blank.")]
        [SerializeField] private NetworkAnnouncerRelay announcerRelay;

        [Header("Language & Freshness Filtering")]
        [Tooltip("Preferred announcer language code (e.g., \"en\" or \"es\"). Overridden by ?lang=xx in WebGL builds.")]
        [SerializeField] private string userLanguage = "en";

        [Tooltip("Drop announcements older than this many seconds so late-joining clients skip stale callouts.")]
        [SerializeField, Min(1f)] private double maxEventAgeSeconds = 8.0;

        [Tooltip("Maximum pending announcements allowed in the FIFO queue.")]
        [SerializeField, Min(1)] private int maxQueueCapacity = 12;

        [Header("2D Headset / WebXR Radio AudioSource")]
        [SerializeField] private AudioSource announcerAudioSource;
        [SerializeField, Range(0f, 1f)] private float announcerVolume = 1.0f;
        [SerializeField, Min(0f)] private float postClipPaddingSeconds = 0.12f;
        [SerializeField, Min(2)] private int downloadTimeoutSeconds = 10;
        [SerializeField, Min(0.2f)] private float webGlClipDecodeTimeoutSeconds = 2.0f;
        [SerializeField, Min(0.05f)] private float autoplayBlockedGraceSeconds = 0.30f;

        [Header("AudioMixer & Ducking (PlayableGraph-Safe)")]
        [Tooltip("Optional AudioMixer containing AnnouncerVoice, BackgroundMusic, and MachineSFX groups.")]
        [SerializeField] private AudioMixer audioMixer;
        [SerializeField] private AudioMixerGroup announcerVoiceMixerGroup;
        [SerializeField] private string announcerGroupName = "AnnouncerVoice";
        [SerializeField] private string announcerMixerVolumeParam = "AnnouncerVoiceVolume";
        [SerializeField] private string musicMixerVolumeParam = "BackgroundMusicVolume";
        [SerializeField] private string machineMixerVolumeParam = "MachineSFXVolume";

        [Tooltip("Target AnnouncerVoice level in dB on AudioMixer (0 dB to +2 dB).")]
        [SerializeField, Range(-6f, 3f)] private float announcerVoiceTargetDb = 1.5f;

        [Tooltip("BackgroundMusic ducking amount in dB while announcer is speaking (~-8 dB).")]
        [SerializeField, Range(-24f, 0f)] private float backgroundMusicDuckDb = -8.0f;

        [Tooltip("MachineSFX gentle attenuation in dB while announcer is speaking during 10s track draw (~-3 dB).")]
        [SerializeField, Range(-12f, 0f)] private float machineSfxDuckDb = -3.0f;

        [SerializeField, Min(0.05f)] private float duckFadeInSeconds = 0.15f;
        [SerializeField, Min(0.05f)] private float duckRestoreSeconds = 0.25f;

        [Header("HUD Subtitle Feed Hook")]
        [Tooltip("Invoked with the live announcer text right as playback begins (even if browser autoplay is blocked).")]
        public SubtitleUpdatedEvent OnSubtitleUpdated = new SubtitleUpdatedEvent();

        /// <summary>
        /// Optional UI event raised right as an announcement begins playing (for subtitle overlays).
        /// </summary>
        public event Action<AnnouncementItem> OnAnnouncementPlaybackStarted;

        /// <summary>
        /// Optional UI event raised once an announcement finishes playing.
        /// </summary>
        public event Action<AnnouncementItem> OnAnnouncementPlaybackFinished;

        private readonly Queue<AnnouncementItem> _queue = new Queue<AnnouncementItem>();
        private Coroutine _queueCoroutine;
        private bool _isPlaying;
        private float _duckBlend; // 0 = restored, 1 = fully ducked
        private bool _isHeadless;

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
            set => userLanguage = NormalizeBaseLanguage(value);
        }

        public bool IsPlaying => _isPlaying;
        public int QueuedCount => _queue.Count;

        private void Awake()
        {
            _isHeadless = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || Application.isBatchMode;
            userLanguage = NormalizeBaseLanguage(userLanguage);

#if UNITY_WEBGL && !UNITY_EDITOR
            ApplyWebGlUrlLanguageOverride();
#endif

            if (!_isHeadless)
            {
                EnsureBrowserAudioUnlocked();
                ResolveReferences();
                ConfigureAnnouncerAudioSource();
                ConfigureMixerGroupRouting();
            }
        }

        private void OnEnable()
        {
            if (_isHeadless) return;

            EnsureBrowserAudioUnlocked();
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
            if (_isHeadless) return;

            float targetBlend = _isPlaying ? 1f : 0f;
            float fadeDuration = _isPlaying ? duckFadeInSeconds : duckRestoreSeconds;
            float step = fadeDuration > 0.001f ? Time.unscaledDeltaTime / fadeDuration : 1f;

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

        private static void EnsureBrowserAudioUnlocked()
        {
            if (AudioListener.pause)
            {
                AudioListener.pause = false;
            }
            if (AudioListener.volume <= 0.001f)
            {
                AudioListener.volume = 1f;
            }
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private void ApplyWebGlUrlLanguageOverride()
        {
            string url = Application.absoluteURL;
            if (string.IsNullOrEmpty(url)) return;

            string queryLang = ExtractQueryParameter(url, "lang");
            if (!string.IsNullOrWhiteSpace(queryLang))
            {
                userLanguage = NormalizeBaseLanguage(queryLang);
                Debug.Log($"[RaceAnnouncerClientPlayer] WebGL URL query language override applied: lang='{userLanguage}'");
            }
        }

        private static string ExtractQueryParameter(string url, string key)
        {
            int qIndex = url.IndexOf('?');
            if (qIndex < 0 || qIndex >= url.Length - 1) return string.Empty;

            string query = url.Substring(qIndex + 1);
            int hashIndex = query.IndexOf('#');
            if (hashIndex >= 0) query = query.Substring(0, hashIndex);

            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (string.IsNullOrEmpty(pair)) continue;

                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;

                string k = Uri.UnescapeDataString(pair.Substring(0, eq)).Trim();
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    return eq < pair.Length - 1 ? Uri.UnescapeDataString(pair.Substring(eq + 1)).Trim() : string.Empty;
                }
            }

            return string.Empty;
        }
#endif

        private static string NormalizeBaseLanguage(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "en";
            string trimmed = raw.Trim().ToLowerInvariant();
            int sep = trimmed.IndexOfAny(new[] { '-', '_' });
            string baseCode = sep > 0 ? trimmed.Substring(0, sep) : trimmed;
            return string.IsNullOrEmpty(baseCode) ? "en" : baseCode;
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
                _machineAudioController = FindInOwnScene<TrackDrawMachineAudioController>();
            }

            if (_fallbackMusicSource == null || _fallbackMusicSource.gameObject.scene != gameObject.scene)
            {
                RaceMusicController musicController = FindInOwnScene<RaceMusicController>();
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

            // Dedicated 2D race-engineer radio AudioSource (no 3D rolloff in WebXR / Quest MRUK rooms)
            announcerAudioSource.playOnAwake = false;
            announcerAudioSource.loop = false;
            announcerAudioSource.spatialBlend = 0.0f;
            announcerAudioSource.dopplerLevel = 0.0f;
            announcerAudioSource.volume = Mathf.Clamp01(announcerVolume);
        }

        private void ConfigureMixerGroupRouting()
        {
            if (audioMixer == null || announcerAudioSource == null) return;

            if (announcerVoiceMixerGroup == null && !string.IsNullOrEmpty(announcerGroupName))
            {
                AudioMixerGroup[] matches = audioMixer.FindMatchingGroups(announcerGroupName);
                if (matches != null && matches.Length > 0)
                {
                    announcerVoiceMixerGroup = matches[0];
                }
            }

            if (announcerVoiceMixerGroup != null)
            {
                announcerAudioSource.outputAudioMixerGroup = announcerVoiceMixerGroup;
            }

#if !UNITY_WEBGL || UNITY_EDITOR
            if (!string.IsNullOrEmpty(announcerMixerVolumeParam))
            {
                audioMixer.SetFloat(announcerMixerVolumeParam, announcerVoiceTargetDb);
            }
#endif
        }

        private void SubscribeToRelay()
        {
            if (announcerRelay != null)
            {
                announcerRelay.AnnouncementReceived -= HandleAnnouncementBroadcast;
                announcerRelay.AnnouncementReceived += HandleAnnouncementBroadcast;
            }
            else
            {
                NetworkAnnouncerRelay.OnAnnouncementReceived -= HandleGlobalAnnouncementBroadcast;
                NetworkAnnouncerRelay.OnAnnouncementReceived += HandleGlobalAnnouncementBroadcast;
            }
        }

        private void UnsubscribeFromRelay()
        {
            if (announcerRelay != null)
            {
                announcerRelay.AnnouncementReceived -= HandleAnnouncementBroadcast;
            }

            NetworkAnnouncerRelay.OnAnnouncementReceived -= HandleGlobalAnnouncementBroadcast;
        }

        private void HandleGlobalAnnouncementBroadcast(AnnouncerBroadcast broadcast)
        {
            // Scope global fallback cleanly to matching client runner
            if (announcerRelay != null && announcerRelay.Runner != null && broadcast.SourceRunner != announcerRelay.Runner)
            {
                return;
            }

            HandleAnnouncementBroadcast(broadcast);
        }

        private void HandleAnnouncementBroadcast(AnnouncerBroadcast broadcast)
        {
            // Strict client-only playback guard
            if (_isHeadless || Application.isBatchMode) return;
            if (broadcast.SourceRunner != null && broadcast.SourceRunner.IsServer) return;
            if (announcerRelay != null && announcerRelay.Runner != null && announcerRelay.Runner.IsServer) return;

            if (string.IsNullOrWhiteSpace(broadcast.AudioUrl) && string.IsNullOrWhiteSpace(broadcast.SubtitleText))
            {
                return;
            }

            // 1. Filter by userLanguage ("en" or "es")
            if (!MatchesUserLanguage(broadcast.Lang))
            {
                return;
            }

            // 2. Stale event guard (> 8 seconds old -> skip for late-joining clients)
            if (IsBroadcastStale(broadcast, out double ageSeconds))
            {
                Debug.Log($"[RaceAnnouncerClientPlayer] Skipped stale announcement (age={ageSeconds:F2}s > {maxEventAgeSeconds:F1}s | event={broadcast.EventType}).");
                return;
            }

            // 3. Enqueue into FIFO queue
            while (_queue.Count >= maxQueueCapacity)
            {
                _queue.Dequeue();
            }

            _queue.Enqueue(new AnnouncementItem(broadcast));

            if (_queueCoroutine == null && isActiveAndEnabled)
            {
                _queueCoroutine = StartCoroutine(ProcessQueueCoroutine());
            }
        }

        private bool MatchesUserLanguage(string incomingLang)
        {
            if (string.IsNullOrWhiteSpace(incomingLang)) return true;

            string preferred = NormalizeBaseLanguage(userLanguage);
            string candidate = NormalizeBaseLanguage(incomingLang);
            return string.Equals(candidate, preferred, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsBroadcastStale(AnnouncerBroadcast broadcast, out double ageSeconds)
        {
            ageSeconds = 0.0;
            if (broadcast.ServerTimestamp <= 0.0) return false;

            // Python grl-announcer publishes Unix epoch timestamps (> 1e9); Fusion fallback uses SimulationTime.
            if (broadcast.ServerTimestamp > 1_000_000_000.0)
            {
                double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                ageSeconds = nowUnix - broadcast.ServerTimestamp;
                return ageSeconds > maxEventAgeSeconds;
            }

            if (broadcast.SourceRunner != null)
            {
                ageSeconds = broadcast.SourceRunner.SimulationTime - broadcast.ServerTimestamp;
                return ageSeconds > maxEventAgeSeconds;
            }

            return false;
        }

        private IEnumerator ProcessQueueCoroutine()
        {
            while (_queue.Count > 0)
            {
                AnnouncementItem item = _queue.Dequeue();

                // Subtitle-only callout (no audio URL)
                if (string.IsNullOrWhiteSpace(item.AudioUrl))
                {
                    RaiseSubtitleUpdatedSafe(item.SubtitleText);
                    OnAnnouncementPlaybackStarted?.Invoke(item);
                    yield return new WaitForSecondsRealtime(Mathf.Max(0.25f, postClipPaddingSeconds));
                    OnAnnouncementPlaybackFinished?.Invoke(item);
                    continue;
                }

                AudioType audioType = ResolveAudioType(item.AudioUrl, item.Format);
                AudioClip downloadedClip = null;

                using (UnityWebRequest request = UnityWebRequestMultimedia.GetAudioClip(item.AudioUrl, audioType))
                {
                    request.timeout = downloadTimeoutSeconds;
                    yield return request.SendWebRequest();

                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        Debug.LogWarning($"[RaceAnnouncerClientPlayer] Failed to download announcer clip '{item.AudioUrl}' ({audioType}): {request.error}");
                        if (!string.IsNullOrWhiteSpace(item.SubtitleText))
                        {
                            RaiseSubtitleUpdatedSafe(item.SubtitleText);
                            OnAnnouncementPlaybackFinished?.Invoke(item);
                        }
                        continue;
                    }

                    downloadedClip = DownloadHandlerAudioClip.GetContent(request);
                }

                if (downloadedClip == null)
                {
                    Debug.LogWarning($"[RaceAnnouncerClientPlayer] Downloaded AudioClip was null for '{item.AudioUrl}'.");
                    continue;
                }

                try
                {
                    // WebGL / async decode guard: wait until AudioDataLoadState.Loaded and clip.length > 0
                    float decodeElapsed = 0f;
                    while ((downloadedClip.loadState == AudioDataLoadState.Loading || downloadedClip.length <= 0.01f)
                        && downloadedClip.loadState != AudioDataLoadState.Failed
                        && decodeElapsed < webGlClipDecodeTimeoutSeconds)
                    {
                        decodeElapsed += Time.unscaledDeltaTime;
                        yield return null;
                    }

                    if (downloadedClip.loadState == AudioDataLoadState.Failed || downloadedClip.length <= 0.01f)
                    {
                        Debug.LogWarning($"[RaceAnnouncerClientPlayer] AudioClip was empty or failed to decode for '{item.AudioUrl}'.");
                        if (!string.IsNullOrWhiteSpace(item.SubtitleText))
                        {
                            RaiseSubtitleUpdatedSafe(item.SubtitleText);
                        }
                        continue;
                    }

                    EnsureBrowserAudioUnlocked();
                    ConfigureAnnouncerAudioSource();
                    ConfigureMixerGroupRouting();

                    _isPlaying = true;
                    announcerAudioSource.clip = downloadedClip;
                    announcerAudioSource.volume = Mathf.Clamp01(announcerVolume);
                    announcerAudioSource.Play();

                    Debug.Log($"[RaceAnnouncerClientPlayer] Playing [{item.Lang}] {item.EventType} ({downloadedClip.length:F2}s): \"{item.SubtitleText}\"");
                    RaiseSubtitleUpdatedSafe(item.SubtitleText);
                    OnAnnouncementPlaybackStarted?.Invoke(item);

                    float clipLen = Mathf.Max(downloadedClip.length, 0.2f);
                    float maxWaitSeconds = clipLen + Mathf.Max(0.15f, postClipPaddingSeconds);
                    float elapsed = 0f;
                    bool everObservedPlaying = announcerAudioSource.isPlaying;

                    // Browser autoplay-safe wait loop: never hangs the FIFO queue if WebAudio blocks first Play()
                    while (elapsed < maxWaitSeconds)
                    {
                        elapsed += Time.unscaledDeltaTime;

                        if (announcerAudioSource.isPlaying)
                        {
                            everObservedPlaying = true;
                        }
                        else if (!everObservedPlaying && elapsed >= autoplayBlockedGraceSeconds)
                        {
                            Debug.LogWarning($"[RaceAnnouncerClientPlayer] AudioSource did not start within {autoplayBlockedGraceSeconds:F2}s (likely browser autoplay policy before user gesture). Subtitle shown; advancing FIFO queue cleanly.");
                            break;
                        }
                        else if (everObservedPlaying && elapsed >= clipLen + Mathf.Max(0f, postClipPaddingSeconds))
                        {
                            break;
                        }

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

                    // Always destroy downloaded AudioClip immediately after playback so Quest RAM & WebGL WASM heap never grow
                    if (downloadedClip != null)
                    {
                        Destroy(downloadedClip);
                    }

                    OnAnnouncementPlaybackFinished?.Invoke(item);
                }
            }

            _isPlaying = false;
            _queueCoroutine = null;
        }

        private void RaiseSubtitleUpdatedSafe(string subtitleText)
        {
            if (string.IsNullOrWhiteSpace(subtitleText) || OnSubtitleUpdated == null) return;

            try
            {
                OnSubtitleUpdated.Invoke(subtitleText);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[RaceAnnouncerClientPlayer] OnSubtitleUpdated listener threw: {ex.Message}");
            }
        }

        private static AudioType ResolveAudioType(string url, string format)
        {
            if (!string.IsNullOrWhiteSpace(format) && format.Trim().Equals("mp3", StringComparison.OrdinalIgnoreCase))
            {
                return AudioType.MPEG;
            }

            if (!string.IsNullOrWhiteSpace(url))
            {
                string pathOnly = url;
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
            float musicDuckOffsetDb = backgroundMusicDuckDb * clamped; // ~ -8 dB at full duck
            float machineDuckOffsetDb = machineSfxDuckDb * clamped;    // ~ -3 dB at full duck

            ResolveReferences();

            // 1. Preferred cooperative path: delegate into TrackDrawMachineAudioController so both
            //    BackgroundMusic and MachineSFX (10s track-draw blimp) blend smoothly without fighting each other
            //    and without touching RaceMusicController's PlayableGraph.
            if (_machineAudioController != null)
            {
                _machineAudioController.SetExternalAnnouncerDucking(musicDuckOffsetDb, machineDuckOffsetDb);
                return;
            }

            // 2. Direct AudioMixer fallback when TrackDrawMachineAudioController is not present
            bool usedMixer = false;
#if !UNITY_WEBGL || UNITY_EDITOR
            if (audioMixer != null)
            {
                if (!string.IsNullOrEmpty(musicMixerVolumeParam))
                {
                    if (!_hasCapturedMixerMusicBaseline && audioMixer.GetFloat(musicMixerVolumeParam, out float curMusicDb))
                    {
                        _mixerMusicBaselineDb = curMusicDb;
                        _hasCapturedMixerMusicBaseline = true;
                    }
                    if (_hasCapturedMixerMusicBaseline)
                    {
                        audioMixer.SetFloat(musicMixerVolumeParam, _mixerMusicBaselineDb + musicDuckOffsetDb);
                        usedMixer = true;
                    }
                }

                if (!string.IsNullOrEmpty(machineMixerVolumeParam))
                {
                    if (!_hasCapturedMixerMachineBaseline && audioMixer.GetFloat(machineMixerVolumeParam, out float curMachineDb))
                    {
                        _mixerMachineBaselineDb = curMachineDb;
                        _hasCapturedMixerMachineBaseline = true;
                    }
                    if (_hasCapturedMixerMachineBaseline)
                    {
                        audioMixer.SetFloat(machineMixerVolumeParam, _mixerMachineBaselineDb + machineDuckOffsetDb);
                    }
                }
            }
#endif
            if (usedMixer) return;

            // 3. Direct AudioSource.volume fallback on RaceMusicController's AudioSource (PlayableGraph stays untouched)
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
                if (audioMixer != null)
                {
                    if (_hasCapturedMixerMusicBaseline && !string.IsNullOrEmpty(musicMixerVolumeParam))
                    {
                        audioMixer.SetFloat(musicMixerVolumeParam, _mixerMusicBaselineDb);
                    }
                    if (_hasCapturedMixerMachineBaseline && !string.IsNullOrEmpty(machineMixerVolumeParam))
                    {
                        audioMixer.SetFloat(machineMixerVolumeParam, _mixerMachineBaselineDb);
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
