using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Shield Soccer (originals: SoccerManager, SoccerBall, SoccerShield,
/// SoccerGoal/GoalEvent, SoccerPowerup_Star, SoccerGarageDoor; teleport-run
/// locomotion, ball smacked with shields).
///
/// The Star powerup is adapted: collecting it arms a double-goal for your
/// team (original's exact physics effect is not recoverable from metadata —
/// see docs/PLAN.md).
/// </summary>
public class ShieldSoccerGame : UdonSharpBehaviour
{
    [Header("Wiring")]
    public ActivityScoreboard scoreboard;
    public ThrownBall ball;
    public Transform[] team1Spawns;
    public Transform[] team2Spawns;

    [Header("Rules")]
    public int scoreToWin = 3;
    public float countdownSeconds = 3f;
    public float starRespawnSeconds = 25f;

    [Header("Star powerup")]
    public GameObject starPickup;
    public Transform starTrigger;   // object with StarZone trigger
    public Transform ballReset;     // where the ball goes after a goal/kickoff

    [Tooltip("Scratch state written by GoalZone before it fans out OnGoalScored.")]
    public GoalReport report;

    // ---- synced ----
    [UdonSynced] private int starTeam;      // team currently holding the star (0 = none)
    [UdonSynced] private bool starArmed;    // star collected, double-goal ready
    [UdonSynced] private bool starVisible = true;

    private int goalCooldown;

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
            starTeam = 0;
            starArmed = false;
            starVisible = true;
            ApplyStarVisibility();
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

    // ----------------------------------------------------------- star path --

    /// <summary>Put on the star trigger: reports the local player's team.</summary>
    public void OnStarTouched()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (starVisible == false) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;

        int team = scoreboard.GetLocalTeam();
        if (team == 0) return;

        starTeam = team;
        starArmed = true;
        starVisible = false;
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteStarFx));
        SendCustomEventDelayedSeconds(nameof(_RespawnStar), starRespawnSeconds);
    }

    public void _RespawnStar()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        starVisible = true;
        starTeam = 0;
        starArmed = false;
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteStarFx));
    }

    public void RemoteStarFx()
    {
        ApplyStarVisibility();
        // Hook: star VFX / sound.
    }

    private void ApplyStarVisibility()
    {
        if (starPickup != null) starPickup.SetActive(starVisible);
    }

    // ----------------------------------------------------------- goal path --

    public void OnGoalScored()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        if (goalCooldown > 0) return;

        int team = report != null ? report.scoringTeam : 0;
        if (team != 1 && team != 2) return;
        goalCooldown = 1;
        SendCustomEventDelayedSeconds(nameof(_ClearGoalCooldown), 2.0f);

        int delta = 1;
        if (starArmed && starTeam == team)
        {
            delta = 2; // adapted star effect: powered goal counts double
            starArmed = false;
            starTeam = 0;
            SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteStarFx));
        }
        scoreboard.AddScore(team, delta);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteGoalFx));

        if (scoreboard.GetScore(team) >= scoreToWin)
        {
            scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
            return;
        }
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteResetBall));
    }

    private void _ClearGoalCooldown()
    {
        goalCooldown = 0;
    }

    // -------------------------------------------------------------- effects --

    public void RemoteMatchStart()
    {
        TeleportLocalToSpawn();
        ResetBallIfOwner();
        ApplyStarVisibility();
    }

    public void RemoteGoalFx()
    {
        // Hook: goal burst VFX (original FrontGoalFireBurst / BackGoalFireBurst).
    }

    public void RemoteResetBall()
    {
        ResetBallIfOwner();
    }

    public void OnBallThrown() { }
    public void OnBallPickedUp() { }
    public void OnBallHit() { }

    // -------------------------------------------------------------- helpers --

    private void TeleportLocalToSpawn()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        Transform dest = null;
        int team = scoreboard.GetLocalTeam();
        if (team == 1 && team1Spawns != null && team1Spawns.Length > 0)
            dest = team1Spawns[local.playerId % team1Spawns.Length];
        else if (team == 2 && team2Spawns != null && team2Spawns.Length > 0)
            dest = team2Spawns[local.playerId % team2Spawns.Length];
        if (dest != null) local.TeleportTo(dest.position, dest.rotation);
    }

    private void ResetBallIfOwner()
    {
        if (ball == null || ballReset == null) return;
        if (!Networking.IsOwner(ball.gameObject)) return;
        ball.TeleportBallTo(ballReset);
    }
}
