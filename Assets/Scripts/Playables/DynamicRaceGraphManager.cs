using UnityEngine;
using UnityEngine.Playables;

namespace Racing.Playables
{
    public partial class DynamicRaceGraphManager : MonoBehaviour
    {
        [Header("Music Integration")]
        [Tooltip("Optional dedicated music playable controller for smooth phase crossfades and stingers.")]
        [SerializeField] private RaceMusicController raceMusicController;

        [Tooltip("Snap music weights/offsets immediately when elapsed time indicates a late join or fast-forward.")]
        [SerializeField] private double lateJoinSnapThresholdSeconds = 0.25;

        [Tooltip("Optional event types that also trigger a music stinger alongside visual/audio injection.")]
        [SerializeField]
        private RaceDynamicEventType[] stingerEventTypes =
        {
            RaceDynamicEventType.TrackIntro
        };

        public RaceMusicController MusicController
        {
            get => raceMusicController;
            set => raceMusicController = value;
        }

        /// <summary>
        /// Call this from ApplyPhaseState after updating phase state and _baseAudioMixer
        /// so RaceMusicController crossfades or snaps to the current race phase.
        /// </summary>
        protected void SyncMusicForPhase(
            RacePhase phase,
            double phaseStartTime,
            double currentClockTime,
            bool forceSnap = false)
        {
            if (raceMusicController == null) return;

            double elapsed = System.Math.Max(0.0, currentClockTime - phaseStartTime);
            bool snapImmediate = forceSnap || elapsed > lateJoinSnapThresholdSeconds;

            raceMusicController.ApplyRacePhase(
                phase: phase,
                elapsedInPhase: elapsed,
                snapImmediate: snapImmediate
            );
        }

        /// <summary>
        /// Call this from InjectTransientEvent when an event matches a configured stinger event.
        /// </summary>
        protected void TryTriggerMusicStinger(RaceDynamicEventType eventType, AudioClip overrideClip = null)
        {
            if (raceMusicController == null || stingerEventTypes == null) return;

            for (int i = 0; i < stingerEventTypes.Length; i++)
            {
                if (stingerEventTypes[i] == eventType)
                {
                    raceMusicController.PlayStinger(overrideClip);
                    break;
                }
            }
        }
    }
}