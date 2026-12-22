using UdonSharp;
using UnityEngine;
using TMPro;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Disc Golf (originals: DiscGolfManager, DiscGolfTee/Hole/Goal/Disc/PowerUp,
/// DiscGolfCompletedHole(Event), DiscGolfHolesUnderPar; scoring vocabulary
/// Hole-in-One / Albatross / Eagle / Birdie / Par / Bogey / Double / Triple).
///
/// Course data is the tee+basket per hole; strokes are synced as
/// "playerId:strokes,..." and the current hole as a synced index.
/// </summary>
// UdonSharp rejects nested type declarations, so Hole lives at namespace scope.
[System.Serializable]
public class Hole
{
    public Transform tee;
    public DiscGolfBasket basket;
    public int par = 3;
}

public class DiscGolfCourse : UdonSharpBehaviour
{
    [Header("Wiring")]
    public ActivityScoreboard scoreboard;
    public Hole[] holes;
    public ThrownBall disc;
    public TextMeshProUGUI holeText;
    public TextMeshProUGUI messageText;

    [Header("Rules")]
    public float countdownSeconds = 3f;

    // Scratch state written by DiscGolfBasket before it fans OnDiscInBasket.
    public int pendingHoleIndex;
    public int pendingThrowerId;

    // ---- synced ----
    [UdonSynced] private int currentHole;
    [UdonSynced] private string strokeData = "";  // "playerId:strokes,..." total strokes
    [UdonSynced] private string holeResult = ""; // last result text ("Birdie!")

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
            currentHole = 0;
            strokeData = "";
            holeResult = "";
        }
    }

    public void OnActivityScoreChanged() { }

    public void _CountdownDone()
    {
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_STARTING) return;
        if (!Networking.IsOwner(scoreboard.gameObject)) return;
        scoreboard.SetPhase(ActivityScoreboard.PHASE_RUNNING);
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteHoleStart));
    }

    // ------------------------------------------------------------ throw path --

    /// <summary>Counted by the throwing client (owner of this behaviour after fan-out).</summary>
    public void OnDiscInBasket()
    {
        if (!Networking.IsOwner(gameObject)) return;
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_RUNNING) return;

        int hole = pendingHoleIndex;
        if (hole != currentHole) return; // only the current hole counts

        int playerId = pendingThrowerId;
        if (playerId == 0) return;

        int before = GetStrokes(playerId);
        int after = before + 1;
        SetStrokes(playerId, after);

        int par = holes != null && hole < holes.Length && holes[hole] != null ? holes[hole].par : 3;
        holeResult = ScoreWord(after, par);

        if (hole + 1 >= (holes != null ? holes.Length : 0))
        {
            scoreboard.SetPhase(ActivityScoreboard.PHASE_RESULTS);
            SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteHoleFx));
            return;
        }

        currentHole = hole + 1;
        SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteHoleStart));
    }

    /// <summary>Stroke counted when the disc is thrown (local to thrower, then synced).</summary>
    public void OnBallThrown()
    {
        // Strokes are counted at basket-entry for the whole hole; per-throw
        // counting is a rules variant (see docs/PLAN.md).
    }

    public void OnBallPickedUp() { }
    public void OnBallHit() { }

    // ------------------------------------------------------------- controls --

    public void RemoteHoleStart()
    {
        TeleportLocalToTee();
        ResetDiscIfOwner();
        RefreshText();
    }

    public void RemoteHoleFx()
    {
        RefreshText();
        // Hook: chains VFX + score chime (original: pin-hit particles).
    }

    public override void OnDeserialization()
    {
        RefreshText();
    }

    // -------------------------------------------------------------- helpers --

    private void RefreshText()
    {
        if (holeText != null)
        {
            int displayHole = currentHole + 1;
            int par = holes != null && currentHole < holes.Length && holes[currentHole] != null
                ? holes[currentHole].par : 3;
            holeText.text = "HOLE " + displayHole + "   PAR " + par;
        }
        if (messageText != null)
        {
            messageText.text = holeResult;
        }
    }

    private void TeleportLocalToTee()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        if (holes == null || currentHole >= holes.Length) return;
        Hole h = holes[currentHole];
        if (h == null || h.tee == null) return;
        local.TeleportTo(h.tee.position, h.tee.rotation);
    }

    private void ResetDiscIfOwner()
    {
        if (disc == null || holes == null || currentHole >= holes.Length) return;
        Hole h = holes[currentHole];
        if (h == null || h.tee == null) return;
        if (!Networking.IsOwner(disc.gameObject)) return;
        disc.TeleportBallTo(h.tee);
    }

    private int GetStrokes(int playerId)
    {
        if (strokeData == null || strokeData.Length == 0) return 0;
        int i = 0;
        while (i < strokeData.Length)
        {
            int id = 0;
            int strokes = 0;
            bool readingId = true;
            while (i < strokeData.Length && strokeData[i] != ',')
            {
                char c = strokeData[i];
                if (c == ':') readingId = false;
                else if (readingId) id = id * 10 + (c - '0');
                else strokes = strokes * 10 + (c - '0');
                i++;
            }
            i++;
            if (id == playerId) return strokes;
        }
        return 0;
    }

    private void SetStrokes(int playerId, int strokes)
    {
        string result = "";
        bool replaced = false;
        if (strokeData != null && strokeData.Length > 0)
        {
            int i = 0;
            while (i < strokeData.Length)
            {
                int id = 0;
                int s = 0;
                bool readingId = true;
                while (i < strokeData.Length && strokeData[i] != ',')
                {
                    char c = strokeData[i];
                    if (c == ':') readingId = false;
                    else if (readingId) id = id * 10 + (c - '0');
                    else s = s * 10 + (c - '0');
                    i++;
                }
                i++;
                if (id == playerId)
                {
                    s = strokes;
                    replaced = true;
                }
                if (id != 0) result = result + id + ":" + s + ",";
            }
        }
        if (!replaced) result = result + playerId + ":" + strokes + ",";
        strokeData = result;
    }

    private string ScoreWord(int strokes, int par)
    {
        int diff = strokes - par;
        if (strokes == 1) return "HOLE IN ONE!";
        if (diff <= -3) return "ALBATROSS";
        if (diff == -2) return "EAGLE";
        if (diff == -1) return "BIRDIE";
        if (diff == 0) return "PAR";
        if (diff == 1) return "BOGEY";
        if (diff == 2) return "DOUBLE BOGEY";
        if (diff == 3) return "TRIPLE BOGEY";
        return "+" + diff;
    }
}
