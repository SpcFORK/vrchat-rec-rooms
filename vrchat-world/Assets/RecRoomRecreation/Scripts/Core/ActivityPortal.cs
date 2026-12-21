using UdonSharp;
using UnityEngine;
using TMPro;
using VRC.SDKBase;

/// <summary>
/// An activity door in the Locker Room hub (original: activity posters +
/// TeleportationPortal objects leading into each activity).
///
/// Two modes:
///  * zoneTarget != null  -> teleports the local player to a zone inside this
///    world (used while only the hub exists);
///  * otherwise           -> displays the activity name only; pair the door
///    with a VRCPortalMarker component (SDK, no code) to link to a separately
///    uploaded activity world once it exists.
/// </summary>
public class ActivityPortal : UdonSharpBehaviour
{
    [Tooltip("Shown above the door, e.g. \"Dodgeball\".")]
    public string activityName = "Activity";

    public TextMeshProUGUI label;

    [Tooltip("In-world zone spawn. Leave empty to rely on a VRCPortalMarker instead.")]
    public Transform zoneTarget;

    [Tooltip("Optional: open the scoreboard panel for this activity on touch.")]
    public GameObject activityPanel;

    private void Start()
    {
        if (label != null) label.text = activityName;
        if (activityPanel != null) activityPanel.SetActive(false);
    }

    private void OnTriggerEnter(Collider other)
    {
        VRCPlayerApi owner = Networking.GetOwner(other.gameObject);
        if (owner == null || !Utilities.IsValid(owner)) return;
        if (!owner.isLocal) return;

        if (zoneTarget != null)
        {
            owner.TeleportTo(zoneTarget.position, zoneTarget.rotation);
            if (activityPanel != null) activityPanel.SetActive(true);
        }
        // No zone: a VRCPortalMarker on this GameObject handles the travel.
    }

    /// <summary>UI hook: close an activity panel.</summary>
    public void ClosePanel()
    {
        if (activityPanel != null) activityPanel.SetActive(false);
    }
}
