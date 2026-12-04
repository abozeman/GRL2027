using Fusion;
using UnityEngine;
using UnityEngine.Playables;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
#if !UNITY_WEBGL || UNITY_EDITOR
using M2MqttUnity;
#endif
using Racing.Playables;
using TMPro;

public class RaceAnimationController : NetworkBehaviour
{
    public const string HouseAIBenchmarkBanner = "HOUSE AI (1.5 m/s) SETTING BENCHMARK...";
    public const string YourTurnBeatGhostBanner = "YOUR TURN — BEAT THE AI GHOST!";

    [System.Serializable]
    public struct RaceStateBools : INetworkStruct
    {
        public NetworkBool IsScheduled;
        public NetworkBool IsPreRace;
        public NetworkBool IsAcceptingContestants;
        public NetworkBool IsCountdown;
        public NetworkBool IsFinalCountdown;
        public NetworkBool IsInProgress;
        public NetworkBool IsFinished;
    }

    [Networked] public RaceStateBools AnimationStates { get; set; }

    // The exact Fusion simulation time when the Python Race Manager changed the state
    [Networked] public double StateStartTime { get; set; }

    // Multi-Turn RL-First Race Flow status replicated cleanly to Quest & WebXR clients
    [Networked] public int ActiveTurnIndex { get; set; }
    [Networked] public int ActiveDriverPlayerId { get; set; }
    [Networked] public NetworkBool IsAITurn { get; set; }

    /// <summary>
    /// Client-only event fired whenever ActiveTurnIndex, ActiveDriverPlayerId, or IsAITurn changes.
    /// Signature: (activeTurnIndex, activeDriverPlayerId, isAITurn, formattedBannerText).
    /// </summary>
    public event Action<int, int, bool, string> OnTurnStatusChanged;

    /// <summary>
    /// Static client-only convenience event for HUD widgets not directly bound to a specific controller instance.
    /// Signature: (sourceController, activeTurnIndex, activeDriverPlayerId, isAITurn, formattedBannerText).
    /// </summary>
    public static event Action<RaceAnimationController, int, int, bool, string> OnAnyTurnStatusChanged;

    private ChangeDetector _changes;
    private readonly ConcurrentQueue<string> _pendingStateUpdates = new ConcurrentQueue<string>();
    private readonly List<string> _subscribedStateTopics = new List<string>(2);
    private string _sessionNameNormalized = string.Empty;
    private bool _hasActiveBrokerStateSubscription;

    [Header("Timeline Orchestrator")]
    [SerializeField] private PlayableDirector _sequenceDirector;

    [Header("Dynamic Race Graph & Start Lights")]
    [SerializeField] private DynamicRaceGraphManager _dynamicRaceGraphManager;
    [SerializeField] private StartLightLiftController _startLightLiftController;

    [Header("Optional Client Turn Banner HUD")]
    [SerializeField] private TMP_Text _turnStatusBannerText;

    [Header("Pre-Race Timing Floor")]
    [Tooltip("Minimum enforced Pre-Race duration in seconds (always clamped to at least 15.0s).")]
    [SerializeField, Min(15f)] private double _minPreRaceDurationSeconds = PlayableTimeMath.DefaultMinPreRaceDurationSeconds;

    [Header("Cinematic Chunks (Playable Assets)")]
    [SerializeField] private PlayableAsset _preRaceChunk;
    [SerializeField] private PlayableAsset _acceptContestantsChunk;
    [SerializeField] private PlayableAsset _countdownChunk;
    [SerializeField] private PlayableAsset _finalCountdownChunk;
    [SerializeField] private PlayableAsset _inProgressChunk;

    // Local caches for the dynamic durations
    private int _preRaceSecs = 18;
    private int _acceptContestantsSecs = 60;
    private int _countdownSecs = 30;
    private RacePhase _lastAppliedClientPhase = RacePhase.None;
    private double _lastAppliedStateStartTime = -1.0;
    private bool _lastAppliedFinalCountdown;

    // Client turn-status change tracking
    private bool _hasAppliedTurnStatus;
    private int _lastAppliedTurnIndex = -1;
    private int _lastAppliedDriverPlayerId = int.MinValue;
    private bool _lastAppliedIsAITurn;

    public int EffectivePreRaceSeconds => _preRaceSecs;

    public string CurrentPhaseName
    {
        get
        {
            if (AnimationStates.IsInProgress) return "IN_PROGRESS";
            if (AnimationStates.IsFinalCountdown) return "FINAL_COUNTDOWN";
            if (AnimationStates.IsCountdown) return "COUNTDOWN";
            if (AnimationStates.IsAcceptingContestants) return "ACCEPT_CONTESTANTS";
            if (AnimationStates.IsPreRace) return "PRE_RACE";
            if (AnimationStates.IsScheduled) return "SCHEDULED";
            if (AnimationStates.IsFinished) return "FINISHED";
            return "NONE";
        }
    }

    /// <summary>
    /// Safely parses both JSON ({"state":"IN_PROGRESS"}) and plain raw text (IN_PROGRESS)
    /// race state payloads without throwing JsonReaderException.
    /// </summary>
    public static string ParseRaceStatePayload(string rawPayload)
    {
        if (string.IsNullOrWhiteSpace(rawPayload)) return string.Empty;

        string trimmed = rawPayload.Trim();
        if (trimmed.StartsWith("{"))
        {
            try
            {
                JObject json = JObject.Parse(trimmed);
                string stateVal = (string)json.GetValue("state", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(stateVal))
                {
                    return stateVal.Trim().ToUpperInvariant();
                }
            }
            catch (Newtonsoft.Json.JsonReaderException)
            {
                // Fall through to raw string parsing
            }
        }

        return trimmed.Trim('"', '\'', ' ').ToUpperInvariant();
    }

    public bool IsLocalPlayersTurn =>
        !IsAITurn
        && Runner != null
        && Runner.LocalPlayer != PlayerRef.None
        && ActiveDriverPlayerId == Runner.LocalPlayer.PlayerId;

    public string CurrentTurnBannerText => GetTurnBannerTextForLocalPlayer();

    public string GetTurnBannerTextForLocalPlayer()
    {
        if (IsAITurn)
        {
            return HouseAIBenchmarkBanner;
        }

        if (Runner != null && Runner.LocalPlayer != PlayerRef.None && ActiveDriverPlayerId == Runner.LocalPlayer.PlayerId)
        {
            return YourTurnBeatGhostBanner;
        }

        if (ActiveDriverPlayerId >= 0)
        {
            return $"DRIVER #{ActiveDriverPlayerId} RACING THE AI GHOST...";
        }

        return string.Empty;
    }

    /// <summary>
    /// Server-side entry point called by GameManager when a turn starts (Turn 0 = RL_AI, Turn 1..N = HUMAN).
    /// </summary>
    public void SetTurnStatus(int turnIndex, int driverPlayerId, bool isAITurn)
    {
        if (Runner == null || !Runner.IsServer || Object == null || !Object.IsValid || !HasStateAuthority)
        {
            return;
        }

        ActiveTurnIndex = Mathf.Max(0, turnIndex);
        ActiveDriverPlayerId = driverPlayerId;
        IsAITurn = isAITurn;
        Debug.Log($"[RaceAnimationController] Replicated turn status -> Turn={ActiveTurnIndex}, DriverPlayerId={ActiveDriverPlayerId}, IsAITurn={IsAITurn}");
    }

    private void OnValidate()
    {
        _minPreRaceDurationSeconds = PlayableTimeMath.ClampPreRaceFloor(_minPreRaceDurationSeconds);
    }

    public override void Spawned()
    {
        _changes = GetChangeDetector(ChangeDetector.Source.SnapshotFrom);
        _hasAppliedTurnStatus = false;

        // 1. Retrieve the dynamic phase durations assigned by the Orchestrator and enforce the Pre-Race floor
        double requestedPreRace = _preRaceSecs;
        if (Runner.SessionInfo.Properties.TryGetValue("preRaceSecs", out var preRaceProp))
            requestedPreRace = (int)preRaceProp;

        double effectivePreRace = PlayableTimeMath.EnforceMinPreRaceDuration(requestedPreRace, _minPreRaceDurationSeconds);
        _preRaceSecs = Mathf.CeilToInt((float)effectivePreRace);

        if (Runner.SessionInfo.Properties.TryGetValue("acceptContestantsSecs", out var acceptProp))
            _acceptContestantsSecs = acceptProp;

        if (Runner.SessionInfo.Properties.TryGetValue("countdownSecs", out var countdownProp))
            _countdownSecs = countdownProp;

        Debug.Log($"[RaceAnimationController] Loaded Dynamic Phase Durations -> PreRace: {_preRaceSecs}s (requested={requestedPreRace}s, floor={PlayableTimeMath.ClampPreRaceFloor(_minPreRaceDurationSeconds):F1}s) | Accept: {_acceptContestantsSecs}s | Countdown: {_countdownSecs}s");

        if (Runner.IsServer)
        {
            if (HasStateAuthority)
            {
                ActiveTurnIndex = 0;
                ActiveDriverPlayerId = -1;
                IsAITurn = false;
            }

#if !UNITY_WEBGL || UNITY_EDITOR
            TryEnsureServerMqttStateSubscription();
#endif
        }
        else
        {
            // LATE JOINER CATCH: Evaluate immediately upon entering the room
            EvaluateTurnStatusForClient(forceNotify: true);
            EvaluateAndPlayCurrentState();
        }
    }

    public override void Despawned(NetworkRunner runner, bool hasState)
    {
        while (_pendingStateUpdates.TryDequeue(out _)) { }
#if !UNITY_WEBGL || UNITY_EDITOR
        if (Runner != null && Runner.IsServer && M2MqttUnityClientNetwork.Instance != null)
        {
            M2MqttUnityClientNetwork.Instance.OnMessageReceived -= DecodeStateMessage;
            M2MqttUnityClientNetwork.Instance.ConnectionSucceeded -= HandleMqttReconnected;
            for (int i = 0; i < _subscribedStateTopics.Count; i++)
            {
                M2MqttUnityClientNetwork.Instance.UnsubscribeFromTopic(_subscribedStateTopics[i]);
            }
        }
#endif
        _subscribedStateTopics.Clear();
        _hasActiveBrokerStateSubscription = false;
    }

#if !UNITY_WEBGL || UNITY_EDITOR
    private void TryEnsureServerMqttStateSubscription()
    {
        if (Runner == null || !Runner.IsServer) return;
        if (_hasActiveBrokerStateSubscription && _subscribedStateTopics.Count > 0) return;

        string rawRoom = (Runner.SessionInfo != null && Runner.SessionInfo.IsValid && !string.IsNullOrWhiteSpace(Runner.SessionInfo.Name))
            ? Runner.SessionInfo.Name.Trim()
            : string.Empty;
        if (string.IsNullOrEmpty(rawRoom)) return;

        _sessionNameNormalized = rawRoom.ToLowerInvariant();
        var mqtt = M2MqttUnityClientNetwork.Instance;
        if (mqtt == null) return;

        mqtt.OnMessageReceived -= DecodeStateMessage;
        mqtt.OnMessageReceived += DecodeStateMessage;
        mqtt.ConnectionSucceeded -= HandleMqttReconnected;
        mqtt.ConnectionSucceeded += HandleMqttReconnected;

        _subscribedStateTopics.Clear();
        string exactTopic = $"race/{rawRoom}/state";
        _subscribedStateTopics.Add(exactTopic);
        mqtt.SubscribeToTopic(exactTopic);

        string lowerTopic = $"race/{_sessionNameNormalized}/state";
        if (!string.Equals(exactTopic, lowerTopic, StringComparison.Ordinal))
        {
            _subscribedStateTopics.Add(lowerTopic);
            mqtt.SubscribeToTopic(lowerTopic);
        }

        if (mqtt.client != null && mqtt.client.IsConnected)
        {
            _hasActiveBrokerStateSubscription = true;
            Debug.Log($"[RaceAnimationController] Server subscribed to state topic(s): {string.Join(", ", _subscribedStateTopics)}");
        }
    }

    private void HandleMqttReconnected()
    {
        if (Runner == null || !Runner.IsServer || M2MqttUnityClientNetwork.Instance == null) return;
        var mqtt = M2MqttUnityClientNetwork.Instance;
        for (int i = 0; i < _subscribedStateTopics.Count; i++)
        {
            mqtt.SubscribeToTopic(_subscribedStateTopics[i]);
        }
        if (mqtt.client != null && mqtt.client.IsConnected && _subscribedStateTopics.Count > 0)
        {
            _hasActiveBrokerStateSubscription = true;
        }
    }
#endif

    private void DecodeStateMessage(string topic, byte[] message)
    {
        if (string.IsNullOrEmpty(topic) || message == null || message.Length == 0) return;

        // Strictly match race/{thisRoom}/state (case-insensitive room match)
        string[] segments = topic.Split('/');
        if (segments.Length != 3) return;
        if (!string.Equals(segments[0], "race", StringComparison.OrdinalIgnoreCase)) return;
        if (!string.Equals(segments[2], "state", StringComparison.OrdinalIgnoreCase)) return;
        if (!string.IsNullOrEmpty(_sessionNameNormalized)
            && !string.Equals(segments[1].Trim(), _sessionNameNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            string msgRaw = System.Text.Encoding.UTF8.GetString(message);
            string newState = ParseRaceStatePayload(msgRaw);

            if (!string.IsNullOrEmpty(newState))
            {
                _pendingStateUpdates.Enqueue(newState);
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[RaceAnimationController] MQTT Parse Exception: {e.Message}");
        }
    }

    public override void FixedUpdateNetwork()
    {
        if (Runner == null || !Runner.IsServer || Object == null || !Object.IsValid || !HasStateAuthority) return;

#if !UNITY_WEBGL || UNITY_EDITOR
        if (!_hasActiveBrokerStateSubscription || _subscribedStateTopics.Count == 0)
        {
            TryEnsureServerMqttStateSubscription();
        }
#endif

        while (_pendingStateUpdates.TryDequeue(out string newState))
        {
            ApplyServerRaceState(newState);
        }
    }

    public void ApplyServerRaceState(string newState)
    {
        if (Runner == null || !Runner.IsServer || Object == null || !Object.IsValid || !HasStateAuthority) return;
        if (string.IsNullOrWhiteSpace(newState)) return;

        string normalized = newState.Trim().ToUpperInvariant();
        if (string.Equals(CurrentPhaseName, normalized, StringComparison.Ordinal))
        {
            return;
        }

        var states = AnimationStates;
        states.IsScheduled = false;
        states.IsPreRace = false;
        states.IsAcceptingContestants = false;
        states.IsCountdown = false;
        states.IsFinalCountdown = false;
        states.IsInProgress = false;
        states.IsFinished = false;

        switch (normalized)
        {
            case "SCHEDULED": states.IsScheduled = true; break;
            case "PRE_RACE": states.IsPreRace = true; break;
            case "ACCEPT_CONTESTANTS": states.IsAcceptingContestants = true; break;
            case "COUNTDOWN": states.IsCountdown = true; break;
            case "FINAL_COUNTDOWN": states.IsFinalCountdown = true; break;
            case "IN_PROGRESS": states.IsInProgress = true; break;
            case "FINISHED": states.IsFinished = true; break;
            default: return;
        }

        AnimationStates = states;
        StateStartTime = Runner.SimulationTime;
        Debug.Log($"[RaceAnimationController] Server race state -> {normalized} (SimTime={StateStartTime:F2})");
    }

    public override void Render()
    {
        if (Runner != null && Runner.IsServer) return;

        bool stateChanged = false;
        bool turnChanged = false;
        if (_changes != null)
        {
            foreach (string propertyName in _changes.DetectChanges(this))
            {
                if (propertyName == nameof(AnimationStates) || propertyName == nameof(StateStartTime))
                {
                    stateChanged = true;
                }
                else if (propertyName == nameof(ActiveTurnIndex)
                    || propertyName == nameof(ActiveDriverPlayerId)
                    || propertyName == nameof(IsAITurn))
                {
                    turnChanged = true;
                }
            }
        }

        EvaluateTurnStatusForClient(forceNotify: turnChanged);

        // Belt-and-suspenders phase check: guarantees client state transitions (especially IN_PROGRESS)
        // never get missed by ChangeDetector snapshot timing or late scene initialization.
        RacePhase currentPhase = ResolveCurrentPhaseFromStates(out bool isFinalCountdown);
        if (stateChanged
            || currentPhase != _lastAppliedClientPhase
            || Math.Abs(StateStartTime - _lastAppliedStateStartTime) > 0.001
            || isFinalCountdown != _lastAppliedFinalCountdown)
        {
            EvaluateAndPlayCurrentState();
        }
    }

    private void EvaluateTurnStatusForClient(bool forceNotify)
    {
        if (Runner != null && Runner.IsServer) return;

        int currentTurn = ActiveTurnIndex;
        int currentDriverId = ActiveDriverPlayerId;
        bool currentIsAI = IsAITurn;

        if (!forceNotify
            && _hasAppliedTurnStatus
            && currentTurn == _lastAppliedTurnIndex
            && currentDriverId == _lastAppliedDriverPlayerId
            && currentIsAI == _lastAppliedIsAITurn)
        {
            return;
        }

        _hasAppliedTurnStatus = true;
        _lastAppliedTurnIndex = currentTurn;
        _lastAppliedDriverPlayerId = currentDriverId;
        _lastAppliedIsAITurn = currentIsAI;

        if (_dynamicRaceGraphManager == null || _dynamicRaceGraphManager.gameObject.scene != gameObject.scene)
        {
            _dynamicRaceGraphManager = FindInOwnScene<DynamicRaceGraphManager>();
        }
        if (_dynamicRaceGraphManager != null)
        {
            _dynamicRaceGraphManager.SetActiveTurnIndex(currentTurn);
        }

        string bannerText = GetTurnBannerTextForLocalPlayer();
        if (_turnStatusBannerText != null && !Application.isBatchMode)
        {
            _turnStatusBannerText.text = bannerText;
            _turnStatusBannerText.gameObject.SetActive(!string.IsNullOrEmpty(bannerText));
        }

        OnTurnStatusChanged?.Invoke(currentTurn, currentDriverId, currentIsAI, bannerText);
        OnAnyTurnStatusChanged?.Invoke(this, currentTurn, currentDriverId, currentIsAI, bannerText);
    }

    private RacePhase ResolveCurrentPhaseFromStates(out bool isFinalCountdown)
    {
        isFinalCountdown = AnimationStates.IsFinalCountdown;
        if (AnimationStates.IsInProgress) return RacePhase.InProgress;
        if (AnimationStates.IsFinished) return RacePhase.Finished;
        if (AnimationStates.IsFinalCountdown || AnimationStates.IsCountdown) return RacePhase.Countdown;
        if (AnimationStates.IsAcceptingContestants) return RacePhase.AcceptingContestants;
        if (AnimationStates.IsPreRace) return RacePhase.PreRace;
        if (AnimationStates.IsScheduled) return RacePhase.Scheduled;
        return RacePhase.None;
    }

    private void EvaluateAndPlayCurrentState()
    {
        // Visual timeline chunks, start-light drop/hide, and camera transitions are client-only.
        if (Runner != null && Runner.IsServer) return;

        RacePhase phase = ResolveCurrentPhaseFromStates(out bool isFinalCountdown);
        _lastAppliedClientPhase = phase;
        _lastAppliedStateStartTime = StateStartTime;
        _lastAppliedFinalCountdown = isFinalCountdown;

        // Stop any previous timeline chunk cleanly BEFORE applying IN_PROGRESS / FINISHED / SCHEDULED
        // so leftover PlayableDirector bindings never fight StartLight drop/hide or camera follow.
        if ((phase == RacePhase.InProgress && _inProgressChunk == null)
            || phase == RacePhase.Finished
            || phase == RacePhase.Scheduled)
        {
            if (_sequenceDirector != null && _sequenceDirector.state == PlayState.Playing)
            {
                _sequenceDirector.Stop();
            }
        }

        bool synced = SyncDynamicRaceGraphForCurrentState();
        if (!synced && phase != RacePhase.None)
        {
            // Retry on the next Render() frame once RaceTrackShell1 finishes scene integration
            _lastAppliedClientPhase = RacePhase.None;
            _lastAppliedStateStartTime = -1.0;
        }

        if (AnimationStates.IsPreRace) PlaySyncedTimelineChunk(_preRaceChunk);
        else if (AnimationStates.IsAcceptingContestants) PlaySyncedTimelineChunk(_acceptContestantsChunk);
        else if (AnimationStates.IsCountdown) PlaySyncedTimelineChunk(_countdownChunk);
        else if (AnimationStates.IsFinalCountdown) PlaySyncedTimelineChunk(_finalCountdownChunk);
        else if (AnimationStates.IsInProgress) PlaySyncedTimelineChunk(_inProgressChunk);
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

    private bool SyncDynamicRaceGraphForCurrentState()
    {
        if (Runner == null || Runner.IsServer) return false;

        // Strictly scope lookups to THIS client's Unity scene (never FindAnyObjectByType across Multi-Peer scenes!)
        if (_dynamicRaceGraphManager == null || _dynamicRaceGraphManager.gameObject.scene != gameObject.scene)
        {
            _dynamicRaceGraphManager = FindInOwnScene<DynamicRaceGraphManager>();
        }

        double simTime = Runner.SimulationTime;

        if (_dynamicRaceGraphManager != null)
        {
            _dynamicRaceGraphManager.SetClockProvider(() => Runner != null ? Runner.SimulationTime : Time.timeAsDouble);
            _dynamicRaceGraphManager.SetActiveTurnIndex(ActiveTurnIndex);

            if (AnimationStates.IsScheduled)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Scheduled, StateStartTime, simTime, activeTurnIndex: ActiveTurnIndex);
            }
            else if (AnimationStates.IsPreRace)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.PreRace, StateStartTime, simTime, _preRaceSecs, activeTurnIndex: ActiveTurnIndex);
            }
            else if (AnimationStates.IsAcceptingContestants)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.AcceptingContestants, StateStartTime, simTime, _acceptContestantsSecs, activeTurnIndex: ActiveTurnIndex);
            }
            else if (AnimationStates.IsCountdown)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Countdown, StateStartTime, simTime, _countdownSecs, isFinalCountdown: false, activeTurnIndex: ActiveTurnIndex);
            }
            else if (AnimationStates.IsFinalCountdown)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Countdown, StateStartTime, simTime, _countdownSecs, isFinalCountdown: true, activeTurnIndex: ActiveTurnIndex);
            }
            else if (AnimationStates.IsInProgress)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.InProgress, StateStartTime, simTime, activeTurnIndex: ActiveTurnIndex);
            }
            else if (AnimationStates.IsFinished)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Finished, StateStartTime, simTime, activeTurnIndex: ActiveTurnIndex);
            }
            return true;
        }

        // Fallback if no DynamicRaceGraphManager exists in this client's scene
        if (_startLightLiftController == null || _startLightLiftController.gameObject.scene != gameObject.scene)
        {
            _startLightLiftController = FindInOwnScene<StartLightLiftController>();
        }

        if (_startLightLiftController == null) return false;

        if (AnimationStates.IsScheduled)
        {
            _startLightLiftController.ApplyRacePhase(RacePhase.Scheduled, StateStartTime, simTime);
        }
        else if (AnimationStates.IsPreRace)
        {
            _startLightLiftController.ApplyRacePhase(RacePhase.PreRace, StateStartTime, simTime);
        }
        else if (AnimationStates.IsAcceptingContestants)
        {
            _startLightLiftController.ApplyRacePhase(RacePhase.AcceptingContestants, StateStartTime, simTime);
        }
        else if (AnimationStates.IsCountdown)
        {
            _startLightLiftController.ApplyRacePhase(RacePhase.Countdown, StateStartTime, simTime);
        }
        else if (AnimationStates.IsFinalCountdown)
        {
            if (!_startLightLiftController.IsRaised) _startLightLiftController.SnapRaised();
            _startLightLiftController.SetBulbStateTrigger("FinalCountdown");
        }
        else if (AnimationStates.IsInProgress)
        {
            _startLightLiftController.ApplyRacePhase(RacePhase.InProgress, StateStartTime, simTime);
            var framer = FindAnyObjectByType<TrackCameraFramer>(FindObjectsInactive.Include);
            if (framer != null)
            {
                bool lateJoin = (simTime - StateStartTime) > 0.25;
                framer.StartCarFollow(framer.trackTarget != null ? framer.trackTarget : _startLightLiftController.transform.root, snapImmediate: lateJoin);
            }
        }
        else if (AnimationStates.IsFinished)
        {
            _startLightLiftController.ApplyRacePhase(RacePhase.Finished, StateStartTime, simTime);
            var framer = FindAnyObjectByType<TrackCameraFramer>(FindObjectsInactive.Include);
            if (framer != null) framer.StopCarFollow();
        }

        return true;
    }

    private void PlaySyncedTimelineChunk(PlayableAsset timelineChunk)
    {
        if (timelineChunk == null || _sequenceDirector == null) return;

        if (_sequenceDirector.state == PlayState.Playing)
        {
            _sequenceDirector.Stop();
        }

        _sequenceDirector.playableAsset = timelineChunk;

        // Calculate exact time elapsed since the server broadcast the state change
        double elapsedTime = Runner.SimulationTime - StateStartTime;
        if (elapsedTime < 0) elapsedTime = 0;

        // 1. If the late-joiner missed the cinematic entirely, snap to the final visual state
        if (elapsedTime >= timelineChunk.duration)
        {
            Debug.Log($"[Playables] Chunk {timelineChunk.name} already finished. Snapping to final holding frame.");

            // Fast-forward to the very end of the clip
            _sequenceDirector.time = timelineChunk.duration;

            // Evaluate() forces the timeline to instantly apply the visual changes (lights, shaders, transforms) 
            // of the final frame without actually playing the animation block.
            _sequenceDirector.Evaluate();
            return;
        }

        // 2. Play the cinematic from the perfectly synchronized timestamp
        _sequenceDirector.time = elapsedTime;
        _sequenceDirector.Play();
        Debug.Log($"[Playables] Executing {timelineChunk.name} chunk dynamically at {elapsedTime:F2}s");
    }
}