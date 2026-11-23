using UnityEngine;

public class LobbyCameraAndUIPositioner : MonoBehaviour
{
    [Header("Preferred Post-Room-Load Camera Pose")]
    public Vector3 cameraPosition = new Vector3(0.28f, 4.48978424f, -6.20000172f);
    public Quaternion cameraRotation = new Quaternion(0.39690763f, 0.0f, 0.0f, 0.91785854f);

    [Header("Race Selection UI Panel Placement")]
    [Tooltip("Root panel (or Canvas/container) that holds the race selection buttons")]
    public Transform raceSelectionPanel;

    [Tooltip("Distance in front of the camera along its forward/view direction")]
    public float panelDistance = 2.5f;

    [Tooltip("Local offset applied after stepping forward from the camera (negative Y lowers it toward the lower third of view)")]
    public Vector3 panelLocalOffset = new Vector3(0f, -0.35f, 0f);

    [Tooltip("If true, faces the camera directly so buttons are easy to read and click")]
    public bool faceCamera = true;

    public void ApplyPostRoomLoadLayout()
    {
        Camera cam = Camera.main;
        if (cam == null)
        {
            Debug.LogWarning("[LobbyLayout] No MainCamera found to apply post-room-load transform.");
            return;
        }

        if (UnityEngine.XR.XRSettings.enabled && LocalXRPersistence.Instance != null)
        {
            // Avoid directly overriding headset camera transform; align environment relative to desired view
            Vector3 desiredForward = cameraRotation * Vector3.forward;
            desiredForward.y = 0f;
            Vector3 currentForward = cam.transform.forward;
            currentForward.y = 0f;

            if (desiredForward.sqrMagnitude > 0.0001f && currentForward.sqrMagnitude > 0.0001f)
            {
                float yawDelta = Vector3.SignedAngle(currentForward, desiredForward, Vector3.up);
                LocalXRPersistence.Instance.transform.RotateAround(cam.transform.position, Vector3.up, yawDelta);
            }
        }
        else
        {
            cam.transform.position = cameraPosition;
            cam.transform.rotation = cameraRotation;
        }

        PositionRaceSelectionPanel(cam.transform);
    }

    public void PositionRaceSelectionPanel(Transform referenceCamera = null)
    {
        if (raceSelectionPanel == null) return;

        Transform camTransform = referenceCamera != null
            ? referenceCamera
            : (Camera.main != null ? Camera.main.transform : null);

        if (camTransform == null) return;

        Vector3 targetPos = camTransform.position
            + (camTransform.forward * panelDistance)
            + (camTransform.right * panelLocalOffset.x)
            + (camTransform.up * panelLocalOffset.y)
            + (camTransform.forward * panelLocalOffset.z);

        raceSelectionPanel.position = targetPos;

        if (faceCamera)
        {
            // Face toward the camera with upright world up so text/buttons aren't upside-down
            Vector3 lookDir = raceSelectionPanel.position - camTransform.position;
            if (lookDir.sqrMagnitude > 0.0001f)
            {
                raceSelectionPanel.rotation = Quaternion.LookRotation(lookDir.normalized, Vector3.up);
            }
        }
        else
        {
            raceSelectionPanel.rotation = camTransform.rotation;
        }
    }
}