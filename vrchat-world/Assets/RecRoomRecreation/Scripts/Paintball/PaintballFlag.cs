using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Paintball capture-the-flag flag (originals: PaintballFlag_LOD, FlagGoal,
/// FlagTool, PaintballFlagCapture/Event).
///
/// State lives on the flag itself: carrierId == 0 means home. The touching
/// local player takes ownership, so the carrier's client drives the follow
/// transform (hand tracking) — no per-frame network traffic from anyone else.
/// </summary>
public class PaintballFlag : UdonSharpBehaviour
{
    [Header("Wiring")]
    public PaintballCTF game;
    public Transform home;

    [Tooltip("The team this flag BELONGS to (it is captured by the other team).")]
    public int team = 1;

    [Tooltip("Both FlagBase objects in the scene.")]
    public FlagBase[] bases;

    [Tooltip("Seconds before a dropped/carrier-less flag returns home.")]
    public float returnHomeSeconds = 20f;

    [Tooltip("Hand used while carrying (falls back to head).")]
    public VRCPlayerApi.TrackingDataType carryTracking = VRCPlayerApi.TrackingDataType.RightHand;

    // ---- synced ----
    [UdonSynced] private int carrierId;   // 0 = home or dropped
    [UdonSynced] private bool returning;

    private int returnTimerToken;
    private VRCPlayerApi carrierCache;
    private int carrierCacheId = -1;

    // -------------------------------------------------------------- pickup --

    private void OnTriggerEnter(Collider other)
    {
        VRCPlayerApi player = Networking.GetOwner(other.gameObject);
        if (player == null || !Utilities.IsValid(player)) return;
        if (!player.isLocal) return;

        int localTeam = game != null ? game.scoreboard.GetLocalTeam() : 0;
        if (localTeam == 0) return;

        // Entering a base while carrying the enemy flag = capture.
        FlagBase zone = other.GetComponent<FlagBase>();
        if (zone == null)
        {
            if (carrierId == 0 && !returning)
            {
                if (team == localTeam)
                {
                    // Touching your own flag returns it to its pedestal.
                    if (!Networking.IsOwner(gameObject))
                    {
                        Networking.SetOwner(Networking.LocalPlayer, gameObject);
                    }
                    ReturnHome();
                    SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteState));
                }
                else
                {
                    TakeAndCarry(player);
                }
            }
            return;
        }

        if (carrierId == player.playerId && zone.team == localTeam && team != localTeam)
        {
            Capture(localTeam);
        }
    }

    private void TakeAndCarry(VRCPlayerApi player)
    {
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        carrierId = player.playerId;
        returning = false;
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteState));
    }

    private void Capture(int byTeam)
    {
        if (game == null) return;
        if (!Networking.IsOwner(game.gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, game.gameObject);
        }
        game.pendingCaptureTeam = byTeam;
        game.SendCustomNetworkEvent(NetworkTarget.All, nameof(PaintballCTF.OnFlagCaptured));

        ReturnHome();
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteState));
    }

    // ----------------------------------------------------------- carrier IO --

    /// <summary>Called by PaintballCTF (owner path) when a player is out.</summary>
    public void NotifyCarrierDown(int downId)
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (carrierId == downId)
        {
            carrierId = 0;
            ScheduleReturn();
            SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteState));
        }
    }

    public void RemoteState()
    {
        // Hook: home/return VFX (flag shimmer, return beam).
    }

    /// <summary>Fanned by PaintballCTF after a kill; owner drops the flag if needed.</summary>
    public void RemoteCheckCarrier()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (carrierId == 0 || game == null) return;
        if (game.IsPlayerOut(carrierId))
        {
            carrierId = 0;
            ScheduleReturn();
            SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteState));
        }
    }

    private void ReturnHome()
    {
        carrierId = 0;
        returning = false;
        if (home != null && Networking.IsOwner(gameObject))
        {
            transform.SetPositionAndRotation(home.position, home.rotation);
        }
    }

    private void ScheduleReturn()
    {
        returnTimerToken = returnTimerToken + 1;
        SendCustomEventDelayedSeconds(nameof(_ReturnIfStillHome), returnHomeSeconds);
    }

    public void _ReturnIfStillHome()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (carrierId == 0 && home != null)
        {
            transform.SetPositionAndRotation(home.position, home.rotation);
        }
    }

    // -------------------------------------------------------------- follow --

    private void Update()
    {
        if (carrierId == 0) return;
        if (!Networking.IsOwner(gameObject)) return;

        VRCPlayerApi carrier = ResolveCarrier();
        if (carrier == null || !Utilities.IsValid(carrier))
        {
            // Carrier left the instance: flag drops home.
            ReturnHome();
            SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteState));
            return;
        }

        VRCPlayerApi.TrackingData data = carrier.GetTrackingData(carryTracking);
        transform.position = data.position;
        transform.rotation = data.rotation;
    }

    private VRCPlayerApi ResolveCarrier()
    {
        if (carrierCache != null && Utilities.IsValid(carrierCache) && carrierCache.playerId == carrierCacheId)
        {
            return carrierCache;
        }
        carrierCache = null;
        carrierCacheId = carrierId;
        VRCPlayerApi[] players = new VRCPlayerApi[80];
        int count = Networking.GetPlayers(players);
        for (int i = 0; i < count; i++)
        {
            if (players[i] != null && Utilities.IsValid(players[i]) && players[i].playerId == carrierId)
            {
                carrierCache = players[i];
                break;
            }
        }
        return carrierCache;
    }
}
