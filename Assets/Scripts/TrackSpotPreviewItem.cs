using TMPro;
using UnityEngine;

public class TrackSpotPreviewItem : MonoBehaviour
{
    [Header("Optional References (Auto-found if empty)")]
    public TextMeshProUGUI labelText;
    [Tooltip("Child containing CenterStem and SpotLabelCanvas so their size stays readable at any pad scale")]
    public Transform visualMarkersRoot;

    private int _spotIndex;
    private LobbyTrackPlacementManager _manager;
    private PreviewHighlight _highlight;
    private bool _isSelected;

    public int SpotIndex => _spotIndex;

    private void Awake()
    {
        _highlight = GetComponent<PreviewHighlight>();
        if (labelText == null)
        {
            labelText = GetComponentInChildren<TextMeshProUGUI>(true);
        }
        if (visualMarkersRoot == null)
        {
            Transform markers = transform.Find("VisualMarkers");
            if (markers != null)
            {
                visualMarkersRoot = markers;
            }
            else if (labelText != null)
            {
                SpotLabelBillboard billboard = labelText.GetComponentInParent<SpotLabelBillboard>();
                if (billboard != null && billboard.transform.parent != null && billboard.transform.parent != transform)
                {
                    visualMarkersRoot = billboard.transform.parent;
                }
            }
        }
    }

    public void Initialize(int index, LobbyTrackPlacementManager manager, string displayLabel, float padScale = 1f)
    {
        _spotIndex = index;
        _manager = manager;

        if (labelText != null)
        {
            labelText.text = displayLabel;
        }

        if (visualMarkersRoot != null && padScale > 0.0001f)
        {
            visualMarkersRoot.localScale = Vector3.one / padScale;
        }
    }

    public void SetSelectedState(bool selected)
    {
        _isSelected = selected;
        if (_highlight != null)
        {
            _highlight.ToggleHighlight(_isSelected);
        }
    }

    public void OnHoverEnter()
    {
        if (!_isSelected && _highlight != null)
        {
            _highlight.ToggleHighlight(true);
        }
    }

    public void OnHoverExit()
    {
        if (!_isSelected && _highlight != null)
        {
            _highlight.ToggleHighlight(false);
        }
    }

    public void OnSelectSpot()
    {
        if (_manager != null)
        {
            _manager.SelectPlacementSpot(_spotIndex);
        }
    }

    private void OnMouseDown()
    {
        OnSelectSpot();
    }
}