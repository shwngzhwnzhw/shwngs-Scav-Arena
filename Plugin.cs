using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.Interactive;
using EFT.Game.Spawning;
using HarmonyLib;
using UnityEngine;

namespace ScavArena;

/// <summary>
/// For recording videos (offline SPT). Blocks the game's own bot spawns, teleports you to a saved spot
/// and spawns scavs on the map's spawn points around you that come at you.
/// </summary>
[BepInPlugin("shwng.scavarena", "shwng's Scav Arena", "0.1.0")]
public class Plugin : BaseUnityPlugin
{
    private const string Sec = "Scav Arena";

    private static Plugin _instance;
    private static ManualLogSource _log;

    private ConfigEntry<bool> _blockNatural, _autoWaves, _showMessages, _preferHidden;
    private ConfigEntry<KeyboardShortcut> _teleportKey, _saveKey, _waveKey;
    private ConfigEntry<int> _waveSize, _minAlive;
    private ConfigEntry<float> _minDist, _maxDist, _waveDelay, _huntInterval, _corpseTime;
    private ConfigEntry<bool> _corpseHidden, _labels, _push, _rush, _rushSprint, _relocate;
    private ConfigEntry<float> _farDist;
    private ConfigEntry<bool> _ambush;
    private ConfigEntry<int> _ambushCount;
    private ConfigEntry<float> _ambushMin, _ambushMax, _ambushLeave;
    private float _lastAmbushWave = -999f;
    private readonly List<float> _pendingAmbush = new List<float>();
    private ConfigEntry<float> _spawnGap;
    private ConfigEntry<bool> _prewarm, _logHitches;
    // Spawns are queued and released one at a time (each one builds a whole bot on the main thread).
    private readonly Queue<KeyValuePair<Candidate, bool>> _spawnQueue = new Queue<KeyValuePair<Candidate, bool>>();
    private float _nextQueued;
    // Creation data made ahead of time, so the gear bundle / pool work isn't in the same frame as the spawn.
    private BotCreationData _warm;
    private BotDifficulty _warmDifficulty;
    private bool _warming;
    private readonly Dictionary<BotOwner, float> _spawnedAt = new Dictionary<BotOwner, float>();
    private static readonly Dictionary<BotOwner, Vector3> LastSearch = new Dictionary<BotOwner, Vector3>();
    private float _nextFarCheck;
    private ConfigEntry<float> _rushStop, _rushWalk, _rushFight;
    private ConfigEntry<KeyboardShortcut> _freecamKey;
    private ConfigEntry<float> _camSpeed, _camSens, _statusEvery;

    // free cam
    private bool _freecam;
    private Vector3 _camPos;
    private float _camYaw, _camPitch;
    private GamePlayerOwner _owner;
    private bool _axisError;

    // status log
    private float _nextStatus;
    private readonly Dictionary<BotOwner, float> _lastDist = new Dictionary<BotOwner, float>();
    private GUIStyle _labelStyle;
    private ConfigEntry<BotDifficulty> _difficulty;
    private ConfigEntry<string> _spots;

    private Harmony _harmony;
    private readonly List<BotOwner> _ours = new List<BotOwner>();
    private readonly Dictionary<BotOwner, string> _weapons = new Dictionary<BotOwner, string>();
    private readonly List<DeadScav> _dead = new List<DeadScav>();
    private float _nextCorpseCheck;

    private static readonly AccessTools.FieldRef<Player, Corpse> CorpseOf = AccessTools.FieldRefAccess<Player, Corpse>("Corpse");

    private class DeadScav
    {
        public Player Player;
        public string WeaponId;
        public float DiedAt;
    }
    // Spawns asked for but not in the game yet (creation + activation are async). Expire after 20 s in case one fails silently.
    private readonly List<float> _pending = new List<float>();
    private static int Count(List<float> pending)
    {
        pending.RemoveAll(t => Time.time - t > 20f);
        return pending.Count;
    }
    private float _nextHunt, _lastWave = -999f;
    private string _message;
    private float _messageUntil;

    private void Awake()
    {
        _blockNatural = Config.Bind(Sec, "Block Natural Spawns", true, "Block every spawn of the game (scavs, PMCs, bosses, waves). Only this mod's scavs spawn");
        _teleportKey = Config.Bind(Sec, "Teleport Key", new KeyboardShortcut(KeyCode.F7), "Teleport to the spot saved for this map");
        _saveKey = Config.Bind(Sec, "Save Spot Key", new KeyboardShortcut(KeyCode.F7, KeyCode.LeftControl), "Save where you stand (and where you look) as this map's spot");
        _waveKey = Config.Bind(Sec, "Spawn Wave Key", new KeyboardShortcut(KeyCode.F8), "Spawn a wave of scavs around you");
        _waveSize = Config.Bind(Sec, "Wave Size", 3, new ConfigDescription("Scavs per wave", new AcceptableValueRange<int>(1, 12)));
        _minDist = Config.Bind(Sec, "Min Distance", 30f, new ConfigDescription("Meters. Scavs never spawn closer than this", new AcceptableValueRange<float>(5f, 200f)));
        _maxDist = Config.Bind(Sec, "Max Distance", 90f, new ConfigDescription("Meters. Spawn points farther than this are used only if there aren't enough closer ones", new AcceptableValueRange<float>(10f, 400f)));
        _preferHidden = Config.Bind(Sec, "Prefer Hidden Spawns", true, "Prefer spawn points you can't see from where you stand");
        _difficulty = Config.Bind(Sec, "Difficulty", BotDifficulty.normal, "Scav difficulty");
        _push = Config.Bind(Sec, "Push", true, "Scavs never hold back because you are far: they treat every distance as fight distance and push you (hard-bot push layer on)");
        _rush = Config.Bind(Sec, "Rush", true, "(BigBrain) While a scav can't see you it walks/sprints straight at you; when it sees you the game's own fighting takes over");
        _rushSprint = Config.Bind(Sec, "Rush Sprint", true, "Sprint while farther than Rush Walk Distance");
        _rushWalk = Config.Bind(Sec, "Rush Walk Distance", 15f, new ConfigDescription("Meters. Closer than this they walk", new AcceptableValueRange<float>(0f, 100f)));
        _rushStop = Config.Bind(Sec, "Rush Stop Distance", 6f, new ConfigDescription("Meters. Closer than this rushing stops", new AcceptableValueRange<float>(1f, 50f)));
        _rushFight = Config.Bind(Sec, "Rush Fight Time", 3f, new ConfigDescription("Seconds the game's fighting keeps control after the scav last saw you", new AcceptableValueRange<float>(0f, 30f)));
        _huntInterval = Config.Bind(Sec, "Hunt Interval", 3f, new ConfigDescription("Seconds. How often the mod's scavs are told where you are (they come at you)", new AcceptableValueRange<float>(0.5f, 30f)));
        _relocate = Config.Bind(Sec, "Respawn Far Scavs", true, "A scav of this mod farther than Far Distance is removed (out of view) and a new one spawns around you. Lets the fight follow you anywhere on the map");
        _farDist = Config.Bind(Sec, "Far Distance", 150f, new ConfigDescription("Meters", new AcceptableValueRange<float>(30f, 1000f)));
        _autoWaves = Config.Bind(Sec, "Auto Scavs", false, "Keep a fixed number of the mod's scavs alive: every one that dies is replaced around you");
        _minAlive = Config.Bind(Sec, "Auto Scav Count", 3, new ConfigDescription("Auto Scavs: how many are kept alive", new AcceptableValueRange<int>(1, 20)));
        _waveDelay = Config.Bind(Sec, "Auto Refill Delay", 5f, new ConfigDescription("Auto Scavs: seconds between refills (a replacement comes this long after a death at the earliest)", new AcceptableValueRange<float>(0f, 120f)));
        _ambush = Config.Bind(Sec, "Ambushers", false, "(BigBrain) A separate group kept at Ambusher Count: they go to a hidden spot near you, crouch and wait. If you get farther than Ambush Leave Distance from their spot they move to a new spot near you");
        _ambushCount = Config.Bind(Sec, "Ambusher Count", 2, new ConfigDescription("Ambushers: how many are kept alive (on top of Auto Scavs)", new AcceptableValueRange<int>(1, 20)));
        _ambushMin = Config.Bind(Sec, "Ambush Min Distance", 5f, new ConfigDescription("Meters from you. Ambush spots are chosen between Min and Max", new AcceptableValueRange<float>(2f, 100f)));
        _ambushMax = Config.Bind(Sec, "Ambush Max Distance", 25f, new ConfigDescription("Meters from you", new AcceptableValueRange<float>(5f, 150f)));
        _ambushLeave = Config.Bind(Sec, "Ambush Leave Distance", 35f, new ConfigDescription("Meters. When you get this far from an ambusher's spot it picks a new one near you", new AcceptableValueRange<float>(5f, 200f)));
        _corpseTime = Config.Bind(Sec, "Corpse Lifetime", 45f, new ConfigDescription("Seconds. Bodies of the mod's scavs (and the gun they dropped) are removed after this. 0 = never", new AcceptableValueRange<float>(0f, 600f)));
        _corpseHidden = Config.Bind(Sec, "Remove Corpses Out Of View Only", true, "Wait until the body is off screen or behind a wall before removing it (no popping on video)");
        _freecamKey = Config.Bind(Sec, "Free Cam Key", new KeyboardShortcut(KeyCode.F9), "Free camera on/off. WASD move, mouse look, Space/E up, Ctrl/Q down, Shift fast. Your character stands still");
        _camSpeed = Config.Bind(Sec, "Free Cam Speed", 8f, new ConfigDescription("Meters per second (Shift = x4)", new AcceptableValueRange<float>(1f, 50f)));
        _camSens = Config.Bind(Sec, "Free Cam Mouse Sensitivity", 2f, new ConfigDescription("", new AcceptableValueRange<float>(0.1f, 10f)));
        _labels = Config.Bind(Sec, "Bot Labels", false, "Show labels over the mod's scavs also outside the free cam (in the free cam they are always shown)");
        _statusEvery = Config.Bind(Sec, "Status Log Interval", 5f, new ConfigDescription("Seconds. Writes each scav's distance and what it is doing to LogOutput.log. 0 = off", new AcceptableValueRange<float>(0f, 60f)));
        _spawnGap = Config.Bind(Sec, "Spawn Gap", 0.75f, new ConfigDescription("Seconds between two spawns of the same wave (spreads the spawn hitches)", new AcceptableValueRange<float>(0f, 5f)));
        _prewarm = Config.Bind(Sec, "Prepare Next Scav", true, "While Auto Scavs or Ambushers is on, the next scav's data and gear are prepared ahead of time");
        _logHitches = Config.Bind(Sec, "Log Hitches", false, "Diagnostics: when a frame takes over 50 ms, write what the mod did in it to LogOutput.log");
        _showMessages = Config.Bind(Sec, "Show Messages", true, "Show a short message on screen after a key press");
        _spots = Config.Bind(Sec, "Saved Spots", "", "map=x,y,z,yaw;... (written by Save Spot Key)");

        _instance = this;
        _log = Logger;
        _harmony = new Harmony("shwng.scavarena." + Guid.NewGuid().ToString("N"));
        var block = new HarmonyMethod(AccessTools.Method(typeof(Plugin), nameof(BlockVoid)));
        var blockTask = new HarmonyMethod(AccessTools.Method(typeof(Plugin), nameof(BlockTask)));
        _harmony.Patch(AccessTools.Method(typeof(BotSpawner), nameof(BotSpawner.ActivateBotsByWave), new[] { typeof(SpawnWave) }), prefix: blockTask);
        _harmony.Patch(AccessTools.Method(typeof(BotSpawner), nameof(BotSpawner.ActivateBotsByWave), new[] { typeof(BossLocationSpawn) }), prefix: block);
        _harmony.Patch(AccessTools.Method(typeof(BotSpawner), nameof(BotSpawner.ActivateBotsWithoutWave)), prefix: blockTask);
        _harmony.Patch(AccessTools.Method(typeof(BotSpawner), nameof(BotSpawner.TrySpawnFreeAndDelay)), prefix: block);
        _harmony.Patch(AccessTools.Method(typeof(BotSpawner), nameof(BotSpawner.TryToSpawnInZoneAndDelay)), prefix: block);
        try
        {
            Rush.Alive = true;
            DrakiaXYZ.BigBrain.Brains.BrainManager.AddCustomLayer(typeof(RushLayer), new List<string> { "Assault" }, 75);
        }
        catch (Exception e)
        {
            Logger.LogError("BigBrain rush layer: " + e.Message);
        }
        try
        {
            Ambush.Alive = true;
            DrakiaXYZ.BigBrain.Brains.BrainManager.AddCustomLayer(typeof(AmbushLayer), new List<string> { "Assault" }, 76);
        }
        catch (Exception e)
        {
            Logger.LogError("BigBrain ambush layer: " + e.Message);
        }
        Logger.LogInfo("ScavArena loaded");
    }

    private void OnDestroy()
    {
        SetFreecam(false);
        Rush.Alive = false;
        Rush.Ours.Clear();
        Ambush.Alive = false;
        Ambush.Ours.Clear();
        Ambush.Spots.Clear();
        _harmony?.UnpatchSelf();
        if (_instance == this) _instance = null;
    }

    private static bool Blocking => _instance != null && _instance._blockNatural.Value;

    private static bool BlockVoid() => !Blocking;

    private static bool BlockTask(ref Task __result)
    {
        if (!Blocking) return true;
        __result = Task.CompletedTask;
        return false;
    }

    // ---------------------------------------------------------------- update

    private void Update()
    {
        Diag.Enabled = _logHitches.Value;
        if (Diag.Enabled)
        {
            string did = Diag.Take();
            if (Time.unscaledDeltaTime > 0.05f) Logger.LogInfo($"hitch {Time.unscaledDeltaTime * 1000f:F0} ms, mod: {did}");
        }
        GameWorld world = Singleton<GameWorld>.Instance;
        Player player = world?.MainPlayer;
        if (player == null || !player.HealthController.IsAlive)
        {
            if (world == null) { Rush.Ours.Clear(); Ambush.Ours.Clear(); Ambush.Spots.Clear(); _ours.Clear(); _weapons.Clear(); _dead.Clear(); _spawnQueue.Clear(); _pending.Clear(); _pendingAmbush.Clear(); _warm = null; _spawnedAt.Clear(); LastSearch.Clear(); }
            return;
        }

        Rush.Enabled = _rush.Value;
        Rush.Sprint = _rushSprint.Value;
        Rush.WalkDistance = _rushWalk.Value;
        Rush.StopDistance = _rushStop.Value;
        Rush.FightTime = _rushFight.Value;
        Ambush.FightTime = _rushFight.Value;
        Ambush.MinDistance = Mathf.Min(_ambushMin.Value, _ambushMax.Value);
        Ambush.MaxDistance = Mathf.Max(_ambushMin.Value, _ambushMax.Value);
        Ambush.LeaveDistance = _ambushLeave.Value;
        try
        {
            if (_saveKey.Value.IsDown()) SaveSpot(world.LocationId, player);
            else if (_teleportKey.Value.IsDown()) Teleport(world.LocationId, player);
            if (_waveKey.Value.IsDown()) StartWave(player);
            if (_freecamKey.Value.IsDown()) SetFreecam(!_freecam);
            if (_freecam) MoveFreecam();

            for (int i = _ours.Count - 1; i >= 0; i--)
            {
                BotOwner b = _ours[i];
                if (b != null && !b.IsDead) continue;
                if (b != null && b.GetPlayer != null)
                {
                    _weapons.TryGetValue(b, out string weaponId);
                    _dead.Add(new DeadScav { Player = b.GetPlayer, WeaponId = weaponId, DiedAt = Time.time });
                }
                if (b != null) Forget(b);
                _ours.RemoveAt(i);
            }
            if (_statusEvery.Value > 0f && Time.time >= _nextStatus)
            {
                _nextStatus = Time.time + _statusEvery.Value;
                LogStatus(player);
            }
            if (_relocate.Value && Time.time >= _nextFarCheck)
            {
                _nextFarCheck = Time.time + 2f;
                var t0 = Diag.Start();
                RelocateFar(player);
                Diag.Stop("far check", t0);
            }
            if (Time.time >= _nextCorpseCheck)
            {
                _nextCorpseCheck = Time.time + 0.5f;
                var t0 = Diag.Start();
                CleanCorpses(world);
                Diag.Stop("corpses", t0);
            }
            if (_autoWaves.Value && Time.time - _lastWave > _waveDelay.Value)
            {
                int missing = _minAlive.Value - (_ours.Count - Ambush.Ours.Count) - Count(_pending);
                if (missing > 0) StartWave(player, missing, true, false);
            }
            if (_ambush.Value && Time.time - _lastAmbushWave > _waveDelay.Value)
            {
                int missing = _ambushCount.Value - Ambush.Ours.Count - Count(_pendingAmbush);
                if (missing > 0) StartWave(player, missing, true, true);
            }

            if (_spawnQueue.Count > 0 && Time.time >= _nextQueued)
            {
                _nextQueued = Time.time + _spawnGap.Value;
                var next = _spawnQueue.Dequeue();
                BotSpawner sp = Singleton<IBotGame>.Instance?.BotsController?.BotSpawner;
                if (sp != null) SpawnOne(sp, next.Key, next.Value, false);
                else (next.Value ? _pendingAmbush : _pending).Clear();
            }
            if (_prewarm.Value && (_autoWaves.Value || _ambush.Value) && _spawnQueue.Count == 0 && !_warming && _warm == null) Prewarm();

            if (Time.time >= _nextHunt)
            {
                _nextHunt = Time.time + _huntInterval.Value;
                var th = Diag.Start();
                foreach (BotOwner bot in _ours)
                {
                    Hunt(bot, player);
                    string w = bot.GetPlayer?.HandsController?.Item?.Id;
                    if (w != null) _weapons[bot] = w;
                }
                Diag.Stop("hunt", th);
            }
        }
        catch (Exception e)
        {
            Logger.LogError(e);
        }
    }

    // ---------------------------------------------------------------- spots

    private Dictionary<string, string> ReadSpots()
    {
        var map = new Dictionary<string, string>();
        foreach (string part in _spots.Value.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq > 0) map[part.Substring(0, eq).Trim()] = part.Substring(eq + 1).Trim();
        }
        return map;
    }

    private void SaveSpot(string location, Player player)
    {
        Vector3 p = player.Position;
        var map = ReadSpots();
        map[location] = string.Format(CultureInfo.InvariantCulture, "{0:F2},{1:F2},{2:F2},{3:F1}", p.x, p.y, p.z, player.Rotation.x);
        var parts = new List<string>();
        foreach (var kv in map) parts.Add(kv.Key + "=" + kv.Value);
        _spots.Value = string.Join(";", parts);
        Say($"Spot saved for {location}");
    }

    private void Teleport(string location, Player player)
    {
        if (!ReadSpots().TryGetValue(location, out string s))
        {
            Say($"No spot saved for {location} (Ctrl+F7 saves one)");
            return;
        }
        string[] v = s.Split(',');
        float F(int i) => float.Parse(v[i], CultureInfo.InvariantCulture);
        player.Teleport(new Vector3(F(0), F(1) + 0.1f, F(2)));
        if (v.Length > 3) player.Rotation = new Vector2(F(3), 0f);
        Say("Teleported");
    }

    // ---------------------------------------------------------------- waves

    private struct Candidate
    {
        public BotZone Zone;
        public ISpawnPoint Point;
        public float Dist;
        public bool Hidden;
        public float Rnd;
    }

    private void StartWave(Player player) => StartWave(player, _waveSize.Value, false, false);

    private void StartWave(Player player, int size, bool quiet, bool ambush)
    {
        BotSpawner spawner = Singleton<IBotGame>.Instance?.BotsController?.BotSpawner;
        if (spawner == null || spawner._allBotZones == null)
        {
            Say("No bot spawner in this raid");
            return;
        }
        if (ambush) _lastAmbushWave = Time.time;
        else _lastWave = Time.time;

        Vector3 me = player.Position;
        Vector3 eye = player.PlayerBones.Head.position;
        var all = new List<Candidate>();
        foreach (BotZone zone in spawner._allBotZones)
        {
            if (zone == null || zone.SpawnPointMarkers == null) continue;
            foreach (SpawnPointMarker m in zone.SpawnPointMarkers)
            {
                if (m == null || m.SpawnPoint == null) continue;
                Vector3 pos = m.SpawnPoint.Position;
                float d = Vector3.Distance(me, pos);
                if (d < _minDist.Value) continue;
                bool hidden = !_preferHidden.Value || Physics.Linecast(eye, pos + Vector3.up * 1.5f, LayersMaskController.HighPolyWithTerrainMask, QueryTriggerInteraction.Ignore);
                all.Add(new Candidate { Zone = zone, Point = m.SpawnPoint, Dist = d, Hidden = hidden, Rnd = UnityEngine.Random.value });
            }
        }
        if (all.Count == 0)
        {
            Say("No spawn points far enough");
            return;
        }

        // In range + hidden first (random among them), then in range, then the closest ones beyond the range.
        float max = _maxDist.Value;
        all.Sort((a, b) =>
        {
            int ga = a.Dist <= max ? (a.Hidden ? 0 : 1) : 2;
            int gb = b.Dist <= max ? (b.Hidden ? 0 : 1) : 2;
            if (ga != gb) return ga.CompareTo(gb);
            return ga == 2 ? a.Dist.CompareTo(b.Dist) : a.Rnd.CompareTo(b.Rnd);
        });

        int count = Mathf.Min(size, all.Count);
        var t0 = Diag.Start();
        for (int i = 0; i < count; i++)
        {
            (ambush ? _pendingAmbush : _pending).Add(Time.time);
            _spawnQueue.Enqueue(new KeyValuePair<Candidate, bool>(all[i], ambush));
        }
        Diag.Stop("wave pick", t0);
        if (quiet) Logger.LogInfo($"auto/respawn: {count} {(ambush ? "ambusher" : "scav")}(s), {all[0].Dist:F0}-{all[count - 1].Dist:F0} m");
        else Say($"Wave: {count} scav(s), {all[0].Dist:F0}-{all[count - 1].Dist:F0} m");
    }

    private Task<BotCreationData> CreateData(BotSpawner spawner) =>
        BotCreationData.Create(new GetProfileDataParams(EPlayerSide.Savage, WildSpawnType.assault, _difficulty.Value, 0f),
            spawner._botCreator, 1, spawner);

    private async void Prewarm()
    {
        if (_warming || (_warm != null && _warmDifficulty == _difficulty.Value)) return;
        BotSpawner spawner = Singleton<IBotGame>.Instance?.BotsController?.BotSpawner;
        if (spawner == null) return;
        _warming = true;
        try
        {
            BotDifficulty diff = _difficulty.Value;
            var t0 = Diag.Start();
            BotCreationData data = await CreateData(spawner);
            Diag.Stop("prepare", t0);
            if (data != null && data.Count > 0) { _warm = data; _warmDifficulty = diff; }
        }
        catch (Exception e)
        {
            _log.LogWarning("prepare: " + e.Message);
        }
        finally
        {
            _warming = false;
        }
    }

    private async void SpawnOne(BotSpawner spawner, Candidate c, bool ambush, bool retried)
    {
        List<float> pending = ambush ? _pendingAmbush : _pending;
        try
        {
            BotCreationData data = null;
            if (_warm != null && _warmDifficulty == _difficulty.Value && _warm.Count > 0) data = _warm;
            _warm = null;
            if (data == null) data = await CreateData(spawner);
            if (data == null || data.Count == 0)
            {
                // The game sometimes hands back no profile ("generate profile with same id"): try once more.
                _log.LogWarning("spawn: no bot profile" + (retried ? ", giving up" : ", retrying"));
                if (!retried) SpawnOne(spawner, c, ambush, true);
                else if (pending.Count > 0) pending.RemoveAt(0);
                return;
            }
            var t0 = Diag.Start();
            spawner.SpawnBotsInZoneOnPositions(new List<ISpawnPoint> { c.Point }, c.Zone, data, bot => OnSpawned(bot, ambush));
            Diag.Stop("spawn", t0);
        }
        catch (Exception e)
        {
            _log.LogError(e);
            if (pending.Count > 0) pending.RemoveAt(0);
        }
    }

    private void OnSpawned(BotOwner bot, bool ambush)
    {
        if (bot == null) return;
        List<float> pending = ambush ? _pendingAmbush : _pending;
        if (pending.Count > 0) pending.RemoveAt(0);
        var t0 = Diag.Start();
        _ours.Add(bot);
        _spawnedAt[bot] = Time.time;
        if (ambush) Ambush.Ours.Add(bot);
        else Rush.Ours.Add(bot);
        Player player = Singleton<GameWorld>.Instance?.MainPlayer;
        if (player != null) Logger.LogInfo($"spawned {bot.Profile?.Nickname} ({bot.Profile?.Info?.Settings?.Role}) at {Vector3.Distance(bot.Position, player.Position):F0} m{(ambush ? " [ambusher]" : "")}");
        if (_push.Value && !ambush) MakePushy(bot);
        if (player != null) Hunt(bot, player);
        Diag.Stop("spawned", t0);
    }

    /// <summary>
    /// Scavs hide and hold when the enemy is farther than Mind.DIST_TO_HIDE_ASSAULT / Shoot.FAR_DISTANCE_*
    /// (AssaultEnemyFar layer, "toofar" in the fight layers). Make every distance a fight distance and turn on
    /// the push-and-suppress layer that normally only hard bots get.
    /// </summary>
    private void MakePushy(BotOwner bot)
    {
        try
        {
            var fs = bot.Settings.FileSettings;
            fs.Mind.DIST_TO_HIDE_ASSAULT = 1000f;
            fs.Shoot.FAR_DISTANCE_ALL_WEAPONS = 1000f;
            fs.Shoot.FAR_DISTANCE_PISTOLS = 1000f;
            fs.Shoot.FAR_DISTANCE_SHOTGUNS = 1000f;
            if (bot.Brain?.BaseBrain is StandardAssaultLayersStrategy || bot.Brain?.BaseBrain is AssaultGroupLayersStrategy)
                bot.Brain.BaseBrain.ActivateLayer(18); // PushAndSuppress
        }
        catch (Exception e)
        {
            Logger.LogWarning("push: " + e.Message);
        }
    }

    /// <summary>Tell the scav's group where you are: they treat you as an enemy and come to check the spot.</summary>
    private static void Hunt(BotOwner bot, Player player)
    {
        try
        {
            if (bot == null || bot.IsDead || bot.BotsGroup == null) return;
            BotsGroup group = bot.BotsGroup;
            if (!group.IsEnemy(player)) group.AddEnemy(player, EBotEnemyCause.addPlayer);
            if (Ambush.Ours.Contains(bot)) return; // ambushers wait; telling them where you are makes them search
            group.ReportAboutEnemy(player, EEnemyPartVisibleType.Sence, bot);
            // Each search point costs a NavMesh path; only add a new one when you've moved.
            if (!LastSearch.TryGetValue(bot, out Vector3 last) || (last - player.Position).sqrMagnitude > 10f * 10f)
            {
                LastSearch[bot] = player.Position;
                group.AddPointToSearch(player.Position, 100f, bot);
            }
        }
        catch (Exception e)
        {
            _log.LogWarning("hunt: " + e.Message);
        }
    }

    // ---------------------------------------------------------------- far scavs

    /// <summary>Removes the mod's scavs that are too far (and out of view) and spawns the same number around you.</summary>
    private void RelocateFar(Player player)
    {
        // Never closer than the spawn range + 30 m, or a scav could be removed right where it spawned.
        float far = Mathf.Max(_farDist.Value, _maxDist.Value + 30f);
        int removed = 0; // regular scavs only; ambushers are refilled by their own count
        for (int i = _ours.Count - 1; i >= 0; i--)
        {
            BotOwner b = _ours[i];
            if (b == null || b.IsDead) continue;
            if ((b.Position - player.Position).sqrMagnitude < far * far) continue;
            if (_spawnedAt.TryGetValue(b, out float at) && Time.time - at < 15f) continue;
            Vector3 head = b.GetPlayer != null ? b.GetPlayer.PlayerBones.Head.position : b.Position;
            if (OnScreen(head)) continue;
            try
            {
                bool ambusher = Ambush.Ours.Contains(b);
                _ours.RemoveAt(i);
                Forget(b);
                b.LeaveData.RemoveFromMap();
                if (!ambusher) removed++;
                else Logger.LogInfo("despawned far ambusher");
            }
            catch (Exception e)
            {
                Logger.LogWarning("despawn: " + e.Message);
            }
        }
        if (removed > 0)
        {
            Logger.LogInfo($"despawned {removed} far scav(s)");
            StartWave(player, removed, true, false);
        }
    }

    private void Forget(BotOwner b)
    {
        _weapons.Remove(b);
        _lastDist.Remove(b);
        Rush.Ours.Remove(b);
        Ambush.Ours.Remove(b);
        Ambush.Spots.Remove(b);
        _spawnedAt.Remove(b);
        LastSearch.Remove(b);
    }

    // ---------------------------------------------------------------- corpses

    private void CleanCorpses(GameWorld world)
    {
        float life = _corpseTime.Value;
        if (life <= 0f) return;
        for (int i = _dead.Count - 1; i >= 0; i--)
        {
            DeadScav d = _dead[i];
            if (Time.time - d.DiedAt < life) continue;
            if (d.Player == null) { _dead.RemoveAt(i); continue; }
            Corpse corpse = CorpseOf(d.Player);
            if (corpse == null)
            {
                if (Time.time - d.DiedAt > life + 30f) _dead.RemoveAt(i); // never became a corpse
                continue;
            }
            Vector3 pos = d.Player.PlayerBones != null ? d.Player.PlayerBones.Pelvis.position : corpse.transform.position;
            if (_corpseHidden.Value && OnScreen(pos)) continue;

            try
            {
                if (d.WeaponId != null)
                {
                    foreach (IKillable loot in world.LootList)
                        if (loot is LootItem li && !(li is Corpse) && li.ItemId == d.WeaponId)
                        {
                            world.DestroyLoot(li);
                            break;
                        }
                }
                world.DestroyLoot(corpse);
            }
            catch (Exception e)
            {
                Logger.LogWarning("corpse: " + e.Message);
            }
            _dead.RemoveAt(i);
        }
    }

    /// <summary>Close, or in the view and not behind a wall.</summary>
    private static bool OnScreen(Vector3 pos)
    {
        Camera cam = CameraManager.Instance?.Camera;
        if (cam == null) return false;
        Vector3 from = cam.transform.position;
        if ((pos - from).sqrMagnitude < 5f * 5f) return true;
        Vector3 v = cam.WorldToViewportPoint(pos);
        if (v.z <= 0f || v.x < -0.1f || v.x > 1.1f || v.y < -0.1f || v.y > 1.1f) return false;
        return !Physics.Linecast(from, pos + Vector3.up * 0.3f, LayersMaskController.HighPolyWithTerrainMask, QueryTriggerInteraction.Ignore);
    }

    // ---------------------------------------------------------------- messages

    private void Say(string text)
    {
        Logger.LogInfo(text);
        _message = text;
        _messageUntil = Time.time + 2.5f;
    }

    private void OnGUI()
    {
        if (_freecam || _labels.Value) DrawLabels();
        if (!_showMessages.Value || _message == null || Time.time > _messageUntil) return;
        GUI.Label(new Rect(20, 20, 600, 24), "Scav Arena: " + _message);
    }

    // ---------------------------------------------------------------- status / labels

    private static string Doing(BotOwner bot, Player player)
    {
        string layer = "?";
        try { layer = bot.Brain?.ActiveLayerName() ?? "?"; } catch { }
        var goal = bot.Memory?.GoalEnemy;
        string target = goal == null ? "no target" : ReferenceEquals(goal.Person, player) ? (goal.IsVisible ? "SEES YOU" : "after you") : "other target";
        return layer + ", " + target;
    }

    private void LogStatus(Player player)
    {
        if (_ours.Count == 0) return;
        var sb = new System.Text.StringBuilder($"status: {_ours.Count} alive");
        foreach (BotOwner bot in _ours)
        {
            if (bot == null || bot.IsDead) continue;
            float d = Vector3.Distance(bot.Position, player.Position);
            string trend = _lastDist.TryGetValue(bot, out float prev) ? (d < prev - 1f ? " closer" : d > prev + 1f ? " farther" : " same") : "";
            _lastDist[bot] = d;
            sb.Append($" | {(Ambush.Ours.Contains(bot) ? "[A] " : "")}{bot.Profile?.Nickname} {d:F0} m{trend}, {Doing(bot, player)}");
        }
        Logger.LogInfo(sb.ToString());
    }

    private void DrawLabels()
    {
        Camera cam = CameraManager.Instance?.Camera;
        Player player = Singleton<GameWorld>.Instance?.MainPlayer;
        if (cam == null || player == null) return;
        if (_labelStyle == null)
        {
            _labelStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.LowerCenter, fontSize = 14, fontStyle = FontStyle.Bold };
            _labelStyle.normal.textColor = Color.yellow;
        }
        float sx = Screen.width / (float)cam.pixelWidth, sy = Screen.height / (float)cam.pixelHeight;
        foreach (BotOwner bot in _ours)
        {
            if (bot == null || bot.IsDead) continue;
            Vector3 head = bot.GetPlayer.PlayerBones.Head.position + Vector3.up * 0.45f;
            Vector3 sp = cam.WorldToScreenPoint(head);
            if (sp.z <= 0f) continue;
            float x = sp.x * sx, y = Screen.height - sp.y * sy;
            string text = $"{(Ambush.Ours.Contains(bot) ? "[AMBUSH] " : "")}{bot.Profile?.Nickname}  {Vector3.Distance(bot.Position, player.Position):F0} m\n{Doing(bot, player)}";
            GUI.Label(new Rect(x - 150, y - 44, 300, 44), text, _labelStyle);
        }
        if (_freecam)
        {
            Vector3 me = player.PlayerBones.Head.position + Vector3.up * 0.45f;
            Vector3 sp = cam.WorldToScreenPoint(me);
            if (sp.z > 0f) GUI.Label(new Rect(sp.x * sx - 50, Screen.height - sp.y * sy - 24, 100, 24), "YOU", _labelStyle);
        }
    }

    // ---------------------------------------------------------------- free cam

    private void SetFreecam(bool on)
    {
        if (on == _freecam) return;
        Player player = Singleton<GameWorld>.Instance?.MainPlayer;
        Camera cam = CameraManager.Instance?.Camera;
        if (on)
        {
            if (player == null || cam == null) return;
            _camPos = cam.transform.position;
            Vector3 e = cam.transform.eulerAngles;
            _camYaw = e.y;
            _camPitch = e.x > 180f ? e.x - 360f : e.x;
            _owner = player.GetComponentInChildren<GamePlayerOwner>(true);
            if (_owner != null) _owner.enabled = false; // the player's input node (movement, look, hands) gets nothing
            Camera.onPreCull += PlaceCamera;
            _freecam = true;
            Say("Free cam on");
        }
        else
        {
            Camera.onPreCull -= PlaceCamera;
            if (_owner != null) _owner.enabled = true;
            _owner = null;
            _freecam = false;
            if (player != null) Say("Free cam off");
        }
    }

    private void MoveFreecam()
    {
        float mx = 0f, my = 0f;
        if (!_axisError)
        {
            try { mx = Input.GetAxisRaw("Mouse X"); my = Input.GetAxisRaw("Mouse Y"); }
            catch (Exception e) { _axisError = true; Logger.LogWarning("free cam mouse: " + e.Message + " (arrow keys turn instead)"); }
        }
        if (Input.GetKey(KeyCode.LeftArrow)) mx -= 2f;
        if (Input.GetKey(KeyCode.RightArrow)) mx += 2f;
        if (Input.GetKey(KeyCode.UpArrow)) my += 1.5f;
        if (Input.GetKey(KeyCode.DownArrow)) my -= 1.5f;
        _camYaw += mx * _camSens.Value;
        _camPitch = Mathf.Clamp(_camPitch - my * _camSens.Value, -89f, 89f);

        Quaternion rot = Quaternion.Euler(_camPitch, _camYaw, 0f);
        Vector3 move = Vector3.zero;
        if (Input.GetKey(KeyCode.W)) move += rot * Vector3.forward;
        if (Input.GetKey(KeyCode.S)) move -= rot * Vector3.forward;
        if (Input.GetKey(KeyCode.D)) move += rot * Vector3.right;
        if (Input.GetKey(KeyCode.A)) move -= rot * Vector3.right;
        if (Input.GetKey(KeyCode.Space) || Input.GetKey(KeyCode.E)) move += Vector3.up;
        if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.Q)) move -= Vector3.up;
        float speed = _camSpeed.Value * (Input.GetKey(KeyCode.LeftShift) ? 4f : 1f);
        _camPos += move * (speed * Time.unscaledDeltaTime);
    }

    private void PlaceCamera(Camera cam)
    {
        if (!_freecam || cam == null || cam != CameraManager.Instance?.Camera) return;
        cam.transform.SetPositionAndRotation(_camPos, Quaternion.Euler(_camPitch, _camYaw, 0f));
    }
}
