using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Racing.DSI
{
    /// <summary>
    /// Displays one racer's per-lap DSI progression, optional telemetry sub-metrics,
    /// latest DSI, average DSI, and lap-over-lap delta.
    /// </summary>
    public class DsiRacerRowView : MonoBehaviour
    {
        [Header("Row Chrome")]
        [SerializeField] private Image rowBackgroundImage;
        [SerializeField] private Image rankAccentImage;

        [Header("Identity & Metrics")]
        [SerializeField] private TMP_Text rankText;
        [SerializeField] private TMP_Text racerNameText;
        [SerializeField] private TMP_Text subMetricsText;

        [Header("Per-Lap Chips")]
        [SerializeField] private Transform lapChipsContainer;
        [SerializeField] private DsiLapChipView lapChipTemplate;

        [Header("Summary Columns")]
        [SerializeField] private TMP_Text latestDsiText;
        [SerializeField] private TMP_Text averageDsiText;
        [SerializeField] private TMP_Text deltaDsiText;

        private readonly List<DsiLapChipView> _pooledChips = new List<DsiLapChipView>();

        public string BoundRacerId { get; private set; }
        public int ActiveChipCount { get; private set; }
        public TMP_Text RacerNameText => racerNameText;
        public TMP_Text SubMetricsText => subMetricsText;
        public TMP_Text LatestDsiText => latestDsiText;
        public TMP_Text AverageDsiText => averageDsiText;
        public TMP_Text DeltaDsiText => deltaDsiText;

        public void Bind(
            RacerDsiRecord record,
            int displayRank,
            int maxVisibleLaps,
            bool showSubMetrics,
            DsiVisualPalette palette)
        {
            if (record == null) return;
            BoundRacerId = record.racerId;

            Color latestTierColor = palette.EvaluateDsiColor(record.LatestDsi);

            if (rowBackgroundImage != null)
            {
                rowBackgroundImage.color = (displayRank % 2 == 1)
                    ? palette.RowBackgroundOdd
                    : palette.RowBackgroundEven;
            }

            if (rankAccentImage != null)
            {
                rankAccentImage.color = latestTierColor;
            }

            if (rankText != null)
            {
                rankText.text = $"#{displayRank}";
            }

            if (racerNameText != null)
            {
                bool distinctId = !string.Equals(record.displayName, record.racerId, System.StringComparison.OrdinalIgnoreCase);
                racerNameText.text = distinctId
                    ? $"{record.displayName} <size=75%><color=#8E9CB2>({record.racerId})</color></size>"
                    : record.displayName;
            }

            if (subMetricsText != null)
            {
                bool hasSub = showSubMetrics && record.LatestSubMetrics.hasMetrics;
                subMetricsText.gameObject.SetActive(hasSub);
                if (hasSub)
                {
                    subMetricsText.text = record.LatestSubMetrics.ToCompactString();
                }
            }

            BindLapChips(record, maxVisibleLaps, palette);

            if (latestDsiText != null)
            {
                latestDsiText.text = record.LapCount > 0 ? record.LatestDsi.ToString("F1") : "--";
                latestDsiText.color = record.LapCount > 0 ? latestTierColor : palette.DeltaNeutral;
            }

            if (averageDsiText != null)
            {
                averageDsiText.text = record.LapCount > 0 ? record.AverageDsi.ToString("F1") : "--";
                averageDsiText.color = record.LapCount > 0
                    ? palette.EvaluateDsiColor(record.AverageDsi)
                    : palette.DeltaNeutral;
            }

            if (deltaDsiText != null)
            {
                if (!record.HasLapDelta)
                {
                    deltaDsiText.text = "--";
                    deltaDsiText.color = palette.DeltaNeutral;
                }
                else
                {
                    float delta = record.LatestLapDelta;
                    string sign = delta > 0.05f ? "+" : string.Empty;
                    deltaDsiText.text = $"{sign}{delta:F1}";
                    deltaDsiText.color = delta > 0.05f
                        ? palette.DeltaPositive
                        : (delta < -0.05f ? palette.DeltaNegative : palette.DeltaNeutral);
                }
            }
        }

        private void BindLapChips(RacerDsiRecord record, int maxVisibleLaps, DsiVisualPalette palette)
        {
            if (lapChipsContainer == null || lapChipTemplate == null)
            {
                ActiveChipCount = 0;
                return;
            }

            if (lapChipTemplate.gameObject.activeSelf)
            {
                lapChipTemplate.gameObject.SetActive(false);
            }

            var laps = record.Laps;
            int totalLaps = laps.Count;
            int visibleLimit = Mathf.Max(1, maxVisibleLaps);
            int startIndex = Mathf.Max(0, totalLaps - visibleLimit);
            int visibleCount = totalLaps - startIndex;

            EnsureChipPoolSize(visibleCount);

            for (int i = 0; i < _pooledChips.Count; i++)
            {
                var chip = _pooledChips[i];
                if (i < visibleCount)
                {
                    var lapEntry = laps[startIndex + i];
                    bool isLatest = (startIndex + i) == (totalLaps - 1);
                    chip.gameObject.SetActive(true);
                    chip.Bind(lapEntry, palette.EvaluateDsiColor(lapEntry.dsiScore), palette.ChipBackground, isLatest);
                }
                else
                {
                    chip.gameObject.SetActive(false);
                }
            }

            ActiveChipCount = visibleCount;
        }

        private void EnsureChipPoolSize(int requiredCount)
        {
            while (_pooledChips.Count < requiredCount)
            {
                var chip = Instantiate(lapChipTemplate, lapChipsContainer);
                chip.name = $"LapChip_{_pooledChips.Count + 1}";
                chip.gameObject.SetActive(false);
                _pooledChips.Add(chip);
            }
        }

        public bool HasValidReferences()
        {
            return rowBackgroundImage != null
                && rankAccentImage != null
                && rankText != null
                && racerNameText != null
                && subMetricsText != null
                && lapChipsContainer != null
                && lapChipTemplate != null
                && lapChipTemplate.HasValidReferences()
                && latestDsiText != null
                && averageDsiText != null
                && deltaDsiText != null;
        }
    }
}
