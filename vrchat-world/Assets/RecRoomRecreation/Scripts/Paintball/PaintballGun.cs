using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

/// <summary>
/// Hitscan paintball weapon (originals: PaintBall_Pistol / Shotgun / Rifle
/// (scoped) with PaintballGunPool, PaintballHit/HitEvent; fire via the
/// pickup's Use button, exactly like Rec Room's trigger-pull).
///
/// Put on the same GameObject as a VRC_Pickup. Assign `game`.
/// </summary>
public class PaintballGun : UdonSharpBehaviour
{
    public PaintballCTF game;

    [Tooltip("Optional muzzle transform; defaults to the gun's own forward.")]
    public Transform muzzle;

    public float range = 60f;
    public float cooldownSeconds = 0.25f;

    [Tooltip("Pellet spread in degrees (shotgun is wider).")]
    public float spreadDegrees = 0f;

    [Header("Optional VFX hooks")]
    public ParticleSystem muzzleFlash;
    public AudioSource audioSource;

    private float nextFireTime;

    public override void OnPickupUseDown()
    {
        if (game == null) return;
        if (Time.time < nextFireTime) return;
        nextFireTime = Time.time + cooldownSeconds;

        if (muzzleFlash != null) muzzleFlash.Play();
        if (audioSource != null) audioSource.Play();

        Vector3 origin = muzzle != null ? muzzle.position : transform.position;
        Vector3 direction = muzzle != null ? muzzle.forward : transform.forward;
        if (spreadDegrees > 0f)
        {
            direction = RandomDirection(direction, spreadDegrees);
        }

        RaycastHit hit;
        if (!Physics.Raycast(origin, direction, out hit, range)) return;

        VRCPlayerApi target = Networking.GetOwner(hit.collider.gameObject);
        if (target == null || !Utilities.IsValid(target)) return;
        if (target.isLocal) return; // don't shoot yourself with your own barrel
        if (target.playerId == Networking.LocalPlayer.playerId) return;

        if (!Networking.IsOwner(game.gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, game.gameObject);
        }
        game.pendingShooterId = Networking.LocalPlayer.playerId;
        game.pendingTargetId = target.playerId;
        game.SendCustomNetworkEvent(VRC.Udon.Common.Interfaces.NetworkTarget.All, nameof(PaintballCTF.OnGunHit));
    }

    public override void OnPickupUseUp() { }

    private Vector3 RandomDirection(Vector3 baseDir, float spread)
    {
        float half = spread * 0.5f;
        float yaw = Random.Range(-half, half);
        float pitch = Random.Range(-half, half);
        Quaternion q = Quaternion.Euler(pitch, yaw, 0f);
        return q * baseDir;
    }
}
