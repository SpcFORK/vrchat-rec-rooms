using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

/// <summary>
/// Epic Quest dungeon controller (originals: QuestManager, QuestGameState,
/// QuestPlayerStats, QuestPortalTarget, scoreboard projector; "Starting Room",
/// "Hallway 1" ...). Tracks the checkpoint room and restarts the run when a
/// new match starts.
/// </summary>
public class QuestDungeon : UdonSharpBehaviour
{
    [Header("Wiring")]
    public ActivityScoreboard scoreboard;
    public QuestRoom[] rooms;
    public Transform[] roomSpawns;

    [Header("Rules")]
    public float countdownSeconds = 3f;

    // ---- synced ----
    [UdonSynced] private int checkpointRoom;

    private int phaseSeen = -1;

    public int GetCheckpoint()
    {
        return checkpointRoom;
    }

    public void OnActivityPhaseChanged()
    {
        int phase = scoreboard.GetPhase();
        if (phase == phaseSeen) return;
        phaseSeen = phase;

        if (phase == ActivityScoreboard.PHASE_STARTING)
        {
            if (Networking.IsOwner(scoreboard.gameObject))
            {
                SendCustomEventDelayedSeconds(nameof(_CountdownDone), countdownSeconds);
            }
        }
        else if (phase == ActivityScoreboard.PHASE_RUNNING)
        {
            SendCustomNetworkEvent(VRC.Udon.Common.Interfaces.NetworkTarget.All, nameof(RemoteRunStart));
        }
        else if (phase == ActivityScoreboard.PHASE_LOBBY)
        {
            checkpointRoom = 0;
        }
    }

    public void OnActivityScoreChanged() { }

    public void _CountdownDone()
    {
        if (scoreboard.GetPhase() != ActivityScoreboard.PHASE_STARTING) return;
        if (!Networking.IsOwner(scoreboard.gameObject)) return;
        scoreboard.SetPhase(ActivityScoreboard.PHASE_RUNNING);
    }

    public void RemoteRunStart()
    {
        checkpointRoom = 0;
        TeleportLocalToCheckpoint();

        // The run's owner rewinds every room and enemy for a fresh attempt.
        if (Networking.IsOwner(gameObject) && rooms != null)
        {
            for (int i = 0; i < rooms.Length; i++)
            {
                QuestRoom room = rooms[i];
                if (room == null) continue;
                room.ResetRoom();
                QuestEnemy[] enemies = room.enemies;
                if (enemies == null) continue;
                for (int j = 0; j < enemies.Length; j++)
                {
                    if (enemies[j] != null)
                    {
                        enemies[j].SendCustomNetworkEvent(
                            VRC.Udon.Common.Interfaces.NetworkTarget.All, nameof(QuestEnemy.RemoteReset));
                    }
                }
            }
        }
    }

    // ------------------------------------------------------- room callbacks --

    /// <summary>Called (locally) by QuestRoom when a player enters it.</summary>
    public void OnRoomEntered(int roomIndex)
    {
        if (roomIndex < checkpointRoom) return;
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        checkpointRoom = roomIndex;
    }

    /// <summary>Called by QuestRoom when its last enemy dies.</summary>
    public void OnRoomCleared(int roomIndex)
    {
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        // Score a point per cleared room (co-op "progress" score).
        scoreboard.AddScore(1, 1);
        // Hook: door-open fanfare, next-room lighting, etc.
    }

    // ------------------------------------------------------------- KO logic --

    /// <summary>Local player touched an enemy: send them back to the checkpoint.</summary>
    public void TeleportLocalToCheckpoint()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (local == null || !Utilities.IsValid(local)) return;
        if (roomSpawns == null || roomSpawns.Length == 0) return;
        int idx = checkpointRoom;
        if (idx < 0 || idx >= roomSpawns.Length) idx = 0;
        Transform dest = roomSpawns[idx];
        if (dest != null) local.TeleportTo(dest.position, dest.rotation);
    }

    public override void OnDeserialization()
    {
        // Late joiners land at the current checkpoint on spawn handled by the
        // scene's spawn points; nothing else needed here yet.
    }
}
