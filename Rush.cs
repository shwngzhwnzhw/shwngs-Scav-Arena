using System.Collections.Generic;
using DrakiaXYZ.BigBrain.Brains;
using EFT;
using UnityEngine;
using UnityEngine.AI;

namespace ScavArena;

/// <summary>
/// Shared state for the BigBrain layer. BigBrain keeps layer types registered across hot reloads, so a
/// layer from an old copy of this DLL reads the old copy's statics: Alive = false turns it off.
/// </summary>
internal static class Rush
{
    public static bool Alive;
    public static bool Enabled = true, Sprint = true;
    public static float StopDistance = 6f, WalkDistance = 15f, FightTime = 3f;
    public static readonly HashSet<BotOwner> Ours = new HashSet<BotOwner>();

    public static Player Target
    {
        get
        {
            Player p = Comfort.Common.Singleton<GameWorld>.Instance?.MainPlayer;
            return p != null && p.HealthController.IsAlive ? p : null;
        }
    }
}

/// <summary>
/// Above the vanilla fight layers: while the scav can't see / shoot you it walks or sprints straight to you.
/// When it sees you, vanilla takes over (shooting, cover) and keeps it for FightTime after losing sight.
/// </summary>
internal class RushLayer : CustomLayer
{
    private float _lastSeen = -999f;

    public RushLayer(BotOwner botOwner, int priority) : base(botOwner, priority) { }

    public override string GetName() => "ScavRush";

    public override bool IsActive()
    {
        if (!Rush.Alive || !Rush.Enabled || BotOwner == null || BotOwner.IsDead || !Rush.Ours.Contains(BotOwner)) return false;
        Player target = Rush.Target;
        if (target == null) return false;

        EnemyInfo goal = BotOwner.Memory?.GoalEnemy;
        if (goal != null && goal.IsVisible && goal.CanShoot) _lastSeen = Time.time;
        if (Time.time - _lastSeen < Rush.FightTime) return false;

        return (BotOwner.Position - target.Position).sqrMagnitude > Rush.StopDistance * Rush.StopDistance;
    }

    public override Action GetNextAction() => new Action(typeof(RushLogic), "rush");

    public override bool IsCurrentActionEnding() => false;
}

internal class RushLogic : CustomLogic
{
    private float _nextPath, _backoffUntil;
    private Vector3 _pathTarget;

    public RushLogic(BotOwner botOwner) : base(botOwner) { }

    public override void Start()
    {
        _nextPath = 0f;
    }

    public override void Stop()
    {
        BotOwner.Sprint(false);
    }

    public override void Update(CustomLayer.ActionData data)
    {
        Player target = Rush.Target;
        if (target == null) return;

        Vector3 to = target.Position;
        float dist = Vector3.Distance(BotOwner.Position, to);
        BotOwner.SetPose(1f);
        BotOwner.SetTargetMoveSpeed(1f);
        BotOwner.Steering.LookToMovingDirection();
        BotOwner.Sprint(Rush.Sprint && dist > Rush.WalkDistance && BotOwner.CanSprintPlayer);

        if (Time.time >= _nextPath || (Time.time >= _backoffUntil && (to - _pathTarget).sqrMagnitude > 4f))
        {
            _nextPath = Time.time + 1f;
            _pathTarget = to;
            if (NavMesh.SamplePosition(to, out NavMeshHit hit, 3f, NavMesh.AllAreas)) to = hit.position;
            // onlyShortTrie: an unreachable target costs one path query instead of one per AI core point on the map.
            var t0 = Diag.Start();
            NavMeshPathStatus status = BotOwner.GoToPoint(to, true, 1.5f, false, false, true, true);
            Diag.Stop("rush path", t0);
            if (status != NavMeshPathStatus.PathComplete) _nextPath = _backoffUntil = Time.time + 3f; // can't reach you from here: back off
        }
    }
}
