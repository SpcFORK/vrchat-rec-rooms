using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

/// <summary>
/// Goal trigger shared by Paddleball and Shield Soccer
/// (originals: PaddleballGoal / SoccerGoal with FireBurst + Landmine VFX and
/// Team1GoalTeleportRegion regions).
///
/// Put on the goal's trigger collider. `scoringTeam` is the team that SCORES
/// when a ball enters — i.e. the defending team of this goal is the opponent.
/// </summary>
public class GoalZone : UdonSharpBehaviour
{
    [Tooltip("The team that scores when a ball enters this goal.")]
    public int scoringTeam = 1;

    [Tooltip("PaddleballGame / ShieldSoccerGame.")]
    public UdonSharpBehaviour game;
    public string scoreEvent = "OnGoalScored";

    [Tooltip("Scratch state shared with the game (assign the scene's GoalReport).")]
    public GoalReport report;

    [Tooltip("Reset point for the ball after a goal (optional).")]
    public Transform ballReset;

    private bool cooldown;

    private void OnTriggerEnter(Collider other)
    {
        if (cooldown) return;

        // Only react to the shared throwable, not players walking in.
        ThrownBall ball = other.GetComponent<ThrownBall>();
        if (ball == null) return;
        if (ball.IsHeld()) return;

        cooldown = true;
        SendCustomEventDelayedSeconds(nameof(_ClearCooldown), 2.0f);

        if (ballReset != null)
        {
            ball.TeleportBallTo(ballReset);
        }

        if (game == null) return;
        if (!Networking.IsOwner(game.gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, game.gameObject);
        }
        if (report != null)
        {
            report.scoringTeam = scoringTeam;
        }
        game.SendCustomNetworkEvent(VRC.Udon.Common.Interfaces.NetworkTarget.All, scoreEvent);
    }

    private void _ClearCooldown()
    {
        cooldown = false;
    }
}
