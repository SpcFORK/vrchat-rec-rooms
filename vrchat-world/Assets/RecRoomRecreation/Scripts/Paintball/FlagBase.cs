using UdonSharp;
using UnityEngine;

/// <summary>
/// Base/pedestal trigger for Paintball CTF (original: FlagGoal + FlagPedestal).
/// Only carries the owning team id; PaintballFlag does the rules.
/// </summary>
public class FlagBase : UdonSharpBehaviour
{
    [Tooltip("Team defending this base (flags of the OTHER team are captured here).")]
    public int team = 1;
}
