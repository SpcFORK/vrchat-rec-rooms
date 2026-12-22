using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

/// <summary>
/// Quest enemy (originals: QuestEnemy + QUEST_KNIGHT / QUEST_GROUND /
/// QUEST_FLYING / QUEST_BOSS subtypes, pathing AI, melee + ranged damage).
///
/// AI is reduced to: idle in room, damage on touch, take damage from any
/// player-held pickup that collides with it (sword/bow stand-ins). Hits are
/// owner-authoritative: the client that lands the hit owns the enemy while
/// applying damage. `dead` is synced so rooms can derive their clear state.
/// </summary>
public class QuestEnemy : UdonSharpBehaviour
{
    [Header("Wiring")]
    public QuestRoom room;

    [Header("Stats")]
    public int maxHealth = 3;
    public int playerDamage = 1;
    public float touchCooldownSeconds = 2f;

    [Header("VFX hooks")]
    public Animator animator;
    public ParticleSystem deathBurst;

    // ---- synced ----
    [UdonSynced] public bool dead;

    private int health;
    private float nextTouchTime;
    private bool deathPlayed;

    private void Start()
    {
        health = maxHealth;
    }

    private void Update()
    {
        if (dead && !deathPlayed)
        {
            deathPlayed = true;
            PlayDeath();
        }
        if (!dead && deathPlayed)
        {
            // Resurrected by a run reset.
            deathPlayed = false;
            if (animator != null) animator.enabled = true;
            Renderer[] rends = GetComponentsInChildren<Renderer>();
            for (int i = 0; i < rends.Length; i++) rends[i].enabled = true;
            Collider[] cols = GetComponentsInChildren<Collider>();
            for (int i = 0; i < cols.Length; i++) cols[i].enabled = true;
        }
    }

    private void OnTriggerEnter(Collider other)
    {
        if (dead) return;

        VRCPlayerApi owner = Networking.GetOwner(other.gameObject);
        if (owner == null || !Utilities.IsValid(owner)) return;

        // Player body touch -> KO that player back to the checkpoint.
        if (owner.isLocal)
        {
            if (Time.time < nextTouchTime) return;
            nextTouchTime = Time.time + touchCooldownSeconds;
            if (room != null && room.dungeon != null)
            {
                room.dungeon.TeleportLocalToCheckpoint();
            }
            if (deathBurst != null) deathBurst.Play();
            return;
        }

        // Weapon/pickup touch -> damage (only when we own the hit resolution).
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        if (Time.time < nextTouchTime) return;
        nextTouchTime = Time.time + 0.5f;

        health = health - 1;
        if (animator != null) animator.SetTrigger("Hit");
        if (health <= 0)
        {
            dead = true;
            SendCustomNetworkEvent(NetworkTarget.All, nameof(RemoteDie));
            if (room != null)
            {
                room.SendCustomNetworkEvent(NetworkTarget.All, nameof(QuestRoom.RemoteCheckClear));
            }
        }
    }

    public void RemoteDie()
    {
        PlayDeath();
    }

    /// <summary>Fanned by QuestDungeon when a new run starts.</summary>
    public void RemoteReset()
    {
        if (!Networking.IsOwner(gameObject))
        {
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
        dead = false;
        health = maxHealth;
        deathPlayed = false;
    }

    private void PlayDeath()
    {
        if (animator != null)
        {
            animator.SetTrigger("Die");
            animator.enabled = false;
        }
        if (deathBurst != null) deathBurst.Play();
        Renderer[] rends = GetComponentsInChildren<Renderer>();
        for (int i = 0; i < rends.Length; i++) rends[i].enabled = false;
        Collider[] cols = GetComponentsInChildren<Collider>();
        for (int i = 0; i < cols.Length; i++) cols[i].enabled = false;
    }
}
