using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Paddleball (originals: PaddleballManager, PaddleballPaddle, PaddleballBall,
/// PaddleballGoal, first to 5). Two spawners, two goals; GoalZone triggers
/// report scores through the shared GoalReport scratch object.
/// </summary>
public class PaddleballGame : UdonSharpBehaviour
{
    [Header("Wiring")]
    public ActivityScoreboard scoreboard;
    public ThrownBall[] balls;
    public Transform[] ballSpawns;
    public Transform[] team1Spawns;
    public Transform[] team2Spawns;

    [Header("Rules")]
    public int scoreToWin = 5;
    public float countdownSeconds = 3f;

    [Tooltip("Scratch state written by GoalZone before it fans out OnGoalScored.")]
    public GoalReport report;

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
    }

    public void OnActivityScoreChanged() { }

    public void _CountdownDone()
    {
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_STARTING) return;
        if (!Networking.IsOwner(scoreboard.gameObject)) return;
        scoreboard.SetPhase(ActivityScoreboard.PHASE_RUNNING);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteMatchStart));
    }

    // ----------------------------------------------------------- goal path --

    /// <summary>Fanned by GoalZone; owner applies the score.</summary>
    public void OnGoalScored()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        if (goalCooldown > 0) return;

        int team = report != null ? report.scoringTeam : 0;
        if (team != 1 && team != 2) return;
        goalCooldown = 1;
        SendCustomEventDelayedSeconds(nameof(_ClearGoalCooldown), 2.0f);

        scoreboard.AddScore(team, 1);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteGoalFx));

        if (scoreboard.GetScore(team) >= scoreToWin)
        {
            scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
            return;
        }
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteResetBalls));
    }

    private void _ClearGoalCooldown()
    {
        goalCooldown = 0;
    }

    // -------------------------------------------------------------- effects --

    public void RemoteMatchStart()
    {
        TeleportLocalToSpawn();
        ResetBallsIfOwner();
    }

    public void RemoteGoalFx()
    {
        // Hook: goal fire-burst / landmine VFX + sound (original
        // BackGoalFireBurst / FrontGoalFireBurst).
    }

    public void RemoteResetBalls()
    {
        ResetBallsIfOwner();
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
        if (dest == null && team1Spawns != null && team1Spawns.Length > 0) dest = team1Spawns[0];
        if (dest != null) local.TeleportTo(dest.position, dest.rotation);
    }

    private void ResetBallsIfOwner()
    {
        if (balls == null) return;
        for (int i = 0; i < balls.Length; i++)
        {
            if (balls[i] == null) continue;
            if (!Networking.IsOwner(balls[i].gameObject)) continue;
            Transform dest = null;
            if (ballSpawns != null && ballSpawns.Length > 0) dest = ballSpawns[i % ballSpawns.Length];
            balls[i].TeleportBallTo(dest);
        }
    }
}
