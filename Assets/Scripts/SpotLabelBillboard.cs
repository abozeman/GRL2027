using UnityEngine;

public class SpotLabelBillboard : MonoBehaviour
{
    [Tooltip("Keep upright on Y axis only, or full 3D face-to-camera")]
    public bool yawOnly = false;

    private void LateUpdate()
    {
        Camera cam = Camera.main;
        if (cam == null) return;

        if (yawOnly)
        {
            Vector3 lookDir = transform.position - cam.transform.position;
            lookDir.y = 0f;
            if (lookDir.sqrMagnitude > 0.0001f)
                transform.rotation = Quaternion.LookRotation(lookDir);
        }
        else
        {
            // Faces the camera's forward plane cleanly so text is never mirrored
            transform.rotation = Quaternion.LookRotation(transform.position - cam.transform.position, Vector3.up);
        }
    }
}