using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Racing.DSI
{
    /// <summary>
    /// Displays a single lap's DSI chip (e.g. "L1" / "86.4") inside a racer's row card.
    /// </summary>
    public class DsiLapChipView : MonoBehaviour
    {
        [SerializeField] private Image backgroundImage;
        [SerializeField] private Image accentBarImage;
        [SerializeField] private TMP_Text lapLabelText;
        [SerializeField] private TMP_Text scoreValueText;

        public TMP_Text LapLabelText => lapLabelText;
        public TMP_Text ScoreValueText => scoreValueText;

        public void Bind(LapDsiEntry entry, Color tierColor, Color backgroundColor, bool isLatestLap)
        {
            if (entry == null) return;

            if (lapLabelText != null)
            {
                lapLabelText.text = $"L{entry.lapNumber}";
                lapLabelText.color = isLatestLap
                    ? new Color(0.95f, 0.97f, 1.0f, 1.0f)
                    : new Color(0.68f, 0.74f, 0.84f, 1.0f);
            }

            if (scoreValueText != null)
            {
                scoreValueText.text = entry.dsiScore.ToString("F1");
                scoreValueText.color = tierColor;
            }

            if (backgroundImage != null)
            {
                backgroundImage.color = isLatestLap
                    ? new Color(
                        Mathf.Clamp01(backgroundColor.r + 0.06f),
                        Mathf.Clamp01(backgroundColor.g + 0.08f),
                        Mathf.Clamp01(backgroundColor.b + 0.12f),
                        backgroundColor.a)
                    : backgroundColor;
            }

            if (accentBarImage != null)
            {
                accentBarImage.color = tierColor;
            }
        }

        public bool HasValidReferences()
        {
            return backgroundImage != null
                && accentBarImage != null
                && lapLabelText != null
                && scoreValueText != null;
        }
    }
}
