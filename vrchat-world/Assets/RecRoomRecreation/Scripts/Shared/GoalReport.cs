using UdonSharp;
using UnityEngine;

/// <summary>
/// Scratch state passed from a GoalZone to a game behaviour: the zone writes
/// `scoringTeam` on its own client before fanning the score event (Udon
/// network events cannot carry arguments).
/// </summary>
public class GoalReport : UdonSharpBehaviour
{
    public int scoringTeam;
}
