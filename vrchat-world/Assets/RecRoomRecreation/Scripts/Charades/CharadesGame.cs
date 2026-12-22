using UdonSharp;
using UnityEngine;
using TMPro;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// 3D Charades (originals: CharadesManager, CharadesPodium, CharadesRoundTimer,
/// CharadesCardSet, CharadesWinsGuesser/Performer; modes Teams / Together /
/// Team Lightning — exposed through the scoreboard's mode button).
///
/// The 3D pen (MeshExtruderTool) is out of scope; guessing happens through
/// the "Got it!" button. The word is synced so everyone can see it — a known
/// simplification (the original hides it from guessers; see docs/PLAN.md).
/// </summary>
public class CharadesGame : UdonSharpBehaviour
{
    [Header("Wiring")]
    public ActivityScoreboard scoreboard;  // modeNames: { "Teams", "Together", "Team Lightning" }
    public string[] deck =
    {
        "ELEPHANT", "SKATEBOARD", "VOLCANO", "PIZZA", "ROCKET",
        "DENTIST", "TORNADO", "GOLF", "MERMAID", "ROBOT"
    };

    public TextMeshProUGUI wordText;
    public TextMeshProUGUI timerText;
    public TextMeshProUGUI roundText;

    [Header("Rules")]
    public float roundSeconds = 60f;
    public float countdownSeconds = 3f;
    public int roundsPerTeam = 2;

    // ---- synced ----
    [UdonSynced] private int cardIndex;
    [UdonSynced] private int performerId;
    [UdonSynced] private int secondsLeft;
    [UdonSynced] private int roundNumber;
    [UdonSynced] private bool guessingOpen;

    private bool ticking;
    private int tickSeconds;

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
            roundNumber = 0;
            guessingOpen = false;
        }
    }

    public void OnActivityScoreChanged() { }

    public void _CountdownDone()
    {
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_STARTING) return;
        if (!Networking.IsOwner(scoreboard.gameObject)) return;
        scoreboard.SetPhase(ActivityScoreboard.PHASE_RUNNING);
        roundNumber = 1;
        PickPerformerAndCard();
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteRoundStart));
    }

    // ------------------------------------------------------------ round flow --

    private void PickPerformerAndCard()
    {
        // Round-robin over the joined players of the acting team.
        int mode = scoreboard.GetMode();
        int team = 1;
        if (mode == 0 || mode == 2) // Teams / Team Lightning alternate teams
        {
            team = (roundNumber % 2 == 1) ? 1 : 2;
        }
        int count = scoreboard.CountTeam(team);
        if (count == 0)
        {
            team = scoreboard.CountTeam(1) > 0 ? 1 : 2;
            count = scoreboard.CountTeam(team);
        }
        if (count == 0) return;

        int pick = roundNumber % count;
        performerId = scoreboard.GetTeamPlayerId(team, pick);
        cardIndex = (cardIndex + 1) % (deck != null ? deck.Length : 1);
        secondsLeft = (int)roundSeconds;
        tickSeconds = (int)roundSeconds;
        guessingOpen = true;
        if (!ticking)
        {
            ticking = true;
            SendCustomEventDelayedSeconds(nameof(_Tick), 1f);
        }
    }

    public void RemoteRoundStart()
    {
        RefreshText();
    }

    public void _Tick()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING || !guessingOpen)
        {
            ticking = false;
            return;
        }
        tickSeconds = tickSeconds - 1;
        secondsLeft = tickSeconds;
        if (tickSeconds <= 0)
        {
            ticking = false;
            EndRound(false);
            return;
        }
        SendCustomEventDelayedSeconds(nameof(_Tick), 1f);
    }

    /// <summary>UI hook: "Got it!" — guessers scored the current performer's team.</summary>
    public void OnGotItPressed()
    {
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        if (!guessingOpen) return;
        EndRound(true);
    }

    /// <summary>UI hook: skip to the next card without scoring.</summary>
    public void OnSkipPressed()
    {
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;
        if (!guessingOpen) return;
        EndRound(false);
    }

    private void EndRound(bool guessed)
    {
        if (!Networking.IsOwner(gameObject)) return;
        guessingOpen = false;
        ticking = false;

        if (guessed)
        {
            int mode = scoreboard.GetMode();
            if (mode == 1) // "Together": everyone scores together
            {
                scoreboard.AddScore(1, 1);
            }
            else
            {
                VRCPlayerApi performer = ResolvePlayer(performerId);
                int team = performer != null ? scoreboard.GetTeamOf(performer) : 0;
                if (team == 0) team = (roundNumber % 2 == 1) ? 1 : 2;
                scoreboard.AddScore(team, 1);
            }
        }

        int totalRounds = roundsPerTeam * 2;
        if (roundNumber >= totalRounds)
        {
            scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
            SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteRoundStart));
            return;
        }

        roundNumber = roundNumber + 1;
        PickPerformerAndCard();
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteRoundStart));
    }

    // -------------------------------------------------------------- helpers --

    public void OnBallThrown() { }
    public void OnBallPickedUp() { }
    public void OnBallHit() { }

    private VRCPlayerApi ResolvePlayer(int playerId)
    {
        if (playerId == 0) return null;
        VRCPlayerApi[] players = new VRCPlayerApi[80];
        int count = Networking.GetPlayers(players);
        for (int i = 0; i < count; i++)
        {
            if (players[i] != null && Utilities.IsValid(players[i]) && players[i].playerId == playerId)
            {
                return players[i];
            }
        }
        return null;
    }

    public override void OnDeserialization()
    {
        RefreshText();
    }

    private void Start()
    {
        RefreshText();
    }

    private void RefreshText()
    {
        bool localIsPerformer = false;
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local != null && Utilities.IsValid(local) && local.playerId == performerId)
        {
            localIsPerformer = true;
        }

        if (wordText != null)
        {
            if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING)
            {
                wordText.text = "";
            }
            else if (localIsPerformer)
            {
                wordText.text = deck != null && cardIndex < deck.Length ? deck[cardIndex] : "?";
            }
            else
            {
                wordText.text = "..."; // guessers don't see the word (UI only)
            }
        }
        if (timerText != null) timerText.text = secondsLeft.ToString();
        if (roundText != null) roundText.text = "Round " + roundNumber;
    }
}
