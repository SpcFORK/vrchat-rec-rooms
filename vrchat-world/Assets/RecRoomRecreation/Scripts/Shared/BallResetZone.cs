using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

/// <summary>
/// Out-of-bounds / reset volume: any ThrownBall that wanders in is snapped
/// back to `resetTarget` by its current owner. Used by Paddleball, Soccer and
/// Disc Golf (originals: PaddleballTeleportRestriction, kill floors, disc
/// respawn rules).
/// </summary>
public class BallResetZone : UdonSharpBehaviour
{
    public Transform resetTarget;

    private void OnTriggerEnter(Collider other)
    {
        if (resetTarget == null) return;
        ThrownBall ball = other.GetComponent<ThrownBall>();
        if (ball == null) return;
        ball.TeleportBallTo(resetTarget);
    }
}
