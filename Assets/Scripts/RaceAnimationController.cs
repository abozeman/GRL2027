using Fusion;
using UnityEngine;
using UnityEngine.Playables;
using System;
using Newtonsoft.Json.Linq;
using M2MqttUnity;
using Racing.Playables;

public class RaceAnimationController : NetworkBehaviour
{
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

    private ChangeDetector _changes;

    [Header("Timeline Orchestrator")]
    [SerializeField] private PlayableDirector _sequenceDirector;

    [Header("Dynamic Race Graph & Start Lights")]
    [SerializeField] private DynamicRaceGraphManager _dynamicRaceGraphManager;
    [SerializeField] private StartLightLiftController _startLightLiftController;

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

    public int EffectivePreRaceSeconds => _preRaceSecs;

    private void OnValidate()
    {
        _minPreRaceDurationSeconds = PlayableTimeMath.ClampPreRaceFloor(_minPreRaceDurationSeconds);
    }

    public override void Spawned()
    {
        _changes = GetChangeDetector(ChangeDetector.Source.SnapshotFrom);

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
#if !UNITY_WEBGL || UNITY_EDITOR
            if (M2MqttUnityClientNetwork.Instance != null)
            {
                M2MqttUnityClientNetwork.Instance.OnMessageReceived += DecodeStateMessage;
                string topic = $"race/{Runner.SessionInfo.Name}/state";
                M2MqttUnityClientNetwork.Instance.SubscribeToTopic(topic);
            }
#endif
        }
        else
        {
            // LATE JOINER CATCH: Evaluate immediately upon entering the room
            EvaluateAndPlayCurrentState();
        }
    }

    public override void Despawned(NetworkRunner runner, bool hasState)
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        if (Runner.IsServer && M2MqttUnityClientNetwork.Instance != null)
        {
            M2MqttUnityClientNetwork.Instance.OnMessageReceived -= DecodeStateMessage;
        }
#endif
    }

    private void DecodeStateMessage(string topic, byte[] message)
    {
        if (!topic.EndsWith("/state")) return;

        try
        {
            string msgRaw = System.Text.Encoding.UTF8.GetString(message);
            JObject json = JObject.Parse(msgRaw);
            string newState = json["state"]?.ToString();

            if (string.IsNullOrEmpty(newState)) return;

            var states = AnimationStates;
            states.IsScheduled = false;
            states.IsPreRace = false;
            states.IsAcceptingContestants = false;
            states.IsCountdown = false;
            states.IsFinalCountdown = false;
            states.IsInProgress = false;
            states.IsFinished = false;

            switch (newState)
            {
                case "SCHEDULED": states.IsScheduled = true; break;
                case "PRE_RACE": states.IsPreRace = true; break;
                case "ACCEPT_CONTESTANTS": states.IsAcceptingContestants = true; break;
                case "COUNTDOWN": states.IsCountdown = true; break;
                case "FINAL_COUNTDOWN": states.IsFinalCountdown = true; break;
                case "IN_PROGRESS": states.IsInProgress = true; break;
                case "FINISHED": states.IsFinished = true; break;
            }

            AnimationStates = states;

            // Stamp the global Fusion time to sync all clients perfectly
            StateStartTime = Runner.SimulationTime;
        }
        catch (Exception e)
        {
            Debug.LogError($"[RaceAnimationController] MQTT Parse Exception: {e.Message}");
        }
    }

    public override void Render()
    {
        if (Runner != null && Runner.IsServer) return;

        bool changed = false;
        if (_changes != null)
        {
            foreach (string propertyName in _changes.DetectChanges(this))
            {
                if (propertyName == nameof(AnimationStates) || propertyName == nameof(StateStartTime))
                {
                    changed = true;
                }
            }
        }

        // Belt-and-suspenders phase check: guarantees client state transitions (especially IN_PROGRESS)
        // never get missed by ChangeDetector snapshot timing or late scene initialization.
        RacePhase currentPhase = ResolveCurrentPhaseFromStates(out bool isFinalCountdown);
        if (changed
            || currentPhase != _lastAppliedClientPhase
            || Math.Abs(StateStartTime - _lastAppliedStateStartTime) > 0.001
            || isFinalCountdown != _lastAppliedFinalCountdown)
        {
            EvaluateAndPlayCurrentState();
        }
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

            if (AnimationStates.IsScheduled)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Scheduled, StateStartTime, simTime);
            }
            else if (AnimationStates.IsPreRace)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.PreRace, StateStartTime, simTime, _preRaceSecs);
            }
            else if (AnimationStates.IsAcceptingContestants)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.AcceptingContestants, StateStartTime, simTime, _acceptContestantsSecs);
            }
            else if (AnimationStates.IsCountdown)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Countdown, StateStartTime, simTime, _countdownSecs, isFinalCountdown: false);
            }
            else if (AnimationStates.IsFinalCountdown)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Countdown, StateStartTime, simTime, _countdownSecs, isFinalCountdown: true);
            }
            else if (AnimationStates.IsInProgress)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.InProgress, StateStartTime, simTime);
            }
            else if (AnimationStates.IsFinished)
            {
                _dynamicRaceGraphManager.ApplyPhaseState(RacePhase.Finished, StateStartTime, simTime);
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