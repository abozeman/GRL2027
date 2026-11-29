using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Racing.DSI
{
    [Serializable]
    public struct DsiVisualPalette
    {
        public Color TierElite;       // >= 85
        public Color TierStrong;      // >= 70
        public Color TierDeveloping;  // >= 55
        public Color TierNeedsWork;   // < 55
        public Color DeltaPositive;
        public Color DeltaNegative;
        public Color DeltaNeutral;
        public Color RowBackgroundOdd;
        public Color RowBackgroundEven;
        public Color ChipBackground;

        public static DsiVisualPalette Default => new DsiVisualPalette
        {
            TierElite = new Color(0.22f, 0.90f, 0.56f, 1f),
            TierStrong = new Color(0.24f, 0.78f, 0.98f, 1f),
            TierDeveloping = new Color(0.98f, 0.76f, 0.24f, 1f),
            TierNeedsWork = new Color(0.96f, 0.36f, 0.36f, 1f),
            DeltaPositive = new Color(0.25f, 0.92f, 0.55f, 1f),
            DeltaNegative = new Color(0.98f, 0.38f, 0.38f, 1f),
            DeltaNeutral = new Color(0.66f, 0.73f, 0.84f, 1f),
            RowBackgroundOdd = new Color(0.10f, 0.13f, 0.19f, 0.90f),
            RowBackgroundEven = new Color(0.08f, 0.10f, 0.15f, 0.90f),
            ChipBackground = new Color(0.13f, 0.17f, 0.25f, 0.96f)
        };

        public Color EvaluateDsiColor(float score)
        {
            if (score >= 85f) return TierElite;
            if (score >= 70f) return TierStrong;
            if (score >= 55f) return TierDeveloping;
            return TierNeedsWork;
        }
    }

    /// <summary>
    /// Renders per-racer, per-lap Driver Skill Index (DSI) cards in either World Space (XR)
    /// or Screen Space - Overlay (HUD), refreshing automatically as laps complete.
    /// </summary>
    public class DsiVisualizationController : MonoBehaviour
    {
        [Header("Data Source")]
        [SerializeField] private RacerLapDsiTracker tracker;
        [SerializeField] private bool autoFindTracker = true;

        [Header("Display Settings")]
        [SerializeField] private DsiSortMode sortMode = DsiSortMode.LatestDsiDescending;
        [SerializeField, Min(1)] private int maxVisibleLapsPerRacer = 6;
        [SerializeField] private bool showSubMetrics = true;
        [SerializeField] private DsiVisualPalette palette = new DsiVisualPalette
        {
            TierElite = new Color(0.22f, 0.90f, 0.56f, 1f),
            TierStrong = new Color(0.24f, 0.78f, 0.98f, 1f),
            TierDeveloping = new Color(0.98f, 0.76f, 0.24f, 1f),
            TierNeedsWork = new Color(0.96f, 0.36f, 0.36f, 1f),
            DeltaPositive = new Color(0.25f, 0.92f, 0.55f, 1f),
            DeltaNegative = new Color(0.98f, 0.38f, 0.38f, 1f),
            DeltaNeutral = new Color(0.66f, 0.73f, 0.84f, 1f),
            RowBackgroundOdd = new Color(0.10f, 0.13f, 0.19f, 0.90f),
            RowBackgroundEven = new Color(0.08f, 0.10f, 0.15f, 0.90f),
            ChipBackground = new Color(0.13f, 0.17f, 0.25f, 0.96f)
        };

        [Header("UI References")]
        [SerializeField] private Canvas targetCanvas;
        [SerializeField] private TMP_Text titleText;
        [SerializeField] private TMP_Text statusSummaryText;
        [SerializeField] private TMP_Text emptyStateText;
        [SerializeField] private Transform rowsContainer;
        [SerializeField] private DsiRacerRowView racerRowTemplate;

        private readonly List<DsiRacerRowView> _pooledRows = new List<DsiRacerRowView>();
        private RacerLapDsiTracker _subscribedTracker;

        public RacerLapDsiTracker Tracker => tracker;
        public int ActiveRowCount { get; private set; }
        public IReadOnlyList<DsiRacerRowView> PooledRows => _pooledRows;
        public TMP_Text StatusSummaryText => statusSummaryText;

        private bool IsHeadlessBatchMode()
        {
            return Application.isPlaying && Application.isBatchMode;
        }

        private void Awake()
        {
            if (IsHeadlessBatchMode())
            {
                if (targetCanvas != null) targetCanvas.enabled = false;
                return;
            }

            if (racerRowTemplate != null && racerRowTemplate.gameObject.activeSelf)
            {
                racerRowTemplate.gameObject.SetActive(false);
            }
        }

        private void OnEnable()
        {
            if (IsHeadlessBatchMode())
            {
                if (targetCanvas != null) targetCanvas.enabled = false;
                return;
            }

            ResolveAndSubscribeTracker();
            RefreshView();
        }

        private void OnDisable()
        {
            UnsubscribeTracker();
        }

        public void BindTracker(RacerLapDsiTracker newTracker)
        {
            if (_subscribedTracker == newTracker && tracker == newTracker)
            {
                RefreshView();
                return;
            }

            UnsubscribeTracker();
            tracker = newTracker;
            ResolveAndSubscribeTracker();
            RefreshView();
        }

        public void SetSortMode(DsiSortMode mode)
        {
            sortMode = mode;
            RefreshView();
        }

        public void SetShowSubMetrics(bool show)
        {
            showSubMetrics = show;
            RefreshView();
        }

        public void ConfigureRenderMode(RenderMode renderMode, Camera worldCamera = null)
        {
            if (targetCanvas == null) return;
            targetCanvas.renderMode = renderMode;
            if (renderMode == RenderMode.WorldSpace && worldCamera != null)
            {
                targetCanvas.worldCamera = worldCamera;
            }
        }

        [ContextMenu("DSI UI / Refresh View")]
        public void RefreshView()
        {
            if (IsHeadlessBatchMode())
            {
                if (targetCanvas != null) targetCanvas.enabled = false;
                return;
            }

            if (racerRowTemplate != null && racerRowTemplate.gameObject.activeSelf)
            {
                racerRowTemplate.gameObject.SetActive(false);
            }

            if (tracker == null && autoFindTracker)
            {
                ResolveAndSubscribeTracker();
            }

            if (tracker == null || tracker.RacerCount == 0)
            {
                HideAllRows();
                if (emptyStateText != null)
                {
                    emptyStateText.gameObject.SetActive(true);
                    emptyStateText.text = "Awaiting completed laps... Push sample data or complete a race lap to view per-lap DSI scores.";
                }

                if (statusSummaryText != null)
                {
                    statusSummaryText.text = "0 RACERS  |  NO LAPS RECORDED";
                }

                return;
            }

            if (emptyStateText != null)
            {
                emptyStateText.gameObject.SetActive(false);
            }

            var sortedRacers = tracker.GetSortedRacers(sortMode);
            EnsureRowPoolSize(sortedRacers.Count);

            for (int i = 0; i < _pooledRows.Count; i++)
            {
                var row = _pooledRows[i];
                if (i < sortedRacers.Count)
                {
                    row.gameObject.SetActive(true);
                    row.Bind(sortedRacers[i], i + 1, maxVisibleLapsPerRacer, showSubMetrics, palette);
                }
                else
                {
                    row.gameObject.SetActive(false);
                }
            }

            ActiveRowCount = sortedRacers.Count;

            if (statusSummaryText != null)
            {
                string lapSuffix = tracker.MaxRecordedLap == 1 ? "LAP" : "LAPS";
                string racerSuffix = sortedRacers.Count == 1 ? "RACER" : "RACERS";
                statusSummaryText.text = $"{sortedRacers.Count} {racerSuffix}  |  {tracker.MaxRecordedLap} {lapSuffix}  |  SORT: {FormatSortLabel(sortMode)}";
            }

            if (rowsContainer is RectTransform rectTransform)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(rectTransform);
            }
        }

        public bool ValidateReferences(out List<string> missingReferences)
        {
            missingReferences = new List<string>();
            if (targetCanvas == null) missingReferences.Add(nameof(targetCanvas));
            if (titleText == null) missingReferences.Add(nameof(titleText));
            if (statusSummaryText == null) missingReferences.Add(nameof(statusSummaryText));
            if (emptyStateText == null) missingReferences.Add(nameof(emptyStateText));
            if (rowsContainer == null) missingReferences.Add(nameof(rowsContainer));
            if (racerRowTemplate == null)
            {
                missingReferences.Add(nameof(racerRowTemplate));
            }
            else if (!racerRowTemplate.HasValidReferences())
            {
                missingReferences.Add("racerRowTemplate internal UI references");
            }

            return missingReferences.Count == 0;
        }

        private void ResolveAndSubscribeTracker()
        {
            if (tracker == null && autoFindTracker)
            {
                tracker = GetComponent<RacerLapDsiTracker>();
                if (tracker == null) tracker = GetComponentInParent<RacerLapDsiTracker>();
                if (tracker == null) tracker = RacerLapDsiTracker.Instance;
                if (tracker == null) tracker = FindAnyObjectByType<RacerLapDsiTracker>();
            }

            if (tracker == null || _subscribedTracker == tracker) return;

            UnsubscribeTracker();
            _subscribedTracker = tracker;
            _subscribedTracker.OnLapDsiRecorded += HandleLapDsiRecorded;
            _subscribedTracker.OnTrackerCleared += HandleTrackerCleared;
        }

        private void UnsubscribeTracker()
        {
            if (_subscribedTracker == null) return;
            _subscribedTracker.OnLapDsiRecorded -= HandleLapDsiRecorded;
            _subscribedTracker.OnTrackerCleared -= HandleTrackerCleared;
            _subscribedTracker = null;
        }

        private void HandleLapDsiRecorded(RacerDsiRecord record, LapDsiEntry entry)
        {
            RefreshView();
        }

        private void HandleTrackerCleared()
        {
            RefreshView();
        }

        private void EnsureRowPoolSize(int requiredCount)
        {
            if (rowsContainer == null || racerRowTemplate == null) return;

            while (_pooledRows.Count < requiredCount)
            {
                var row = Instantiate(racerRowTemplate, rowsContainer);
                row.name = $"RacerDsiRow_{_pooledRows.Count + 1}";
                row.gameObject.SetActive(false);
                _pooledRows.Add(row);
            }
        }

        private void HideAllRows()
        {
            for (int i = 0; i < _pooledRows.Count; i++)
            {
                if (_pooledRows[i] != null)
                {
                    _pooledRows[i].gameObject.SetActive(false);
                }
            }

            ActiveRowCount = 0;
        }

        private static string FormatSortLabel(DsiSortMode mode)
        {
            switch (mode)
            {
                case DsiSortMode.AverageDsiDescending: return "AVG DSI";
                case DsiSortMode.RegistrationOrder: return "GRID";
                case DsiSortMode.LatestDsiDescending:
                default: return "LATEST DSI";
            }
        }
    }
}
