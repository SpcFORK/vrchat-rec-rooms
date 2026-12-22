using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

/// <summary>
/// One encounter room of the Epic Quest (originals: QuestRoom,
/// QuestEncounterSpace/Trigger, QuestRoomDoor/DoorTrigger, QuestNextRoom).
///
/// Place on the room's entry trigger with `enemies` filled in. The door
/// (typically a `[QuestDoor]`) stays closed until every enemy is dead.
/// </summary>
public class QuestRoom : UdonSharpBehaviour
{
    [Header("Wiring")]
    public QuestDungeon dungeon;
    public int roomIndex;
    public QuestEnemy[] enemies;

    [Tooltip("Door GameObject closed while the room is uncleared.")]
    public GameObject door;

    [Tooltip("Exit/entry pad for this room (checkpoint teleport target).")]
    public Transform spawn;

    // ---- synced ----
    [UdonSynced] private bool cleared;

    private bool entered;

    private void Start()
    {
        ApplyDoor();
    }

    public bool IsCleared()
    {
        return cleared;
    }

    private void OnTriggerEnter(Collider other)
    {
        VRCPlayerApi player = Networking.GetOwner(other.gameObject);
        if (player == null || !Utilities.IsValid(player)) return;
        if (!player.isLocal) return;
        if (dungeon == null) return;

        if (!entered)
        {
            entered = true;
            dungeon.OnRoomEntered(roomIndex);
        }
    }

    /// <summary>Fanned by QuestEnemy after a kill; the owner recomputes the clear state.</summary>
    public void RemoteCheckClear()
    {
        SendCustomEventDelayedSeconds(nameof(_CheckClear), 0.5f);
    }

    public void _CheckClear()
    {
        if (cleared) return;
        if (enemies == null) return;
        if (!Networking.IsOwner(gameObject))
        {
            // Only the room's owner may flip synced state; try to take it —
            // if we can't right now, the next event will retry.
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        for (int i = 0; i < enemies.Length; i++)
        {
            if (enemies[i] != null && !enemies[i].dead) return;
        }
        cleared = true;
        ApplyDoor();
        if (dungeon != null) dungeon.OnRoomCleared(roomIndex);
    }

    /// <summary>Called by QuestDungeon when a run restarts (owner path).</summary>
    public void ResetRoom()
    {
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        cleared = false;
        entered = false;
        ApplyDoor();
    }

    public override void OnDeserialization()
    {
        ApplyDoor();
    }

    private void ApplyDoor()
    {
        if (door != null) door.SetActive(!cleared);
    }
}
