using UdonSharp;
using UnityEngine;
using TMPro;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// VRChat re-implementation of Rec Room's scoreboard/lobby flow
/// (original: GameScoreboardView + &lt;Activity&gt;Manager lobby state).
///
/// Provides the same public button handlers the original UI used:
///   OnJoinGameButtonPress / OnStartGameButtonPress /
///   OnSwitchTeamButtonPress / OnSwitchModeButtonPress / OnViewResultsButtonPress
/// Wire world-space Canvas buttons directly to these methods.
///
/// Sync model: this is the single synced authority for phase/mode/teams/scores.
/// Whoever presses Start takes ownership and drives the match; the attached
/// `game` behaviour listens for OnActivityPhaseChanged / OnActivityScoreChanged.
/// </summary>
public class ActivityScoreboard : UdonSharpBehaviour
{
    public const int PHASE_LOBBY = 0;
    public const int PHASE_STARTING = 1;
    public const int PHASE_RUNNING = 2;
    public const int PHASE_RESULTS = 3;

    [Header("Room identity")]
    public string activityName = "Activity";

    [Tooltip("Shown by the mode button; index is synced.")]
    public string[] modeNames = { "Default" };

    [Header("UI (optional)")]
    public TextMeshProUGUI titleText;
    public TextMeshProUGUI statusText;
    public TextMeshProUGUI scoreText;
    public TextMeshProUGUI modeText;

    [Header("Game hook")]
    [Tooltip("DodgeballGame / PaintballCTF / ... — gets OnActivityPhaseChanged and OnActivityScoreChanged")]
    public UdonSharpBehaviour game;

    // ---- synced state ----
    [UdonSynced] private int phase = PHASE_LOBBY;
    [UdonSynced] private int modeIndex;
    [UdonSynced] private int score1;
    [UdonSynced] private int score2;

    // "playerId:team,playerId:team,..." — plain string keeps sync simple and portable.
    [UdonSynced] private string teamData = "";

    private int phaseSeen = -1;
    private int scoreSeen1 = -1;
    private int scoreSeen2 = -1;

    private void Start()
    {
        RefreshUI();
    }

    public override void OnDeserialization()
    {
        RefreshUI();
        if (phase != phaseSeen)
        {
            phaseSeen = phase;
            NotifyGame("OnActivityPhaseChanged");
        }
        if (score1 != scoreSeen1 || score2 != scoreSeen2)
        {
            scoreSeen1 = score1;
            scoreSeen2 = score2;
            NotifyGame("OnActivityScoreChanged");
        }
    }

    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        if (Networking.IsOwner(gameObject))
        {
            PruneTeams();
            RefreshUI();
        }
    }

    public override void OnPlayerLeft(VRCPlayerApi player)
    {
        if (Networking.IsOwner(gameObject))
        {
            PruneTeams();
            RefreshUI();
        }
    }

    // ------------------------------------------------------------------ UI --

    /// <summary>Original handler name preserved for drop-in UI wiring.</summary>
    public void OnJoinGameButtonPress()
    {
        if (phase == PHASE_RUNNING) return;
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        if (GetTeamOfId(local.playerId) != 0) return;
        TakeOwnership();
        int team = CountTeam(1) <= CountTeam(2) ? 1 : 2;
        SetTeam(local.playerId, team);
        RefreshUI();
    }

    public void OnSwitchTeamButtonPress()
    {
        if (phase == PHASE_RUNNING) return;
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        int team = GetTeamOfId(local.playerId);
        if (team == 0) return;
        TakeOwnership();
        SetTeam(local.playerId, team == 1 ? 2 : 1);
        RefreshUI();
    }

    public void OnSwitchModeButtonPress()
    {
        if (phase == PHASE_RUNNING || phase == PHASE_STARTING) return;
        if (modeNames == null || modeNames.Length == 0) return;
        TakeOwnership();
        modeIndex = (modeIndex + 1) % modeNames.Length;
        RefreshUI();
        NotifyGame("OnActivityModeChanged");
    }

    public void OnStartGameButtonPress()
    {
        if (phase == PHASE_RUNNING || phase == PHASE_STARTING) return;
        TakeOwnership();
        // RESULTS -> STARTING is the rematch path; LOBBY -> STARTING starts fresh.
        if (phase == PHASE_LOBBY)
        {
            score1 = 0;
            score2 = 0;
        }
        phase = PHASE_STARTING;
        RefreshUI();
        NotifyGame("OnActivityPhaseChanged");
    }

    public void OnViewResultsButtonPress()
    {
        TakeOwnership();
        phase = PHASE_RESULTS;
        RefreshUI();
        NotifyGame("OnActivityPhaseChanged");
    }

    // ----------------------------------------------------------- game API --

    public int GetPhase() { return phase; }
    public int GetMode() { return modeIndex; }
    public string GetModeName()
    {
        if (modeNames == null || modeNames.Length == 0) return "Default";
        int i = modeIndex;
        if (i < 0 || i >= modeNames.Length) i = 0;
        return modeNames[i];
    }
    public int GetScore(int team) { return team == 1 ? score1 : score2; }

    /// <summary>Master/game side: set phase (STARTING -> RUNNING is done by the game after its countdown).</summary>
    public void SetPhase(int newPhase)
    {
        TakeOwnership();
        phase = newPhase;
        RefreshUI();
        NotifyGame("OnActivityPhaseChanged");
    }

    public void SetScore(int team, int value)
    {
        TakeOwnership();
        if (team == 1) score1 = value; else score2 = value;
        RefreshUI();
        NotifyGame("OnActivityScoreChanged");
    }

    public void AddScore(int team, int delta)
    {
        SetScore(team, (team == 1 ? score1 : score2) + delta);
    }

    public int GetTeamOf(VRCPlayerApi player)
    {
        if (player == null || !Utilities.IsValid(player)) return 0;
        return GetTeamOfId(player.playerId);
    }

    public int GetLocalTeam()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return 0;
        return GetTeamOfId(local.playerId);
    }

    /// <summary>1 or 2 for a playerId, 0 when not joined.</summary>
    public int GetTeamOfId(int playerId)
    {
        if (teamData == null || teamData.Length == 0) return 0;
        int i = 0;
        while (i < teamData.Length)
        {
            int id = 0;
            int team = 0;
            bool readingId = true;
            while (i < teamData.Length && teamData[i] != ',')
            {
                char c = teamData[i];
                if (c == ':')
                {
                    readingId = false;
                }
                else if (readingId)
                {
                    id = id * 10 + (c - '0');
                }
                else
                {
                    team = team * 10 + (c - '0');
                }
                i++;
            }
            i++; // skip ','
            if (id == playerId) return team;
        }
        return 0;
    }

    /// <summary>Nth joined playerId of a team (0 = none). Used for alive-counts.</summary>
    public int GetTeamPlayerId(int team, int nth)
    {
        if (teamData == null || teamData.Length == 0) return 0;
        int seen = 0;
        int i = 0;
        while (i < teamData.Length)
        {
            int id = 0;
            int t = 0;
            bool readingId = true;
            while (i < teamData.Length && teamData[i] != ',')
            {
                char c = teamData[i];
                if (c == ':') readingId = false;
                else if (readingId) id = id * 10 + (c - '0');
                else t = t * 10 + (c - '0');
                i++;
            }
            i++;
            if (t == team && id != 0)
            {
                if (seen == nth) return id;
                seen++;
            }
        }
        return 0;
    }

    public int CountTeam(int team)
    {
        int count = 0;
        if (teamData == null || teamData.Length == 0) return 0;
        int i = 0;
        while (i < teamData.Length)
        {
            int id = 0;
            int t = 0;
            bool readingId = true;
            while (i < teamData.Length && teamData[i] != ',')
            {
                char c = teamData[i];
                if (c == ':')
                {
                    readingId = false;
                }
                else if (readingId)
                {
                    id = id * 10 + (c - '0');
                }
                else
                {
                    t = t * 10 + (c - '0');
                }
                i++;
            }
            i++;
            if (t == team && id != 0) count++;
        }
        return count;
    }

    // ------------------------------------------------------------- helpers --

    private void TakeOwnership()
    {
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
    }

    private void SetTeam(int playerId, int team)
    {
        string result = "";
        if (teamData != null && teamData.Length > 0)
        {
            int i = 0;
            while (i < teamData.Length)
            {
                int id = 0;
                int t = 0;
                bool readingId = true;
                while (i < teamData.Length && teamData[i] != ',')
                {
                    char c = teamData[i];
                    if (c == ':')
                    {
                        readingId = false;
                    }
                    else if (readingId)
                    {
                        id = id * 10 + (c - '0');
                    }
                    else
                    {
                        t = t * 10 + (c - '0');
                    }
                    i++;
                }
                i++;
                if (id == playerId)
                {
                    t = team;
                }
                if (id != 0 && t != 0)
                {
                    result = result + id + ":" + t + ",";
                }
            }
        }
        bool replaced = false;
        // re-scan for our id (SetTeam loop above folded replacement in-place)
        int j = 0;
        while (j < result.Length)
        {
            int id = 0;
            bool readingId = true;
            while (j < result.Length && result[j] != ',')
            {
                char c = result[j];
                if (c == ':') readingId = false;
                else if (readingId) id = id * 10 + (c - '0');
                j++;
            }
            j++;
            if (id == playerId) replaced = true;
        }
        if (!replaced && team != 0)
        {
            result = result + playerId + ":" + team + ",";
        }
        teamData = result;
    }

    private void PruneTeams()
    {
        if (teamData == null || teamData.Length == 0) return;
        VRCPlayerApi[] players = new VRCPlayerApi[80];
        int count = Networking.GetPlayers(players);
        string result = "";
        int i = 0;
        while (i < teamData.Length)
        {
            int id = 0;
            int t = 0;
            bool readingId = true;
            while (i < teamData.Length && teamData[i] != ',')
            {
                char c = teamData[i];
                if (c == ':') readingId = false;
                else if (readingId) id = id * 10 + (c - '0');
                else t = t * 10 + (c - '0');
                i++;
            }
            i++;
            if (id == 0 || t == 0) continue;
            for (int p = 0; p < count; p++)
            {
                if (Utilities.IsValid(players[p]) && players[p].playerId == id)
                {
                    result = result + id + ":" + t + ",";
                    break;
                }
            }
        }
        teamData = result;
    }

    private void NotifyGame(string eventName)
    {
        if (game != null)
        {
            game.SendCustomEvent(eventName);
        }
    }

    private void RefreshUI()
    {
        if (titleText != null) titleText.text = activityName;
        if (modeText != null) modeText.text = "Mode: " + GetModeName();
        if (scoreText != null) scoreText.text = score1 + " : " + score2;
        if (statusText != null)
        {
            if (phase == PHASE_LOBBY) statusText.text = "Press Join, then Start";
            else if (phase == PHASE_STARTING) statusText.text = "Get ready...";
            else if (phase == PHASE_RUNNING) statusText.text = "Playing!";
            else statusText.text = "Results  -  " + score1 + " : " + score2;
        }
    }
}
