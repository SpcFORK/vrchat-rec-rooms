using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

/// <summary>
/// Trigger for the Shield Soccer Star powerup (original: SoccerPowerup_Star).
/// Hands the game behaviour ownership (so its synced star state can be
/// written) and fires OnStarTouched on the local (touching) client.
/// </summary>
public class StarZone : UdonSharpBehaviour
{
    public ShieldSoccerGame game;

    private bool cooldown;

    private void OnTriggerEnter(Collider other)
    {
        if (cooldown || game == null) return;

        VRCPlayerApi owner = Networking.GetOwner(other.gameObject);
        if (owner == null || !Utilities.IsValid(owner)) return;
        if (!owner.isLocal) return;

        cooldown = true;
        SendCustomEventDelayedSeconds(nameof(_ClearCooldown), 2.0f);

        if (!Networking.IsOwner(game.gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, game.gameObject);
        }
        game.SendCustomEvent(nameof(ShieldSoccerGame.OnStarTouched));
    }

    private void _ClearCooldown()
    {
        cooldown = false;
    }
}
