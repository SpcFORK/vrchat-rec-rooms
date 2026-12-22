using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Paintball (originals: PaintballManager, PaintballMode {CTF, Team Battle},
/// PaintballFlagCapture/Event, PaintballHit/HitEvent, PaintballGrenade,
/// PaintballShield, PaintballTimer; maps Paintball: River / Homestead / Quarry).
///
/// Modes come from the scoreboard: "Capture the Flag" (captures to win) or
/// "Team Battle" (kills to win). Match timer counts down from 9:00 like the
/// original scoreboard ("8:50" visible in the extracted UI).
/// </summary>
public class PaintballCTF : UdonSharpBehaviour
{
    [Header("Wiring")]
    public ActivityScoreboard scoreboard;   // modeNames: { "Capture the Flag", "Team Battle" }
    public PaintballFlag[] flags;
    public Transform[] team1Spawns;
    public Transform[] team2Spawns;

    [Header("Rules")]
    public int capturesToWin = 3;
    public int killsToWin = 15;
    public float countdownSeconds = 3f;
    public int matchSeconds = 540;          // 9:00
    public float respawnDelaySeconds = 3f;

    // Scratch state written by PaintballGun before it fans OnGunHit.
    public int pendingShooterId;
    public int pendingTargetId;

    // Scratch state written by PaintballFlag before it fans OnFlagCaptured.
    public int pendingCaptureTeam;

    // ---- synced ----
    [UdonSynced] private int secondsLeft;
    [UdonSynced] private string outData = "";   // "playerId," awaiting respawn

    private int tickSecondsLeft;
    private bool ticking;

    // ------------------------------------------------------------ game hook --

    public void OnActivityPhaseChanged()
    {
        int phase = scoreboard.GetPhase();
        if (phase == ActivityScoreboard.PHASE_STARTING)
        {
            if (Networking.IsOwner(scoreboard.gameObject))
            {
                SendCustomEventDelayedSeconds(nameof(_CountdownDone), countdownSeconds);
            }
        }
        else if (phase == ActivityScoreboard.PHASE_LOBBY)
        {
            outData = "";
            ticking = false;
        }
    }

    public void OnActivityScoreChanged() { }

    public void _CountdownDone()
    {
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_STARTING) return;
        if (!Networking.IsOwner(scoreboard.gameObject)) return;
        scoreboard.SetPhase(ActivityScoreboard.PHASE_RUNNING);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteMatchStart));
    }

    // --------------------------------------------------------------- timer --

    public void RemoteMatchStart()
    {
        TeleportLocalToSpawn();
        if (Networking.IsOwner(gameObject))
        {
            outData = "";
            secondsLeft = matchSeconds;
            tickSecondsLeft = matchSeconds;
            if (!ticking)
            {
                ticking = true;
                SendCustomEventDelayedSeconds(nameof(_Tick), 1f);
            }
        }
    }

    public void _Tick()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING)
        {
            ticking = false;
            return;
        }
        tickSecondsLeft = tickSecondsLeft - 1;
        secondsLeft = tickSecondsLeft;
        if (tickSecondsLeft <= 0)
        {
            ticking = false;
            FinishByScore();
            return;
        }
        SendCustomEventDelayedSeconds(nameof(_Tick), 1f);
    }

    private void FinishByScore()
    {
        int s1 = scoreboard.GetScore(1);
        int s2 = scoreboard.GetScore(2);
        if (s1 != s2)
        {
            // scores already reflect winners; nothing extra to add
        }
        scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
    }

    public int GetSecondsLeft()
    {
        return secondsLeft;
    }

    /// <summary>Public so PaintballFlag can check whether its carrier is out.</summary>
    public bool IsPlayerOut(int playerId)
    {
        if (outData == null || outData.Length == 0) return false;
        int i = 0;
        while (i < outData.Length)
        {
            int id = 0;
            while (i < outData.Length && outData[i] != ',')
            {
                id = id * 10 + (outData[i] - '0');
                i++;
            }
            i++;
            if (id == playerId) return true;
        }
        return false;
    }

    // ----------------------------------------------------------- gun path --

    /// <summary>Fanned by PaintballGun; owner applies the hit.</summary>
    public void OnGunHit()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;

        int targetId = pendingTargetId;
        int shooterId = pendingShooterId;
        if (targetId == 0 || shooterId == 0) return;
        if (IsOut(targetId)) return;

        int shooterTeam = scoreboard.GetTeamOfId(shooterId);
        int targetTeam = scoreboard.GetTeamOfId(targetId);
        if (shooterTeam == 0 || targetTeam == 0 || shooterTeam == targetTeam) return;

        MarkOut(targetId);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteHitFx));

        // Dropped flag if the victim was carrying one.
        if (flags != null)
        {
            for (int i = 0; i < flags.Length; i++)
            {
                if (flags[i] != null)
                {
                    flags[i].SendCustomNetworkEvent(NetworkTarget.All, nameof(PaintballFlag.RemoteCheckCarrier));
                }
            }
        }

        if (scoreboard.GetMode() == 1)
        {
            // Team Battle: kills score.
            scoreboard.AddScore(shooterTeam, 1);
            if (scoreboard.GetScore(shooterTeam) >= killsToWin)
            {
                scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
                return;
            }
        }
    }

    /// <summary>The out player's client removes itself from outData after respawning.</summary>
    public void RemoteRespawnDone()
    {
        // handled locally in _RespawnSelf below via ownership
    }

    public void _RespawnSelf()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        if (!IsOut(local.playerId)) return;

        TeleportLocalToSpawn();
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        RemoveOut(local.playerId);
    }

    // ----------------------------------------------------------- flag path --

    /// <summary>Fanned by PaintballFlag; owner applies the capture.</summary>
    public void OnFlagCaptured()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        if (scoreboard.GetMode() != 0) return; // CTF only

        int team = pendingCaptureTeam;
        if (team != 1 && team != 2) return;

        scoreboard.AddScore(team, 1);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteCaptureFx));
        if (scoreboard.GetScore(team) >= capturesToWin)
        {
            scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
        }
    }

    public void RemoteCaptureFx()
    {
        // Hook: capture sfx/vfx + "Blue/Red scores!" banner.
    }

    public void RemoteHitFx()
    {
        // Hook: splat VFX + hit sound.
    }

    // -------------------------------------------------------------- helpers --

    private void TeleportLocalToSpawn()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        int team = scoreboard.GetLocalTeam();
        Transform dest = null;
        if (team == 1 && team1Spawns != null && team1Spawns.Length > 0)
            dest = team1Spawns[local.playerId % team1Spawns.Length];
        else if (team == 2 && team2Spawns != null && team2Spawns.Length > 0)
            dest = team2Spawns[local.playerId % team2Spawns.Length];
        if (dest != null) local.TeleportTo(dest.position, dest.rotation);
    }

    private bool IsOut(int playerId)
    {
        if (outData == null || outData.Length == 0) return false;
        int i = 0;
        while (i < outData.Length)
        {
            int id = 0;
            while (i < outData.Length && outData[i] != ',')
            {
                id = id * 10 + (outData[i] - '0');
                i++;
            }
            i++;
            if (id == playerId) return true;
        }
        return false;
    }

    private void MarkOut(int playerId)
    {
        if (outData == null) outData = "";
        if (IsOut(playerId)) return;
        outData = outData + playerId + ",";
        // Schedule the victim's own respawn (runs on every client; only the
        // victim acts because IsOut filters on their id).
        SendCustomEventDelayedSeconds(nameof(_TryRespawnVictim), respawnDelaySeconds);
    }

    public void _TryRespawnVictim()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        if (!IsOut(local.playerId)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        _RespawnSelf();
    }

    private void RemoveOut(int playerId)
    {
        if (outData == null) return;
        string result = "";
        int i = 0;
        while (i < outData.Length)
        {
            int id = 0;
            while (i < outData.Length && outData[i] != ',')
            {
                id = id * 10 + (outData[i] - '0');
                i++;
            }
            i++;
            if (id != 0 && id != playerId)
            {
                result = result + id + ",";
            }
        }
        outData = result;
    }

    public override void OnDeserialization()
    {
        // Late joiners / remote updates: local player sees themself out ->
        // ensure respawn timer is scheduled (idempotent thanks to IsOut).
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        if (IsOut(local.playerId))
        {
            SendCustomEventDelayedSeconds(nameof(_TryRespawnVictim), 0.5f);
        }
    }
}
