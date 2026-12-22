using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Dodgeball (Rec Room original: DodgeballManager, DodgeballOut / DodgeballCatch /
/// DodgeballHitPlayer events, DodgeballSpawnPointTags, competitive + cooperative
/// scoreboards).
///
/// Round loop: STARTING -> countdown -> RUNNING -> a team wiped out (or the
/// round timer expiring) scores a round -> first team to `roundsToWin` wins.
/// Outs are synced as "playerId,playerId,..." on this behaviour.
/// </summary>
public class DodgeballGame : UdonSharpBehaviour
{
    [Header("Wiring")]
    public ActivityScoreboard scoreboard;

    [Tooltip("All dodgeballs in the scene (each needs ThrownBall + listener = this).")]
    public ThrownBall[] balls;

    public Transform[] team1Spawns;
    public Transform[] team2Spawns;
    public Transform spectatorSpawn;

    [Header("Rules")]
    public int roundsToWin = 3;
    public float countdownSeconds = 3f;
    public float roundTimeSeconds = 75f;

    // ---- synced ----
    [UdonSynced] private string outData = "";
    [UdonSynced] private int round = 1;

    // round timer guard
    private int timerRound;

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
            round = 1;
            outData = "";
        }
    }

    public void OnActivityScoreChanged() { }

    public void _CountdownDone()
    {
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_STARTING) return;
        if (!Networking.IsOwner(scoreboard.gameObject)) return;
        scoreboard.SetPhase(ActivityScoreboard.PHASE_RUNNING);
    }

    // ------------------------------------------------------------- hit path --

    /// <summary>Fanned out by ThrownBall; only the owner applies it.</summary>
    public void OnBallHit()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;

        ThrownBall ball = null;
        if (balls != null)
        {
            for (int i = 0; i < balls.Length; i++)
            {
                if (balls[i] != null && balls[i].hitPending)
                {
                    ball = balls[i];
                    break;
                }
            }
        }
        if (ball == null) return;
        ball.hitPending = false;

        VRCPlayerApi target = ball.lastHitPlayer;
        if (target == null || !Utilities.IsValid(target)) return;
        int targetTeam = scoreboard.GetTeamOf(target);
        if (targetTeam == 0) return;

        int throwerTeam = ball.lastThrowerTeam;
        if (throwerTeam == 0 && ball.lastThrower != null && Utilities.IsValid(ball.lastThrower))
        {
            throwerTeam = scoreboard.GetTeamOf(ball.lastThrower);
        }
        if (throwerTeam == targetTeam || throwerTeam == 0) return; // no friendly-fire outs
        if (IsOut(target.playerId)) return;

        MarkOut(target.playerId);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteOutFx));
        CheckRoundEnd();
    }

    /// <summary>Called by ThrownBall on pickup — a grabbed ball is a catch.</summary>
    public void OnBallPickedUp()
    {
        // Catch rule: touching a slow ball with your hands (grab) removes an
        // existing out for the catcher's team? Rec Room gives catches back to
        // the thrower's victim — we keep it simple: nothing to do; possession
        // change is enough. (Documented in docs/PLAN.md.)
    }

    public void OnBallThrown() { }

    // -------------------------------------------------------------- effects --

    public void RemoteOutFx()
    {
        // Hook for audio/particles; the out player self-teleports in
        // OnDeserialization once their id appears in outData.
    }

    // -------------------------------------------------------- round control --

    private void CheckRoundEnd()
    {
        int alive1 = CountAlive(1);
        int alive2 = CountAlive(2);
        if (alive1 > 0 && alive2 > 0) return;

        int winner = alive1 > 0 ? 1 : 2;
        if (alive1 == 0 && alive2 == 0) winner = 0; // double KO: no score

        if (winner != 0)
        {
            scoreboard.AddScore(winner, 1);
        }

        if (scoreboard.GetScore(1) >= roundsToWin || scoreboard.GetScore(2) >= roundsToWin
            || round >= roundsToWin * 2)
        {
            scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
            return;
        }

        round = round + 1;
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteNextRound));
    }

    public void RemoteNextRound()
    {
        TeleportLocalToSpawn();
        if (Networking.IsOwner(gameObject))
        {
            outData = "";
            timerRound = round;
            SendCustomEventDelayedSeconds(nameof(_RoundTimeout), roundTimeSeconds);
        }
        // reset balls — each ball is reset by its current owner
        if (balls != null)
        {
            for (int i = 0; i < balls.Length; i++)
            {
                if (balls[i] != null && Networking.IsOwner(balls[i].gameObject))
                {
                    Transform dest = null;
                    Transform[] spawns = scoreboard.GetLocalTeam() == 1 ? team1Spawns : team2Spawns;
                    if (spawns != null && spawns.Length > 0) dest = spawns[i % spawns.Length];
                    if (dest == null && team1Spawns != null && team1Spawns.Length > 0) dest = team1Spawns[0];
                    balls[i].TeleportBallTo(dest);
                }
            }
        }
    }

    /// <summary>Fanned when the scoreboard enters RUNNING.</summary>
    public void RemoteRoundStart()
    {
        TeleportLocalToSpawn();
        if (Networking.IsOwner(gameObject))
        {
            outData = "";
            timerRound = round;
            SendCustomEventDelayedSeconds(nameof(_RoundTimeout), roundTimeSeconds);
        }
    }

    private void _RoundTimeout()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        if (timerRound != round) return;

        // Time! team with more players alive takes the round.
        int alive1 = CountAlive(1);
        int alive2 = CountAlive(2);
        int winner = 0;
        if (alive1 > alive2) winner = 1;
        if (alive2 > alive1) winner = 2;
        if (winner != 0) scoreboard.AddScore(winner, 1);

        if (scoreboard.GetScore(1) >= roundsToWin || scoreboard.GetScore(2) >= roundsToWin)
        {
            scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
            return;
        }
        round = round + 1;
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteNextRound));
    }

    /// <summary>Sent by the scoreboard owner when phase becomes RUNNING.</summary>
    public void RemoteStartFromScoreboard()
    {
        RemoteRoundStart();
    }

    // -------------------------------------------------------------- helpers --

    private void TeleportLocalToSpawn()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;

        int team = scoreboard.GetLocalTeam();
        bool outThisRound = IsOut(local.playerId);
        Transform dest = null;

        if (team == 1 && !outThisRound && team1Spawns != null && team1Spawns.Length > 0)
            dest = team1Spawns[local.playerId % team1Spawns.Length];
        else if (team == 2 && !outThisRound && team2Spawns != null && team2Spawns.Length > 0)
            dest = team2Spawns[local.playerId % team2Spawns.Length];
        else if (spectatorSpawn != null)
            dest = spectatorSpawn;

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
    }

    private int CountAlive(int team)
    {
        int alive = 0;
        int count = scoreboard.CountTeam(team);
        for (int i = 0; i < count; i++)
        {
            int id = scoreboard.GetTeamPlayerId(team, i);
            if (id != 0 && !IsOut(id)) alive++;
        }
        return alive;
    }

    public override void OnDeserialization()
    {
        // The out player moves themselves to the bleachers as soon as their
        // id shows up in the synced out list.
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        if (IsOut(local.playerId) && spectatorSpawn != null)
        {
            local.TeleportTo(spectatorSpawn.position, spectatorSpawn.rotation);
        }
    }
}
