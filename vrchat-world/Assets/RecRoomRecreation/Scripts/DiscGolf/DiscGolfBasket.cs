using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

/// <summary>
/// Disc golf target (original: DiscGolfGoal / FrisbeeGoal with Chains + Flag).
/// Trigger volume reporting a disc entry to the course.
/// </summary>
public class DiscGolfBasket : UdonSharpBehaviour
{
    [Tooltip("DiscGolfCourse this basket belongs to.")]
    public DiscGolfCourse course;

    [Tooltip("Hole index (0-based) this basket completes.")]
    public int holeIndex;

    [Tooltip("How deep into the basket counts as 'in'.")]
    public float absorbRadius = 0.4f;

    private bool cooldown;

    private void OnTriggerEnter(Collider other)
    {
        if (cooldown || course == null) return;
        ThrownBall disc = other.GetComponent<ThrownBall>();
        if (disc == null) return;
        if (disc.IsHeld()) return;

        cooldown = true;
        SendCustomEventDelayedSeconds(nameof(_ClearCooldown), 3.0f);

        if (!Networking.IsOwner(course.gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, course.gameObject);
        }
        course.pendingHoleIndex = holeIndex;
        course.pendingThrowerId = disc.lastThrower != null && Utilities.IsValid(disc.lastThrower)
            ? disc.lastThrower.playerId : 0;
        course.SendCustomNetworkEvent(VRC.Udon.Common.Interfaces.NetworkTarget.All, nameof(DiscGolfCourse.OnDiscInBasket));

        // Park the disc in the chains.
        Transform anchor = transform;
        disc.TeleportBallTo(anchor);
    }

    private void _ClearCooldown()
    {
        cooldown = false;
    }
}
