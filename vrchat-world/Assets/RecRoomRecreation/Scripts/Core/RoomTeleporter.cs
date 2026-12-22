using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

/// <summary>
/// Trigger volume that teleports the LOCAL player to a target transform.
/// Rec Room original: TeleportationPortal / GameSpawnPoint / dodgeball
/// sideline "TeleportRegionTags" / paintball respawn regions.
///
/// Only the local client moves its own player — remote avatars that wander
/// into the trigger are ignored (VRChat players can only be moved by
/// themselves).
/// </summary>
public class RoomTeleporter : UdonSharpBehaviour
{
    [Tooltip("Where the player is sent (position + rotation).")]
    public Transform target;

    [Tooltip("If set, only players on this team can teleport (0 = everyone).")]
    public int requiredTeam = 0;

    [Tooltip("Scoreboard used to resolve requiredTeam (optional).")]
    public ActivityScoreboard scoreboard;

    [Tooltip("If true the trigger disables itself after one teleport (spawn pads).")]
    public bool oneShot = false;

    private bool spent = false;

    private void OnTriggerEnter(Collider other)
    {
        if (spent || target == null) return;

        VRCPlayerApi owner = Networking.GetOwner(other.gameObject);
        if (owner == null || !Utilities.IsValid(owner)) return;
        if (!owner.isLocal) return;

        if (requiredTeam != 0 && scoreboard != null && scoreboard.GetLocalTeam() != requiredTeam)
        {
            return;
        }

        owner.TeleportTo(target.position, target.rotation);
        if (oneShot) spent = true;
    }
}
