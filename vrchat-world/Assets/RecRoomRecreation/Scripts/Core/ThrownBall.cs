using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Generic networked throwable used by several rooms (originals:
/// DodgeballBall, PaddleballBall, SoccerBall, DiscGolfDisc — all PhotonView
/// rigidbodies with catch/out and throw callbacks).
///
/// Put on the same GameObject as a Rigidbody (recommended: + VRCObjectSync)
/// and a trigger collider. Ownership follows the grabber (VRChat default),
/// so the client that last held the ball simulates it and evaluates hits.
///
/// Hit model: while not held, entering a player's collider calls the
/// listener's `hitEvent` on every client (after handing the listener's
/// ownership to this client); the listener's owner then applies game rules
/// using the fields below.
/// </summary>
public class ThrownBall : UdonSharpBehaviour
{
    [Header("Wiring")]
    [Tooltip("Game behaviour (DodgeballGame, DiscGolfCourse, ...).")]
    public UdonSharpBehaviour listener;
    public string hitEvent = "OnBallHit";
    public string throwEvent = "OnBallThrown";
    public string pickupEvent = "OnBallPickedUp";

    [Header("Tuning")]
    [Tooltip("Relative speed required for a hit to count as a throw (m/s).")]
    public float hitSpeedThreshold = 2.0f;

    [Header("Results written by the listener / this script")]
    public VRCPlayerApi lastThrower;
    public int lastThrowerTeam;
    public VRCPlayerApi lastHitPlayer;
    public int lastHitTeam;
    public float lastHitSpeed;

    [Tooltip("Set when a hit fires; the game consumes it in OnBallHit.")]
    public bool hitPending;

    private bool held;
    private Rigidbody body;

    private void Start()
    {
        body = GetComponent<Rigidbody>();
    }

    public bool IsHeld()
    {
        return held;
    }

    public override void OnPickup()
    {
        held = true;
        lastThrower = Networking.LocalPlayer;
        if (listener != null) listener.SendCustomEvent(pickupEvent);
    }

    public override void OnDrop()
    {
        held = false;
        if (listener != null) listener.SendCustomEvent(throwEvent);
    }

    private void OnTriggerEnter(Collider other)
    {
        if (held) return;
        if (body == null) return;

        float speed = body.velocity.magnitude;
        if (speed < hitSpeedThreshold) return;

        VRCPlayerApi target = Networking.GetOwner(other.gameObject);
        if (target == null || !Utilities.IsValid(target)) return;
        if (target.isLocal && lastThrower != null && Utilities.IsValid(lastThrower) && target.playerId == lastThrower.playerId)
        {
            return; // never "hit" the thrower with their own ball
        }

        lastHitPlayer = target;
        lastHitSpeed = speed;
        lastHitTeam = 0;
        hitPending = true;

        if (listener == null) return;
        // The client that simulates this rigidbody becomes the listener's
        // owner so its state writes are authoritative, then fans the event out.
        if (!Networking.IsOwner(listener.gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, listener.gameObject);
        }
        listener.SendCustomNetworkEvent(NetworkTarget.All, hitEvent);
    }

    /// <summary>Network-event target: snap the ball to a spawn (owner only).</summary>
    public void ResetBall()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (body != null)
        {
            body.velocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
        }
        // Caller positions the transform before/after via its own owner logic;
        // games typically call SetBallPosition() next.
    }

    /// <summary>Move the ball (call from the owner client).</summary>
    public void TeleportBallTo(Transform destination)
    {
        if (!Networking.IsOwner(gameObject) || destination == null) return;
        transform.SetPositionAndRotation(destination.position, destination.rotation);
        if (body != null)
        {
            body.velocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
        }
    }
}
