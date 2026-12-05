using System.Collections.Generic;
using DrakiaXYZ.BigBrain.Brains;
using EFT;
using UnityEngine;
using UnityEngine.AI;

namespace ScavArena;

/// <summary>
/// Shared state for the ambush layer (same hot-reload rule as <see cref="Rush"/>: Alive = false turns an old
/// copy's layer off).
/// </summary>
internal static class Ambush
{
    public static bool Alive;
    public static float MinDistance = 5f, MaxDistance = 25f, LeaveDistance = 35f, FightTime = 3f;
    public static readonly HashSet<BotOwner> Ours = new HashSet<BotOwner>();
    /// <summary>Spot of every ambusher, so two don't pick the same corner.</summary>
    public static readonly Dictionary<BotOwner, Vector3> Spots = new Dictionary<BotOwner, Vector3>();

    /// <summary>
    /// A NavMesh point MinDistance..MaxDistance from the player, preferably out of the player's sight at
    /// crouch height (cover) and away from the other ambushers. Null if nothing was found.
    /// </summary>
    private static readonly List<KeyValuePair<float, Vector3>> Candidates = new List<KeyValuePair<float, Vector3>>();
    private static readonly NavMeshPath Path = new NavMeshPath();

    public static Vector3? FindSpot(BotOwner self, Player target)
    {
        var t0 = Diag.Start();
        Vector3 me = target.Position;
        Vector3 eye = target.PlayerBones.Head.position;
        Candidates.Clear();
        for (int i = 0; i < 30; i++)
        {
            Vector2 dir = Random.insideUnitCircle.normalized;
            float r = Random.Range(MinDistance, MaxDistance);
            Vector3 probe = me + new Vector3(dir.x, 0f, dir.y) * r;
            if (!NavMesh.SamplePosition(probe, out NavMeshHit hit, 3f, NavMesh.AllAreas)) continue;
            Vector3 p = hit.position;
            float d = Vector3.Distance(p, me);
            if (d < MinDistance || d > MaxDistance + 2f || Mathf.Abs(p.y - me.y) > 6f) continue;

            float score = Random.value;
            bool hidden = Physics.Linecast(eye, p + Vector3.up * 1.0f, LayersMaskController.HighPolyWithTerrainMask, QueryTriggerInteraction.Ignore);
            if (hidden) score += 10f;
            foreach (var kv in Spots)
                if (kv.Key != self && (kv.Value - p).sqrMagnitude < 5f * 5f) score -= 5f;
            Candidates.Add(new KeyValuePair<float, Vector3>(score, p));
        }
        // Best first; take the first one the scav can actually walk to (locked rooms are NavMesh islands).
        Candidates.Sort((a, b) => b.Key.CompareTo(a.Key));
        Vector3? best = null;
        for (int i = 0; i < Candidates.Count && i < 3; i++)
        {
            if (NavMesh.CalculatePath(self.Position, Candidates[i].Value, NavMesh.AllAreas, Path) && Path.status == NavMeshPathStatus.PathComplete)
            {
                best = Candidates[i].Value;
                break;
            }
        }
        Diag.Stop("ambush spot", t0);
        return best;
    }
}

/// <summary>
/// Ambushers: go to a hidden spot near the player, crouch and wait facing the player. If the player gets
/// farther than LeaveDistance from the spot, pick a new spot near the player. When the scav sees you the
/// game's own fighting takes over (and keeps it FightTime after losing sight).
/// </summary>
internal class AmbushLayer : CustomLayer
{
    private float _lastSeen = -999f;

    public AmbushLayer(BotOwner botOwner, int priority) : base(botOwner, priority) { }

    public override string GetName() => "ScavAmbush";

    public override bool IsActive()
    {
        if (!Ambush.Alive || BotOwner == null || BotOwner.IsDead || !Ambush.Ours.Contains(BotOwner)) return false;
        if (Rush.Target == null) return false;
        EnemyInfo goal = BotOwner.Memory?.GoalEnemy;
        if (goal != null && goal.IsVisible && goal.CanShoot) _lastSeen = Time.time;
        return Time.time - _lastSeen >= Ambush.FightTime;
    }

    public override Action GetNextAction() => new Action(typeof(AmbushLogic), "ambush");

    public override bool IsCurrentActionEnding() => false;
}

internal class AmbushLogic : CustomLogic
{
    private Vector3? _spot;
    private float _nextPath, _nextSearch;

    public AmbushLogic(BotOwner botOwner) : base(botOwner) { }

    public override void Start()
    {
        _nextPath = 0f;
        // Keep the old spot if the player is still close to it (e.g. after a short fight).
        if (Ambush.Spots.TryGetValue(BotOwner, out Vector3 s)) _spot = s;
    }

    public override void Stop()
    {
        BotOwner.Sprint(false);
    }

    public override void Update(CustomLayer.ActionData data)
    {
        Player target = Rush.Target;
        if (target == null) return;
        Vector3 me = target.Position;

        float leave = Ambush.LeaveDistance;
        if (_spot.HasValue && (_spot.Value - me).sqrMagnitude > leave * leave) _spot = null;
        if (!_spot.HasValue && Time.time >= _nextSearch)
        {
            _nextSearch = Time.time + 1f;
            _spot = Ambush.FindSpot(BotOwner, target);
            if (_spot.HasValue)
            {
                Ambush.Spots[BotOwner] = _spot.Value;
                _nextPath = 0f;
            }
        }
        if (!_spot.HasValue)
        {
            BotOwner.SetPose(0f);
            BotOwner.Steering.LookToPoint(target.PlayerBones.Head.position);
            return;
        }

        Vector3 spot = _spot.Value;
        float toSpot = Vector3.Distance(BotOwner.Position, spot);
        if (toSpot > 1.5f)
        {
            // Run while it is far from the spot and you, sneak in the last part.
            bool sneak = Vector3.Distance(BotOwner.Position, me) < Ambush.MaxDistance + 10f;
            BotOwner.SetPose(sneak ? 0.6f : 1f);
            BotOwner.SetTargetMoveSpeed(sneak ? 0.5f : 1f);
            BotOwner.Steering.LookToMovingDirection();
            BotOwner.Sprint(!sneak && toSpot > 15f && BotOwner.CanSprintPlayer);
            if (Time.time >= _nextPath)
            {
                _nextPath = Time.time + 2f;
                var t0 = Diag.Start();
                NavMeshPathStatus status = BotOwner.GoToPoint(spot, true, 1f, false, false, true, true);
                Diag.Stop("ambush path", t0);
                if (status != NavMeshPathStatus.PathComplete)
                {
                    // Unreachable after all: pick another spot (next search in 1 s).
                    _spot = null;
                    Ambush.Spots.Remove(BotOwner);
                    BotOwner.StopMove();
                }
            }
            return;
        }

        // At the spot: crouch, stay, face the player.
        BotOwner.Sprint(false);
        BotOwner.StopMove();
        BotOwner.SetPose(0f);
        BotOwner.Steering.LookToPoint(target.PlayerBones.Head.position);
    }
}
